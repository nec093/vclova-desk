#!/usr/bin/env python3
"""List TCP connection attempts / resets / DNS questions in work/net.pcap (QEMU filter-dump) after a given time.
usage: pcap_flows.py [HH:MM:SS (pcap clock = host local time - 9 h in this setup)]"""
import struct, sys, datetime
d = open(__import__("os").path.join(__import__("os").path.dirname(__file__), "..", "work", "net.pcap"), "rb").read()
o = 24; pk = []
while o + 16 <= len(d):
    sec, usec, caplen, ln = struct.unpack_from("<IIII", d, o)
    if o + 16 + caplen > len(d): break
    pk.append((sec + usec / 1e6, d[o + 16:o + 16 + caplen])); o += 16 + caplen
tz = datetime.timezone.utc
def ts(t): return datetime.datetime.fromtimestamp(t, tz).strftime("%H:%M:%S.%f")[:-3]
since = sys.argv[1] if len(sys.argv) > 1 else "00:00:00"
def dns_name(p, off):
    labels = []
    while p[off]:
        n = p[off]; labels.append(p[off + 1:off + 1 + n].decode("ascii", "replace")); off += n + 1
    return ".".join(labels)
# the capture clock may be shifted from the host by the time zone: detect by comparing with "now"
print("capture:", ts(pk[0][0]), "->", ts(pk[-1][0]), "(UTC reading of the pcap clock)")
for t, p in pk:
    if ts(t) < since or len(p) < 42 or p[12:14] != b"\x08\x00": continue
    ihl = (p[14] & 15) * 4; proto = p[23]; src = ".".join(map(str, p[26:30])); dst = ".".join(map(str, p[30:34])); l4 = 14 + ihl
    if proto == 17:
        sp, dp = struct.unpack_from(">HH", p, l4)
        if dp == 53:
            try: print(ts(t), "DNS?", dns_name(p, l4 + 8 + 12))
            except Exception: pass
    elif proto == 6:
        sp, dp = struct.unpack_from(">HH", p, l4); fl = p[l4 + 13]
        if fl & 2: print(ts(t), "SYN" if not fl & 16 else "SYN+ACK", f"{src}:{sp} -> {dst}:{dp}")
        elif fl & 4: print(ts(t), "RST", f"{src}:{sp} -> {dst}:{dp}")
