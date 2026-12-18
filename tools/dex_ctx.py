#!/usr/bin/env python3
"""dex 内で、指定した文字列を const-string で参照している箇所の前後にある文字列/メソッド/フィールド参照を表示する (調査用)。

usage: dex_ctx.py <classes.dex> <string> [before_units=120] [after_units=40]
"""
import struct
import sys

d = open(sys.argv[1], "rb").read()
needle = sys.argv[2]
before = int(sys.argv[3]) if len(sys.argv) > 3 else 120
after = int(sys.argv[4]) if len(sys.argv) > 4 else 40
(ss, so, ts, to, ps, po, fs, fo, ms, mo, cs, co, dsz, doff) = struct.unpack_from("<14I", d, 0x38)


def uleb(o):
    r = s = 0
    while True:
        b = d[o]
        o += 1
        r |= (b & 0x7F) << s
        s += 7
        if not b & 0x80:
            return r, o


def string(i):
    o = struct.unpack_from("<I", d, so + 4 * i)[0]
    _, o = uleb(o)
    e = d.index(b"\0", o)
    return d[o:e].decode("utf-8", "replace")


def typ(i):
    return string(struct.unpack_from("<I", d, to + 4 * i)[0])


def method(i):
    c, p, n = struct.unpack_from("<HHI", d, mo + 8 * i)
    return typ(c) + "->" + string(n)


def field(i):
    c, t, n = struct.unpack_from("<HHI", d, fo + 8 * i)
    return typ(c) + "->" + string(n)


idx = [i for i in range(ss) if string(i) == needle]
if not idx:
    sys.exit("string not found")
target = idx[0]


def refs():
    """const-string (0x1a, 16 ビット) と const-string/jumbo (0x1b, 32 ビット) の両方を探す"""
    for op, fmt in ((0x1A, "<H"), (0x1B, "<I")):
        key = struct.pack(fmt, target)
        if op == 0x1A and target > 0xFFFF:
            continue
        pos = doff
        while True:
            pos = d.find(key, pos + 1)
            if pos < 0:
                break
            if pos >= 2 and d[pos - 2] == op and (pos - 2) % 2 == 0:
                yield pos - 2


for at in refs():
    print(f"== const-string at 0x{at:x}")
    o = at - 2 * before
    while o < at + 2 * after:
        op = d[o]
        if op == 0x1A:
            i = struct.unpack_from("<H", d, o + 2)[0]
            if i < ss:
                print(f"  {o - at:+5d} const-string {string(i)!r}")
        elif op == 0x1B:
            i = struct.unpack_from("<I", d, o + 2)[0]
            if i < ss:
                print(f"  {o - at:+5d} const-string/jumbo {string(i)!r}")
        elif 0x6E <= op <= 0x72 or 0x74 <= op <= 0x78:
            i = struct.unpack_from("<H", d, o + 2)[0]
            if i < ms:
                print(f"  {o - at:+5d} invoke {method(i)}")
        elif 0x52 <= op <= 0x6D:
            i = struct.unpack_from("<H", d, o + 2)[0]
            if i < fs:
                print(f"  {o - at:+5d} field {field(i)}")
        elif 0x38 <= op <= 0x3D:
            print(f"  {o - at:+5d} if-*z (op 0x{op:02x}) -> {struct.unpack_from('<h', d, o + 2)[0] * 2:+d}")
        o += 2
