/*
 * Replacements for the two libskia.so functions that take most of the time when apps draw on the CPU:
 * bilinear scaling of opaque bitmaps (full-screen backgrounds) and blending of premultiplied pixels.
 *
 * The stock versions use widening NEON multiplications.  On a real Cortex-A53 that is the fast way;
 * QEMU executes each of them through a helper function.  Plain integer arithmetic on several colour
 * channels at once, and NEON operations that keep the lane width (and, shift, add, 16-bit mul),
 * translate to a few host instructions instead.  The results are identical (test/skiatest.c).
 *
 * libskia.so on the system partition stays as it is: skia_fast_install() writes a jump over the start
 * of the functions in memory.  It runs in zygote (which loads the EGL driver before it forks), so every
 * app inherits the change.  androidboot.emu_skia=stock turns it off.
 */
#include <arm_neon.h>
#include <dlfcn.h>
#include <stdint.h>
#include <string.h>
#include <sys/mman.h>
#include <unistd.h>
#include <sys/system_properties.h>
#include "skia_fast.h"

/* SkBitmapProcState starts with the source SkPixmap */
struct proc_state { const uint8_t *pixels; const void *color_table; size_t row_bytes; };

/* the four channels of a pixel in 16-bit lanes */
#ifdef __LP64__
typedef uint64_t lanes;
static inline lanes widen(uint32_t p) { return ((uint64_t)(p & 0xff00ff00u) << 24) | (p & 0x00ff00ffu); }
static inline lanes mix(lanes a, uint32_t wa, lanes b, uint32_t wb) { return a * wa + b * wb; }
static inline uint32_t narrow(lanes v)      /* / 256 */
{
    v = (v >> 8) & 0x00ff00ff00ff00ffull;
    return (uint32_t)(v >> 24) | (uint32_t)v;
}
#else
typedef struct { uint32_t rb, ag; } lanes;
static inline lanes widen(uint32_t p) { lanes v = { p & 0x00ff00ffu, (p >> 8) & 0x00ff00ffu }; return v; }
static inline lanes mix(lanes a, uint32_t wa, lanes b, uint32_t wb)
{
    lanes v = { a.rb * wa + b.rb * wb, a.ag * wa + b.ag * wb };
    return v;
}
static inline uint32_t narrow(lanes v) { return ((v.rb >> 8) & 0x00ff00ffu) | (v.ag & 0xff00ff00u); }
#endif

/* xy[0]: y0 << 18 | fraction (4 bits) << 14 | y1;  xy[1..count]: the same for x */
static void filter_lazy(const struct proc_state *s, const uint32_t *xy, int count, uint32_t *dst)
{
    uint32_t yy = *xy++, fy = (yy >> 14) & 15;
    const uint32_t *row0 = (const uint32_t *)(s->pixels + (yy >> 18) * s->row_bytes);
    const uint32_t *row1 = (const uint32_t *)(s->pixels + (yy & 0x3fff) * s->row_bytes);
    uint32_t have0 = ~0u, have1 = ~0u;      /* columns whose vertical mix is in c0 / c1 */
    lanes c0 = widen(0), c1 = widen(0);

    while (count-- > 0) {
        uint32_t xx = *xy++, x0 = xx >> 18, fx = (xx >> 14) & 15, x1 = xx & 0x3fff;
        if (x0 != have0) {
            c0 = x0 == have1 ? c1 : mix(widen(row0[x0]), 16 - fy, widen(row1[x0]), fy);
            have0 = x0;
        }
        if (x1 != have1) {
            c1 = mix(widen(row0[x1]), 16 - fy, widen(row1[x1]), fy);
            have1 = x1;
        }
        *dst++ = narrow(mix(c0, 16 - fx, c1, fx));
    }
}

#define MAX_COLUMNS 2048

