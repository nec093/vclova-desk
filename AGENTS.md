# AGENTS.md

本リポジトリで作業する開発者および自動化エージェント向けの決まりです。

## 全体像

LINE Clova Desk (IF-S700N) を Windows 上の QEMU でエミュレートする一式です。利用者が使うのは
`VClovaDesk.exe` 1 つで、管理画面・初回セットアップ・ランタイムの取得・音声ブリッジを含みます。
実行は Windows のみで、Python と WSL は不要です。WSL はカーネルとネイティブライブラリの
ビルドにのみ使います。構成の詳細は [README.md](README.md) と
[docs/architecture.md](docs/architecture.md) を参照してください。

## リポジトリに含めないもの

次は `.gitignore` 済みです。コミットしないでください。

- サードパーティ製ソフトウェア (`runtime/` 配下、ビルド用の `downloads/`、`*.xapk`)。
  `runtime/` と `img/` は `README.md` のみを管理対象とします。
- 実機ダンプ (`img/` 配下) と、そこから生成するイメージ (`images/`)。ダンプには端末固有の
  情報が含まれます。
- ビルド生成物 (`VClovaDesk.exe`、`dist/`、`kernel/Image`、`kernel/wlan.ko`、
  `ramdisk_overlay/emu/{bin,gles}`、`ramdisk_overlay/emu/hwcomposer.so` など)。
- 実行時の作業ディレクトリ・ログ・証明書・機密 (`work/`、`secrets/`、`ramdisk_overlay/emu/ca/`、
  `*.log`、`*.key`、`*.pfx`)。認可コード・トークン・CA 秘密鍵が含まれます。

## ディレクトリと役割

| パス | 役割 |
|---|---|
| `src/manager/` | VClovaDesk.exe の C# ソース。`sources.txt` の順に 1 つにつなげてコンパイル |
| `scripts/` | PowerShell の入口。`build.ps1` 以外は VClovaDesk.exe を呼ぶか QEMU を起動する |
| `kernel/` | カーネルのビルドと QEMU 向けドライバ・パッチ |
| `ramdisk_overlay/` | ramdisk に追加する init スクリプト・制御スクリプト |
| `gles/` `hwc/` `boot/` | ネイティブコード (WSL + NDK でビルド) |
| `tools/` | 開発・調査用の補助スクリプト。`logview.ps1`、`frida15_gate.py`、`frida_bypass.js` は実行時にも使う |
| `docs/` | 手順書 |

## パスに関する前提

- リポジトリルート (リリースの zip では `VClovaDesk\`) は `VClovaDesk.exe` の置き場所です。exe は
  自分の場所を、`scripts\*.ps1` は `$PSScriptRoot` の 1 つ上をルートとして扱います。
- 管理画面は `scripts\run.ps1` を起動して QEMU を動かします。`run.ps1` は音声ブリッジと起動補助に
  ルートの `VClovaDesk.exe` を使います。
- ネイティブビルド (`gles/`、`hwc/`、`boot/`) の各 `build.sh` は「スクリプトの 1 階層上がリポジトリ
  ルート」を前提にしています (`$HERE/..`)。これらのディレクトリは階層を変えないでください。

## コーディング上の決まり

- `.ps1` / `.cmd` は ASCII のみ (Windows PowerShell 5.1 は BOM のない UTF-8 を ANSI として読むため)。
- `.cs` / `.xaml` は UTF-8 (日本語可。`scripts\build.ps1` は `-codepage:65001`、`ui.ps1` は UTF-8 で読む)。
- C# は C# 5 までの構文で書きます (Windows 標準の `csc.exe` と PowerShell 5.1 の `Add-Type` のため)。
  文字列補間、`?.`、式形式のメンバーなどは使えません。
- .cs を追加したら `src/manager/sources.txt` に加えます。using は `core.cs` にまとめます。
- `.ps1` / `.cmd` / `.cs` / `.xaml` の改行は CRLF、`.sh` / `.py` / `.c` / `.h` / `init.*.rc` は LF
  (`.gitattributes` で固定)。
- 利用者が使う機能 (管理画面、初回セットアップ、取得、音声) に Python を使わないでください。
  例外は Frida の常駐ドライバ (`tools/frida15_gate.py`) で、取得処理が置く `runtime/python/`
  (埋め込み用 Python 3.10 + frida 15.2.2) で動かします。PC の Python には頼らないでください。
- 管理画面のラベルは簡潔にし、カッコ書きの補足は付けません。

## ビルドと確認

- exe のビルド: `powershell -File scripts\build.ps1`。
- コンパイルのみの確認: `powershell -File src\manager\ui.ps1 -Check` (`ok` を出力)。
- 管理画面の表示確認: `VClovaDesk.exe --shot <dir>` (各状態の画像)、`--setup-shot <png>`
  (初回セットアップの画面)。どちらも操作は行いません。
- 初回セットアップ: `powershell -File scripts\setup.ps1` ([docs/images.md](docs/images.md))。
- カーネルとネイティブ: [docs/build.md](docs/build.md) (WSL)。
- 配置の確認: `powershell -File scripts\check-deps.ps1 -All`。

## リリースと版の固定

- サードパーティ製ソフトウェアの版とハッシュ値は `src/manager/fetch.cs` の先頭に固定しています。
  版を上げるときは URL とハッシュ値を同時に更新し、取得から起動までを確認してください。
- カーネルの上流ソースは `kernel/build.sh` の `DESK_COMMIT` に固定しています。配布するカーネルの
  対応ソースとなるため、変更した場合は次のリリースで必ずパッケージを作り直します。
- リリースの zip は `scripts\package-release.ps1` で作成します ([docs/release.md](docs/release.md))。
  版は `src/manager/app.cs` の `Version` です。実機ダンプ由来のファイルと証明書を含めないでください。
- ライセンスは MIT ([LICENSE](LICENSE))。`kernel/emu/` のみ GPL-2.0 です。

## 実行中のエミュレータに触れる操作

- シリアルコンソール (ポート 4556) は 1 本の root シェルを共有します。長時間占有すると管理画面の
  操作を待たせます。確認コマンドは短時間で終えてください。
- ディスクやカーネル、ramdisk の差し替え、`run.ps1` の再起動、QMP の quit は、動作中のゲストを
  止めます。実行中に行う場合は影響を確認してください。
- 試験で QEMU やサーバを別に起動する場合は、使用中のポート (4556-4559、5555、6402、7681、8443、
  9080、9443、27042) を避けてください。
- `img/` と `kernel/` は極力そのまま使い、差分は ramdisk の bind マウントで行う方針です。
