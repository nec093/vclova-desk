#!/usr/bin/env python3
"""エミュレータのシリアルコンソール (root シェル) にコマンドを送り、出力を表示する。

run.ps1 を -SerialLog と -SerialTcpPort 付き (tools\\emu_bg.ps1 start) で起動している場合に使える。
adb がまだ繋がらない起動初期の調査用。

usage: serial_cmd.py [--port 4556] [--timeout 20] "<shell command>"
"""
import argparse
import socket
import sys
import time
import uuid

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, default=4556)
ap.add_argument("--timeout", type=float, default=20)
ap.add_argument("command")
a = ap.parse_args()

tag = "EOC" + uuid.uuid4().hex[:8]
s = socket.create_connection(("127.0.0.1", a.port), timeout=5)
s.settimeout(0.5)
# マーカーは echo で組み立てる (入力エコーに同じ文字列が現れないよう分割)
# 行編集 (emacs モード) を切っておくと、長いコマンドでもエコーが乱れない
s.sendall(b"\nset +o emacs +o vi 2>/dev/null\n")
time.sleep(0.3)
try:
    while s.recv(65536):
        pass
except socket.timeout:
    pass
s.sendall((a.command + "; echo " + tag[:3] + "''" + tag[3:] + "\n").encode())
buf = b""
end = time.time() + a.timeout
while time.time() < end:
    try:
        d = s.recv(65536)
    except socket.timeout:
        continue
    if not d:
        break
    buf += d
    if tag.encode() in buf:
        break
s.close()
text = buf.decode("utf-8", "replace").replace("\r", "")
if tag in text:
    text = text[:text.index(tag)]
else:
    text += "\n[serial_cmd: timeout]"
# 送ったコマンド行のエコーを落とす
lines = text.split("\n")
lines = [l for l in lines if tag[3:] not in l]
sys.stdout.buffer.write("\n".join(lines).strip("\n").encode("utf-8", "replace") + b"\n")
