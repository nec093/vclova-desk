#!/bin/bash
# Build gles/test/egltest.c for arm64 / arm with the NDK (run in WSL).  Output: work/gles/wv/egltest-<abi>
set -euo pipefail
HERE="$(cd "$(dirname "$0")" && pwd)"
EMU="$(cd "$HERE/.." && pwd)"
G=~/clova-desk-emu/gles
NDK=$G/ndk/toolchains/llvm/prebuilt/linux-x86_64
mkdir -p "$EMU/work/gles/wv"
for abi in arm64:aarch64-linux-android24 arm:armv7a-linux-androideabi24; do
  a=${abi%%:*}; t=${abi#*:}
  cp "$HERE/test/egltest.c" /tmp/egltest.c
  $NDK/bin/$t-clang -O1 -o "$EMU/work/gles/wv/egltest-$a" /tmp/egltest.c -lEGL -lGLESv2
  ls -l "$EMU/work/gles/wv/egltest-$a" | awk '{print $5, $9}'
done