void skia_fast_filter_dx(const void *state, const uint32_t *xy, int count, uint32_t *dst)
{
    const struct proc_state *s = state;
    uint32_t lo = ~0u, hi = 0, yy = xy[0], fy = (yy >> 14) & 15;
    int i = 1;

    /* range of source columns (tiling may wrap, so look at all of them) */
    if (count >= 4) {
        uint32x4_t vlo = vdupq_n_u32(~0u), vhi = vdupq_n_u32(0), m = vdupq_n_u32(0x3fff);
        for (; i + 3 <= count; i += 4) {
            uint32x4_t v = vld1q_u32(xy + i), x0 = vshrq_n_u32(v, 18), x1 = vandq_u32(v, m);
            vlo = vminq_u32(vlo, vminq_u32(x0, x1));
            vhi = vmaxq_u32(vhi, vmaxq_u32(x0, x1));
        }
        uint32_t l[4], h[4];
        vst1q_u32(l, vlo);
        vst1q_u32(h, vhi);
        for (int k = 0; k < 4; k++) {
            lo = l[k] < lo ? l[k] : lo;
            hi = h[k] > hi ? h[k] : hi;
        }
    }
    for (; i <= count; i++) {
        uint32_t x0 = xy[i] >> 18, x1 = xy[i] & 0x3fff, a = x0 < x1 ? x0 : x1, b = x0 < x1 ? x1 : x0;
        lo = a < lo ? a : lo;
        hi = b > hi ? b : hi;
    }
    if (count < 8 || hi - lo >= MAX_COLUMNS || hi - lo > 2 * (uint32_t)count) {
        filter_lazy(s, xy, count, dst);
        return;
    }

    /* vertical mix of these columns, then the horizontal one per pixel */
    lanes col[MAX_COLUMNS + 4];
    const uint32_t *row0 = (const uint32_t *)(s->pixels + (yy >> 18) * s->row_bytes) + lo;
    const uint32_t *row1 = (const uint32_t *)(s->pixels + (yy & 0x3fff) * s->row_bytes) + lo;
    uint16x8_t w0 = vdupq_n_u16(16 - fy), w1 = vdupq_n_u16(fy), mask = vdupq_n_u16(0xff);
    int n = hi - lo + 1;
    for (i = 0; i + 4 <= n; i += 4) {
        uint16x8_t p = vreinterpretq_u16_u32(vld1q_u32(row0 + i)), q = vreinterpretq_u16_u32(vld1q_u32(row1 + i));
        uint32x4_t rb = vreinterpretq_u32_u16(vaddq_u16(vmulq_u16(vandq_u16(p, mask), w0), vmulq_u16(vandq_u16(q, mask), w1)));
        uint32x4_t ag = vreinterpretq_u32_u16(vaddq_u16(vmulq_u16(vshrq_n_u16(p, 8), w0), vmulq_u16(vshrq_n_u16(q, 8), w1)));
        uint32x4x2_t z = vzipq_u32(rb, ag);
        vst1q_u32((uint32_t *)&col[i], z.val[0]);
        vst1q_u32((uint32_t *)&col[i + 2], z.val[1]);
    }
    for (; i < n; i++)
        col[i] = mix(widen(row0[i]), 16 - fy, widen(row1[i]), fy);
    for (i = 1; i <= count; i++) {
        uint32_t xx = xy[i], fx = (xx >> 14) & 15;
        *dst++ = narrow(mix(col[(xx >> 18) - lo], 16 - fx, col[(xx & 0x3fff) - lo], fx));
    }
}

