#!/bin/bash
# Build boottune (run in WSL; NDK as for gles/).   build.sh [output file]
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
OUT=${1:-$HERE/../ramdisk_overlay/emu/bin/boottune}
BIN=~/clova-desk-emu/gles/ndk/toolchains/llvm/prebuilt/linux-x86_64/bin
$BIN/aarch64-linux-android24-clang -O2 -Wall -Wextra -o /tmp/boottune "$HERE/boottune.c"
$BIN/llvm-strip /tmp/boottune
mkdir -p "$(dirname "$OUT")"
cp /tmp/boottune "$OUT"
ls -l "$OUT"
