/*
 * Stand-in for the stock libGLES_android.so (Android's built-in software GLES 1.x renderer) in
 * /system/lib/egl and /system/lib64/egl.
 *
 * Android's EGL loader (libEGL.so) dlopen()s that one file, finds eglGetProcAddress() in it with
 * dlsym() and then obtains every other eglXxx and glXxx entry point either with dlsym() or, when that
 * fails, through eglGetProcAddress().  This library therefore exports nothing but eglGetProcAddress()
 * and forwards it to one of two implementations, chosen once per process when the library is loaded:
 *
 *   Mesa (software rasterizer "softpipe": GLES 1.x, 2.0 and 3.x, pbuffers and surfaceless contexts)
 *       - used by every normal process.  Zygote loads the driver before it forks, so all apps inherit it.
 *   the stock libGLES_android.so (copy: libGLES_agl.so, GLES 1.x only, but it can draw into windows)
 *       - used by SurfaceFlinger and the boot animation, which need window surfaces, and by every
 *         process when the property emu.gles is "agl".
 *
 * Mesa's EGL chooses its platform from the environment.  There is no DRM device, so the "surfaceless"
 * platform is used.
 *
 * Being loaded by zygote also makes this the place to replace two slow libskia functions (skia_fast.c).
 */
#define _GNU_SOURCE
#include <dlfcn.h>
#include <fcntl.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <unistd.h>
#include <sys/system_properties.h>
#include <android/log.h>
#include "skia_fast.h"

#ifndef EGLDIR
#error EGLDIR must name the directory of the drivers, e.g. -DEGLDIR='"/system/lib64/egl"'
#endif

typedef void (*proc_t)(void);
typedef proc_t (*getproc_t)(const char *);

static void *g_agl;            /* stock renderer */
static getproc_t g_agl_getproc;
static getproc_t g_mesa_getproc;
static int g_trace;            /* log selected EGL calls to logcat */

/* processes that draw into windows with EGL and are not served by the Mesa build */
static int needs_stock_driver(void)
{
    static const char *const names[] = { "surfaceflinger", "bootanimation", NULL };
    char buf[256];
    char value[PROP_VALUE_MAX] = "";
    ssize_t n;
    int fd;

    if (__system_property_get("emu.gles", value) > 0 && !strcmp(value, "agl"))
        return 1;
    fd = open("/proc/self/cmdline", O_RDONLY | O_CLOEXEC);
    if (fd < 0)
        return 1;
    n = read(fd, buf, sizeof buf - 1);
    close(fd);
    if (n <= 0)
        return 1;
    buf[n] = '\0';                         /* the first argument ends at the first NUL */
    const char *base = strrchr(buf, '/');
    base = base ? base + 1 : buf;
    for (int i = 0; names[i]; i++)
        if (!strcmp(base, names[i]))
            return 1;
    return 0;
}

__attribute__((constructor)) static void clova_emu_gles_init(void)
{
    char tv[PROP_VALUE_MAX] = "";
    g_trace = __system_property_get("emu.gles.trace", tv) > 0 && tv[0] == '1';
    int replaced = skia_fast_install();
    if (replaced)
        __android_log_print(ANDROID_LOG_INFO, "emu-gles", "%d libskia functions replaced", replaced);
    if (!needs_stock_driver()) {
        setenv("EGL_PLATFORM", "surfaceless", 0);
        void *mesa = dlopen(EGLDIR "/libEGL_mesa.so.1", RTLD_NOW | RTLD_LOCAL);
        if (mesa) {
            g_mesa_getproc = (getproc_t)dlsym(mesa, "eglGetProcAddress");
            if (g_mesa_getproc)
                return;
        }
    }
    g_agl = dlopen(EGLDIR "/libGLES_agl.so", RTLD_NOW | RTLD_LOCAL);
    if (g_agl)
        g_agl_getproc = (getproc_t)dlsym(g_agl, "eglGetProcAddress");
}

/* ---- optional call trace (property emu.gles.trace = 1 when the process starts): logcat tag "emu-gles" */
typedef void *(*create_ctx_t)(void *, void *, void *, const int *);
typedef unsigned (*make_cur_t)(void *, void *, void *, void *);
typedef const unsigned char *(*get_str_t)(unsigned);
static create_ctx_t g_real_create;
static make_cur_t g_real_make;

static void *trace_create_context(void *dpy, void *cfg, void *share, const int *attr)
{
    char b[160] = "";
    int n = 0;
    for (int i = 0; attr && attr[i] != 0x3038 && i < 16; i += 2)
        n += snprintf(b + n, sizeof b - n, " %x=%d", attr[i], attr[i + 1]);
    void *r = g_real_create(dpy, cfg, share, attr);
    __android_log_print(ANDROID_LOG_INFO, "emu-gles", "eglCreateContext cfg=%p share=%p attr:%s -> %p", cfg, share, b, r);
    return r;
}

static unsigned trace_make_current(void *dpy, void *draw, void *read, void *ctx)
{
    unsigned r = g_real_make(dpy, draw, read, ctx);
    get_str_t gs = (get_str_t)g_mesa_getproc("glGetString");
    __android_log_print(ANDROID_LOG_INFO, "emu-gles",
                        "eglMakeCurrent draw=%p read=%p ctx=%p -> %u ; glGetString(EXTENSIONS)=%p VERSION=%p",
                        draw, read, ctx, r, gs ? gs(0x1F03) : 0, gs ? gs(0x1F02) : 0);
    return r;
}

__attribute__((visibility("default")))
proc_t eglGetProcAddress(const char *name)
{
    proc_t f;

    if (g_mesa_getproc && g_trace) {
        if (!strcmp(name, "eglCreateContext")) {
            g_real_create = (create_ctx_t)g_mesa_getproc(name);
            return (proc_t)trace_create_context;
        }
        if (!strcmp(name, "eglMakeCurrent")) {
            g_real_make = (make_cur_t)g_mesa_getproc(name);
            return (proc_t)trace_make_current;
        }
    }
    if (g_mesa_getproc)
        return g_mesa_getproc(name);
    if (!g_agl)
        return NULL;
    f = (proc_t)dlsym(g_agl, name);        /* libagl exports its GLES 1.x functions */
    if (!f && g_agl_getproc)
        f = g_agl_getproc(name);
    return f;
}
