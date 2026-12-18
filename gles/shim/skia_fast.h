#pragma once
#include <stdint.h>
void skia_fast_filter_dx(const void *state, const uint32_t *xy, int count, uint32_t *dst);
void skia_fast_srcover(uint32_t *dst, const uint32_t *src, int count, unsigned alpha);
int skia_fast_install(void);        /* returns the number of functions replaced in this process */
