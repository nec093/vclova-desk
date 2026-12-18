#!/usr/bin/env python3
"""実機 boot.img の ramdisk を QEMU 用に作り直す。

元の ramdisk (newc cpio) をメモリ上で読み、必要最小限だけ書き換えて cpio.gz を出力する。
ファイルシステムに展開しないので、デバイスノードやパーミッションは元のまま保たれる。

変更点:
  fstab.qcom    : system の dm-verity (verify) と userdata の強制暗号化 (forceencrypt) を外す
  default.prop  : ro.debuggable=1、adbd の TCP 待ち受け、HAL (gralloc など) を default 実装に固定
  init.*.rc     : 純正の adbd 起動/停止トリガを外す (adbd は init.emu.rc の adbd-emu が TCP で動かす)
  init.rc       : `import /init.emu.rc` を追加
  + overlay/    : Emulator/ramdisk_overlay 以下のファイルを追加/置換 (init.emu.rc など)

usage: make_ramdisk.py <ramdisk.cpio.gz> <overlay dir> <out.cpio.gz>
"""
import gzip
import os
import re
import sys


def read_cpio(data):
    """newc cpio -> list of dict(name, mode, uid, gid, nlink, mtime, devmajor, devminor, rdevmajor, rdevminor, data)"""
    ents = []
    pos = 0
    while True:
        if data[pos:pos + 6] != b"070701":
            raise ValueError(f"bad cpio magic at {pos}")
        f = [int(data[pos + 6 + i * 8:pos + 14 + i * 8], 16) for i in range(13)]
        ino, mode, uid, gid, nlink, mtime, fsize, dmaj, dmin, rmaj, rmin, nsize, _chk = f
        name = data[pos + 110:pos + 110 + nsize - 1].decode()
        pos = (pos + 110 + nsize + 3) & ~3
        body = data[pos:pos + fsize]
        pos = (pos + fsize + 3) & ~3
        if name == "TRAILER!!!":
            break
        ents.append(dict(name=name, mode=mode, uid=uid, gid=gid, nlink=nlink, mtime=mtime,
                         dmaj=dmaj, dmin=dmin, rmaj=rmaj, rmin=rmin, data=body))
    return ents


def write_cpio(ents):
    out = bytearray()

    def emit(ino, e):
        name = e["name"].encode() + b"\0"
        hdr = "070701" + "".join("%08X" % v for v in (
            ino, e["mode"], e["uid"], e["gid"], e["nlink"], e["mtime"], len(e["data"]),
            e["dmaj"], e["dmin"], e["rmaj"], e["rmin"], len(name), 0))
        out.extend(hdr.encode())
        out.extend(name)
        while len(out) & 3:
            out.append(0)
        out.extend(e["data"])
        while len(out) & 3:
            out.append(0)

    for i, e in enumerate(ents):
        emit(300000 + i, e)
    emit(0, dict(name="TRAILER!!!", mode=0, uid=0, gid=0, nlink=1, mtime=0,
                 dmaj=0, dmin=0, rmaj=0, rmin=0, data=b""))
    while len(out) % 512:
        out.append(0)
    return bytes(out)


def set_props(text, props):
    lines = text.split("\n")
    seen = set()
    for i, ln in enumerate(lines):
        m = re.match(r"([A-Za-z0-9_.\-]+)=", ln)
        if m and m.group(1) in props:
            lines[i] = f"{m.group(1)}={props[m.group(1)]}"
            seen.add(m.group(1))
    extra = [f"{k}={v}" for k, v in props.items() if k not in seen]
    if extra:
        lines += ["#", "# CLOVA DESK EMULATOR", "#"] + extra + [""]
    return "\n".join(lines)


