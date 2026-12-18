#!/usr/bin/env python3
"""ディスクイメージ内の cache / userdata パーティションを ext4 でフォーマットする (WSL / Linux で実行)。

build_disk.py が出力した <disk>.json からオフセットを読み、mke2fs -E offset= でイメージ内に直接作る。
3.18 カーネルと Android 7 の e2fsck が扱える機能だけを有効にする。

usage: format_data.py <disk.img> [name ...]     (既定: cache userdata)
"""
import json
import subprocess
import sys

disk = sys.argv[1]
names = sys.argv[2:] or ["cache", "userdata"]
meta = json.load(open(disk + ".json", encoding="utf-8"))
parts = {p["name"]: p for p in meta["partitions"]}

for name in names:
    p = parts[name]
    size = p["size"]
    if name == "userdata":
        size -= 16384  # 末尾 16KiB は暗号化フッタ用 (fstab: encryptable=footer)
    blocks = size // 4096
    cmd = ["mke2fs", "-q", "-F", "-t", "ext4", "-b", "4096", "-m", "0", "-L", name,
           "-O", "^metadata_csum,^64bit,^huge_file",
           "-E", f"offset={p['offset']},nodiscard,lazy_itable_init=1,lazy_journal_init=1",
           disk, str(blocks)]
    print(" ".join(cmd))
    subprocess.check_call(cmd)
    print(f"formatted {name}: {blocks} blocks at offset {p['offset']:#x}")
