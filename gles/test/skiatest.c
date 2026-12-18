/* Compares shim/skia_fast.c with the functions in the guest's libskia.so: results and speed. */
#include <dlfcn.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include "../shim/skia_fast.h"

#define W 1024
#define H 600
typedef void (*filter_t)(const void *, const uint32_t *, int, uint32_t *);
typedef void (*blend_t)(uint32_t *, const uint32_t *, int, unsigned);
static uint32_t src[W * H], a[W * H], b[W * H], bg[W * H], xy[W + 1];

static double now(void) { struct timespec t; clock_gettime(CLOCK_MONOTONIC, &t); return t.tv_sec * 1e3 + t.tv_nsec / 1e6; }

static double filter(filter_t f, uint32_t *out, int sw, int sh)
{
    struct { const void *p; const void *ct; size_t rb; } st = { src, 0, sw * 4 };
    double t = now();
    for (int y = 0; y < H; y++) {
        unsigned fy = (unsigned)((uint64_t)y * (sh - 1) * 16 / H), y0 = fy >> 4;
        xy[0] = y0 << 18 | (fy & 15) << 14 | (y0 + 1);
        for (int x = 0; x < W; x++) {
            unsigned fx = (unsigned)x * (sw - 1) * 16 / W, x0 = fx >> 4;
            xy[x + 1] = x0 << 18 | (fx & 15) << 14 | (x0 + 1);
        }
        f(&st, xy, W, out + y * W);
    }
    return now() - t;
}

static double blend(blend_t f, uint32_t *out)
{
    memcpy(out, bg, sizeof bg);
    double t = now();
    for (int y = 0; y < H; y++)
        f(out + y * W, src + y * W, W, 255);
    return now() - t;
}

static void report(const char *what, double t0, double t1)
{
    int max = 0, diff = 0;
    const uint8_t *p = (const uint8_t *)a, *q = (const uint8_t *)b;
    for (size_t i = 0; i < sizeof a; i++) {
        int d = abs(p[i] - q[i]);
        diff += d != 0;
        if (d > max) max = d;
    }
    printf("%-34s stock %6.2f ms  fast %6.2f ms  max difference %d (%d bytes)\n", what, t0, t1, max, diff);
}

int main(void)
{
    void *skia = dlopen("libskia.so", RTLD_NOW);
    if (!skia) { puts(dlerror()); return 1; }
    filter_t f = (filter_t)dlsym(skia, "_Z29S32_opaque_D32_filter_DX_neonRK17SkBitmapProcStatePKjiPj");
    static const char *const names[] = { "_Z26S32A_Opaque_BlitRow32_neonPjPKjij",
        "_Z36S32A_Opaque_BlitRow32_neon_src_alphaPjPKjij", "perf_S32A_Opaque_BlitRow32_arm" };
    for (int i = 0; i < W * H; i++) { src[i] = rand() * 2u ^ rand(); bg[i] = (rand() * 2u ^ rand()) | 0xff000000u; }
    static const int sizes[][2] = { { 512, 300 }, { 800, 480 }, { 1024, 600 } };
    for (int pass = 0; pass < 2; pass++) {
        for (int i = 0; i < 3; i++) {
            char n[64];
            snprintf(n, sizeof n, "filter %dx%d", sizes[i][0], sizes[i][1]);
            filter(f, a, sizes[i][0], sizes[i][1]);
            double t0 = filter(f, a, sizes[i][0], sizes[i][1]);
            filter(skia_fast_filter_dx, b, sizes[i][0], sizes[i][1]);
            report(n, t0, filter(skia_fast_filter_dx, b, sizes[i][0], sizes[i][1]));
        }
        for (int kind = 0; kind < 2; kind++) {
            /* kind 0: every alpha;  kind 1: mostly transparent, some opaque, like an overlay window */
            for (int i = 0; i < W * H; i++) {
                unsigned al = kind ? (i / 64 % 10 < 8 ? 0 : i / 64 % 10 == 8 ? 255 : 128) : (unsigned)rand() & 255;
                src[i] = al << 24 | (rand() % (al + 1)) << 16 | (rand() % (al + 1)) << 8 | (rand() % (al + 1));
            }
            for (int i = 0; i < 3; i++) {
                blend_t g = (blend_t)dlsym(skia, names[i]);
                if (!g) continue;
                blend(g, a);
                double t0 = blend(g, a);
                blend(skia_fast_srcover, b);
                char n[64];
                snprintf(n, sizeof n, "blend %s #%d", kind ? "overlay" : "random", i);
                report(n, t0, blend(skia_fast_srcover, b));
            }
        }
        if (!pass) printf("--- installed: %d functions; \"stock\" is redirected now\n", skia_fast_install());
    }
    return 0;
}