def main():
    src, overlay, dst = sys.argv[1:4]
    # 追加ファイル: "ramdisk 内の名前=ホスト上のパス" (例: emu/wlan.ko=kernel/wlan.ko)。無ければ飛ばす
    extra = [a.split("=", 1) for a in sys.argv[4:]]
    ents = read_cpio(gzip.open(src, "rb").read())
    by_name = {e["name"]: e for e in ents}

    def edit(name, fn):
        e = by_name[name]
        new = fn(e["data"].decode()).encode()
        if new == e["data"]:
            print(f"warning: {name} unchanged", file=sys.stderr)
        e["data"] = new

    # --- fstab: verity / 強制暗号化を外す
    def fix_fstab(t):
        t = re.sub(r"(by-name/system\s.*\s)wait,verify\b", r"\1wait", t)
        t = t.replace("forceencrypt=footer", "encryptable=footer")
        return t
    edit("fstab.qcom", fix_fstab)

    # --- default.prop
    edit("default.prop", lambda t: set_props(t, {
        "ro.secure": "1",
        # user ビルドの adbd は ro.adb.secure に関係なく RSA 認証を要求する。フレームワーク側の
        # 許可ダイアログ (UsbDebuggingManager) は ro.adb.secure=1 かつ USB 設定に adb が
        # 含まれるときだけ動くので、実機と同じ「初回接続時に画面で許可」の流れにする。
        "ro.adb.secure": "1",
        "ro.debuggable": "1",
        "persist.sys.usb.config": "adb",
        "service.adb.tcp.port": "5555",
        # hw_get_module() は ro.hardware.<module> を最優先で見る。Qualcomm 実装の代わりに
        # system に同梱されている標準実装 (*.default.so) を使わせる。
        "ro.hardware.gralloc": "default",        # ashmem + fbdev (msm8953 版は MDSS/ION 依存)
        "ro.hardware.audio.primary": "default",  # msm8953 版は ADSP/ACDB 依存。default の上に emu_fixup.sh が USB オーディオ HAL を bind する
        "ro.hardware.keystore": "default",       # ソフトウェア keymaster (msm8953 版は TrustZone 依存)
        "ro.emu.clova": "1",
        # TCG では初回起動時のブートイメージ生成 (dex2oat) が 9.5 分のウォッチドッグを超えうる
        "dalvik.vm.image-dex2oat-flags": "--no-watch-dog",
        "dalvik.vm.dex2oat-flags": "--no-watch-dog",
    }))

    # --- init.rc: エミュレータ用 rc を読み込む / シリアルコンソールのシェルを root にする
    def fix_init_rc(t):
        t = t.replace("import /init.usb.rc\n", "import /init.usb.rc\nimport /init.emu.rc\n", 1)
        t = re.sub(r"(service console /system/bin/sh\n(?:    .*\n)*?)    user shell\n    group shell log readproc\n",
                   r"\1    user root\n    group root shell log readproc\n", t, count=1)
        return t
    edit("init.rc", fix_init_rc)

    # --- adbd: 純正の USB 設定トリガ (sys.usb.config の変化で adbd を start/stop/restart) を外す。
    # エミュレータでは init.emu.rc の adbd-emu (TCP 5555) を常時動かす。純正 adbd が後から
    # 起動すると /dev/socket/adbd を奪ってしまい、認証ダイアログが出なくなる。
    for rc in sorted(n for n in by_name if n.endswith(".rc") and (by_name[n]["mode"] & 0o170000) == 0o100000):
        old = by_name[rc]["data"].decode()
        new = re.sub(r"^[ \t]+(?:start|stop|restart) adbd[ \t]*\n", "", old, flags=re.M)
        if new != old:
            by_name[rc]["data"] = new.encode()
            print(f"{rc}: removed adbd start/stop triggers")

    # --- overlay
    for root, _dirs, files in os.walk(overlay):
        for fn in files:
            full = os.path.join(root, fn)
            name = os.path.relpath(full, overlay).replace(os.sep, "/")
            data = open(full, "rb").read()
            if fn.endswith((".rc", ".sh", ".prop", ".txt")) or name.startswith("fstab"):
                data = data.replace(b"\r\n", b"\n")
            mode = 0o100750 if fn.endswith((".rc", ".sh")) or "/bin/" in "/" + name else 0o100644
            if name in by_name:
                by_name[name]["data"] = data
                print(f"overlay: replace {name}")
            else:
                # 親ディレクトリが無ければ作る
                parts = name.split("/")
                for i in range(1, len(parts)):
                    d = "/".join(parts[:i])
                    if d not in by_name:
                        de = dict(name=d, mode=0o040755, uid=0, gid=0, nlink=2, mtime=0,
                                  dmaj=0, dmin=0, rmaj=0, rmin=0, data=b"")
                        ents.append(de)
                        by_name[d] = de
                e = dict(name=name, mode=mode, uid=0, gid=0, nlink=1, mtime=0,
                         dmaj=0, dmin=0, rmaj=0, rmin=0, data=data)
                ents.append(e)
                by_name[name] = e
                print(f"overlay: add {name} ({len(data)} bytes)")

    for name, path in extra:
        if not os.path.exists(path):
            print(f"extra: {path} not found, skipped ({name})")
            continue
        data = open(path, "rb").read()
        parts = name.split("/")
        for i in range(1, len(parts)):
            d = "/".join(parts[:i])
            if d not in by_name:
                de = dict(name=d, mode=0o040755, uid=0, gid=0, nlink=2, mtime=0,
                          dmaj=0, dmin=0, rmaj=0, rmin=0, data=b"")
                ents.append(de)
                by_name[d] = de
        if name in by_name:
            by_name[name]["data"] = data
        else:
            e = dict(name=name, mode=0o100644, uid=0, gid=0, nlink=1, mtime=0,
                     dmaj=0, dmin=0, rmaj=0, rmin=0, data=data)
            ents.append(e)
            by_name[name] = e
        print(f"extra: add {name} ({len(data)} bytes)")

    raw = write_cpio(ents)
    with gzip.GzipFile(dst, "wb", compresslevel=6, mtime=0) as f:
        f.write(raw)
    print(f"wrote {dst}: {len(ents)} entries, {os.path.getsize(dst)} bytes")


if __name__ == "__main__":
    main()
