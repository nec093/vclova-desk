#!/bin/bash
# Decompile an APK in work/apk to Java sources in work/src/<name> (read-only analysis).
#   run_jadx.sh <apk name without .apk>
# jadx must be unpacked into work/jadx (see docs/pairing.md).
BASE="$(cd "$(dirname "$0")/.." && pwd)"
cd "$BASE/work/jadx" || exit 1
sed -i 's/\r$//' bin/jadx 2>/dev/null
chmod +x bin/jadx
./bin/jadx --no-res --log-level ERROR -j 4 -d "$BASE/work/src/$1" "$BASE/work/apk/$1.apk" 2>&1 | tail -15
find "$BASE/work/src/$1" -name '*.java' | wc -l
