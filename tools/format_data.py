#!/usr/bin/env python3
"""ディスクイメージ内の cache / userdata パーティションを ext4 でフォーマットする (WSL / Linux で実行)。

初回セットアップ (src/manager/setup.cs の GptDisk) が出力した <disk>.json からオフセットを読み、mke2fs -E offset= でイメージ内に直接作る。
3.18 カーネルと Android 7 の e2fsck が扱える機能だけを有効にする。
既定のサイズでは使わない: 初回セットアップは空の ext4 (images/template/*.fsimg、tools/fsimage.py make) を書き込む。

usage: format_data.py <disk.img> [name ...]     (既定: cache userdata)
"""
import json
import subprocess
import sys

USERDATA_FOOTER = 16384  # userdata 末尾 16KiB は暗号化フッタ用 (fstab: encryptable=footer)


def fs_blocks(name, part_size):
    """パーティションサイズから、作るファイルシステムの 4KiB ブロック数を求める。"""
    size = part_size - USERDATA_FOOTER if name == "userdata" else part_size
    return size // 4096


def mke2fs_cmd(target, name, blocks, offset=None):
    ext = "nodiscard,lazy_itable_init=1,lazy_journal_init=1"
    if offset is not None:
        ext = f"offset={offset}," + ext
    return ["mke2fs", "-q", "-F", "-t", "ext4", "-b", "4096", "-m", "0", "-L", name,
            "-O", "^metadata_csum,^64bit,^huge_file", "-E", ext, target, str(blocks)]


def main():
    disk = sys.argv[1]
    names = sys.argv[2:] or ["cache", "userdata"]
    meta = json.load(open(disk + ".json", encoding="utf-8"))
    parts = {p["name"]: p for p in meta["partitions"]}
    for name in names:
        p = parts[name]
        blocks = fs_blocks(name, p["size"])
        cmd = mke2fs_cmd(disk, name, blocks, p["offset"])
        print(" ".join(cmd))
        subprocess.check_call(cmd)
        print(f"formatted {name}: {blocks} blocks at offset {p['offset']:#x}")


if __name__ == "__main__":
    main()
