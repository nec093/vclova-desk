# vclova-desk — LINE Clova Desk (IF-S700N) エミュレータ

実機 LINE Clova Desk の eMMC ダンプと公開カーネルソースをもとに、Windows 上の QEMU で
Clova Desk の Android 環境を起動するための一式です。端末は既定で韓国の NAVER CLOVA のサーバと
通信し、実物の CLOVA アプリで初期設定を行えます。サーバに頼らずに初期設定を完走させるダミー
サーバと、スマートフォンアプリ役の仮想端末も同梱しています。

## 使い方

1. [リリース](https://github.com/nec093/vclova-desk/releases) から `VClovaDesk-<版>-win64.zip` を
   ダウンロードし、任意のフォルダに展開します。
2. `VClovaDesk.exe` を起動します。
3. 初回セットアップの画面で実機ダンプのフォルダを選び、「開始」を押します。QEMU と netsimd を
   公式の配布元から取得し、ダンプから起動用のイメージを生成します (数分)。
4. 完了後に「起動」を押すと管理画面が開きます。電源ボタンで Clova Desk が起動します。

必要なものは次のとおりです。

- Windows 10 / 11 (x64)
- 実機 IF-S700N の eMMC ダンプ ([img/README.md](img/README.md))。再配布できないため、各自の
  実機から用意してください。
- 7-Zip (任意)。QEMU の配布物の展開に使用します。無い場合は QEMU のインストーラを実行するため、
  管理者の確認が 1 回表示されます。

Python や WSL のインストールは不要です。通信の傍受 ([docs/capture.md](docs/capture.md)) に使う Frida
は、初回セットアップが自動で取得します。実物の CLOVA アプリでのペアリング
([docs/pairing.md](docs/pairing.md)) は任意の機能で、初回セットアップの画面で追加できます。

## 構成の概要

| 項目 | 実機 | エミュレータ |
|---|---|---|
| SoC / マシン | Qualcomm MSM8953 (Cortex-A53 x8) | QEMU `virt` (Cortex-A53, TCG) |
| カーネル | 3.18.31-perf (GCC 4.9) | 同一ソースを QEMU 向け構成で再ビルド |
| OS | Android 7.1.2 | ダンプした system パーティションを無改造で使用 |
| 画面 | 7 インチ 1024x600 | ramfb 1024x600 + ソフトウェア描画 |
| 音声 | ADSP + コーデック | 仮想 ALSA カード → PC のスピーカー / マイク |
| Wi-Fi | WCN36xx | `mac80211_hwsim` による仮想 AP 経由でインターネット接続 |
| Bluetooth | WCN36xx | HCI を PC 上の netsimd (RootCanal 内蔵) へ中継 |

system パーティションは変更していません。実機との差分はすべてカーネルと ramdisk 側にあり、
system 内のファイルを置き換える必要がある箇所は、起動時の bind マウントで対応しています。
詳細は [docs/architecture.md](docs/architecture.md) を参照してください。

## ソースから使う場合

```powershell
git clone https://github.com/nec093/vclova-desk.git
cd vclova-desk
.\scripts\build.ps1                  # VClovaDesk.exe を作成 (Windows 標準の C# コンパイラを使用)
.\scripts\fetch-runtime.ps1          # QEMU、netsimd と、リリースのビルド済みバイナリを取得
.\VClovaDesk.exe
```

カーネルやネイティブライブラリを自分でビルドする場合は [docs/build.md](docs/build.md) を参照して
ください (WSL を使用します)。

## ディレクトリ構成

```
vclova-desk/
├─ src/manager/           VClovaDesk.exe (管理画面、初回セットアップ、音声、取得処理) の C# ソース
├─ scripts/               PowerShell の入口 (build、run、setup、fetch-runtime、clovaphone など)
├─ kernel/                カーネルのビルドスクリプトと QEMU 向けドライバ・パッチ
├─ ramdisk_overlay/       ramdisk に追加するファイル (init スクリプト、各種制御スクリプト)
├─ gles/ hwc/ boot/       ソフトウェア描画・HAL・起動補助のネイティブコード
├─ tools/                 開発・調査用の補助スクリプト
├─ docs/                  手順書
├─ runtime/               QEMU・netsimd などの置き場所 (中身は Git 管理外)
└─ img/                   実機ダンプの置き場所 (中身は Git 管理外)
```

## 手順書

| 文書 | 内容 |
|---|---|
| [docs/setup.md](docs/setup.md) | 取得するソフトウェアと実機ダンプ、手動で配置する場合の手順 |
| [docs/images.md](docs/images.md) | 起動用の ramdisk と eMMC ディスクイメージの作り方 |
| [docs/build.md](docs/build.md) | VClovaDesk.exe、カーネル、ネイティブライブラリのビルド |
| [docs/pairing.md](docs/pairing.md) | Android Emulator (AVD) と実物の CLOVA アプリによるペアリング |
| [docs/capture.md](docs/capture.md) | 端末全体の HTTPS 通信の傍受 (MITM + Frida) |
| [docs/architecture.md](docs/architecture.md) | 実機との差分と内部構成 |
| [docs/release.md](docs/release.md) | リリースの作成手順 (メンテナ向け) |
| [AGENTS.md](AGENTS.md) | 開発上の決まりと注意点 |

## 制限事項

- x86 上での ARM64 命令エミュレーション (TCG) のため、実機より低速です。
- GPU はソフトウェア実装のみです。OpenGL ES 2.0 以上を必須とする画面の一部は表示できません。
- 無線はすべて仮想です。Bluetooth は netsimd 内の仮想機器としか通信できません。
- 音声認識・会話・音楽などが応答するかは、NAVER CLOVA のサーバ側の状況によります。
  ダミーサーバは初期設定を完走させるためのもので、ホーム画面の表示までを対象とします。

## ライセンス

本リポジトリは MIT License です ([LICENSE](LICENSE))。ただし `kernel/emu/` のファイルは Linux
カーネルの一部または派生物であり、GPL-2.0 です。リリースで配布するビルド済みバイナリの
ライセンスと対応ソースは、リリースの zip 内の `NOTICE.txt` に記載しています。

## 権利・出典

- カーネルソース: [clovadevice/desk](https://github.com/clovadevice/desk)
- system イメージおよび eMMC ダンプは実機由来です。再配布せず、各自の実機から取得してください。
- NAVER CLOVA アプリ、QEMU、Android SDK、Frida、Mesa などのサードパーティ製ソフトウェアは
  本リポジトリに含みません。各製品のライセンスに従って入手してください。
