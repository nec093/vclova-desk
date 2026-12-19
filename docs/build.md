# ビルド手順

リポジトリから使う場合のビルド手順です。リリースの zip を使う場合は、この文書の作業は不要です。

| 生成物 | 作り方 | 必要なもの |
|---|---|---|
| `VClovaDesk.exe` | `scripts\build.ps1` | Windows のみ |
| `kernel/Image`、`kernel/wlan.ko` | `scripts\setup.ps1 -RebuildKernel` または `kernel/build.sh` | WSL |
| `ramdisk_overlay/emu/gles/`、`hwcomposer.so`、`bin/boottune` | `gles/`、`hwc/`、`boot/` の各 `build.sh` | WSL、NDK、Mesa、AOSP ヘッダ |
| `images/template/*.fsimg` (空の ext4) | `tools/fsimage.py make` (`scripts\package-release.ps1` が実行) | WSL |
| 起動用の ramdisk とディスク | 初回セットアップ ([images.md](images.md)) | 実機ダンプ |

カーネル以下の 3 つは、リリースのビルド済みバイナリで代替できます。`scripts\fetch-runtime.ps1` は
`kernel/Image` が無い場合、最新リリースの zip から該当ファイルだけを取り出して配置します
(`MANIFEST.json` の SHA-256 と照合します)。

## VClovaDesk.exe (src/manager/)

```powershell
.\scripts\build.ps1               # VClovaDesk.exe を作成
.\scripts\build.ps1 -IfNeeded     # ソースが exe より新しいときだけ作成
```

- Windows に標準で入っている .NET Framework 4 の C# コンパイラ (`csc.exe`、C# 5) を使います。
  追加のインストールは不要です。
- `src/manager/sources.txt` の順に .cs をつなげて 1 つのソースとしてコンパイルし、`ui.xaml` を
  埋め込みます。using は先頭の `core.cs` にまとめています。
- `scripts\` の各スクリプトは、ソースが新しければ自動で `build.ps1 -IfNeeded` を実行します。
- 開発中は `src\manager\ui.ps1` で、exe を作らずに管理画面を開けます (`-Check` でコンパイルのみ)。

## カーネル (kernel/)

```powershell
.\scripts\setup.ps1 -RebuildKernel     # WSL でビルドしてから初回セットアップを実行
```

WSL 内で単体実行もできます。

```bash
bash kernel/build.sh            # Image, wlan.ko, Image.config を生成
bash kernel/build.sh clean      # ビルドディレクトリを削除
```

- WSL2 (Ubuntu) に `git make gcc bc python3` を導入しておきます。
- ソースとツールチェーンは `~/clova-desk-emu/` に自動取得します (clovadevice/desk、GCC 4.9)。
  上流ソースは `kernel/build.sh` の `DESK_COMMIT` のコミットに固定しています。
- QEMU 向け構成は `kernel/emu/emu.config`、パッチ適用は `kernel/emu/apply.py` が行います。
- 追加ドライバ (画面・入力・音声・仮想 Wi-Fi・仮想 Bluetooth) は `kernel/emu/*.c` にあります。

## ネイティブライブラリ (gles/ hwc/ boot/)

いずれも WSL で Android NDK r21e を用いてビルドします。次のものを `downloads/` に用意します。

| 対象 | 入手先 | 配置先 |
|---|---|---|
| Android NDK r21e (Linux x86_64) | [developer.android.com/ndk](https://developer.android.com/ndk/downloads) | `downloads/android-ndk-r21e-linux-x86_64.zip` |
| Mesa 19.3.5 | [archive.mesa3d.org](https://archive.mesa3d.org/) | `downloads/mesa-19.3.5.tar.xz` |
| AOSP 7.1.2_r36 のヘッダ・ライブラリ | AOSP (`system/core`、`hardware/libhardware`、`external/expat`、`external/libdrm`) | `downloads/aosp-7.1.2_r36/` |

NDK は WSL 側の `~/clova-desk-emu/gles/ndk` に展開して使います。WSL には
`meson ninja-build e2fsprogs` も導入します。

### ソフトウェア描画 (gles/)

Mesa の softpipe (GLES 1.x / 2.0) を Android 7.1.2 向けにクロスコンパイルします。system イメージ
から参照ライブラリを読み出してから、ビルド・収集します。

```bash
bash tools/extract_devlibs.sh    # img/25.system.img から参照ライブラリを読み出す (読み取り専用)
bash gles/build_mesa.sh arm64    # Mesa をビルド
bash gles/package_gles.sh arm64  # ramdisk_overlay/emu/gles/lib64 へ収集 + シムをビルド
```

32 ビット側は `arm` で同様に実行します。詳細は [gles/README.md](../gles/README.md) を参照して
ください。

### HAL と起動補助 (hwc/, boot/)

```bash
bash hwc/build.sh      # ramdisk_overlay/emu/hwcomposer.so を生成
bash boot/build.sh     # ramdisk_overlay/emu/bin/boottune を生成
```

## ビルド順のまとめ (すべてを自分でビルドする場合)

1. `scripts\build.ps1` (VClovaDesk.exe)
2. `tools/extract_devlibs.sh` → `gles/build_mesa.sh` → `gles/package_gles.sh` (描画)
3. `hwc/build.sh`、`boot/build.sh` (HAL・起動補助)
4. `scripts\setup.ps1 -RebuildKernel` (カーネル、証明書、ramdisk、ディスク)

ディスクの cache / userdata は、`images/template/` に空の ext4 が無ければ WSL の `mke2fs` で
初期化します。
