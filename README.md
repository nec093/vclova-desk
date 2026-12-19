# vclova-desk — LINE Clova Desk (IF-S700N) エミュレータ

実機 LINE Clova Desk の eMMC ダンプと公開カーネルソースをもとに、Windows 上の QEMU で
Clova Desk の Android 環境を起動するための一式です。実機のクラウドサービスは提供終了して
いるため、初期設定を完走させるダミーサーバと、スマートフォンアプリ役の仮想端末を同梱して
います。

本リポジトリにはソースコードとビルド・運用スクリプトのみを収録しています。QEMU 本体、
Android システムイメージ、実機ダンプなどは含みません。公開されているものは取得スクリプトで
入手でき、カーネルなどのビルド済みバイナリは GitHub のリリースで配布しています。実機ダンプ
のみ、各自の実機から用意する必要があります。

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

## ディレクトリ構成

```
vclova-desk/
├─ ManagerUI.cmd          管理 GUI の起動 (ダブルクリック)
├─ run.ps1                エミュレータ起動スクリプト (QEMU のコマンドライン)
├─ setup.ps1              ダンプから起動に必要なものを生成
├─ clovaphone.ps1         実物の CLOVA アプリを動かす仮想スマートフォン (Android Emulator)
├─ manager.ps1            画面なしの道具 (ダミーサーバ、MITM、スマホ役)
├─ src/manager/           管理 GUI の実装 (WPF、C# + XAML、ui.ps1 が起動)
├─ kernel/                カーネルのビルドスクリプトと QEMU 向けドライバ・パッチ
├─ ramdisk_overlay/       ramdisk に追加するファイル (init スクリプト、各種制御スクリプト)
├─ gles/ hwc/ boot/       ソフトウェア描画・HAL・起動補助のネイティブコード
├─ tools/                 ビルド・運用・調査の補助スクリプト (Python / シェル)
├─ docs/                  手順書
├─ runtime/               QEMU・netsimd などのサードパーティ製ソフトウェアを置く場所 (中身は Git 管理外)
└─ img/                   実機ダンプを置く場所 (中身は Git 管理外)
```

## 動作環境

- Windows 10 / 11 (x64)
- Windows 版 Python 3
- WSL2 (Ubuntu) — ビルド時のみ使用。実行には不要です。

## 導入の流れ

ビルド済みバイナリを使う場合、WSL は不要です。PowerShell で次の順に実行します。

```powershell
git clone https://github.com/nec093/vclova-desk.git
cd vclova-desk
.\tools\fetch-runtime.ps1          # QEMU・netsimd・ビルド済みバイナリを runtime\ に取得
#   実機ダンプ <index>.<name>.img を img\ に配置する (img\README.md)
.\setup.ps1                         # 起動用の ramdisk とディスクイメージを生成
.\ManagerUI.cmd                     # 管理 GUI から起動 (または .\run.ps1)
```

- 前提: Windows 版 Python 3、7-Zip (QEMU の展開に使用)
- 取得内容と手動で配置する場合の手順は [docs/setup.md](docs/setup.md) を参照してください。
- カーネルやネイティブライブラリを自分でビルドする場合は [docs/build.md](docs/build.md)、
  ディスクイメージの詳細は [docs/images.md](docs/images.md) を参照してください。
- 実物のアプリでのペアリングは [docs/pairing.md](docs/pairing.md)、通信の傍受は
  [docs/capture.md](docs/capture.md) を参照してください。

## 手順書

| 文書 | 内容 |
|---|---|
| [docs/setup.md](docs/setup.md) | 前提ソフトウェアと実機ダンプの入手・配置 |
| [docs/build.md](docs/build.md) | カーネル・ネイティブライブラリ・ramdisk・証明書のビルド |
| [docs/images.md](docs/images.md) | boot.img と eMMC ディスクイメージの作り方 |
| [docs/pairing.md](docs/pairing.md) | Android Emulator (AVD) と実物の CLOVA アプリによるペアリング |
| [docs/capture.md](docs/capture.md) | 端末全体の HTTPS 通信の傍受 (MITM + Frida) |
| [docs/architecture.md](docs/architecture.md) | 実機との差分と内部構成 |
| [docs/release.md](docs/release.md) | リリースの作成手順 (メンテナ向け) |
| [AGENTS.md](AGENTS.md) | 開発上の決まりと注意点 |

## 制限事項

- x86 上での ARM64 命令エミュレーション (TCG) のため、実機より低速です。
- GPU はソフトウェア実装のみです。OpenGL ES 2.0 以上を必須とする画面の一部は表示できません。
- 無線はすべて仮想です。Bluetooth は netsimd 内の仮想機器としか通信できません。
- Clova のクラウドサービスは終了しているため、音声認識・会話・音楽などの応答は返しません。
  ダミーサーバは初期設定を完走させるためのもので、ホーム画面の表示までを対象とします。

## ライセンス

本リポジトリは MIT License です ([LICENSE](LICENSE))。ただし `kernel/emu/` のファイルは Linux
カーネルの一部または派生物であり、GPL-2.0 です。リリースで配布するビルド済みバイナリの
ライセンスと対応ソースは、パッケージ内の `NOTICE.txt` に記載しています。

## 権利・出典

- カーネルソース: [clovadevice/desk](https://github.com/clovadevice/desk)
- system イメージおよび eMMC ダンプは実機由来です。再配布せず、各自の実機から取得してください。
- NAVER CLOVA アプリ、QEMU、Android SDK、Frida、Mesa などのサードパーティ製ソフトウェアは
  本リポジトリに含みません。各製品のライセンスに従って入手してください。
