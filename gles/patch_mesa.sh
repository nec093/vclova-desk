#!/bin/bash
# Source fixes for building Mesa 19.3.5 (2019) with today's tools.  Idempotent.  usage: patch_mesa.sh <mesa source dir>
set -euo pipefail
S=${1:?mesa source dir}
cd "$S"

# 1. Python >= 3.9 removed Element.getchildren() (used by the glapi / format code generators)
FILES=$(grep -rl "getchildren()" --include=*.py . || true)
for f in $FILES; do
  sed -i -E 's/([A-Za-z_][A-Za-z_0-9.]*(\[[^]]*\])?)\.getchildren\(\)/list(\1)/g' "$f"
  echo "  patched getchildren: $f"
done

# 2. Android 7.1.2's <system/graphics.h> predates two pixel formats that the Android EGL platform mentions
F=src/egl/drivers/dri2/platform_android.c
if ! grep -q "CLOVA_EMU_COMPAT" $F; then
  python3 - "$F" <<'PY'
import sys
p = sys.argv[1]
s = open(p).read()
i = s.index("#include")
s = s[:i] + """/* CLOVA_EMU_COMPAT: pixel formats added after Android 7.1 */
#ifndef HAL_PIXEL_FORMAT_RGBA_FP16
#define HAL_PIXEL_FORMAT_RGBA_FP16 0x16
#endif
#ifndef HAL_PIXEL_FORMAT_RGBA_1010102
#define HAL_PIXEL_FORMAT_RGBA_1010102 0x2B
#endif
/* query() key added in Android 8; unknown keys make Surface::query() fail, which the caller tolerates */
#ifndef NATIVE_WINDOW_MAX_BUFFER_COUNT
#define NATIVE_WINDOW_MAX_BUFFER_COUNT 0x7f01
#endif
""" + s[i:]
open(p, "w").write(s)
PY
  echo "  patched pixel formats: $F"
fi

# 3. Bionic has no System V shared memory.  The software winsys only uses it when a loader hands it an SHM id
#    (the X11 SHM path), which never happens here.
F=src/gallium/winsys/sw/dri/dri_sw_winsys.c
if ! grep -q "CLOVA_EMU_NOSHM" $F; then
  python3 - "$F" <<'PY'
import re, sys
p = sys.argv[1]
s = open(p).read()
last = [m for m in re.finditer(r'^#include.*\n', s, re.M)][-1]
block = """
/* CLOVA_EMU_NOSHM: no SysV shared memory on Android */
#ifdef __ANDROID__
#undef shmget
#undef shmat
#undef shmdt
#undef shmctl
#define shmget(key, size, flags) (-1)
#define shmat(id, addr, flags) ((void *)-1)
#define shmdt(addr) (-1)
#define shmctl(id, cmd, buf) (-1)
#endif
"""
s = s[:last.end()] + block + s[last.end():]
open(p, "w").write(s)
PY
  echo "  patched no SysV shm: $F"
fi

# 4. Window surfaces for the surfaceless platform (CLOVA_EMU_WINSURF).
#    Chromium (WebView) selects its pbuffer config with EGL_SURFACE_TYPE = WINDOW_BIT | PBUFFER_BIT, so the
#    configs must advertise both.  There is no display here, so an EGL window surface is backed by an off-screen
#    pbuffer of the native window's size: rendering works, swapping is a no-op, nothing reaches the screen.
F=src/egl/drivers/dri2/platform_surfaceless.c
if ! grep -q "CLOVA_EMU_WINSURF" $F; then
  python3 - "$F" <<'PY'
import sys
p = sys.argv[1]
s = open(p).read()
s = s.replace("config_count + 1, EGL_PBUFFER_BIT, NULL,", "config_count + 1, EGL_PBUFFER_BIT | EGL_WINDOW_BIT, NULL,", 1)
anchor = "static EGLBoolean\nsurfaceless_add_configs_for_visuals"
block = r'''/* CLOVA_EMU_WINSURF */
#ifdef __ANDROID__
#include <system/window.h>
#endif

static _EGLSurface *
dri2_surfaceless_create_window_surface(_EGLDriver *drv, _EGLDisplay *disp,
                                       _EGLConfig *conf, void *native_window,
                                       const EGLint *attrib_list)
{
   EGLint attribs[5];
   int w = 1, h = 1;
#ifdef __ANDROID__
   struct ANativeWindow *win = native_window;
   if (win && win->common.magic == ANDROID_NATIVE_WINDOW_MAGIC && win->query) {
      int qw = 0, qh = 0;
      if (win->query(win, NATIVE_WINDOW_WIDTH, &qw) == 0 && qw > 0) w = qw;
      if (win->query(win, NATIVE_WINDOW_HEIGHT, &qh) == 0 && qh > 0) h = qh;
   }
#endif
   attribs[0] = EGL_WIDTH;  attribs[1] = w;
   attribs[2] = EGL_HEIGHT; attribs[3] = h;
   attribs[4] = EGL_NONE;
   return dri2_surfaceless_create_surface(drv, disp, EGL_PBUFFER_BIT, conf, attribs);
}

static EGLBoolean
dri2_surfaceless_swap_buffers(_EGLDriver *drv, _EGLDisplay *disp, _EGLSurface *surf)
{
   return EGL_TRUE;
}

static EGLBoolean
dri2_surfaceless_swap_buffers_with_damage(_EGLDriver *drv, _EGLDisplay *disp,
                                          _EGLSurface *surf, const EGLint *rects,
                                          EGLint n_rects)
{
   return EGL_TRUE;
}

'''
assert anchor in s
s = s.replace(anchor, block + anchor, 1)
vt = "   .create_pbuffer_surface = dri2_surfaceless_create_pbuffer_surface,\n"
assert vt in s
s = s.replace(vt, vt + "   .create_window_surface = dri2_surfaceless_create_window_surface,\n   .swap_buffers = dri2_surfaceless_swap_buffers,\n   .swap_buffers_with_damage = dri2_surfaceless_swap_buffers_with_damage,\n", 1)
open(p, "w").write(s)
PY
  echo "  patched surfaceless window surfaces: $F"
fi
