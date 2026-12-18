#!/usr/bin/env python3
"""Android boot.img (header v0, Qualcomm appended-DTB) を kernel / ramdisk / dtb に分解する。

usage: unpack_bootimg.py <boot.img> <outdir>
"""
import json
import os
import struct
import sys

FDT_MAGIC = b"\xd0\x0d\xfe\xed"


def main():
    src, out = sys.argv[1], sys.argv[2]
    os.makedirs(out, exist_ok=True)
    with open(src, "rb") as f:
        hdr = f.read(4096)
        magic, ks, ka, rs, ra, ss, sa, ta, ps, dts, osv = struct.unpack_from("<8s10I", hdr, 0)
        if magic != b"ANDROID!":
            sys.exit("not an Android boot image")
        cmdline = hdr[0x40:0x240].rstrip(b"\0").decode()
        pg = lambda x: (x + ps - 1) // ps * ps
        koff = ps
        roff = koff + pg(ks)
        f.seek(koff)
        kernel = f.read(ks)
        f.seek(roff)
        ramdisk = f.read(rs)

    # Qualcomm の "UNCOMPRESSED_IMG" ラッパ (16byte magic + 4byte size) を剥がす
    wrapped = kernel.startswith(b"UNCOMPRESSED_IMG")
    if wrapped:
        img_size = struct.unpack_from("<I", kernel, 16)[0]
        body = kernel[20:]
    else:
        img_size = None
        body = kernel

    # 追記 DTB を探す
    dtbs = []
    pos = 0
    while True:
        pos = body.find(FDT_MAGIC, pos)
        if pos < 0:
            break
        total = struct.unpack_from(">I", body, pos + 4)[0]
        version = struct.unpack_from(">I", body, pos + 20)[0]
        if 0x100 < total <= len(body) - pos and version == 17:
            dtbs.append((pos, total))
            pos += total
        else:
            pos += 4

    image_end = dtbs[0][0] if dtbs else len(body)
    with open(os.path.join(out, "Image"), "wb") as f:
        f.write(body[:image_end])
    with open(os.path.join(out, "ramdisk.cpio.gz"), "wb") as f:
        f.write(ramdisk)
    for i, (off, size) in enumerate(dtbs):
        with open(os.path.join(out, f"dtb{i}.dtb"), "wb") as f:
            f.write(body[off:off + size])

    info = {
        "source": os.path.basename(src),
        "kernel_addr": hex(ka), "ramdisk_addr": hex(ra), "tags_addr": hex(ta),
        "page_size": ps, "kernel_size": ks, "ramdisk_size": rs,
        "os_version": f"{(osv >> 25) & 0x7f}.{(osv >> 18) & 0x7f}.{(osv >> 11) & 0x7f}",
        "os_patch": f"{((osv >> 4) & 0x7f) + 2000}-{osv & 0xf:02d}",
        "cmdline": cmdline,
        "uncompressed_img_wrapper": wrapped, "wrapper_size_field": img_size,
        "image_size": image_end,
        "dtbs": [{"offset": hex(o), "size": s} for o, s in dtbs],
    }
    with open(os.path.join(out, "info.json"), "w") as f:
        json.dump(info, f, indent=2)
    print(json.dumps(info, indent=2))


if __name__ == "__main__":
    main()
