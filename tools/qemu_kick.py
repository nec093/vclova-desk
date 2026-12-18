#!/usr/bin/env python3
"""QEMU を -S (一時停止) で起動した直後に呼ばれ、入力デバイスを先に有効化してから実行を始める。

run.ps1 がウィンドウ表示 (SDL) のときだけ使う。理由:

  QEMU の SDL 表示は「絶対座標のポインタ (virtio-tablet) が有効になった」という通知を最初に
  受けたとき、マウスがウィンドウ内にあればマウスをつかみ、ウィンドウタイトルを書き換える。
  この通知は普通ゲストのドライバがタブレットを有効化した瞬間、つまり vCPU スレッドから届く。
  Windows ではタイトルの書き換えがウィンドウを持つメインスレッドへの同期メッセージになり、
  メインスレッドは vCPU スレッドが握っているロックを待っているので、両方が永久に止まる
  (ウィンドウが「応答なし」になり、起動が "virtio_input ... touch mode enabled" で止まる)。

  ここで HMP の mouse_set を QMP 経由 (= メインスレッド) で先に実行しておくと、最初の通知が
  安全な側で処理され、以後ゲスト側からの通知では何も起きなくなる。

usage: qemu_kick.py --port 4557 [--log work/qemu_kick.log]
"""
import argparse
import json
import re
import socket
import sys
import time

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, required=True)
ap.add_argument("--timeout", type=float, default=60)
ap.add_argument("--log", default="")
a = ap.parse_args()


def log(msg):
    line = time.strftime("%H:%M:%S ") + msg
    if a.log:
        try:
            with open(a.log, "a", encoding="utf-8") as f:
                f.write(line + "\n")
        except OSError:
            pass
    else:
        print(line)


def session():
    s = socket.create_connection(("127.0.0.1", a.port), timeout=2)
    try:
        s.settimeout(10)
        f = s.makefile("rw", encoding="utf-8", newline="\n")
        if not f.readline():
            raise OSError("no greeting")

        def call(execute, **arguments):
            obj = {"execute": execute}
            if arguments:
                obj["arguments"] = arguments
            f.write(json.dumps(obj) + "\n")
            f.flush()
            while True:
                line = f.readline()
                if not line:
                    raise OSError("QMP connection closed")
                r = json.loads(line)
                if "return" in r or "error" in r:
                    return r

        call("qmp_capabilities")
        try:
            mice = call("human-monitor-command", **{"command-line": "info mice"}).get("return", "")
            ids = re.findall(r"Mouse #(\d+): ([^\r\n]*)", mice)
            # 絶対座標のデバイス (タブレット) を最後に有効化して、それが「現在のマウス」になるようにする
            ids.sort(key=lambda m: "absolute" in m[1])
            for idx, name in ids:
                r = call("human-monitor-command", **{"command-line": "mouse_set " + idx})
                log(f"mouse_set {idx} ({name.strip()}): {r.get('return', r.get('error'))!r}")
            if not ids:
                log("no pointer device found: " + repr(mice))
        finally:
            r = call("cont")          # 何があってもゲストは必ず走らせる
            log("cont: " + json.dumps(r))
    finally:
        s.close()


end = time.time() + a.timeout
err = None
while time.time() < end:
    try:
        session()
        sys.exit(0)
    except (OSError, ValueError) as e:
        err = e
        time.sleep(0.2)
log(f"gave up: {err}")
sys.exit(1)
