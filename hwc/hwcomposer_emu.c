/*
 * Hardware composer HAL (HWC 1.2) for the Clova Desk emulator.
 *
 * Without a hwcomposer, SurfaceFlinger blends every full-screen layer with the stock GLES 1.x
 * software renderer (pixelflinger) on one thread, then copies the result to the framebuffer.  Under
 * QEMU's TCG that takes about 65 ms per frame.  This HAL blends the layers itself, on several
 * threads, and writes each finished row straight to /dev/graphics/fb0.  Rows are built in a line
 * buffer, so the window never shows a half-composed row.
 *
 * Layers it cannot handle (rotation, unknown pixel formats, coverage blending ...) make the whole
 * frame fall back to SurfaceFlinger's GLES composition; only the final copy is then done here.
 *
 * A gralloc.default buffer handle does not tell width, stride or format.  SurfaceFlinger allocates
 * all graphic buffers in its own process, where this library lives too, so the allocator is wrapped
 * (in memory only) to record them.
 *
 * Statistics: "dumpsys SurfaceFlinger", section "h/w composer state".
 */
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <pthread.h>
#include <stdatomic.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/ioctl.h>
#include <sys/mman.h>
#include <sys/resource.h>
#include <time.h>
#include <unistd.h>
#include <linux/fb.h>
#include <android/log.h>
#include <hardware/hardware.h>
#include <hardware/gralloc.h>
#include <hardware/hwcomposer.h>

#define LOG(...) __android_log_print(ANDROID_LOG_INFO, "hwc-emu", __VA_ARGS__)
#define WORKERS     3       /* plus the calling thread */
#define CHUNK       25      /* rows per work item */
#define MAX_LAYERS  32
#define MAX_WIDTH   4096

/*
 * The device's (Qualcomm) SurfaceFlinger was built with a 128-byte hwc_layer_1_t: same fields as in
 * AOSP's header, but more reserved bytes at the end (AOSP: 120).  Never index hwLayers[] directly.
 */
#define LAYER_SIZE  128
_Static_assert(sizeof(hwc_layer_1_t) <= LAYER_SIZE, "hwc_layer_1_t");

static inline hwc_layer_1_t *layer_at(hwc_display_contents_1_t *c, size_t i)
{
    return (hwc_layer_1_t *)((char *)c->hwLayers + i * LAYER_SIZE);
}

static int64_t now_ns(void)
{
    struct timespec t;
    clock_gettime(CLOCK_MONOTONIC, &t);
    return t.tv_sec * 1000000000LL + t.tv_nsec;
}

/* ---- buffer geometry, recorded by the wrapped allocator ---------------------------------- */

struct buf { struct buf *next; buffer_handle_t h; int width, height, stride, format; };
static struct buf *g_bufs;
static pthread_mutex_t g_buf_lock = PTHREAD_MUTEX_INITIALIZER;
static const gralloc_module_t *g_gralloc;
static int (*g_open)(const hw_module_t *, const char *, hw_device_t **);
static int (*g_alloc)(alloc_device_t *, int, int, int, int, buffer_handle_t *, int *);
static int (*g_free)(alloc_device_t *, buffer_handle_t);

static int find_buf(buffer_handle_t h, struct buf *out)
{
    pthread_mutex_lock(&g_buf_lock);
    struct buf *b = g_bufs;
    while (b && b->h != h)
        b = b->next;
    if (b)
        *out = *b;
    pthread_mutex_unlock(&g_buf_lock);
    return b != NULL;
}

static int wrap_alloc(alloc_device_t *d, int w, int h, int format, int usage, buffer_handle_t *handle, int *stride)
{
    int r = g_alloc(d, w, h, format, usage, handle, stride);
    struct buf *b;
    if (!r && (b = malloc(sizeof *b))) {
        b->h = *handle; b->width = w; b->height = h; b->stride = *stride; b->format = format;
        pthread_mutex_lock(&g_buf_lock);
        b->next = g_bufs;
        g_bufs = b;
        pthread_mutex_unlock(&g_buf_lock);
    }
    return r;
}

