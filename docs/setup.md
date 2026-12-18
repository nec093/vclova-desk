# 前提ソフトウェアと実機ダンプの配置

本リポジトリにはソースコードとスクリプトのみを収録しています。実行とビルドには、以下の
サードパーティ製ソフトウェアと実機由来のデータを各自で用意し、所定の場所に配置します。
配置先はいずれもリポジトリ直下からの相対パスです。

## 1. ランタイム (エミュレータの実行に必要)

### QEMU for Windows → `qemu/`

[https://qemu.weilnetz.de/w64/](https://qemu.weilnetz.de/w64/) の Windows 版インストーラを入手し、
インストール後の内容一式を `qemu/` に展開します。`qemu/qemu-system-aarch64.exe` が存在する
状態にします。

### netsimd (仮想 Bluetooth) → `netsim/`

Android SDK の Emulator パッケージに含まれる `netsimd.exe` と関連 DLL を `netsim/` に配置します。
`<Android SDK>/emulator/` から `netsimd.exe` および同梱の DLL 群をコピーします。無くてもエミュ
レータは起動しますが、その場合の Bluetooth は通信相手のいない内蔵コントローラになります。

### Windows 版 Python 3

[https://www.python.org/](https://www.python.org/) から入手します。`run.ps1` の音声ブリッジ・
起動補助、`setup.ps1` のビルドスクリプトが使用します。管理 GUI 自体には不要です。

## 2. 実機ダンプ (起動イメージの生成に必要)

実機 IF-S700N の全 55 パーティションを `<index>.<name>.img` という名前で、リポジトリと同じ階層の
`img/` ディレクトリに配置します (例: `../img/22.boot.img`, `../img/25.system.img`)。

これらは EDL (Emergency Download Mode) / firehose による実機の読み出しで得られる想定で、本手順の
対象外です。`setup.ps1` および `tools/build_disk.py` は `img/` を読み取り専用で参照します。
特に `22.boot.img` (カーネルと ramdisk の元) と `25.system.img` (OS 本体) が必須です。

配置先は `setup.ps1 -ImgDir <path>` で変更できます。詳細は [images.md](images.md) を参照してください。

## 3. ビルド環境 (イメージやネイティブライブラリを作る場合)

### WSL2 (Ubuntu)

カーネルと ext4 フォーマット、ネイティブライブラリ、証明書の生成に使用します。以下を導入します。

```
sudo apt install git make gcc bc python3 e2fsprogs openssl meson ninja-build
```

カーネルソース (clovadevice/desk) と GCC 4.9 ツールチェーンは `kernel/build.sh` が
`~/clova-desk-emu/` へ自動で取得します。

### Android NDK r21e → `downloads/android-ndk-r21e-linux-x86_64.zip`

ソフトウェア描画 (gles)、HAL (hwc)、起動補助 (boot) のビルドに使用します。
[https://developer.android.com/ndk/downloads](https://developer.android.com/ndk/downloads) から入手します。
WSL 側の `~/clova-desk-emu/gles/ndk` に展開する運用です ([build.md](build.md) 参照)。

### AOSP 7.1.2_r36 ヘッダ・ライブラリ → `downloads/aosp-7.1.2_r36/`

gles のビルドで参照します。expat、libdrm、libhardware、system/core の各ヘッダ・ライブラリです。

### Mesa 19.3.5 ソース → `downloads/mesa-19.3.5.tar.xz`

ソフトウェア GLES (softpipe) のビルドに使用します。
[https://archive.mesa3d.org/](https://archive.mesa3d.org/) から入手します。

## 4. ペアリング検証 (実物のアプリを動かす場合)

### Android SDK (emulator, platform-tools)

[Android Studio](https://developer.android.com/studio) に同梱されます。`clovaphone.ps1` が
`%LOCALAPPDATA%\Android\Sdk` を既定で参照します。

### Android システムイメージ → `phone/sdk/system-images/android-34/google_apis/x86_64/`

Google の SDK リポジトリの `x86_64-34_r14.zip` (Android 14、Google APIs、x86_64) を展開します。
arm64 のアプリを変換して動かせます。

### NAVER CLOVA アプリ (`.xapk`) → リポジトリ直下

`com.naver.nozzle` を含む `.xapk` を [APKPure](https://apkpure.com/) などから入手し、リポジトリ
直下に置きます。`clovaphone.ps1` が自動で検出し、必要な分割 APK のみを無改造で導入します。

## 5. 通信傍受 (任意)

### Frida 15.2.2

- ピン留め回避の常駐ドライバ用の Python 環境を作成します。

  ```
  python -m venv tools/frida15-venv
  tools/frida15-venv/Scripts/pip install frida==15.2.2
  ```

- ゲストに同梱する `frida-server` / `frida-gadget` (arm64) を
  [https://github.com/frida/frida/releases](https://github.com/frida/frida/releases) から入手し、
  `downloads/frida15/` に展開します。`setup.ps1` が ramdisk に取り込みます。

## 配置の確認

主要なランタイムが揃っているかは、次で確認できます。

```powershell
powershell -ExecutionPolicy Bypass -File tools\check-deps.ps1
```
