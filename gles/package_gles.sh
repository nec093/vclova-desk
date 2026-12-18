#!/bin/bash
# Collect the built Mesa libraries into ramdisk_overlay/emu/gles/<lib|lib64> and build the shim.
#   package_gles.sh <arm|arm64> [mesa version]
set -euo pipefail
ABI=${1:?usage: package_gles.sh arm|arm64 [version]}
VER=${2:-19.3.5}
HERE="$(cd "$(dirname "$0")" && pwd)"
EMU="$(cd "$HERE/.." && pwd)"
G=~/clova-desk-emu/gles
NDK=$G/ndk/toolchains/llvm/prebuilt/linux-x86_64
case $ABI in
  arm)   TRIPLE=armv7a-linux-androideabi24; LIBDIR=lib ;;
  arm64) TRIPLE=aarch64-linux-android24;    LIBDIR=lib64 ;;
esac
IN=$G/install/$ABI-$VER/system/$LIBDIR
OUT="$EMU/ramdisk_overlay/emu/gles/$LIBDIR"
STRIP=$NDK/bin/llvm-strip
rm -rf "$OUT"; mkdir -p "$OUT"
echo "== built libraries"; ls -l $IN | awk '{print $5, $9, $10, $11}'
# libEGL_mesa, libglapi and the software DRI driver, each under the name the dynamic linker asks for (SONAME)
for f in $IN/libEGL_mesa.so.1.0.0 $IN/libglapi.so.0.0.0; do
  so=$($NDK/bin/llvm-readelf -d "$f" | sed -n 's/.*(SONAME).*\[\(.*\)\].*/\1/p')
  cp "$f" "$OUT/$so"; $STRIP --strip-unneeded "$OUT/$so"
done
cp $IN/egl/swrast_dri.so "$OUT/swrast_dri.so"; $STRIP --strip-unneeded "$OUT/swrast_dri.so"
# shim: forwards eglGetProcAddress to Mesa or to the stock renderer (see shim/libGLES_android_shim.c)
# and speeds up libskia (shim/skia_fast.c; no auto-vectorisation, see there)
CC=$NDK/bin/${TRIPLE}-clang
T=$(mktemp -d)
cp "$HERE/shim/libGLES_android_shim.c" $T/shim.c
cp "$HERE"/shim/skia_fast.[ch] $T/
( cd $T && $CC -shared -fPIC -O2 -fno-vectorize -fno-slp-vectorize -o libGLES_android.so shim.c skia_fast.c -DEGLDIR="\"/system/$LIBDIR/egl\"" \
    -Wl,-soname,libGLES_android.so -Wl,--no-undefined -llog )
$STRIP --strip-unneeded $T/libGLES_android.so
cp $T/libGLES_android.so "$OUT/libGLES_mesa_shim.so"; rm -rf $T
echo "== packaged into $OUT"; ls -l "$OUT" | awk '{print $5, $9}'
$NDK/bin/llvm-readelf -d "$OUT/libGLES_mesa_shim.so" | grep -E "NEEDED|SONAME|RUNPATH|RPATH"