static int wrap_free(alloc_device_t *d, buffer_handle_t h)
{
    pthread_mutex_lock(&g_buf_lock);
    for (struct buf **p = &g_bufs; *p; p = &(*p)->next)
        if ((*p)->h == h) {
            struct buf *b = *p;
            *p = b->next;
            free(b);
            break;
        }
    pthread_mutex_unlock(&g_buf_lock);
    return g_free(d, h);
}

static int wrap_open(const hw_module_t *m, const char *name, hw_device_t **dev)
{
    int r = g_open(m, name, dev);
    if (!r && !strcmp(name, GRALLOC_HARDWARE_GPU0)) {
        alloc_device_t *a = (alloc_device_t *)*dev;
        g_alloc = a->alloc;
        g_free = a->free;
        a->alloc = wrap_alloc;
        a->free = wrap_free;
    }
    return r;
}

static int hook_gralloc(void)
{
    const hw_module_t *m;
    int r = hw_get_module(GRALLOC_HARDWARE_MODULE_ID, &m);
    if (r)
        return r;
    g_gralloc = (const gralloc_module_t *)m;
    if (g_open)
        return 0;
    uintptr_t page = sysconf(_SC_PAGESIZE), a = (uintptr_t)&m->methods->open;
    if (mprotect((void *)(a & ~(page - 1)), page, PROT_READ | PROT_WRITE))
        return -errno;
    g_open = m->methods->open;
    m->methods->open = wrap_open;
    return 0;
}

/* ---- pixels -------------------------------------------------------------------------------- */

/* d * a / 256 for all four channels; a = 0..256 */
static inline uint32_t mul(uint32_t d, uint32_t a)
{
    uint64_t x = ((uint64_t)(d & 0xff00ff00u) << 24) | (d & 0x00ff00ffu);
    x = ((x * a) >> 8) & 0x00ff00ff00ff00ffull;
    return (uint32_t)(x >> 24) | (uint32_t)x;
}

static inline uint32_t over(uint32_t s, uint32_t d)     /* premultiplied */
{
    uint32_t a = 255 - (s >> 24);
    return s + mul(d, a + (a >> 7));
}

static void blend_row(uint32_t *d, const uint32_t *s, int n)
{
    for (; n >= 4; n -= 4, s += 4, d += 4) {
        uint64_t p, q;
        memcpy(&p, s, 8);
        memcpy(&q, s + 2, 8);
        if (!(p | q))
            continue;
        if (((p & q) & 0xff000000ff000000ull) == 0xff000000ff000000ull) {
            memcpy(d, &p, 8);
            memcpy(d + 2, &q, 8);
            continue;
        }
        for (int i = 0; i < 4; i++)
            if (s[i])
                d[i] = over(s[i], d[i]);
    }
    for (; n > 0; n--, s++, d++)
        *d = over(*s, *d);
}

struct src {
    const uint8_t *base;            /* NULL: black, covered with "alpha" (SurfaceFlinger's dim layer) */
    int bpr, format, opaque;
    uint32_t alpha;                 /* 0..256 */
    int l, t, r, b;                 /* on the screen, clipped */
    int x0, y0, dx, dy;             /* source position of (l, t) and step, 16.16 */
};

