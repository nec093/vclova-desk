#!/usr/bin/env python3
"""Clova Desk エミュレータの音声ブリッジ (ホスト側)。

ゲストの仮想サウンドカード emusnd の PCM (S16LE / 48kHz / ステレオ) を、QEMU の
virtio-serial ポート (TCP ソケット) 経由で Windows の既定の再生デバイスに流す。
--mic を付けたときだけ、既定の録音デバイスの音をゲストのマイク入力へ送る。

  python audio_bridge.py [--port 4558] [--mic] [--parent-pid PID]

  --port        再生ストリームの TCP ポート (マイクは port+1)。run.ps1 の -AudioPort と同じ値
  --parent-pid  このプロセスが終了したらブリッジも終了する (run.ps1 が自分の PID を渡す)
  --log         状態を書き出すファイル (run.ps1 は work\\audio_bridge.log を指定する)

標準ライブラリ (ctypes + winmm.dll) だけで動く。
"""
import argparse
import ctypes
import socket
import sys
import threading
import time
from ctypes import wintypes

RATE, CHANNELS, BITS = 48000, 2, 16
FRAME = CHANNELS * BITS // 8
CHUNK = RATE // 100 * FRAME          # 10 ms
OUT_BUFFERS = 32                     # これ以上たまったら (320 ms) 新しいデータを捨てる
OUT_CUSHION = 6                      # 再生開始/アンダーラン後に入れる無音 (60 ms)
IN_BUFFERS = 8

WAVE_MAPPER = 0xFFFFFFFF
WAVE_FORMAT_PCM = 1
WHDR_DONE, WHDR_PREPARED, WHDR_INQUEUE = 1, 2, 16

winmm = ctypes.WinDLL("winmm")
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)


class WAVEFORMATEX(ctypes.Structure):
    _pack_ = 1
    _fields_ = [("wFormatTag", wintypes.WORD), ("nChannels", wintypes.WORD),
                ("nSamplesPerSec", wintypes.DWORD), ("nAvgBytesPerSec", wintypes.DWORD),
                ("nBlockAlign", wintypes.WORD), ("wBitsPerSample", wintypes.WORD),
                ("cbSize", wintypes.WORD)]


class WAVEHDR(ctypes.Structure):
    _fields_ = [("lpData", ctypes.c_void_p), ("dwBufferLength", wintypes.DWORD),
                ("dwBytesRecorded", wintypes.DWORD), ("dwUser", ctypes.c_size_t),
                ("dwFlags", wintypes.DWORD), ("dwLoops", wintypes.DWORD),
                ("lpNext", ctypes.c_void_p), ("reserved", ctypes.c_size_t)]


for _f in ("waveOutOpen", "waveOutPrepareHeader", "waveOutWrite", "waveOutReset", "waveOutClose",
           "waveInOpen", "waveInPrepareHeader", "waveInAddBuffer", "waveInStart", "waveInReset", "waveInClose"):
    getattr(winmm, _f).restype = wintypes.UINT
winmm.waveOutOpen.argtypes = [ctypes.c_void_p, wintypes.UINT, ctypes.c_void_p, ctypes.c_size_t, ctypes.c_size_t, wintypes.DWORD]
winmm.waveInOpen.argtypes = winmm.waveOutOpen.argtypes
for _f in ("waveOutPrepareHeader", "waveOutWrite", "waveInPrepareHeader", "waveInAddBuffer"):
    getattr(winmm, _f).argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.UINT]
for _f in ("waveOutReset", "waveOutClose", "waveInStart", "waveInReset", "waveInClose"):
    getattr(winmm, _f).argtypes = [wintypes.HANDLE]

stop = threading.Event()
log_file = None
stats = {"out_bytes": 0, "out_peak": 0, "out_dropped": 0, "in_bytes": 0}


def log(msg):
    line = time.strftime("%H:%M:%S ") + msg
    if log_file:
        log_file.write(line + "\n")
        log_file.flush()
    else:
        print(line, flush=True)


def peak_of(chunk):
    """16 bit サンプル列のおおよそのピーク (0..32767)。全サンプルは見ず間引く。"""
    m = 0
    for i in range(1, len(chunk), 64):       # 上位バイトだけ見る
        v = chunk[i]
        v = 256 - v if v > 127 else v
        if v > m:
            m = v
    return min(32767, m * 256)


def wave_format():
    return WAVEFORMATEX(WAVE_FORMAT_PCM, CHANNELS, RATE, RATE * FRAME, FRAME, BITS, 0)


class Buffers:
    """WAVEHDR とそのデータ領域の固定プール。"""

    def __init__(self, count):
        self.data = [ctypes.create_string_buffer(CHUNK) for _ in range(count)]
        self.hdr = (WAVEHDR * count)()
        for h, d in zip(self.hdr, self.data):
            h.lpData = ctypes.addressof(d)
            h.dwBufferLength = CHUNK


def connect(port):
    """QEMU 側 (server) へ接続できるまで待つ。"""
    while not stop.is_set():
        try:
            s = socket.create_connection(("127.0.0.1", port), timeout=2)
            s.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
            return s
        except OSError:
            stop.wait(1.0)
    return None


