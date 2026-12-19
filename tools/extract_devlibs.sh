#!/bin/bash
# read-only: copy the libraries the GLES driver links against out of the system partition dump
# repo root (this script lives in tools/).  The eMMC partition dumps live in $IMG_DIR (default: img/ in the repo).
REPO="$(cd "$(dirname "$0")/.." && pwd)"
IMG_DIR="${IMG_DIR:-$REPO/img}"
SYS="$IMG_DIR/25.system.img"
OUT="$REPO/work/gles/devlibs"
mkdir -p "$OUT/arm" "$OUT/arm64"
for l in libcutils libhardware libsync libexpat libz liblog libutils libui libc libm libdl; do
  for pair in "arm:/lib" "arm64:/lib64"; do
    a=${pair%%:*}; d=${pair#*:}
    T=$(mktemp)    # debugfs splits its arguments at spaces, so dump to a space-free path first
    debugfs -R "dump $d/$l.so $T" "$SYS" 2>/dev/null
    [ -s "$T" ] && cp "$T" "$OUT/$a/$l.so"; rm -f "$T"
    [ -s "$OUT/$a/$l.so" ] && printf "%-6s %-14s %8d\n" $a $l $(stat -c %s "$OUT/$a/$l.so") || echo "MISSING $a $l"
  done
done
file "$OUT/arm/libcutils.so" "$OUT/arm64/libcutils.so" 2>/dev/null | cut -c1-150