static void fetch_row(uint32_t *d, const struct src *s, int y, int n)
{
    int sy = (s->y0 + (int64_t)(y - s->t) * s->dy) >> 16;
    const uint8_t *row = s->base + (size_t)sy * s->bpr;
    int x = s->x0;

    if (s->format == HAL_PIXEL_FORMAT_RGB_565) {
        const uint16_t *p = (const uint16_t *)row;
        for (int i = 0; i < n; i++, x += s->dx) {
            uint32_t v = p[x >> 16], r = v >> 11, g = (v >> 5) & 63, b = v & 31;
            d[i] = 0xff000000u | ((b << 3 | b >> 2) << 16) | ((g << 2 | g >> 4) << 8) | (r << 3 | r >> 2);
        }
    } else {
        const uint32_t *p = (const uint32_t *)row;
        if (s->dx == 65536)
            memcpy(d, p + (x >> 16), n * 4);
        else
            for (int i = 0; i < n; i++, x += s->dx)
                d[i] = p[x >> 16];
        if (s->format == HAL_PIXEL_FORMAT_BGRA_8888)
            for (int i = 0; i < n; i++)
                d[i] = (d[i] & 0xff00ff00u) | ((d[i] >> 16) & 0xff) | ((d[i] & 0xff) << 16);
        if (s->format == HAL_PIXEL_FORMAT_RGBX_8888)
            for (int i = 0; i < n; i++)
                d[i] |= 0xff000000u;
    }
    if (s->alpha != 256)
        for (int i = 0; i < n; i++)
            d[i] = mul(d[i], s->alpha);
}

/* ---- frame composition ----------------------------------------------------------------------- */

static struct { uint8_t *mem; int width, height, bpr; size_t size; struct fb_var_screeninfo var; } g_fb;
static struct src g_src[MAX_LAYERS];
static int g_nsrc;

static int is_plain(const struct src *s)        /* rows can be used in place */
{
    return s->base && s->dx == 65536 && s->alpha == 256 &&
           (s->format == HAL_PIXEL_FORMAT_RGBA_8888 || (s->format == HAL_PIXEL_FORMAT_RGBX_8888 && s->opaque));
}

static const uint32_t *plain_row(const struct src *s, int y)
{
    int sy = (s->y0 + (int64_t)(y - s->t) * s->dy) >> 16;
    return (const uint32_t *)(s->base + (size_t)sy * s->bpr) + (s->x0 >> 16);
}

static void compose_rows(int y, int end)
{
    uint32_t line[MAX_WIDTH], tmp[MAX_WIDTH];

    for (; y < end; y++) {
        uint32_t *out = (uint32_t *)(g_fb.mem + (size_t)y * g_fb.bpr);
        int first = -1, above = 0;
        for (int i = g_nsrc - 1; i >= 0; i--) {
            const struct src *s = &g_src[i];
            if (y < s->t || y >= s->b)
                continue;
            if (s->opaque && s->l == 0 && s->r == g_fb.width) {
                first = i;
                break;
            }
            above++;
        }
        if (first >= 0 && !above && is_plain(&g_src[first])) {
            memcpy(out, plain_row(&g_src[first], y), g_fb.width * 4);
            continue;
        }
        if (first < 0)
            memset(line, 0, g_fb.width * 4);
        for (int i = first < 0 ? 0 : first; i < g_nsrc; i++) {
            const struct src *s = &g_src[i];
            if (y < s->t || y >= s->b)
                continue;
            int n = s->r - s->l;
            if (!s->base) {
                for (int x = s->l; x < s->r; x++)
                    line[x] = mul(line[x], 256 - s->alpha);
            } else if (s->opaque) {
                if (is_plain(s))
                    memcpy(line + s->l, plain_row(s, y), n * 4);
                else
                    fetch_row(line + s->l, s, y, n);
            } else if (is_plain(s)) {
                blend_row(line + s->l, plain_row(s, y), n);
            } else {
                fetch_row(tmp, s, y, n);
                blend_row(line + s->l, tmp, n);
            }
        }
        memcpy(out, line, g_fb.width * 4);
    }
}

static pthread_mutex_t g_work_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_work_cond = PTHREAD_COND_INITIALIZER, g_done_cond = PTHREAD_COND_INITIALIZER;
static unsigned g_generation;
static int g_busy, g_nworkers;
static atomic_int g_next_row;

static void run_chunks(void)
{
    int y;
    while ((y = atomic_fetch_add(&g_next_row, CHUNK)) < g_fb.height)
        compose_rows(y, y + CHUNK < g_fb.height ? y + CHUNK : g_fb.height);
}

