#!/usr/bin/env python3
"""空の ext4 ファイルシステムのテンプレート (.fsimg) を作り、ディスクイメージに書き込む。

format_data.py は mke2fs を使うため WSL / Linux が必要になる。ビルド済みパッケージには、既定サイズの
cache / userdata をあらかじめ mke2fs で作った結果のうち、0 でない部分だけを収めた .fsimg を同梱する。
利用者は apply で、build_disk.py が出力したディスクに書き込むだけでよい (Windows の Python で動く)。

usage:
  fsimage.py make  <out.fsimg> <name> <partition bytes>    (Linux: mke2fs が必要)
  fsimage.py apply <disk.img> <file.fsimg> [...]           (build_disk.py の <disk>.json を参照)
  fsimage.py info  <file.fsimg>

.fsimg の形式 (gzip 圧縮):  b"VCFS1\\n" + JSON 1 行 {"name", "part_size", "blocks"}
                           + レコード列 <QI: オフセット, 長さ> + データ、長さ 0 のレコードで終端
"""
import gzip
import json
import os
import struct
import subprocess
import sys
import tempfile

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from format_data import fs_blocks, mke2fs_cmd  # noqa: E402

MAGIC = b"VCFS1\n"
CHUNK = 64 * 1024
REC = struct.Struct("<QI")


def make(out, name, part_size):
    blocks = fs_blocks(name, part_size)
    fd, tmp = tempfile.mkstemp(suffix=".ext4")
    os.close(fd)
    try:
        subprocess.check_call(mke2fs_cmd(tmp, name, blocks))
        zero = bytes(CHUNK)
        stored = 0
        with open(tmp, "rb") as src, gzip.open(out, "wb", compresslevel=9) as dst:
            dst.write(MAGIC)
            dst.write((json.dumps({"name": name, "part_size": part_size, "blocks": blocks}) + "\n").encode())
            pos = 0
            while True:
                buf = src.read(CHUNK)
                if not buf:
                    break
                if buf != zero[:len(buf)]:
                    dst.write(REC.pack(pos, len(buf)))
                    dst.write(buf)
                    stored += len(buf)
                pos += len(buf)
            dst.write(REC.pack(0, 0))
    finally:
        os.remove(tmp)
    print(f"{out}: {name}, {blocks} blocks, {stored} bytes of metadata")


def read_header(f):
    if f.read(len(MAGIC)) != MAGIC:
        sys.exit("not a .fsimg file")
    return json.loads(f.readline())


def apply(disk, images):
    meta = json.load(open(disk + ".json", encoding="utf-8"))
    parts = {p["name"]: p for p in meta["partitions"]}
    with open(disk, "r+b") as out:
        for path in images:
            with gzip.open(path, "rb") as f:
                h = read_header(f)
                p = parts.get(h["name"])
                if p is None:
                    sys.exit(f"{path}: partition '{h['name']}' not in {disk}")
                if p["size"] != h["part_size"]:
                    sys.exit(f"{path}: made for {h['part_size']} bytes, partition '{h['name']}' is {p['size']}")
                written = 0
                while True:
                    off, n = REC.unpack(f.read(REC.size))
                    if n == 0:
                        break
                    out.seek(p["offset"] + off)
                    out.write(f.read(n))
                    written += n
            print(f"formatted {h['name']}: {h['blocks']} blocks at offset {p['offset']:#x} ({written} bytes)")


def main():
    if len(sys.argv) >= 5 and sys.argv[1] == "make":
        make(sys.argv[2], sys.argv[3], int(sys.argv[4]))
    elif len(sys.argv) >= 4 and sys.argv[1] == "apply":
        apply(sys.argv[2], sys.argv[3:])
    elif len(sys.argv) == 3 and sys.argv[1] == "info":
        with gzip.open(sys.argv[2], "rb") as f:
            print(json.dumps(read_header(f)))
    else:
        sys.exit(__doc__)


if __name__ == "__main__":
    main()
