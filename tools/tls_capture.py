#!/usr/bin/env python3
"""Clova Desk エミュレータの TLS 平文キャプチャ(ホスト側の収集サーバ)。

ゲストの各 Clova アプリに frida-gadget が読み込んだ /emu/frida_tls.js が、暗号化前後の平文を
TCP でここ(127.0.0.1:9000)へ送ってくる。受け取った平文を HTTP として組み立て、リクエスト行・
全ヘッダ・ボディ・レスポンスを work/http.log に書き出す。TLS1.2 のセッション鍵は work/sslkeys.log
(SSLKEYLOGFILE 形式)に書き、work/net.pcap を Wireshark で復号できるようにする。

ゲスト側は frida-gadget(アプリ起動時に読み込む方式)なので、frida-server のような注入(ptrace)を
使わず、エミュレーション上でもタイムアウトしない。カーネルや system イメージは触らない。

対象アプリの有効化はゲストの root シェルで:  sh /emu/frida_ctl.sh on <パッケージ名>
  (例: ai.clova.cdk.service, ai.clova.display.app, android.process.media など)

usage: tls_capture.py [--port 9000] [--out work/http.log] [--keylog work/sslkeys.log]
"""
import argparse
import datetime
import os
import socket
import struct
import sys
import threading

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)


def ts():
    return datetime.datetime.now().strftime("%H:%M:%S.%f")[:-3]


def tls_name(ver):
    return {0x0300: "SSLv3", 0x0301: "TLS1.0", 0x0302: "TLS1.1", 0x0303: "TLS1.2", 0x0304: "TLS1.3"}.get(ver, "TLS?")


def printable(data):
    try:
        s = data.decode("utf-8")
        if sum(1 for c in s if ord(c) < 9 or (13 < ord(c) < 32)) == 0:
            return s
    except UnicodeDecodeError:
        pass
    out = []
    for i in range(0, len(data), 16):
        chunk = data[i:i + 16]
        hexs = " ".join("%02x" % b for b in chunk)
        asc = "".join(chr(b) if 32 <= b < 127 else "." for b in chunk)
        out.append("    %-48s %s" % (hexs, asc))
    return "(binary %d bytes)\n" % len(data) + "\n".join(out)


class HttpSide:
    """片方向(リクエスト列 or レスポンス列)の HTTP/1.x ストリームを順に切り出す。"""

    def __init__(self, is_request):
        self.is_request = is_request
        self.buf = b""

    def feed(self, data):
        self.buf += data
        out = []
        while True:
            msg = self._one()
            if msg is None:
                break
            out.append(msg)
        return out

    def _one(self):
        sep = self.buf.find(b"\r\n\r\n")
        if sep < 0:
            if self.is_request and self.buf.startswith(b"PRI * HTTP/2.0"):
                d = self.buf
                self.buf = b""
                return ("h2", d)
            return None
        head = self.buf[:sep].decode("latin-1")
        lines = head.split("\r\n")
        first = lines[0]
        if self.is_request:
            if " HTTP/1." not in first:
                d = self.buf
                self.buf = b""
                return ("raw", d)
        elif not first.startswith("HTTP/1."):
            d = self.buf
            self.buf = b""
            return ("raw", d)
        headers = {}
        for ln in lines[1:]:
            if ":" in ln:
                k, v = ln.split(":", 1)
                headers[k.strip().lower()] = v.strip()
        body_start = sep + 4
        te = headers.get("transfer-encoding", "").lower()
        if "chunked" in te:
            body, consumed = self._chunked(self.buf[body_start:])
            if body is None:
                return None
            total = body_start + consumed
        elif "content-length" in headers:
            try:
                clen = int(headers["content-length"])
            except ValueError:
                clen = 0
            if len(self.buf) < body_start + clen:
                return None
            body = self.buf[body_start:body_start + clen]
            total = body_start + clen
        else:
            if not self.is_request and first[9:12] not in ("204", "304") and not first.startswith("HTTP/1.1 1"):
                body = self.buf[body_start:]
                total = len(self.buf)
            else:
                body = b""
                total = body_start
        self.buf = self.buf[total:]
        return ("http", first, lines[1:], body)

    @staticmethod
    def _chunked(data):
        body = b""
        i = 0
        while True:
            nl = data.find(b"\r\n", i)
            if nl < 0:
                return None, 0
            try:
                size = int(data[i:nl].split(b";")[0], 16)
            except ValueError:
                return None, 0
            if size == 0:
                end = data.find(b"\r\n", nl + 2)
                return body, (end + 2 if end >= 0 else nl + 2)
            if len(data) < nl + 2 + size + 2:
                return None, 0
            body += data[nl + 2:nl + 2 + size]
            i = nl + 2 + size + 2