static void *worker(void *arg)
{
    unsigned seen = 0;
    (void)arg;
    setpriority(PRIO_PROCESS, gettid(), -8);
    for (;;) {
        pthread_mutex_lock(&g_work_lock);
        while (g_generation == seen)
            pthread_cond_wait(&g_work_cond, &g_work_lock);
        seen = g_generation;
        pthread_mutex_unlock(&g_work_lock);
        run_chunks();
        pthread_mutex_lock(&g_work_lock);
        if (--g_busy == 0)
            pthread_cond_signal(&g_done_cond);
        pthread_mutex_unlock(&g_work_lock);
    }
    return NULL;
}

static void compose(void)
{
    pthread_mutex_lock(&g_work_lock);
    atomic_store(&g_next_row, 0);
    g_busy = g_nworkers;
    g_generation++;
    pthread_cond_broadcast(&g_work_cond);
    pthread_mutex_unlock(&g_work_lock);
    run_chunks();
    pthread_mutex_lock(&g_work_lock);
    while (g_busy)
        pthread_cond_wait(&g_done_cond, &g_work_lock);
    pthread_mutex_unlock(&g_work_lock);
}

/* layer -> src.  0: cannot be composed here */
static int make_src(const hwc_layer_1_t *l, struct src *s)
{
    int dw = l->displayFrame.right - l->displayFrame.left, dh = l->displayFrame.bottom - l->displayFrame.top;
    struct buf b;
    void *base = NULL;

    /* a layer without a buffer always has the skip flag; it is handled below */
    if ((l->handle && (l->flags & HWC_SKIP_LAYER)) || l->transform || dw <= 0 || dh <= 0 ||
        (l->blending != HWC_BLENDING_NONE && l->blending != HWC_BLENDING_PREMULT))
        return 0;
    memset(s, 0, sizeof *s);
    s->alpha = l->blending == HWC_BLENDING_NONE ? 256 : l->planeAlpha + (l->planeAlpha >> 7);
    s->l = l->displayFrame.left < 0 ? 0 : l->displayFrame.left;
    s->t = l->displayFrame.top < 0 ? 0 : l->displayFrame.top;
    s->r = l->displayFrame.right > g_fb.width ? g_fb.width : l->displayFrame.right;
    s->b = l->displayFrame.bottom > g_fb.height ? g_fb.height : l->displayFrame.bottom;
    if (s->r < s->l)
        s->r = s->l;
    if (!l->handle)                 /* dim layer, or a window that was never drawn: black with planeAlpha */
        return 1;
    if (!find_buf(l->handle, &b))
        return 0;
    switch (b.format) {
    case HAL_PIXEL_FORMAT_RGBA_8888: case HAL_PIXEL_FORMAT_RGBX_8888: case HAL_PIXEL_FORMAT_BGRA_8888:
        s->bpr = b.stride * 4;
        break;
    case HAL_PIXEL_FORMAT_RGB_565:
        s->bpr = b.stride * 2;
        break;
    default:
        return 0;
    }
    hwc_rect_t c = l->sourceCropi;
    if (c.left < 0 || c.top < 0 || c.right > b.width || c.bottom > b.height || c.right <= c.left || c.bottom <= c.top)
        return 0;
    if (g_gralloc->lock(g_gralloc, l->handle, GRALLOC_USAGE_SW_READ_OFTEN, 0, 0, b.width, b.height, &base) || !base)
        return 0;
    g_gralloc->unlock(g_gralloc, l->handle);    /* gralloc.default keeps the mapping; lock only returns it */
    s->base = base;
    s->format = b.format;
    s->opaque = s->alpha == 256 && (l->blending == HWC_BLENDING_NONE || b.format == HAL_PIXEL_FORMAT_RGBX_8888 ||
                                    b.format == HAL_PIXEL_FORMAT_RGB_565);
    s->dx = ((int64_t)(c.right - c.left) << 16) / dw;
    s->dy = ((int64_t)(c.bottom - c.top) << 16) / dh;
    s->x0 = (c.left << 16) + (int)((int64_t)(s->l - l->displayFrame.left) * s->dx);
    s->y0 = (c.top << 16) + (int)((int64_t)(s->t - l->displayFrame.top) * s->dy);
    return 1;
}

