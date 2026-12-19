# img/

実機 IF-S700N の eMMC ダンプの配置先です。本ファイル以外は Git の管理対象外です。

全 55 パーティションを `<index>.<name>.img` の名前で置きます (例: `22.boot.img`、
`25.system.img`)。`setup.ps1` と `tools/build_disk.py` は本ディレクトリを読み取り専用で参照し、
生成物は `images/` に出力します。詳細は [docs/images.md](../docs/images.md) を参照してください。
