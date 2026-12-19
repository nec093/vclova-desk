#!/bin/bash
# Clova Desk エミュレータ用カーネルをビルドする (WSL / Linux 上で実行)。
#
#   ソース     : ~/clova-desk-emu/desk        (https://github.com/clovadevice/desk)
#   コンパイラ : ~/clova-desk-emu/toolchain   (AOSP aarch64-linux-android-4.9, 実機と同じ GCC 4.9)
#   出力       : ~/clova-desk-emu/out  ->  kernel/Image にコピー
#
# NTFS 上ではビルドが極端に遅いため、ソースとビルド物は WSL のネイティブ FS に置く。
set -euo pipefail

HERE="$(cd "$(dirname "$0")" && pwd)"
ROOT="${CLOVA_EMU_ROOT:-$HOME/clova-desk-emu}"
SRC="$ROOT/desk/kernel/msm-3.18"
TC="$ROOT/toolchain"
OUT="$ROOT/out"
JOBS="${JOBS:-$(nproc)}"

mkdir -p "$ROOT"
# 上流ソースはこのコミットに固定する (配布するビルド済みカーネルの対応ソース)
DESK_COMMIT="${DESK_COMMIT:-c985e51fbf498933566f31ef4b5a80ed4b7465b0}"
if [ ! -d "$ROOT/desk/.git" ]; then
  git init -q "$ROOT/desk"
  git -C "$ROOT/desk" remote add origin https://github.com/clovadevice/desk
fi
if [ "$(git -C "$ROOT/desk" rev-parse -q --verify HEAD 2>/dev/null)" != "$DESK_COMMIT" ]; then
  git -C "$ROOT/desk" fetch -q --depth 1 origin "$DESK_COMMIT"
  git -C "$ROOT/desk" checkout -q --force "$DESK_COMMIT"
fi
[ -d "$TC/.git" ] || git clone --depth 1 -b android-7.1.2_r36 \
    https://android.googlesource.com/platform/prebuilts/gcc/linux-x86/aarch64/aarch64-linux-android-4.9 "$TC"

# カーネルのスクリプト類は空白を含むパスを扱えないので、パッチ一式を空白の無い場所へ写す
STAGE="$ROOT/emu-stage"
rm -rf "$STAGE"
mkdir -p "$STAGE"
cp "$HERE"/emu/* "$STAGE"/

echo "== apply emulator patches"
python3 "$STAGE/apply.py" "$SRC" "$STAGE"

export ARCH=arm64
export CROSS_COMPILE="$TC/bin/aarch64-linux-android-"
# HOSTCFLAGS: ホスト側ツール (scripts/dtc 等) を新しい GCC でビルドするため
# CC        : CAF 独自の scripts/gcc-wrapper.py (python2 が必要) を通さず直接コンパイラを呼ぶ
MAKE=(make -C "$SRC" O="$OUT" CC="${CROSS_COMPILE}gcc" HOSTCFLAGS="-Wall -O2 -fcommon -Wno-error" -j"$JOBS")

if [ "${1:-}" = "clean" ]; then
  rm -rf "$OUT"
  exit 0
fi

mkdir -p "$OUT"
echo "== configure"
( cd "$SRC" && KCONFIG_CONFIG="$OUT/.config" ARCH=arm64 scripts/kconfig/merge_config.sh -m -O "$OUT" \
    arch/arm64/configs/defconfig android/configs/android-base.cfg android/configs/android-recommended.cfg \
    "$STAGE/emu.config" > "$OUT/merge.log" 2>&1 ) || { tail -20 "$OUT/merge.log"; exit 1; }
if grep -q "can't read" "$OUT/merge.log"; then grep "can't read" "$OUT/merge.log"; exit 1; fi
"${MAKE[@]}" olddefconfig > "$OUT/olddefconfig.log" 2>&1 || { tail -30 "$OUT/olddefconfig.log"; exit 1; }
# CONFIG_MODULES=y は Wi-Fi ドライバ (wlan.ko) のためだけに有効にしている。defconfig 由来の
# "=m" はモジュールにせず従来どおり組み込み (=y) にする。
if grep -v '^CONFIG_EMU_WLAN=' "$OUT/.config" | grep -q '=m$'; then
  sed -i '/^CONFIG_EMU_WLAN=/!s/=m$/=y/' "$OUT/.config"
  "${MAKE[@]}" olddefconfig >> "$OUT/olddefconfig.log" 2>&1 || { tail -30 "$OUT/olddefconfig.log"; exit 1; }
fi

echo "== check requested options"
missing=0
while read -r line; do
  case "$line" in
    CONFIG_*=*) grep -qxF "$line" "$OUT/.config" || { echo "  not applied: $line"; missing=1; } ;;
  esac
done < "$HERE/emu/emu.config"

echo "== build (-j$JOBS)"
if ! "${MAKE[@]}" ${KEEP_GOING:+-k} Image modules > "$OUT/build.log" 2>&1; then
  { grep -nE "error:|undefined reference|multiple definition|No rule to make" "$OUT/build.log" || true; } | sed "s#$SRC/##" | sort -u -t: -k2 | head -60
  tail -5 "$OUT/build.log"
  exit 1
fi

cp "$OUT/arch/arm64/boot/Image" "$HERE/Image"
cp "$OUT/.config" "$HERE/Image.config"
# 仮想 Wi-Fi の局側を出し入れするモジュール (ramdisk に入り、/system/lib/modules/wlan.ko の上に bind マウントされる)
"${CROSS_COMPILE}strip" --strip-debug -o "$HERE/wlan.ko" "$OUT/drivers/net/wireless/wlan.ko"
ls -l "$HERE/wlan.ko"
ls -l "$HERE/Image"
{ strings "$HERE/Image" | grep -m1 "^Linux version"; } || true   # grep -m1 closes the pipe early (SIGPIPE)