/* the GLES fallback's result: always the whole screen (SurfaceFlinger leaves displayFrame invalid) */
static int make_target(const hwc_layer_1_t *target, struct src *s)
{
    hwc_layer_1_t l = *target;
    hwc_rect_t full = { 0, 0, g_fb.width, g_fb.height };
    l.flags = 0;
    l.transform = 0;
    l.blending = HWC_BLENDING_NONE;
    l.sourceCropi = full;
    l.displayFrame = full;
    return l.handle && make_src(&l, s);
}

/* ---- HWC device -------------------------------------------------------------------------------- */

static const hwc_procs_t *g_procs;
static pthread_mutex_t g_vsync_lock = PTHREAD_MUTEX_INITIALIZER;
static pthread_cond_t g_vsync_cond = PTHREAD_COND_INITIALIZER;
static int g_vsync_on;
static int64_t g_period = 16666667;
static unsigned g_frames, g_gles_frames;
static int64_t g_compose_ns, g_compose_max;

static void *vsync_thread(void *arg)
{
    int64_t next = now_ns();
    (void)arg;
    setpriority(PRIO_PROCESS, gettid(), -8);
    for (;;) {
        pthread_mutex_lock(&g_vsync_lock);
        while (!g_vsync_on || !g_procs)
            pthread_cond_wait(&g_vsync_cond, &g_vsync_lock);
        pthread_mutex_unlock(&g_vsync_lock);
        int64_t now = now_ns();
        next += g_period;
        if (next < now)             /* stay on the same phase */
            next += (now - next + g_period - 1) / g_period * g_period;
        struct timespec ts = { next / 1000000000LL, next % 1000000000LL };
        while (clock_nanosleep(CLOCK_MONOTONIC, TIMER_ABSTIME, &ts, NULL) == EINTR)
            ;
        if (g_vsync_on)
            g_procs->vsync(g_procs, HWC_DISPLAY_PRIMARY, next);
    }
    return NULL;
}

/*
 * Decision of the last prepare().  set() must not look at compositionType instead: SurfaceFlinger
 * turns layers with the skip flag back into HWC_FRAMEBUFFER after prepare().
 */
static int g_own;

static int hwc_prepare(struct hwc_composer_device_1 *dev, size_t n, hwc_display_contents_1_t **displays)
{
    (void)dev;
    for (size_t d = 0; d < n; d++) {
        hwc_display_contents_1_t *c = displays[d];
        if (!c)
            continue;
        size_t count = 0;
        struct src s;
        int ok = d == HWC_DISPLAY_PRIMARY;
        for (size_t i = 0; i < c->numHwLayers; i++)
            if (layer_at(c, i)->compositionType != HWC_FRAMEBUFFER_TARGET) {
                count++;
                ok = ok && make_src(layer_at(c, i), &s);
            }
        ok = ok && count <= MAX_LAYERS;
        for (size_t i = 0; i < c->numHwLayers; i++) {
            hwc_layer_1_t *l = layer_at(c, i);
            if (l->compositionType == HWC_FRAMEBUFFER_TARGET)
                continue;
            l->compositionType = ok ? HWC_OVERLAY : HWC_FRAMEBUFFER;
            /* with the flag, a window that was never drawn would cost a useless GLES pass per frame */
            if (ok && !l->handle)
                l->flags &= ~HWC_SKIP_LAYER;
        }
        if (d == HWC_DISPLAY_PRIMARY)
            g_own = ok;
    }
    return 0;
}

