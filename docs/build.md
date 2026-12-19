# ビルド手順

ビルド生成物 (カーネル、ネイティブライブラリ、ramdisk、ディスクイメージ、証明書) は本リポジトリ
に含みません。前提ソフトウェアの配置は [setup.md](setup.md) を参照してください。

## ビルド済みバイナリを使う場合

WSL・NDK・Mesa を必要とする部分は、GitHub リリースのビルド済みパッケージ
(`vclova-desk-prebuilt-<版>.zip`) で代替できます。`tools/fetch-runtime.ps1` で `runtime/` に
取得すると、`setup.ps1` が自動で使用します。

| パッケージの内容 | 自分でビルドする場合 |
|---|---|
| `kernel/Image`、`kernel/wlan.ko` | 下記「カーネル」 (WSL) |
| `ramdisk_overlay/emu/gles/`、`hwcomposer.so`、`bin/boottune` | 下記「ネイティブライブラリ」 (WSL、NDK、Mesa) |
| cache / userdata 用の空の ext4 (`fs/*.fsimg`) | `setup.ps1` が WSL の mke2fs で作成 |

- パッケージ内の `MANIFEST.json` に全ファイルの SHA-256 があり、`setup.ps1` が展開時に照合します。
- 空の ext4 は既定サイズ (cache 256 MiB、userdata 8192 MiB) 用です。`-CacheMB` / `-UserdataMB`
  で別のサイズを指定した場合は、従来どおり WSL でフォーマットします。
- 既存の `kernel/Image` を置き換える場合は `.\setup.ps1 -Prebuilt` を指定します。

以降は、すべてを自分でビルドする場合の手順です。カーネルと ext4 フォーマット、ネイティブ
ビルドは WSL (Ubuntu) で行います。

## 一括ビルド (setup.ps1)

ほとんどの生成物は `setup.ps1` でまとめて作成できます。

```powershell
.\setup.ps1
```

実行内容は次の 4 段階です。

1. `img/22.boot.img` を展開し、カーネル・ramdisk・dtb を取り出す
2. カーネルと Wi-Fi モジュール `wlan.ko` を WSL でビルドする
3. ramdisk を再構築する (`ramdisk_overlay/` と `wlan.ko` を取り込む)
4. eMMC ディスクイメージ `images/emmc.img` を生成する (cache / userdata をフォーマット)

2 と 4 は生成物が存在すればスキップします。作り直すときは次を指定します。

```powershell
.\setup.ps1 -RebuildKernel        # カーネルと wlan.ko を再ビルド
.\setup.ps1 -RebuildDisk          # ディスクを作り直す (userdata が初期化される)
```

主なオプション: `-ImgDir <path>` (ダンプの場所、既定は `img`)、`-UserdataMB`、`-CacheMB`、
`-WslDistro <name>` (使用する WSL ディストリビューション)、`-Prebuilt` / `-PrebuiltZip <path>`
(ビルド済みパッケージを使用)。

ネイティブライブラリ (ソフトウェア描画など) は `setup.ps1` の対象外です。初回は下記の
「ネイティブライブラリ」を先に実行し、生成物を `ramdisk_overlay/emu/` に配置してから
`setup.ps1` を実行してください。

## カーネル (kernel/)

`setup.ps1` から呼ばれますが、単体でも実行できます (WSL 内)。

```bash
bash kernel/build.sh            # Image, wlan.ko, Image.config を生成
bash kernel/build.sh clean      # ビルドディレクトリを削除
```

- ソースとツールチェーンは `~/clova-desk-emu/` に自動取得します (clovadevice/desk、GCC 4.9)。
  上流ソースは `kernel/build.sh` の `DESK_COMMIT` のコミットに固定しています。
- QEMU 向け構成は `kernel/emu/emu.config`、パッチ適用は `kernel/emu/apply.py` が行います。
- 追加ドライバ (画面・入力・音声・仮想 Wi-Fi・仮想 Bluetooth) は `kernel/emu/*.c` にあります。
- 出力は `kernel/Image` と `kernel/wlan.ko` です。

## ネイティブライブラリ (gles/ hwc/ boot/)

いずれも WSL で NDK を用いてビルドします。NDK は `~/clova-desk-emu/gles/ndk` に展開しておきます。

### ソフトウェア描画 (gles/)

Mesa の softpipe (GLES 1.x / 2.0) を Android 7.1.2 向けにクロスコンパイルします。system イメージ
から参照ライブラリを読み出してから、ビルド・収集します。

```bash
bash tools/extract_devlibs.sh    # system.img から参照ライブラリを読み出す (読み取り専用)
bash gles/build_mesa.sh arm64                    # Mesa をビルド
bash gles/package_gles.sh arm64                  # ramdisk_overlay/emu/gles/lib64 へ収集 + shim をビルド
```

32 ビット側が必要な場合は `arm` も同様に実行します。詳細は [gles/README.md](../gles/README.md) を
参照してください。

### HAL と起動補助 (hwc/, boot/)

```bash
bash hwc/build.sh      # ramdisk_overlay/emu/hwcomposer.so を生成
bash boot/build.sh     # ramdisk_overlay/emu/bin/boottune を生成
```

## ダミーサーバの証明書 (tools/make_certs.sh)

初期設定を完走させるダミーサーバ用の CA とサーバ証明書を生成します。一度だけ実行します。
ペアリング検証と通信傍受で使用し、起動のみであれば不要です。WSL のほか、Git for Windows に
付属する Git Bash (openssl 同梱) でも実行できます。

```bash
bash tools/make_certs.sh
```

生成後は `setup.ps1` を再実行し、CA を ramdisk に取り込みます。

- `work/certs/` に CA とサーバ証明書 (`server.pfx`、パスワード `emu`) を作成します。
- `ramdisk_overlay/emu/ca/<hash>.0` に、Android の信頼ストア形式の CA を配置します。起動時に
  overlayfs で端末の信頼ストアへ重ねるため、system パーティションは無改造のままです。
- CA の秘密鍵は `work/certs/` に残ります。リポジトリには含めないでください (`.gitignore` 済み)。

## ビルド順のまとめ (初回)

1. `tools/make_certs.sh` (証明書)
2. `tools/extract_devlibs.sh` → `gles/build_mesa.sh` → `gles/package_gles.sh` (描画)
3. `hwc/build.sh`、`boot/build.sh` (HAL・起動補助)
4. `setup.ps1` (カーネル・ramdisk・ディスクイメージ)
