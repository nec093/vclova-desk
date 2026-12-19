# リリースの作成手順 (メンテナ向け)

利用者が展開して `VClovaDesk.exe` を起動するだけで使えるよう、リリースには実行に必要なものを
1 つの zip にまとめて添付します。

## 配布物

`scripts\package-release.ps1` が `dist\VClovaDesk-<版>-win64.zip` と、その SHA-256 を記載した
`.zip.sha256` を作成します。zip の中身は `VClovaDesk\` フォルダ 1 つです。

| 内容 | 出どころ | ライセンス |
|---|---|---|
| `VClovaDesk.exe` | `src/manager/` (`scripts\build.ps1`) | MIT |
| `kernel/Image`、`kernel/wlan.ko` | WSL でビルド | GPL-2.0 |
| `ramdisk_overlay/` (+ `emu/gles/`、`emu/hwcomposer.so`、`emu/bin/boottune`) | リポジトリ + NDK でビルド | MIT (Mesa 部分も MIT) |
| `images/template/*.fsimg` | WSL の `mke2fs` で作成した空の ext4 | MIT |
| `scripts/`、`tools/`、`docs/`、`README.md`、`LICENSE` | リポジトリ | MIT |
| `MANIFEST.json` | 版、ソースのコミット、バイナリの SHA-256 | — |
| `NOTICE.txt` | ライセンスと対応ソースの所在 | — |

次のものは含めません。

- ソースコード (`src/`、`kernel/emu/`、`gles/` など)。GitHub のタグから参照します。
- サードパーティ製のランタイム (QEMU、netsimd、Frida、Android システムイメージ)。利用者の PC で
  公式の配布元から取得します。
- 実機ダンプとその派生物、証明書 (`ramdisk_overlay/emu/ca/`、`work/`)。証明書は利用者ごとに
  初回セットアップで作成します。

カーネルは GPL-2.0 のため、`NOTICE.txt` に上流ソース (clovadevice/desk) のコミットと、本リポジトリ
のパッチ (`kernel/emu/`) を記載しています。コミットは `kernel/build.sh` の `DESK_COMMIT` から
読み取ります。

## 手順

1. `src/manager/app.cs` の `Version` を新しい版に更新します。
2. 必要に応じて生成物を作り直します ([build.md](build.md))。
3. 変更をすべてコミットします。未コミットの変更があると、パッケージ作成は中断します。
4. パッケージを作成します (空の ext4 を作るため WSL が必要です)。

   ```powershell
   .\scripts\package-release.ps1
   ```

5. 動作を確認します。zip を新しいフォルダに展開し、`VClovaDesk.exe` を起動して、初回セットアップ
   から Clova Desk の起動までを確かめます。
6. タグを付けて push し、GitHub でリリースを作成して `.zip` と `.zip.sha256` の 2 ファイルを
   添付します。

   ```powershell
   git tag -a v0.1.0 -m "v0.1.0"
   git push origin main v0.1.0
   gh release create v0.1.0 dist\VClovaDesk-v0.1.0-win64.zip dist\VClovaDesk-v0.1.0-win64.zip.sha256 --title v0.1.0 --notes-file <リリースノート>
   ```

`scripts\fetch-runtime.ps1` (ソースから使う人向け) は、最新リリースから
`VClovaDesk-*-win64.zip` と同名の `.sha256` を取得し、`MANIFEST.json` の `binaries` だけを
取り出します。

## リリースノートに記載する事項

- 前回からの主な変更点
- zip の SHA-256 (`.zip.sha256` と同じ値)
- カーネルの対応ソース (上流のコミットと本リポジトリのタグ)
- 利用に必要なもの: Windows 10 / 11 (x64)、実機ダンプ

## サードパーティ製ソフトウェアの版を上げる場合

`src/manager/fetch.cs` の先頭にある URL とハッシュ値を更新します。QEMU は配布元の `.sha512`、
それ以外は取得したファイルの SHA-256 を記載します。更新後は、空の `runtime/` で初回セットアップ
から起動までを確認してください。