static int hwc_set(struct hwc_composer_device_1 *dev, size_t n, hwc_display_contents_1_t **displays)
{
    (void)dev;
    for (size_t d = 0; d < n; d++) {
        hwc_display_contents_1_t *c = displays[d];
        if (!c)
            continue;
        for (size_t i = 0; i < c->numHwLayers; i++) {
            hwc_layer_1_t *l = layer_at(c, i);
            if (l->acquireFenceFd >= 0) {
                struct pollfd p = { .fd = l->acquireFenceFd, .events = POLLIN };
                poll(&p, 1, 1000);
                close(l->acquireFenceFd);
                l->acquireFenceFd = -1;
            }
            l->releaseFenceFd = -1;
        }
        c->retireFenceFd = -1;
        if (d != HWC_DISPLAY_PRIMARY)
            continue;
        int gles = !g_own;
        int64_t t = now_ns();
        g_nsrc = 0;
        for (size_t i = 0; i < c->numHwLayers; i++) {
            hwc_layer_1_t *l = layer_at(c, i);
            if ((l->compositionType == HWC_FRAMEBUFFER_TARGET) != gles || g_nsrc == MAX_LAYERS)
                continue;
            g_nsrc += gles ? make_target(l, &g_src[g_nsrc]) : make_src(l, &g_src[g_nsrc]);
        }
        if (gles && !g_nsrc)
            continue;               /* nothing was rendered yet */
        compose();
        t = now_ns() - t;
        g_frames++;
        g_gles_frames += gles;
        g_compose_ns += t;
        if (t > g_compose_max)
            g_compose_max = t;
    }
    return 0;
}

static int hwc_event_control(struct hwc_composer_device_1 *dev, int disp, int event, int enabled)
{
    (void)dev;
    if (disp != HWC_DISPLAY_PRIMARY || event != HWC_EVENT_VSYNC)
        return -EINVAL;
    pthread_mutex_lock(&g_vsync_lock);
    g_vsync_on = enabled;
    pthread_cond_signal(&g_vsync_cond);
    pthread_mutex_unlock(&g_vsync_lock);
    return 0;
}

static int hwc_blank(struct hwc_composer_device_1 *dev, int disp, int blank)
{
    (void)dev;
    if (disp == HWC_DISPLAY_PRIMARY && blank)
        memset(g_fb.mem, 0, (size_t)g_fb.bpr * g_fb.height);
    return 0;
}

static int hwc_query(struct hwc_composer_device_1 *dev, int what, int *value)
{
    (void)dev;
    switch (what) {
    case HWC_BACKGROUND_LAYER_SUPPORTED: *value = 0; return 0;
    case HWC_VSYNC_PERIOD: *value = g_period; return 0;
    case HWC_DISPLAY_TYPES_SUPPORTED: *value = HWC_DISPLAY_PRIMARY_BIT; return 0;
    }
    return -EINVAL;
}

static void hwc_register_procs(struct hwc_composer_device_1 *dev, const hwc_procs_t *procs)
{
    (void)dev;
    pthread_mutex_lock(&g_vsync_lock);
    g_procs = procs;
    pthread_cond_signal(&g_vsync_cond);
    pthread_mutex_unlock(&g_vsync_lock);
}

static void hwc_dump(struct hwc_composer_device_1 *dev, char *buf, int len)
{
    (void)dev;
    snprintf(buf, len, "  hwc-emu: frames=%u gles=%u compose_avg_us=%lld compose_max_us=%lld compose_total_us=%lld threads=%d\n",
             g_frames, g_gles_frames, (long long)(g_frames ? g_compose_ns / g_frames / 1000 : 0),
             (long long)(g_compose_max / 1000), (long long)(g_compose_ns / 1000), g_nworkers + 1);
}

static int hwc_get_configs(struct hwc_composer_device_1 *dev, int disp, uint32_t *configs, size_t *num)
{
    (void)dev;
    if (disp != HWC_DISPLAY_PRIMARY)
        return -EINVAL;
    if (*num)
        configs[0] = 0;
    *num = 1;
    return 0;
}

