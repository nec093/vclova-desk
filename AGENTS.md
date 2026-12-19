# AGENTS.md

本リポジトリで作業する開発者および自動化エージェント向けの決まりです。

## 全体像

LINE Clova Desk (IF-S700N) を Windows 上の QEMU でエミュレートする一式です。実行は Windows、
ビルドは WSL (Ubuntu) で行います。構成の詳細は [README.md](README.md) と
[docs/architecture.md](docs/architecture.md) を参照してください。

## リポジトリに含めないもの

次は `.gitignore` 済みです。コミットしないでください。

- サードパーティ製ソフトウェア (`runtime/` 配下一式、ビルド用の `downloads/`、`*.xapk`)。入手先と配置は [docs/setup.md](docs/setup.md)。
- 実機ダンプ (`img/` 配下) と、そこから生成するイメージ (`images/`)。
- ビルド済みパッケージ (`dist/`)。GitHub リリースの添付ファイルとして配布します
  ([docs/release.md](docs/release.md))。
  `runtime/` と `img/` は `README.md` のみを管理対象とし、他は `.gitignore` で除外しています。
- ビルド生成物 (`kernel/Image`、`kernel/wlan.ko`、`ramdisk_overlay/emu/{bin,gles,ca}`、
  `ramdisk_overlay/emu/hwcomposer.so` など)。各 `build.sh` / `setup.ps1` で再生成します。
- 実行時の作業ディレクトリ・ログ・鍵・機密 (`work/`、`secrets/`、`*.log`、`*.key`、`*.pfx`)。
  認可コード・トークン・CA 秘密鍵が含まれます。コミットしないでください。

## ディレクトリと役割

| パス | 役割 |
|---|---|
| `run.ps1` `setup.ps1` `clovaphone.ps1` `manager.ps1` `ManagerUI.cmd` | Windows 側の入口 |
| `src/manager/` | 管理 GUI (C# + XAML)。`ui.ps1` が実行時にコンパイル |
| `kernel/` | カーネルのビルドと QEMU 向けドライバ・パッチ |
| `ramdisk_overlay/` | ramdisk に追加する init スクリプト・制御スクリプト |
| `gles/` `hwc/` `boot/` | ネイティブコード (WSL + NDK でビルド) |
| `tools/` | ビルド・運用・調査の補助スクリプト |
| `docs/` | 手順書 |

## パスに関する前提

- Windows 側のスクリプト (`run.ps1`、`setup.ps1`、`clovaphone.ps1`、`manager.ps1`) はリポジトリ
  直下に置き、`$PSScriptRoot` をリポジトリルートとして扱います。移動する場合はルート参照を見直して
  ください。
- 管理 GUI はリポジトリルートを基準に `run.ps1`・`tools/`・`work/` などを参照します。`ui.ps1` は
  リポジトリルートを GUI に渡します。
- ネイティブビルド (`gles/`、`hwc/`、`boot/`) の各 `build.sh` は「スクリプトの 1 階層上がリポジトリ
  ルート」を前提にしています (`$HERE/..`)。これらのディレクトリは階層を変えないでください。

## コーディング上の決まり

- `.ps1` / `.cmd` は ASCII のみ (Windows PowerShell 5.1 は BOM のない UTF-8 を ANSI として読むため)。
- `.cs` / `.xaml` は UTF-8 (日本語可。`ui.ps1` / `manager.ps1` が UTF-8 として読み込む)。
- `.ps1` / `.cmd` / `.cs` / `.xaml` の改行は CRLF (`.gitattributes` で指定)。
- `.sh` / `.py` / `.c` / `.h` / `init.*.rc` は改行 LF (ゲストと WSL で実行するため。`.gitattributes`
  で固定)。
- 管理 GUI (`src/manager/`) に Python を使わないでください。補助ツールは Python 可。
- 管理 GUI のラベルは簡潔にし、カッコ書きの補足は付けません。

## ビルドと確認

- 管理 GUI のコンパイル確認: `powershell -File src\manager\ui.ps1 -Check` (`ok` を出力)。
- CLI のコンパイル確認: `powershell -File manager.ps1 -Check`。
- イメージ・カーネル・ramdisk: `powershell -File setup.ps1` ([docs/build.md](docs/build.md))。
- ネイティブ: `gles/`、`hwc/`、`boot/` の各 `build.sh` (WSL)。
- 前提ソフトウェアの配置確認: `powershell -File tools\check-deps.ps1 -All`。

## リリースと版の固定

- サードパーティ製ソフトウェアの版とハッシュ値は `tools/fetch-runtime.ps1` の先頭に固定しています。
  版を上げるときは URL とハッシュ値を同時に更新し、取得から起動までを確認してください。
- カーネルの上流ソースは `kernel/build.sh` の `DESK_COMMIT` に固定しています。ビルド済み
  カーネルの対応ソースとなるため、変更した場合は次のリリースで必ずパッケージを作り直します。
- ビルド済みパッケージは `tools/package-release.ps1` で作成します ([docs/release.md](docs/release.md))。
  パッケージに実機ダンプ由来のファイルを含めないでください。
- ライセンスは MIT ([LICENSE](LICENSE))。`kernel/emu/` のみ GPL-2.0 です。

## 実行中のエミュレータに触れる操作

- シリアルコンソール (ポート 4556) は 1 本の root シェルを共有します。長時間占有すると管理 GUI の
  操作を待たせます。確認コマンドは短時間で終えてください。
- ディスクやカーネル、ramdisk の差し替え、`run.ps1` の再起動、QMP の quit は、動作中のゲストを
  止めます。実行中に行う場合は影響を確認してください。
- `img/` と `kernel/` は極力そのまま使い、差分は ramdisk の bind マウントで行う方針です。
