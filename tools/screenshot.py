#!/usr/bin/env python3
"""QEMU の画面 (ramfb) を PNG で保存する。run.ps1 を -QmpPort 付きで起動している場合に使える。

usage: screenshot.py <out.png> [--port 4557]
"""
import argparse
import json
import os
import socket

ap = argparse.ArgumentParser()
ap.add_argument("out")
ap.add_argument("--port", type=int, default=4557)
a = ap.parse_args()

out = os.path.abspath(a.out)
s = socket.create_connection(("127.0.0.1", a.port), timeout=10)
f = s.makefile("rw", encoding="utf-8", newline="\n")


def cmd(obj):
    f.write(json.dumps(obj) + "\n")
    f.flush()
    while True:
        r = json.loads(f.readline())
        if "return" in r or "error" in r:
            return r


json.loads(f.readline())  # greeting
cmd({"execute": "qmp_capabilities"})
r = cmd({"execute": "screendump", "arguments": {"filename": out, "format": "png"}})
if "error" in r:
    raise SystemExit(f"screendump failed: {r['error']}")
print(out)
