#!/usr/bin/env python3
"""Minimal virtual Bluetooth device for netsimd (test / example).

Connects to netsimd's HCI port (H4 over TCP, default 127.0.0.1:6402).  Every
connection is a new virtual controller in the same simulated "air" as the
Clova Desk emulator.  This script makes that controller visible:

  * Classic: discoverable + connectable, with a name and a class of device
  * LE:      connectable advertising with the same name

and then prints every HCI event it receives (connection requests and so on)
until --seconds have passed or Ctrl+C.  It has no host stack: it does not
answer connection requests.  For a real peer use a Bluetooth host stack with
an H4-over-TCP transport (for example Bumble: tcp-client:127.0.0.1:6402).

usage: bt_peer.py [--port 6402] [--name EmuPeer] [--seconds 60]
"""
import argparse
import socket
import struct
import sys
import time


class Hci:
    def __init__(self, host, port):
        self.sock = socket.create_connection((host, port), timeout=5)
        self.buf = b""

    def _read(self, n):
        while len(self.buf) < n:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("netsimd closed the connection")
            self.buf += chunk
        out, self.buf = self.buf[:n], self.buf[n:]
        return out

    def packet(self, timeout):
        """-> (type, bytes) or None on timeout.  type 4 = event, 2 = ACL."""
        self.sock.settimeout(timeout)
        try:
            t = self._read(1)[0]
            self.sock.settimeout(5)
            if t == 4:
                hdr = self._read(2)
                return t, hdr + self._read(hdr[1])
            if t == 2:
                hdr = self._read(4)
                return t, hdr + self._read(struct.unpack_from("<H", hdr, 2)[0])
            raise ConnectionError(f"unexpected H4 type {t}")
        except socket.timeout:
            return None

    def cmd(self, opcode, params=b""):
        self.sock.sendall(bytes([1]) + struct.pack("<HB", opcode, len(params)) + params)
        end = time.time() + 5
        while time.time() < end:
            p = self.packet(1)
            if not p or p[0] != 4:
                continue
            ev = p[1]
            if ev[0] == 0x0E and struct.unpack_from("<H", ev, 3)[0] == opcode:   # Command Complete
                return ev[5], ev[6:]
            if ev[0] == 0x0F and struct.unpack_from("<H", ev, 4)[0] == opcode:   # Command Status
                return ev[2], b""
        raise TimeoutError(f"no answer to command 0x{opcode:04x}")


EVENTS = {0x03: "Connection Complete", 0x04: "Connection Request", 0x05: "Disconnection Complete",
          0x3E: "LE Meta", 0x13: "Number Of Completed Packets", 0x07: "Remote Name Request Complete"}


def main():
    ap = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=6402)
    ap.add_argument("--name", default="EmuPeer")
    ap.add_argument("--seconds", type=float, default=60)
    a = ap.parse_args()

    h = Hci(a.host, a.port)
    name = a.name.encode()[:20]

    def run(what, opcode, params=b""):
        status, ret = h.cmd(opcode, params)
        print(f"{what}: {'ok' if status == 0 else 'status 0x%02x' % status}", flush=True)
        return ret

    run("Reset", 0x0C03)
    addr = run("Read BD_ADDR", 0x1009)
    print("  address " + ":".join(f"{b:02x}" for b in reversed(addr[:6])), flush=True)
    run("Set Event Mask", 0x0C01, bytes.fromhex("ffffffffffffff3f"))
    run("Write Local Name", 0x0C13, name.ljust(248, b"\0"))
    run("Write Class of Device", 0x0C24, bytes.fromhex("040424"))      # audio / wearable headset
    run("Write Scan Enable (inquiry + page scan)", 0x0C1A, b"\x03")
    run("LE Set Event Mask", 0x2001, bytes.fromhex("1f00000000000000"))
    run("LE Set Advertising Parameters", 0x2006,
        struct.pack("<HHBBB6sBB", 0x00A0, 0x00A0, 0, 0, 0, bytes(6), 7, 0))
    adv = b"\x02\x01\x06" + bytes([len(name) + 1, 0x09]) + name
    run("LE Set Advertising Data", 0x2008, bytes([len(adv)]) + adv.ljust(31, b"\0"))
    run("LE Set Advertising Enable", 0x200A, b"\x01")
    print(f"visible as \"{a.name}\" (Classic + LE) for {a.seconds:.0f} s", flush=True)

    end = time.time() + a.seconds
    try:
        while time.time() < end:
            p = h.packet(1)
            if not p:
                continue
            if p[0] == 4:
                ev = p[1]
                print(f"event 0x{ev[0]:02x} {EVENTS.get(ev[0], '')} {ev[2:].hex()}", flush=True)
            else:
                print(f"ACL {p[1].hex()}", flush=True)
    except KeyboardInterrupt:
        pass
    try:
        h.cmd(0x0C03)       # stop advertising / scanning before leaving
    except Exception:
        pass
    return 0


if __name__ == "__main__":
    sys.exit(main())
