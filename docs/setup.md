# 前提ソフトウェアと実機ダンプの配置

本リポジトリにはソースコードとスクリプトのみを収録しています。実行とビルドには、以下の
サードパーティ製ソフトウェアと実機由来のデータを各自で用意し、リポジトリ内の所定の場所に
配置します。配置先はいずれもリポジトリ直下からの相対パスです。

## 取得スクリプト (tools/fetch-runtime.ps1)

公開されているソフトウェアは、取得スクリプトでまとめて入手できます。いずれも版を固定し、
ダウンロード後にハッシュ値を照合します。PC へのインストールは行いません。

```powershell
.\tools\fetch-runtime.ps1                    # QEMU、netsimd、ビルド済みバイナリ
.\tools\fetch-runtime.ps1 -Capture -Phone    # 加えて Frida (傍受) と Android システムイメージ (ペアリング検証)
```

| 対象 | 取得元 | 配置先 |
|---|---|---|
| QEMU for Windows 20261213 | qemu.weilnetz.de | `runtime/qemu/` |
| netsimd (Android Emulator 37.3.10 に同梱) | dl.google.com | `runtime/netsimd/` |
| ビルド済みバイナリ (カーネル、ネイティブライブラリ) | 本リポジトリの GitHub リリース | `runtime/` |
| Frida 15.2.2 (`-Capture`) | github.com/frida、PyPI | `runtime/frida15/`、`runtime/frida15-venv/` |
| Android 14 システムイメージ (`-Phone`、約 1.5 GB) | dl.google.com | `runtime/phone/sdk/…/x86_64/` |

- 前提として、Windows 版 Python 3 と 7-Zip (QEMU のインストーラを展開するため) が必要です。
- ダウンロードしたファイルは `runtime/.cache/` に保存し、再実行時は再利用します。取得済みの
  ファイルがある場合は `-CacheDir <path>` で指定できます。
- 一部のみ取得する場合は `-Only qemu,netsimd` のように指定します。
- 実機ダンプ、NAVER CLOVA アプリ、Android SDK は取得の対象外です。以下の各節に従って配置して
  ください。

以降の各節は、取得スクリプトを使わずに手動で配置する場合の手順を兼ねています。

## 配置後のディレクトリ構成

```
vclova-desk/
├─ runtime/                  実行に使うサードパーティ製ソフトウェア (Git 管理外)
│  ├─ qemu/                  QEMU for Windows
│  ├─ netsimd/               netsimd.exe と DLL 群
│  ├─ frida15/               frida-server / frida-gadget.so (arm64、傍受を使う場合)
│  ├─ frida15-venv/          Frida 15.2.2 の Python 環境 (傍受を使う場合)
│  ├─ phone/sdk/…/x86_64/    AVD 用 Android システムイメージ (ペアリング検証を使う場合)
│  └─ *.xapk                 NAVER CLOVA アプリ (ペアリング検証を使う場合)
├─ img/                      実機ダンプ <index>.<name>.img (Git 管理外)
├─ downloads/                ビルド専用のソース・ツールチェーン (Git 管理外)
└─ images/                   setup.ps1 が生成する起動用イメージ (Git 管理外)
```

`runtime/` と `img/` には説明用の `README.md` のみを収録しており、中身は Git の管理対象外です。
`runtime/phone/avd/` と `runtime/phone/apk/` は `clovaphone.ps1` が実行時に作成します。

## 1. ランタイム → `runtime/`

### QEMU for Windows → `runtime/qemu/`

[https://qemu.weilnetz.de/w64/](https://qemu.weilnetz.de/w64/) の Windows 版インストーラを入手し、
インストール後の内容一式を `runtime/qemu/` に展開します。`runtime/qemu/qemu-system-aarch64.exe`
が存在する状態にします。

### netsimd (仮想 Bluetooth) → `runtime/netsimd/`

Android SDK の Emulator パッケージに含まれる `netsimd.exe` と関連 DLL を、
`<Android SDK>/emulator/` から `runtime/netsimd/` にコピーします。無くてもエミュレータは起動
しますが、その場合の Bluetooth は通信相手のいない内蔵コントローラになります。

### Windows 版 Python 3

[https://www.python.org/](https://www.python.org/) から入手し、PC にインストールします
(`runtime/` への配置は不要です)。`run.ps1` の音声ブリッジ・起動補助、`setup.ps1` の
ビルドスクリプトが使用します。管理 GUI 自体には不要です。

## 2. 実機ダンプ → `img/`

実機 IF-S700N の全 55 パーティションを `<index>.<name>.img` という名前で `img/` に配置します
(例: `img/22.boot.img`、`img/25.system.img`)。

これらは EDL (Emergency Download Mode) / firehose による実機の読み出しで得られる想定で、本手順の
対象外です。`setup.ps1` および `tools/build_disk.py` は `img/` を読み取り専用で参照します。
特に `22.boot.img` (カーネルと ramdisk の元) と `25.system.img` (OS 本体) が必須です。

別の場所にあるダンプを使う場合は `setup.ps1 -ImgDir <path>` で指定できます。詳細は
[images.md](images.md) を参照してください。

## 3. ビルド環境 (カーネルやネイティブライブラリを自分でビルドする場合)

ビルド済みバイナリ (GitHub リリース) を使う場合、この節は不要です。ここで扱うものはビルド時
にのみ使用し、実行時には参照しないため、`runtime/` ではなく `downloads/` に置きます。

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

[Android Studio](https://developer.android.com/studio) に同梱されます。PC にインストールし、
`clovaphone.ps1` は `%LOCALAPPDATA%\Android\Sdk` を既定で参照します (`-Sdk` で変更可)。

### Android システムイメージ → `runtime/phone/sdk/system-images/android-34/google_apis/x86_64/`

Google の SDK リポジトリの `x86_64-34_r14.zip` (Android 14、Google APIs、x86_64) を展開します。
arm64 のアプリを変換して動かせます。

### NAVER CLOVA アプリ (`.xapk`) → `runtime/`

`com.naver.nozzle` を含む `.xapk` を [APKPure](https://apkpure.com/) などから入手し、`runtime/`
直下に置きます。`clovaphone.ps1` が自動で検出し、必要な分割 APK のみを無改造で導入します。

## 5. 通信傍受 (任意)

### Frida 15.2.2

- ピン留め回避の常駐ドライバ用の Python 環境を作成します。

  ```
  python -m venv runtime/frida15-venv
  runtime/frida15-venv/Scripts/pip install frida==15.2.2
  ```

- ゲストに同梱する `frida-server` / `frida-gadget` (arm64) を
  [https://github.com/frida/frida/releases](https://github.com/frida/frida/releases) から入手し、
  `.xz` を展開して `runtime/frida15/frida-server`、`runtime/frida15/frida-gadget.so` の名前で
  置きます。`setup.ps1` が ramdisk に取り込みます。

## 配置の確認

主要なランタイムが揃っているかは、次で確認できます。`-All` を付けるとビルド・ペアリング・
傍受の前提も確認します。

```powershell
powershell -ExecutionPolicy Bypass -File tools\check-deps.ps1 -All
```
