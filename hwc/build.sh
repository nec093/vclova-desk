#!/bin/bash
# Build the emulator's hwcomposer HAL (run in WSL; same NDK and AOSP headers as gles/).
#   build.sh [output file]      default: ramdisk_overlay/emu/hwcomposer.so
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT=${1:-$HERE/../ramdisk_overlay/emu/hwcomposer.so}
G=~/clova-desk-emu/gles
BIN=$G/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin
HW=$(dirname "$(dirname "$(find $G/aosp/libhardware -name hwcomposer.h | head -1)")")
SYS=$(dirname "$(dirname "$(find $G/aosp/core-include -name native_handle.h | head -1)")")
# no auto-vectorisation: QEMU runs the widening NEON multiplies through slow helper functions
$BIN/aarch64-linux-android24-clang -shared -fPIC -O2 -fno-vectorize -fno-slp-vectorize -fvisibility=hidden \
  -Wall -Wextra -I"$HW" -I"$SYS" -o /tmp/hwcomposer.so "$HERE/hwcomposer_emu.c" \
  -Wl,-soname,hwcomposer.msm8953.so -Wl,--no-undefined -L$G/devlibs/arm64 -lhardware -llog
$BIN/llvm-strip --strip-unneeded /tmp/hwcomposer.so
cp /tmp/hwcomposer.so "$OUT"
ls -l "$OUT"
