# boot.img と eMMC ディスクイメージの作り方

エミュレータは 2 つのイメージを使用します。いずれもリポジトリには含めず、実機ダンプから生成
します。

| 生成物 | 内容 | 生成元 |
|---|---|---|
| `images/ramdisk-emu.cpio.gz` | 起動時の ramdisk | `img/22.boot.img` + `ramdisk_overlay/` + `wlan.ko` |
| `images/emmc.img` | 55 パーティションを持つ GPT ディスク | `img/*.img` (cache / userdata は新規確保) |

## 実機ダンプの配置

実機 IF-S700N の各パーティションを `<index>.<name>.img` の名前で、リポジトリと同じ階層の `img/`
ディレクトリに置きます。

```
img/
├─ 0.modem.img
├─ 22.boot.img        ← カーネルと ramdisk の元 (必須)
├─ 25.system.img      ← OS 本体。無改造で使用 (必須)
├─ ...                   (全 55 パーティション)
└─ 53.backup2.img
```

これらは EDL / firehose による実機の読み出しで得られる想定で、本手順の対象外です。`img/` は
読み取り専用で参照します。配置先は `setup.ps1 -ImgDir <path>` および
`tools/build_disk.py --img <path>` で変更できます。

## 生成

通常は `setup.ps1` が両方を生成します ([build.md](build.md))。個別に実行する場合は以下です。

### ramdisk

```powershell
python tools\unpack_bootimg.py ..\img\22.boot.img work\boot
python tools\make_ramdisk.py work\boot\ramdisk.cpio.gz ramdisk_overlay images\ramdisk-emu.cpio.gz emu/wlan.ko=kernel\wlan.ko
```

`make_ramdisk.py` は元の ramdisk を展開せずにメモリ上で書き換えます。主な変更点は、system の
dm-verity と userdata の強制暗号化の解除、`ro.debuggable=1` と adbd の TCP 待ち受け、HAL の
default 実装への固定、`init.emu.rc` の読み込み、`ramdisk_overlay/` 以下の追加です。

### ディスクイメージ

```powershell
python tools\build_disk.py --img ..\img --out images\emmc.img --cache-mb 256 --userdata-mb 8192
wsl python3 tools/format_data.py /mnt/c/.../images/emmc.img
```

`build_disk.py` は各パーティションダンプを実機と同じ名前で GPT に並べ、1 本の virtio-blk ディスク
として見せます。Android の init は `/dev/block/bootdevice/by-name/<name>` でパーティションを探す
ため、fstab や init スクリプトをほぼ無改造で使用できます。

- 出力は NTFS のスパースファイルです。0 の領域は実ディスクを消費しません。
- ダンプに無い cache / userdata は空領域として確保し、`format_data.py` が WSL で ext4 に
  フォーマットします。
- userdata は空 (工場出荷状態) から始まります。

## 工場出荷状態に戻す

`run.ps1 -Wipe data` または管理 GUI の「初期化」で、その起動時に userdata と cache を消去します。
`-Wipe full` は ART のコンパイル結果 (`/data/dalvik-cache`) も消すため、次回起動が大幅に長く
なります。`setup.ps1 -RebuildDisk` はディスク自体を作り直すため、同様に userdata が初期化されます。
