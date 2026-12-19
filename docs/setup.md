# 取得するソフトウェアと実機ダンプ

VClovaDesk の実行に必要なサードパーティ製ソフトウェアは、リリースの zip にもリポジトリにも
含めていません。初回セットアップの画面 (または `scripts\fetch-runtime.ps1`) が公式の配布元から
取得し、`runtime/` に配置します。実機ダンプのみ、各自で用意します。

## 配置後のディレクトリ構成

```
VClovaDesk/                  (リリースの zip を展開した場所、またはリポジトリ)
├─ VClovaDesk.exe
├─ runtime/                  取得したサードパーティ製ソフトウェア (Git 管理外)
│  ├─ qemu/                  QEMU for Windows
│  ├─ netsimd/               netsimd.exe と DLL 群
│  ├─ frida15/               frida-server / frida-gadget.so (通信傍受を使う場合)
│  ├─ python/                Frida を動かす Python 3.10 (埋め込み用) と frida 15.2.2
│  ├─ phone/sdk/…/x86_64/    AVD 用 Android システムイメージ (ペアリング検証を使う場合)
│  ├─ *.xapk                 NAVER CLOVA アプリ (ペアリング検証を使う場合、手動で配置)
│  └─ .cache/                ダウンロードしたファイル (再取得時に再利用)
├─ img/                      実機ダンプ <index>.<name>.img (任意。別の場所でもよい)
├─ images/                   初回セットアップが生成する起動用イメージ
└─ work/                     実行時のログ、証明書など
```

## 自動で取得するもの

いずれも版を固定し、ダウンロード後に決まったハッシュ値と照合します。PC へのインストールは
行いません (QEMU の例外は下記)。

| 対象 | 版 | 取得元 | 配置先 | 取得する場面 |
|---|---|---|---|---|
| QEMU for Windows | 20261213 | qemu.weilnetz.de | `runtime/qemu/` | 常に |
| netsimd (仮想 Bluetooth) | Android Emulator 37.3.10 に同梱 | dl.google.com | `runtime/netsimd/` | 常に |
| ビルド済みバイナリ | 本リポジトリのリリース | github.com | `kernel/`、`ramdisk_overlay/emu/`、`images/template/` | ソースから使い、カーネルが無い場合 |
| Android 14 システムイメージ (約 1.5 GB) | x86_64-34_r14 | dl.google.com | `runtime/phone/sdk/…/x86_64/` | 「スマートフォン」を選んだ場合 |
| Frida | 15.2.2 | github.com/frida、PyPI | `runtime/frida15/`、`runtime/python/` | 常に (「通信傍受」を外した場合を除く) |
| Python (Frida 用、埋め込み用) | 3.10.11 | python.org | `runtime/python/` | Frida と同時 |

- QEMU の配布物は NSIS 形式のインストーラです。7-Zip がインストールされていれば展開のみで
  済みます。無い場合はインストーラを `runtime\qemu` を指定して無人で実行するため、管理者の確認が
  1 回表示されます。
- Frida は PC 側で Python から動かすため、公式の埋め込み用 Python 3.10.11 を取得して `runtime/python/`
  に展開し、PyPI の frida 15.2.2 (Python 3.10 用) を入れます。PC に Python をインストールする必要は
  ありません。展開後の `python.exe` は Python Software Foundation の署名付きです。
- 管理画面の「起動時に傍受」が ON で Frida が無い場合は、VClovaDesk.exe の起動時に自動で取得します。

コマンドで取得する場合は次のとおりです。

```powershell
.\scripts\fetch-runtime.ps1                    # QEMU、netsimd、Frida (+ 必要ならビルド済みバイナリ)
.\scripts\fetch-runtime.ps1 -Phone             # 加えて Android システムイメージ
.\scripts\fetch-runtime.ps1 -Only qemu -CacheDir D:\downloads   # 取得済みのファイルを使う
```

## 実機ダンプ

実機 IF-S700N の全 55 パーティションを `<index>.<name>.img` の名前で 1 つのフォルダに置きます
(例: `22.boot.img`、`25.system.img`)。初回セットアップの画面でそのフォルダを選びます。既定の
候補は `img/` です。

- EDL (Emergency Download Mode) / firehose による実機の読み出しで得られる想定で、本手順の
  対象外です。
- 特に `22.boot.img` (カーネルと ramdisk の元) と `25.system.img` (OS 本体) が必須です。
- ダンプは読み取り専用で参照し、変更しません。生成物は `images/` に出力します。
- ダンプには端末固有の情報 (MAC アドレス、シリアル番号、校正値など) が含まれます。共有しない
  でください。

## 手動で配置する場合

取得スクリプトを使わない場合は、上の表の取得元から入手して配置先に置きます。

- QEMU: インストーラの内容一式を `runtime/qemu/` に置き、`runtime/qemu/qemu-system-aarch64.exe`
  が存在する状態にします。
- netsimd: Android SDK の `<SDK>/emulator/` から `netsimd.exe` と同梱の DLL 群を
  `runtime/netsimd/` にコピーします。無くても起動はしますが、Bluetooth は通信相手のいない
  内蔵コントローラになります。
- Android システムイメージ: `x86_64-34_r14.zip` の `x86_64/` 以下を
  `runtime/phone/sdk/system-images/android-34/google_apis/x86_64/` に展開します。
- Frida: `frida-server-15.2.2-android-arm64.xz` と `frida-gadget-15.2.2-android-arm64.so.xz` を
  展開し、`runtime/frida15/frida-server`、`runtime/frida15/frida-gadget.so` の名前で置きます。
  `python-3.10.11-embed-amd64.zip` を `runtime/python/` に展開し、`python310._pth` に
  `Lib\site-packages` の行を加え、PyPI の `frida-15.2.2-py3.10-win-amd64.egg` から `frida/` と
  `_frida.cp310-win_amd64.pyd` を `runtime/python/Lib/site-packages/` に取り出します。

## ペアリング検証に必要なもの

実物の CLOVA アプリを動かす場合は、上記に加えて次を用意します ([pairing.md](pairing.md))。

- Android SDK (emulator, platform-tools): [Android Studio](https://developer.android.com/studio)
  に同梱されます。`scripts\clovaphone.ps1` は `%LOCALAPPDATA%\Android\Sdk` を既定で参照します。
- NAVER CLOVA アプリ: `com.naver.nozzle` を含む `.xapk` を入手し、`runtime/` に置きます。
  `scripts\clovaphone.ps1` が検出し、必要な分割 APK のみを無改造で導入します。

## 配置の確認

```powershell
.\scripts\check-deps.ps1         # 起動に必要なもの
.\scripts\check-deps.ps1 -All    # ペアリング・傍受・ソースからのビルドに必要なものも
```