class Conn:
    def __init__(self):
        self.peer = None
        self.ver = 0
        self.req = HttpSide(True)
        self.resp = HttpSide(False)


class Writer:
    def __init__(self, out_path, keylog_path):
        self.out = open(out_path, "a", encoding="utf-8", buffering=1)
        self.keylog = open(keylog_path, "a", encoding="utf-8", buffering=1) if keylog_path else None
        self.lock = threading.Lock()
        with self.lock:
            self.out.write("\n==== %s 収集サーバ開始 ====\n" % ts())

    def key(self, line):
        if self.keylog:
            with self.lock:
                self.keylog.write(line + "\n")

    def transaction(self, app, conn, direction, msg):
        with self.lock:
            kind = msg[0]
            arrow = ">" if direction == 0 else "<"
            if kind == "http":
                first, headers, body = msg[1], msg[2], msg[3]
                self.out.write("\n%s  %s  %s  [%s]\n" % (ts(), app, conn.peer or "?", tls_name(conn.ver)))
                self.out.write("%s %s\n" % (arrow, first))
                for h in headers:
                    self.out.write("%s %s\n" % (arrow, h))
                if body:
                    self.out.write("%s\n%s\n" % (arrow, printable(body)))
            elif kind == "h2":
                self.out.write("\n%s  %s  %s  HTTP/2 (平文)。gRPC の可能性。生データ %d バイト\n"
                               % (ts(), app, conn.peer or "?", len(msg[1])))
                self.out.write(printable(msg[1][:512]) + "\n")
            elif kind == "raw":
                self.out.write("\n%s  %s  %s  %s 非HTTP %d バイト\n"
                               % (ts(), app, conn.peer or "?", arrow, len(msg[1])))
                self.out.write(printable(msg[1][:512]) + "\n")


def recv_exact(sock, n):
    data = b""
    while len(data) < n:
        chunk = sock.recv(n - len(data))
        if not chunk:
            return None
        data += chunk
    return data


def handle(sock, addr, writer):
    app = "app"
    conns = {}
    try:
        while True:
            hdr = recv_exact(sock, 4)
            if not hdr:
                break
            total = struct.unpack(">I", hdr)[0]
            if total < 1 or total > 8 * 1024 * 1024:
                break
            body = recv_exact(sock, total)
            if body is None:
                break
            typ = body[0]
            payload = body[1:]
            if typ == 0:            # hello: アプリ名
                app = payload.decode("utf-8", "replace") or "app"
                print("[+] 接続: %s" % app)
            elif typ == 2:          # log
                print("[%s] %s" % (app, payload.decode("utf-8", "replace")))
            elif typ == 3:          # key
                writer.key(payload.decode("utf-8", "replace"))
            elif typ == 1:          # data
                direction = payload[0]
                mlen = struct.unpack(">H", payload[1:3])[0]
                meta = payload[3:3 + mlen].decode("utf-8", "replace")
                raw = payload[3 + mlen:]
                import json
                m = json.loads(meta)
                cid = m.get("id")
                c = conns.get(cid)
                if c is None:
                    c = Conn()
                    conns[cid] = c
                if m.get("peer"):
                    c.peer = m["peer"]
                if m.get("ver"):
                    c.ver = m["ver"]
                side = c.req if direction == 0 else c.resp
                for msg in side.feed(raw):
                    writer.transaction(app, c, direction, msg)
    except (ConnectionError, OSError):
        pass
    finally:
        sock.close()
        print("[-] 切断: %s" % app)


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--port", type=int, default=9000)
    ap.add_argument("--bind", default="127.0.0.1")
    ap.add_argument("--out", default=os.path.join(ROOT, "work", "http.log"))
    ap.add_argument("--keylog", default=os.path.join(ROOT, "work", "sslkeys.log"))
    a = ap.parse_args()

    os.makedirs(os.path.join(ROOT, "work"), exist_ok=True)
    writer = Writer(a.out, a.keylog)
    srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
    srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    srv.bind((a.bind, a.port))
    srv.listen(16)
    print("TLS 収集サーバ待受 %s:%d  出力: %s" % (a.bind, a.port, a.out))
    print("ゲストで対象アプリを有効化: sh /emu/frida_ctl.sh on <パッケージ名>")
    try:
        while True:
            sock, addr = srv.accept()
            threading.Thread(target=handle, args=(sock, addr, writer), daemon=True).start()
    except KeyboardInterrupt:
        print("\n終了します")
    finally:
        srv.close()


if __name__ == "__main__":
    main()
