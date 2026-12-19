# 起動用の ramdisk と eMMC ディスクイメージ

エミュレータは実機ダンプから生成した 2 つのイメージで起動します。いずれも配布物には含めず、
初回セットアップ (VClovaDesk.exe の画面、または `scripts\setup.ps1`) が各自の PC で生成します。

| 生成物 | 内容 | 生成元 |
|---|---|---|
| `images/ramdisk-emu.cpio.gz` | 起動時の ramdisk | ダンプの `22.boot.img` + `ramdisk_overlay/` + `kernel/wlan.ko` |
| `images/emmc.img` | 55 パーティションを持つ GPT ディスク | ダンプの `*.img` (cache / userdata は新規確保) |

カーネル (`kernel/Image`) はダンプのものではなく、公開ソースを QEMU 向けに構成して再ビルド
したものを使います ([build.md](build.md))。

## 生成の流れ

処理は `src/manager/setup.cs` にあります。

1. **boot.img の展開** (`BootImage`): `22.boot.img` を kernel / ramdisk / dtb に分け、`work/boot/`
   に出力します。Qualcomm 独自の `UNCOMPRESSED_IMG` ラッパと末尾の DTB を取り除きます。
2. **証明書** (`Certs`): ダミーサーバと通信傍受に使う CA とサーバ証明書を `work/certs/` に作り、
   CA を Android の信頼ストアの形式で `ramdisk_overlay/emu/ca/` に置きます。初回のみ作成し、
   以降は再利用します。
3. **ramdisk の再構築** (`Ramdisk`): 元の ramdisk を展開せずにメモリ上で書き換えます。
   - system の dm-verity と userdata の強制暗号化を解除
   - `ro.debuggable=1`、adbd の TCP 待ち受け、HAL の default 実装への固定
   - 純正 adbd の USB 設定トリガを削除し、`init.emu.rc` を読み込ませる
   - `ramdisk_overlay/` 以下と `wlan.ko` (取得済みなら frida-server / gadget も) を追加
4. **ディスクの組み立て** (`GptDisk`): 各パーティションのダンプを実機と同じ名前で GPT に並べ、
   1 本の virtio-blk ディスクとして見せます。Android の init は
   `/dev/block/bootdevice/by-name/<name>` でパーティションを探すため、fstab や init スクリプトを
   ほぼ無改造で使用できます。
   - 出力は NTFS のスパースファイルです。0 の領域は実ディスクを消費しません (見かけ 12 GB)。
   - 配置は `images/emmc.img.json` に書き出します。
5. **cache / userdata の初期化** (`FsImage`): 空の ext4 (`images/template/*.fsimg`) を書き込みます。
   テンプレートは既定のサイズ (cache 256 MiB、userdata 8192 MiB) 用で、リリースに同梱しています。
   別のサイズを指定した場合は、WSL の `mke2fs` で初期化します (`tools/format_data.py`)。

ディスクが既にある場合は作り直しません (userdata を保つため)。ramdisk は毎回作り直します。

## コマンドで実行する場合

```powershell
.\scripts\setup.ps1 -ImgDir D:\dump                       # 既定は img\
.\scripts\setup.ps1 -RebuildDisk                          # ディスクを作り直す (userdata が初期化される)
.\scripts\setup.ps1 -RebuildDisk -UserdataMB 4096         # 別のサイズ (WSL が必要)
```

## 工場出荷状態に戻す

管理画面の「初期化」または `scripts\run.ps1 -Wipe data` で、その起動時に userdata と cache を
消去します。`-Wipe full` は ART のコンパイル結果 (`/data/dalvik-cache`) も消すため、次回の起動が
大幅に長くなります。`-RebuildDisk` はディスク自体を作り直すため、同様に userdata が初期化されます。
