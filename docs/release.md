# リリースの作成手順 (メンテナ向け)

利用者が WSL・NDK・Mesa を用意せずに使えるよう、リリースにはビルド済みパッケージを添付します。
実機ダンプとサードパーティ製のランタイムは、パッケージに含めません。

## パッケージの内容

`tools/package-release.ps1` が次のファイルを `dist/vclova-desk-prebuilt-<版>.zip` にまとめ、
同じ場所に SHA-256 を記載した `.zip.sha256` を出力します。

| ファイル | 内容 | ライセンス |
|---|---|---|
| `kernel/Image`、`kernel/wlan.ko` | カーネルと Wi-Fi モジュール | GPL-2.0 |
| `ramdisk_overlay/emu/gles/` | Mesa (softpipe) とシム | MIT |
| `ramdisk_overlay/emu/hwcomposer.so`、`bin/boottune` | HAL と起動補助 | MIT |
| `fs/cache-256.fsimg`、`fs/userdata-8192.fsimg` | 既定サイズの空の ext4 (WSL を不要にするため) | MIT |
| `MANIFEST.json` | 版、ソースのコミット、全ファイルの SHA-256 | — |
| `NOTICE.txt` | ライセンスと対応ソースの所在 | — |

カーネルは GPL-2.0 のため、`NOTICE.txt` に上流ソース (clovadevice/desk) のコミットと、本リポジトリ
のパッチ (`kernel/emu/`) を記載しています。コミットは `kernel/build.sh` の `DESK_COMMIT` から
読み取ります。

## 手順

1. 変更をすべてコミットします。未コミットの変更があると、パッケージ作成は中断します。
2. 必要に応じて生成物を作り直します ([build.md](build.md))。
   - カーネル: `.\setup.ps1 -RebuildKernel`
   - ネイティブライブラリ: `gles/`、`hwc/`、`boot/` の各ビルド
3. 版のタグを付けます。

   ```powershell
   git tag -a v0.1.0 -m "v0.1.0"
   ```

4. パッケージを作成します (WSL で空の ext4 を作るため、WSL が必要です)。

   ```powershell
   .\tools\package-release.ps1 -Version v0.1.0
   ```

5. 動作を確認します。生成物を消した状態の複製で、パッケージだけを使ってセットアップと起動が
   できることを確かめます。

   ```powershell
   git clone . ..\vclova-desk-check
   copy dist\vclova-desk-prebuilt-v0.1.0.zip* ..\vclova-desk-check\runtime\
   cd ..\vclova-desk-check
   .\tools\fetch-runtime.ps1 -Only qemu,netsimd
   .\setup.ps1 -ImgDir <実機ダンプの場所>
   .\run.ps1
   ```

6. タグを push し、GitHub でリリースを作成して `.zip` と `.zip.sha256` の 2 ファイルを添付します。
   `tools/fetch-runtime.ps1` は、最新リリースから `vclova-desk-prebuilt-*.zip` と同名の
   `.sha256` を取得します。

   ```powershell
   git push origin main v0.1.0
   gh release create v0.1.0 dist\vclova-desk-prebuilt-v0.1.0.zip dist\vclova-desk-prebuilt-v0.1.0.zip.sha256 --title v0.1.0 --notes-file <リリースノート>
   ```

## リリースノートに記載する事項

- 前回からの主な変更点
- ビルド済みパッケージの SHA-256 (`.zip.sha256` と同じ値)
- カーネルの対応ソース (上流のコミットと本リポジトリのタグ)
- 利用に必要なもの: 実機ダンプ、Windows 版 Python 3、7-Zip

## サードパーティ製ソフトウェアの版を上げる場合

`tools/fetch-runtime.ps1` の先頭にある URL とハッシュ値を更新します。QEMU は配布元の
`.sha512`、それ以外は取得したファイルの SHA-256 を記載します。更新後は、空の `runtime/` に対して
取得から起動までを確認してください。
