#!/usr/bin/env python3
"""エミュレータの起動完了 (sys.boot_completed=1) を adb 経由で待つ。

usage: wait_boot.py [--serial 127.0.0.1:5555] [--timeout 3600]
終了コード 0: 起動完了 / 1: タイムアウト
"""
import argparse
import subprocess
import sys
import time

ap = argparse.ArgumentParser()
ap.add_argument("--serial", default="127.0.0.1:5555")
ap.add_argument("--timeout", type=int, default=3600)
a = ap.parse_args()


def adb(*args, timeout=20):
    try:
        r = subprocess.run(["adb", *args], capture_output=True, text=True, timeout=timeout)
        return r.stdout.strip()
    except Exception as e:  # noqa: BLE001
        return f"ERR {e}"


t0 = time.time()
last = None
while time.time() - t0 < a.timeout:
    state = adb("-s", a.serial, "get-state")
    if state != "device":
        adb("disconnect", a.serial)
        adb("connect", a.serial)
        state = adb("-s", a.serial, "get-state")
    if state == "device":
        done = adb("-s", a.serial, "shell", "getprop sys.boot_completed")
        anim = adb("-s", a.serial, "shell", "getprop init.svc.bootanim")
        cur = f"adb=device boot_completed={done or '-'} bootanim={anim}"
        if done == "1":
            print(f"[{time.time() - t0:6.0f}s] {cur}")
            sys.exit(0)
    else:
        cur = f"adb={state or 'unreachable'}"
    if cur != last:
        print(f"[{time.time() - t0:6.0f}s] {cur}", flush=True)
        last = cur
    time.sleep(20)
print("timeout")
sys.exit(1)