static int hwc_get_attributes(struct hwc_composer_device_1 *dev, int disp, uint32_t config, const uint32_t *attr, int32_t *v)
{
    (void)dev; (void)config;
    if (disp != HWC_DISPLAY_PRIMARY)
        return -EINVAL;
    for (int i = 0; attr[i] != HWC_DISPLAY_NO_ATTRIBUTE; i++)
        switch (attr[i]) {
        case HWC_DISPLAY_VSYNC_PERIOD: v[i] = g_period; break;
        case HWC_DISPLAY_WIDTH: v[i] = g_fb.width; break;
        case HWC_DISPLAY_HEIGHT: v[i] = g_fb.height; break;
        case HWC_DISPLAY_DPI_X: v[i] = g_fb.var.width ? g_fb.width * 25400LL / g_fb.var.width : 160000; break;
        case HWC_DISPLAY_DPI_Y: v[i] = g_fb.var.height ? g_fb.height * 25400LL / g_fb.var.height : 160000; break;
        default: v[i] = 0;
        }
    return 0;
}

static int hwc_close(hw_device_t *dev)
{
    (void)dev;                      /* SurfaceFlinger keeps it for its whole life */
    return 0;
}

static struct hwc_composer_device_1 g_dev;

static int hwc_open(const hw_module_t *module, const char *name, hw_device_t **device)
{
    struct fb_fix_screeninfo fix;
    pthread_t t;

    if (strcmp(name, HWC_HARDWARE_COMPOSER))
        return -EINVAL;
    int fd = open("/dev/graphics/fb0", O_RDWR | O_CLOEXEC);
    if (fd < 0)
        return -errno;
    if (ioctl(fd, FBIOGET_FSCREENINFO, &fix) || ioctl(fd, FBIOGET_VSCREENINFO, &g_fb.var) ||
        g_fb.var.bits_per_pixel != 32 || g_fb.var.red.offset != 0 || g_fb.var.xres > MAX_WIDTH) {
        close(fd);
        return -ENODEV;
    }
    g_fb.width = g_fb.var.xres;
    g_fb.height = g_fb.var.yres;
    g_fb.bpr = fix.line_length;
    g_fb.size = fix.smem_len;
    g_fb.mem = mmap(NULL, g_fb.size, PROT_READ | PROT_WRITE, MAP_SHARED, fd, 0);
    close(fd);
    if (g_fb.mem == MAP_FAILED)
        return -ENOMEM;
    int r = hook_gralloc();
    if (r) {
        LOG("cannot wrap gralloc: %d", r);
        return r;
    }
    while (g_nworkers < WORKERS && !pthread_create(&t, NULL, worker, NULL))
        g_nworkers++;
    if (pthread_create(&t, NULL, vsync_thread, NULL))
        return -ENOMEM;

    g_dev.common.tag = HARDWARE_DEVICE_TAG;
    g_dev.common.version = HWC_DEVICE_API_VERSION_1_2;
    g_dev.common.module = (hw_module_t *)module;
    g_dev.common.close = hwc_close;
    g_dev.prepare = hwc_prepare;
    g_dev.set = hwc_set;
    g_dev.eventControl = hwc_event_control;
    g_dev.blank = hwc_blank;
    g_dev.query = hwc_query;
    g_dev.registerProcs = hwc_register_procs;
    g_dev.dump = hwc_dump;
    g_dev.getDisplayConfigs = hwc_get_configs;
    g_dev.getDisplayAttributes = hwc_get_attributes;
    *device = &g_dev.common;
    LOG("%dx%d, %d threads", g_fb.width, g_fb.height, g_nworkers + 1);
    return 0;
}

static struct hw_module_methods_t g_methods = { .open = hwc_open };

__attribute__((visibility("default"))) hwc_module_t HAL_MODULE_INFO_SYM = {
    .common = {
        .tag = HARDWARE_MODULE_TAG,
        .module_api_version = HWC_MODULE_API_VERSION_0_1,
        .hal_api_version = HARDWARE_HAL_API_VERSION,
        .id = HWC_HARDWARE_MODULE_ID,
        .name = "Clova Desk emulator composer",
        .author = "emulator",
        .methods = &g_methods,
    },
};
