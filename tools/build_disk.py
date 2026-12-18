#!/usr/bin/env python3
"""eMMC ダンプ (N.name.img) から、実機と同じパーティション名を持つ GPT ディスクイメージを組み立てる。

Android の init は /dev/block/bootdevice/by-name/<name> でパーティションを探すので、
名前付き GPT を 1 本の virtio-blk ディスクとして見せれば fstab や init.*.rc をほぼ無改造で使える。

- img/ は読み取り専用。書き込み先は --out のみ。
- 出力は NTFS のスパースファイル (中身が 0 の領域は実ディスクを消費しない)。
- ダンプに無い cache / userdata は空領域として確保する (後で mke2fs -E offset= でフォーマット)。

usage:
  build_disk.py --img <img dir> --out <disk.img> [--override name=file ...]
                [--cache-mb 256] [--userdata-mb 8192]
"""
import argparse
import ctypes
import json
import os
import re
import struct
import sys
import uuid
import zlib

SECTOR = 512
ALIGN = 1024 * 1024  # 1MiB
CHUNK = 4 * 1024 * 1024
NUM_ENTRIES = 128
ENTRY_SIZE = 128
# "Linux filesystem data" / "Microsoft basic data"
TYPE_LINUX = uuid.UUID("0FC63DAF-8483-4772-8E79-3D69D8477DE4")
NS = uuid.UUID("6f0e3c1a-9d0b-4c55-9d4e-c10a7a5de5c0")


def set_sparse(path):
    if os.name != "nt":
        return
    import msvcrt
    FSCTL_SET_SPARSE = 0x900C4
    with open(path, "r+b") as f:
        h = msvcrt.get_osfhandle(f.fileno())
        ret = ctypes.c_ulong(0)
        ok = ctypes.windll.kernel32.DeviceIoControl(
            ctypes.c_void_p(h), FSCTL_SET_SPARSE, None, 0, None, 0, ctypes.byref(ret), None)
        if not ok:
            print("warning: FSCTL_SET_SPARSE failed; image will not be sparse", file=sys.stderr)


def align_up(x, a):
    return (x + a - 1) // a * a


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--img", required=True)
    ap.add_argument("--out", required=True)
    ap.add_argument("--override", action="append", default=[], help="name=path : ダンプの代わりに使うイメージ")
    ap.add_argument("--cache-mb", type=int, default=256)
    ap.add_argument("--userdata-mb", type=int, default=8192)
    args = ap.parse_args()

    overrides = dict(o.split("=", 1) for o in args.override)

    parts = {}
    for fn in os.listdir(args.img):
        m = re.fullmatch(r"(\d+)\.(.+)\.img", fn)
        if m:
            parts[int(m.group(1))] = (m.group(2), os.path.join(args.img, fn))
    if not parts:
        sys.exit("no partition dumps found")

    last = max(parts)
    layout = []  # (name, source path or None, size)
    for i in range(last + 1):
        if i in parts:
            name, path = parts[i]
            path = overrides.pop(name, path)
            layout.append((name, path, os.path.getsize(path)))
        else:
            # ダンプに欠けている番号。Clova Desk では 26 番 = cache。
            print(f"note: partition #{i} missing in dump -> empty 'cache' ({args.cache_mb} MiB)")
            layout.append(("cache", None, args.cache_mb * 1024 * 1024))
    layout.append(("userdata", None, args.userdata_mb * 1024 * 1024))
    if overrides:
        sys.exit(f"unknown --override names: {sorted(overrides)}")

    # 配置を決める
    off = ALIGN
    table = []
    for name, path, size in layout:
        size_al = align_up(size, SECTOR)
        table.append({"index": len(table), "name": name, "source": path, "offset": off,
                      "size": size_al, "first_lba": off // SECTOR, "last_lba": (off + size_al) // SECTOR - 1})
        off = align_up(off + size_al, ALIGN)
    total = off + ALIGN  # 末尾にバックアップ GPT 用の余白
    total_lba = total // SECTOR

    disk_guid = uuid.uuid5(NS, "clova-desk-emmc")
    entries = bytearray(NUM_ENTRIES * ENTRY_SIZE)
    for p in table:
        e = struct.pack("<16s16sQQQ72s",
                        TYPE_LINUX.bytes_le,
                        uuid.uuid5(NS, "part-" + p["name"]).bytes_le,
                        p["first_lba"], p["last_lba"], 0,
                        p["name"].encode("utf-16-le").ljust(72, b"\0"))
        entries[p["index"] * ENTRY_SIZE:(p["index"] + 1) * ENTRY_SIZE] = e
    entries_crc = zlib.crc32(bytes(entries)) & 0xFFFFFFFF
    entries_lbas = len(entries) // SECTOR  # 32

    def gpt_header(my_lba, alt_lba, entries_lba):
        first_usable = 2 + entries_lbas
        last_usable = total_lba - 2 - entries_lbas
        h = struct.pack("<8sIIIIQQQQ16sQIII", b"EFI PART", 0x00010000, 92, 0, 0,
                        my_lba, alt_lba, first_usable, last_usable,
                        disk_guid.bytes_le, entries_lba, NUM_ENTRIES, ENTRY_SIZE, entries_crc)
        crc = zlib.crc32(h) & 0xFFFFFFFF
        h = h[:16] + struct.pack("<I", crc) + h[20:]
        return h.ljust(SECTOR, b"\0")

    # protective MBR
    mbr = bytearray(SECTOR)
    mbr[446:462] = struct.pack("<B3sB3sII", 0, b"\x00\x02\x00", 0xEE, b"\xff\xff\xff", 1,
                               min(total_lba - 1, 0xFFFFFFFF))
    mbr[510:512] = b"\x55\xaa"

    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "wb"):
        pass
    set_sparse(args.out)
    zero = bytes(CHUNK)
    with open(args.out, "r+b") as out:
        # 注意: Windows の truncate() は拡張部分に実際に 0 を書き込むのでスパースにならない。
        # サイズは最後にバックアップ GPT を末尾へ書くことで確定させる。
        out.seek(0)
        out.write(mbr)
        out.write(gpt_header(1, total_lba - 1, 2))
        out.write(entries)
        for p in table:
            if not p["source"]:
                continue
            written = 0
            with open(p["source"], "rb") as src:
                pos = p["offset"]
                while True:
                    buf = src.read(CHUNK)
                    if not buf:
                        break
                    if buf != zero[:len(buf)]:
                        out.seek(pos)
                        out.write(buf)
                        written += len(buf)
                    pos += len(buf)
            print(f"  {p['index'] + 1:3d} {p['name']:<14s} off={p['offset']:#012x} size={p['size']:>11d} written={written}")
        # backup GPT
        out.seek((total_lba - 1 - entries_lbas) * SECTOR)
        out.write(entries)
        out.write(gpt_header(total_lba - 1, 1, total_lba - 1 - entries_lbas))

    meta = {"disk": os.path.abspath(args.out), "size": total, "sector": SECTOR,
            "partitions": [{k: v for k, v in p.items() if k != "source"} | {"source": p["source"]} for p in table]}
    with open(args.out + ".json", "w", encoding="utf-8") as f:
        json.dump(meta, f, indent=2, ensure_ascii=False)
    print(f"disk: {args.out}  size={total / 2**30:.2f} GiB, {len(table)} partitions")


if __name__ == "__main__":
    main()