void skia_fast_srcover(uint32_t *dst, const uint32_t *src, int count, unsigned alpha)
{
    const uint16x8_t mask = vdupq_n_u16(0xff), full = vdupq_n_u16(256);
    (void)alpha;                            /* always 255 for this function */
    for (; count >= 4; count -= 4, src += 4, dst += 4) {
        uint64_t p, q;
        memcpy(&p, src, 8);
        memcpy(&q, src + 2, 8);
        if (!(p | q))
            continue;
        if ((p & q & 0xff000000ff000000ull) == 0xff000000ff000000ull) {
            memcpy(dst, &p, 8);
            memcpy(dst + 2, &q, 8);
            continue;
        }
        uint32x4_t s = vld1q_u32(src), a = vshrq_n_u32(s, 24);
        uint16x8_t d = vreinterpretq_u16_u32(vld1q_u32(dst));
        uint16x8_t w = vsubq_u16(full, vreinterpretq_u16_u32(vorrq_u32(a, vshlq_n_u32(a, 16))));
        uint16x8_t rb = vshrq_n_u16(vmulq_u16(vandq_u16(d, mask), w), 8);
        uint16x8_t ag = vbicq_u16(vmulq_u16(vshrq_n_u16(d, 8), w), mask);
        vst1q_u32(dst, vreinterpretq_u32_u8(vaddq_u8(vreinterpretq_u8_u32(s), vreinterpretq_u8_u16(vorrq_u16(rb, ag)))));
    }
    for (; count > 0; count--, src++, dst++) {
        uint32_t s = *src;
        if (s >= 0xff000000u)
            *dst = s;
        else if (s)
            *dst = s + narrow(mix(widen(*dst), 256 - (s >> 24), widen(0), 0));
    }
}

static int redirect(void *function, void *to)
{
    uintptr_t f = (uintptr_t)function, page = sysconf(_SC_PAGESIZE), code = f & ~(uintptr_t)1;
    uintptr_t start = code & ~(page - 1), len = ((code + 16 + page - 1) & ~(page - 1)) - start;

    if (mprotect((void *)start, len, PROT_READ | PROT_WRITE | PROT_EXEC))
        return 0;
#ifdef __LP64__
    static const uint32_t jump[2] = { 0x58000050, 0xd61f0200 };     /* ldr x16, .+8 ; br x16 */
    memcpy((void *)code, jump, 8);
    memcpy((void *)(code + 8), &to, 8);
#else
    if (f & 1) {                            /* Thumb: ldr.w pc, [pc] with a 4-byte aligned literal */
        static const uint16_t nop = 0xbf00, jump[2] = { 0xf8df, 0xf000 };
        uintptr_t p = code;
        if (p & 2) {
            memcpy((void *)p, &nop, 2);
            p += 2;
        }
        memcpy((void *)p, jump, 4);
        memcpy((void *)(p + 4), &to, 4);
    } else {
        static const uint32_t jump = 0xe51ff004;                    /* ldr pc, [pc, #-4] */
        memcpy((void *)code, &jump, 4);
        memcpy((void *)(code + 4), &to, 4);
    }
#endif
    __builtin___clear_cache((char *)code, (char *)code + 16);
    mprotect((void *)start, len, PROT_READ | PROT_EXEC);
    return 1;
}

int skia_fast_install(void)
{
    static const struct { const char *name; void *to; } f[] = {
        { "_Z29S32_opaque_D32_filter_DX_neonRK17SkBitmapProcStatePKjiPj", skia_fast_filter_dx },
        { "_Z26S32A_Opaque_BlitRow32_neonPjPKjij", skia_fast_srcover },
        { "_Z36S32A_Opaque_BlitRow32_neon_src_alphaPjPKjij", skia_fast_srcover },
        { "perf_S32A_Opaque_BlitRow32_arm", skia_fast_srcover },        /* 32 bit only */
    };
    char v[PROP_VALUE_MAX] = "";
    int n = 0;

    if (__system_property_get("ro.boot.emu_skia", v) > 0 && !strcmp(v, "stock"))
        return 0;
    void *skia = dlopen("libskia.so", RTLD_NOW | RTLD_NOLOAD);          /* only where it is in use */
    for (unsigned i = 0; skia && i < sizeof f / sizeof *f; i++) {
        void *p = dlsym(skia, f[i].name);
        if (p)
            n += redirect(p, f[i].to);
    }
    return n;
}
