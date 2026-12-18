#!/bin/bash
# run build_mesa.sh for one ABI with its output in work/gles_build_<abi>.log (handy for background runs)
HERE="$(cd "$(dirname "$0")" && pwd)"
EMU="$(cd "$HERE/.." && pwd)"
bash "$HERE/build_mesa.sh" "$@" > "$EMU/work/gles_build_$1.log" 2>&1
echo "exit=$?" >> "$EMU/work/gles_build_$1.log"