def playback(port):
    silence = b"\0" * CHUNK
    while not stop.is_set():
        sock = connect(port)
        if sock is None:
            return
        hwo = wintypes.HANDLE()
        fmt = wave_format()
        rc = winmm.waveOutOpen(ctypes.byref(hwo), WAVE_MAPPER, ctypes.byref(fmt), 0, 0, 0)
        if rc:
            log(f"playback: waveOutOpen failed ({rc}); no playback device? retry in 5 s")
            sock.close()
            stop.wait(5.0)
            continue
        log(f"playback: connected to 127.0.0.1:{port}")
        bufs = Buffers(OUT_BUFFERS)
        for h in bufs.hdr:
            winmm.waveOutPrepareHeader(hwo, ctypes.byref(h), ctypes.sizeof(WAVEHDR))

        def submit(chunk):
            queued = sum(1 for h in bufs.hdr if h.dwFlags & WHDR_INQUEUE)
            if queued == 0 and chunk is not silence:      # start / underrun: rebuild a little cushion
                for _ in range(OUT_CUSHION):
                    submit(silence)
            for h, d in zip(bufs.hdr, bufs.data):
                if not h.dwFlags & WHDR_INQUEUE:
                    ctypes.memmove(d, chunk, CHUNK)
                    h.dwFlags &= ~WHDR_DONE
                    winmm.waveOutWrite(hwo, ctypes.byref(h), ctypes.sizeof(WAVEHDR))
                    return
            stats["out_dropped"] += 1     # no free buffer: we are 320 ms behind, drop this chunk

        pending = b""
        sock.settimeout(1.0)
        try:
            while not stop.is_set():
                try:
                    data = sock.recv(65536)
                except socket.timeout:
                    continue
                if not data:
                    break
                pending += data
                stats["out_bytes"] += len(data)
                stats["out_peak"] = max(stats["out_peak"], peak_of(data))
                while len(pending) >= CHUNK:
                    submit(pending[:CHUNK])
                    pending = pending[CHUNK:]
        except OSError:
            pass
        log("playback: disconnected")
        winmm.waveOutReset(hwo)
        winmm.waveOutClose(hwo)
        sock.close()
        stop.wait(1.0)


def capture(port):
    while not stop.is_set():
        sock = connect(port)
        if sock is None:
            return
        hwi = wintypes.HANDLE()
        fmt = wave_format()
        rc = winmm.waveInOpen(ctypes.byref(hwi), WAVE_MAPPER, ctypes.byref(fmt), 0, 0, 0)
        if rc:
            log(f"mic: waveInOpen failed ({rc}); no recording device? retry in 5 s")
            sock.close()
            stop.wait(5.0)
            continue
        log(f"mic: connected to 127.0.0.1:{port}")
        bufs = Buffers(IN_BUFFERS)
        for h in bufs.hdr:
            winmm.waveInPrepareHeader(hwi, ctypes.byref(h), ctypes.sizeof(WAVEHDR))
            winmm.waveInAddBuffer(hwi, ctypes.byref(h), ctypes.sizeof(WAVEHDR))
        winmm.waveInStart(hwi)
        nxt = 0
        try:
            while not stop.is_set():
                h = bufs.hdr[nxt]
                if not h.dwFlags & WHDR_DONE:
                    time.sleep(0.003)
                    continue
                sock.sendall(ctypes.string_at(h.lpData, h.dwBytesRecorded))
                stats["in_bytes"] += h.dwBytesRecorded
                h.dwFlags &= ~WHDR_DONE
                winmm.waveInAddBuffer(hwi, ctypes.byref(h), ctypes.sizeof(WAVEHDR))
                nxt = (nxt + 1) % IN_BUFFERS
        except OSError:
            pass
        log("mic: disconnected")
        winmm.waveInReset(hwi)
        winmm.waveInClose(hwi)
        sock.close()
        stop.wait(1.0)


def parent_alive(pid):
    SYNCHRONIZE = 0x00100000
    kernel32.OpenProcess.restype = wintypes.HANDLE
    h = kernel32.OpenProcess(SYNCHRONIZE, False, pid)
    if not h:
        return False
    try:
        return kernel32.WaitForSingleObject(wintypes.HANDLE(h), 0) == 0x102   # WAIT_TIMEOUT = still running
    finally:
        kernel32.CloseHandle(wintypes.HANDLE(h))


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--port", type=int, default=4558)
    ap.add_argument("--mic", action="store_true", help="send the default recording device to the guest microphone")
    ap.add_argument("--parent-pid", type=int, default=0)
    ap.add_argument("--log", help="write status lines to this file (the bridge normally runs without a console)")
    args = ap.parse_args()
    global log_file
    if args.log:
        log_file = open(args.log, "w", encoding="utf-8")

    threads = [threading.Thread(target=playback, args=(args.port,), daemon=True)]
    if args.mic:
        threads.append(threading.Thread(target=capture, args=(args.port + 1,), daemon=True))
    for t in threads:
        t.start()
    try:
        last = dict(stats)
        n = 0
        while not stop.is_set():
            time.sleep(1.0)
            if args.parent_pid and not parent_alive(args.parent_pid):
                break
            n += 1
            if n % 5 == 0:
                d_out = stats["out_bytes"] - last["out_bytes"]
                d_in = stats["in_bytes"] - last["in_bytes"]
                if d_out or d_in or stats["out_dropped"] != last["out_dropped"]:
                    log(f"stats: playback {d_out / 5 / (RATE * FRAME) * 100:.0f}% of realtime, peak {stats['out_peak']}, "
                        f"dropped {stats['out_dropped'] - last['out_dropped']} chunks, mic {d_in / 5 / (RATE * FRAME) * 100:.0f}%")
                last = dict(stats)
                stats["out_peak"] = 0
    except KeyboardInterrupt:
        pass
    stop.set()
    for t in threads:
        t.join(3.0)


if __name__ == "__main__":
    sys.exit(main())
