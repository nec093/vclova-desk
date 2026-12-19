// HTTP/2 for the MITM proxy: frames are relayed unchanged between the Desk and the real server (both sides chose
// "h2" by ALPN, see schannel.cs), and decoded on the way for work\http.log.  Settings, flow control and pings stay
// between the two ends; only HPACK is decoded here, passively, with one decoder per direction.
//
// ui.ps1 / scripts\build.ps1 compile it after core.cs (its using lines, C# 5).  Part of MitmServer (mitm.cs).
namespace ClovaEmu
{
    /// <summary>HPACK (RFC 7541) の復号。記録用で、符号化はしない。</summary>
    class Hpack
    {
        static readonly string[,] Static = {
            { ":authority", "" },
            { ":method", "GET" },
            { ":method", "POST" },
            { ":path", "/" },
            { ":path", "/index.html" },
            { ":scheme", "http" },
            { ":scheme", "https" },
            { ":status", "200" },
            { ":status", "204" },
            { ":status", "206" },
            { ":status", "304" },
            { ":status", "400" },
            { ":status", "404" },
            { ":status", "500" },
            { "accept-charset", "" },
            { "accept-encoding", "gzip, deflate" },
            { "accept-language", "" },
            { "accept-ranges", "" },
            { "accept", "" },
            { "access-control-allow-origin", "" },
            { "age", "" },
            { "allow", "" },
            { "authorization", "" },
            { "cache-control", "" },
            { "content-disposition", "" },
            { "content-encoding", "" },
            { "content-language", "" },
            { "content-length", "" },
            { "content-location", "" },
            { "content-range", "" },
            { "content-type", "" },
            { "cookie", "" },
            { "date", "" },
            { "etag", "" },
            { "expect", "" },
            { "expires", "" },
            { "from", "" },
            { "host", "" },
            { "if-match", "" },
            { "if-modified-since", "" },
            { "if-none-match", "" },
            { "if-range", "" },
            { "if-unmodified-since", "" },
            { "last-modified", "" },
            { "link", "" },
            { "location", "" },
            { "max-forwards", "" },
            { "proxy-authenticate", "" },
            { "proxy-authorization", "" },
            { "range", "" },
            { "referer", "" },
            { "refresh", "" },
            { "retry-after", "" },
            { "server", "" },
            { "set-cookie", "" },
            { "strict-transport-security", "" },
            { "transfer-encoding", "" },
            { "user-agent", "" },
            { "vary", "" },
            { "via", "" },
            { "www-authenticate", "" },
        };
        // RFC 7541 Appendix B: code, bit length (index = symbol, 256 = EOS)
        static readonly uint[] HuffCode = { 0x1ff8, 0x7fffd8, 0xfffffe2, 0xfffffe3, 0xfffffe4, 0xfffffe5, 0xfffffe6, 0xfffffe7, 0xfffffe8, 0xffffea, 0x3ffffffc, 0xfffffe9, 0xfffffea, 0x3ffffffd, 0xfffffeb, 0xfffffec, 0xfffffed, 0xfffffee, 0xfffffef, 0xffffff0, 0xffffff1, 0xffffff2, 0x3ffffffe, 0xffffff3, 0xffffff4, 0xffffff5, 0xffffff6, 0xffffff7, 0xffffff8, 0xffffff9, 0xffffffa, 0xffffffb, 0x14, 0x3f8, 0x3f9, 0xffa, 0x1ff9, 0x15, 0xf8, 0x7fa, 0x3fa, 0x3fb, 0xf9, 0x7fb, 0xfa, 0x16, 0x17, 0x18, 0x0, 0x1, 0x2, 0x19, 0x1a, 0x1b, 0x1c, 0x1d, 0x1e, 0x1f, 0x5c, 0xfb, 0x7ffc, 0x20, 0xffb, 0x3fc, 0x1ffa, 0x21, 0x5d, 0x5e, 0x5f, 0x60, 0x61, 0x62, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6a, 0x6b, 0x6c, 0x6d, 0x6e, 0x6f, 0x70, 0x71, 0x72, 0xfc, 0x73, 0xfd, 0x1ffb, 0x7fff0, 0x1ffc, 0x3ffc, 0x22, 0x7ffd, 0x3, 0x23, 0x4, 0x24, 0x5, 0x25, 0x26, 0x27, 0x6, 0x74, 0x75, 0x28, 0x29, 0x2a, 0x7, 0x2b, 0x76, 0x2c, 0x8, 0x9, 0x2d, 0x77, 0x78, 0x79, 0x7a, 0x7b, 0x7ffe, 0x7fc, 0x3ffd, 0x1ffd, 0xffffffc, 0xfffe6, 0x3fffd2, 0xfffe7, 0xfffe8, 0x3fffd3, 0x3fffd4, 0x3fffd5, 0x7fffd9, 0x3fffd6, 0x7fffda, 0x7fffdb, 0x7fffdc, 0x7fffdd, 0x7fffde, 0xffffeb, 0x7fffdf, 0xffffec, 0xffffed, 0x3fffd7, 0x7fffe0, 0xffffee, 0x7fffe1, 0x7fffe2, 0x7fffe3, 0x7fffe4, 0x1fffdc, 0x3fffd8, 0x7fffe5, 0x3fffd9, 0x7fffe6, 0x7fffe7, 0xffffef, 0x3fffda, 0x1fffdd, 0xfffe9, 0x3fffdb, 0x3fffdc, 0x7fffe8, 0x7fffe9, 0x1fffde, 0x7fffea, 0x3fffdd, 0x3fffde, 0xfffff0, 0x1fffdf, 0x3fffdf, 0x7fffeb, 0x7fffec, 0x1fffe0, 0x1fffe1, 0x3fffe0, 0x1fffe2, 0x7fffed, 0x3fffe1, 0x7fffee, 0x7fffef, 0xfffea, 0x3fffe2, 0x3fffe3, 0x3fffe4, 0x7ffff0, 0x3fffe5, 0x3fffe6, 0x7ffff1, 0x3ffffe0, 0x3ffffe1, 0xfffeb, 0x7fff1, 0x3fffe7, 0x7ffff2, 0x3fffe8, 0x1ffffec, 0x3ffffe2, 0x3ffffe3, 0x3ffffe4, 0x7ffffde, 0x7ffffdf, 0x3ffffe5, 0xfffff1, 0x1ffffed, 0x7fff2, 0x1fffe3, 0x3ffffe6, 0x7ffffe0, 0x7ffffe1, 0x3ffffe7, 0x7ffffe2, 0xfffff2, 0x1fffe4, 0x1fffe5, 0x3ffffe8, 0x3ffffe9, 0xffffffd, 0x7ffffe3, 0x7ffffe4, 0x7ffffe5, 0xfffec, 0xfffff3, 0xfffed, 0x1fffe6, 0x3fffe9, 0x1fffe7, 0x1fffe8, 0x7ffff3, 0x3fffea, 0x3fffeb, 0x1ffffee, 0x1ffffef, 0xfffff4, 0xfffff5, 0x3ffffea, 0x7ffff4, 0x3ffffeb, 0x7ffffe6, 0x3ffffec, 0x3ffffed, 0x7ffffe7, 0x7ffffe8, 0x7ffffe9, 0x7ffffea, 0x7ffffeb, 0xffffffe, 0x7ffffec, 0x7ffffed, 0x7ffffee, 0x7ffffef, 0x7fffff0, 0x3ffffee, 0x3fffffff };
        static readonly byte[] HuffLen = { 13, 23, 28, 28, 28, 28, 28, 28, 28, 24, 30, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 28, 6, 10, 10, 12, 13, 6, 8, 11, 10, 10, 8, 11, 8, 6, 6, 6, 5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 7, 8, 15, 6, 12, 10, 13, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 8, 7, 8, 13, 19, 13, 14, 6, 15, 5, 6, 5, 6, 5, 6, 6, 6, 5, 7, 7, 6, 6, 6, 5, 6, 7, 6, 5, 5, 6, 7, 7, 7, 7, 7, 15, 11, 14, 13, 28, 20, 22, 20, 20, 22, 22, 22, 23, 22, 23, 23, 23, 23, 23, 24, 23, 24, 24, 22, 23, 24, 23, 23, 23, 23, 21, 22, 23, 22, 23, 23, 24, 22, 21, 20, 22, 22, 23, 23, 21, 23, 22, 22, 24, 21, 22, 23, 23, 21, 21, 22, 21, 23, 22, 23, 23, 20, 22, 22, 22, 23, 22, 22, 23, 26, 26, 20, 19, 22, 23, 22, 25, 26, 26, 26, 27, 27, 26, 24, 25, 19, 21, 26, 27, 27, 26, 27, 24, 21, 21, 26, 26, 28, 27, 27, 27, 20, 24, 20, 21, 22, 21, 21, 23, 22, 22, 25, 25, 24, 24, 26, 23, 26, 27, 26, 26, 27, 27, 27, 27, 27, 28, 27, 27, 27, 27, 27, 26, 30 };
        static readonly Dictionary<long, int> HuffLookup = BuildLookup();
        static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
        readonly List<KeyValuePair<string, string>> dyn = new List<KeyValuePair<string, string>>();   // 新しいものが先頭
        int dynSize, maxSize = 4096;

        static Dictionary<long, int> BuildLookup()
        {
            Dictionary<long, int> d = new Dictionary<long, int>();
            for (int i = 0; i < 257; i++) d[((long)HuffLen[i] << 32) | HuffCode[i]] = i;
            return d;
        }

        public List<KeyValuePair<string, string>> Decode(byte[] b, int off, int len)
        {
            List<KeyValuePair<string, string>> r = new List<KeyValuePair<string, string>>();
            int p = off, end = off + len;
            while (p < end)
            {
                byte c = b[p];
                if ((c & 0x80) != 0) r.Add(Get(Int(b, ref p, 7)));                       // indexed
                else if ((c & 0x40) != 0)                                                   // literal, incremental indexing
                {
                    int idx = Int(b, ref p, 6);
                    string n = idx == 0 ? Str(b, ref p) : Get(idx).Key;
                    KeyValuePair<string, string> kv = new KeyValuePair<string, string>(n, Str(b, ref p));
                    r.Add(kv);
                    dyn.Insert(0, kv);
                    dynSize += 32 + kv.Key.Length + kv.Value.Length;
                    Evict();
                }
                else if ((c & 0x20) != 0) { maxSize = Int(b, ref p, 5); Evict(); }          // table size update
                else                                                                        // literal, not indexed / never indexed
                {
                    int idx = Int(b, ref p, 4);
                    string n = idx == 0 ? Str(b, ref p) : Get(idx).Key;
                    r.Add(new KeyValuePair<string, string>(n, Str(b, ref p)));
                }
            }
            return r;
        }

        void Evict()
        {
            while (dynSize > maxSize && dyn.Count > 0)
            {
                KeyValuePair<string, string> last = dyn[dyn.Count - 1];
                dyn.RemoveAt(dyn.Count - 1);
                dynSize -= 32 + last.Key.Length + last.Value.Length;
            }
        }

        KeyValuePair<string, string> Get(int idx)
        {
            if (idx >= 1 && idx <= 61) return new KeyValuePair<string, string>(Static[idx - 1, 0], Static[idx - 1, 1]);
            if (idx - 62 >= 0 && idx - 62 < dyn.Count) return dyn[idx - 62];
            throw new InvalidDataException("HPACK index " + idx);
        }

        static int Int(byte[] b, ref int p, int prefix)
        {
            int mask = (1 << prefix) - 1, v = b[p++] & mask;
            if (v < mask) return v;
            int m = 0, c;
            do { c = b[p++]; v += (c & 127) << m; m += 7; } while ((c & 128) != 0);
            return v;
        }

        static string Str(byte[] b, ref int p)
        {
            bool huff = (b[p] & 0x80) != 0;
            int n = Int(b, ref p, 7);
            string s = huff ? Huff(b, p, n) : Latin1.GetString(b, p, n);
            p += n;
            return s;
        }

        static string Huff(byte[] b, int off, int len)
        {
            StringBuilder sb = new StringBuilder();
            uint code = 0;
            int bits = 0;
            for (int i = off; i < off + len; i++)
            {
                for (int k = 7; k >= 0; k--)
                {
                    code = (code << 1) | (uint)((b[i] >> k) & 1);
                    bits++;
                    int sym;
                    if (bits >= 5 && HuffLookup.TryGetValue(((long)bits << 32) | code, out sym))
                    {
                        if (sym == 256) return sb.ToString();
                        sb.Append((char)sym);
                        code = 0;
                        bits = 0;
                    }
                    else if (bits > 30) throw new InvalidDataException("HPACK Huffman");
                }
            }
            return sb.ToString();       // 残りは EOS の上位ビットによる詰め物
        }
    }

    public partial class MitmServer
    {
        /// <summary>HTTP/2 のストリーム 1 本分の記録。</summary>
        class H2Stream
        {
            public string Method = "", Path = "", Authority = "", Status = "", ReqType, RespType, ReqEnc, RespEnc;
            public List<KeyValuePair<string, string>> ReqHeaders, RespHeaders;
            public MemoryStream ReqBody = new MemoryStream(), RespBody = new MemoryStream();
            public bool Live;           // 応答を受け取るたびに記録する (開いたままの流れ、multipart)
            public int Parts;
        }

        /// <summary>
        /// 両側とも h2 に決まった接続: フレームをそのまま双方向に中継し、要求 / 応答を記録する。
        /// どちらかが閉じたら両方を閉じる。
        /// </summary>
        void RelayH2(Stream client, Stream server, string host)
        {
            Hpack[] dec = { new Hpack(), new Hpack() };                     // [0] Desk → サーバ, [1] サーバ → Desk
            Dictionary<int, H2Stream> streams = new Dictionary<int, H2Stream>();
            object state = new object();
            byte[] preface = ReadN(client, 24);
            if (preface == null || Encoding.ASCII.GetString(preface) != "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n") return;
            server.Write(preface, 0, preface.Length);
            Say("MITM: " + host + " HTTP/2");
            Thread back = new Thread(delegate()
            {
                try { Pump(server, client, true, host, dec[1], streams, state); }
                catch (Exception) { }
                try { client.Dispose(); } catch (Exception) { }
                try { server.Dispose(); } catch (Exception) { }
            });
            back.IsBackground = true;
            back.Start();
            try { Pump(client, server, false, host, dec[0], streams, state); }
            catch (Exception) { }
            try { client.Dispose(); } catch (Exception) { }
            try { server.Dispose(); } catch (Exception) { }
            back.Join(5000);
            // 応答を待っていたストリームも、要求を失わないよう記録する
            lock (state)
            {
                foreach (KeyValuePair<int, H2Stream> kv in streams)
                    if (!kv.Value.Live) FlushStream(host, kv.Key, kv.Value, "(接続が閉じました)");
                streams.Clear();
            }
        }

        void Pump(Stream src, Stream dst, bool fromServer, string host, Hpack dec, Dictionary<int, H2Stream> streams, object state)
        {
            MemoryStream headerBlock = null;
            int headerSid = 0, headerFlags = 0;
            while (true)
            {
                byte[] h = ReadN(src, 9);
                if (h == null) return;
                int len = (h[0] << 16) | (h[1] << 8) | h[2], type = h[3], flags = h[4];
                int sid = ((h[5] & 0x7f) << 24) | (h[6] << 16) | (h[7] << 8) | h[8];
                byte[] p = len > 0 ? ReadN(src, len) : new byte[0];
                if (p == null) return;
                byte[] frame = Concat(h, p);
                dst.Write(frame, 0, frame.Length);
                dst.Flush();
                try
                {
                    lock (state)
                    {
                        if (type == 1 || type == 9)                                  // HEADERS / CONTINUATION
                        {
                            int off = 0, end = len;
                            if (type == 1)
                            {
                                if ((flags & 0x8) != 0) { end -= p[0]; off = 1; }   // PADDED
                                if ((flags & 0x20) != 0) off += 5;                   // PRIORITY
                                headerBlock = new MemoryStream();
                                headerSid = sid;
                                headerFlags = flags;
                            }
                            if (headerBlock != null) headerBlock.Write(p, off, Math.Max(0, end - off));
                            if ((flags & 0x4) != 0 && headerBlock != null)          // END_HEADERS
                            {
                                byte[] blk = headerBlock.ToArray();
                                headerBlock = null;
                                OnHeaders(host, headerSid, fromServer, dec.Decode(blk, 0, blk.Length), (headerFlags & 0x1) != 0, streams);
                            }
                        }
                        else if (type == 0)                                          // DATA
                        {
                            int off = 0, end = len;
                            if ((flags & 0x8) != 0 && len > 0) { end -= p[0]; off = 1; }
                            OnData(host, sid, fromServer, p, off, Math.Max(0, end - off), (flags & 0x1) != 0, streams);
                        }
                        else if (type == 3 && len >= 4)                                // RST_STREAM
                        {
                            H2Stream s;
                            if (streams.TryGetValue(sid, out s)) { FlushStream(host, sid, s, "(stream reset, code " + Bin.U32BE(p, 0) + ")"); streams.Remove(sid); }
                        }
                        else if (type == 7 && len >= 8)                                // GOAWAY (往復ではないので http.log には書かない)
                            Say("MITM(h2 " + host + "): " + (fromServer ? "server" : "Desk") + " GOAWAY, last stream " + (Bin.U32BE(p, 0) & 0x7fffffff) + ", code " + Bin.U32BE(p, 4));
                    }
                }
                catch (Exception e) { Say("MITM(h2 " + host + "): " + e.Message); }
            }
        }

        static string Pseudo(List<KeyValuePair<string, string>> hs, string name)
        {
            foreach (KeyValuePair<string, string> kv in hs) if (kv.Key == name) return kv.Value;
            return null;
        }

        // 管理画面のログ表示 (ui_log.cs の HttpItem) は http.log の 1 かたまりを 1 往復として読む:
        // 要求行 "> METHOD path HTTP/2" と応答行 "< HTTP/2 status" を必ず同じかたまりに書く。

        void OnHeaders(string host, int sid, bool fromServer, List<KeyValuePair<string, string>> hs, bool endStream, Dictionary<int, H2Stream> streams)
        {
            H2Stream s;
            if (!streams.TryGetValue(sid, out s)) { s = new H2Stream(); streams[sid] = s; }
            if (!fromServer)
            {
                s.ReqHeaders = hs;
                s.Method = Pseudo(hs, ":method") ?? "";
                s.Path = Pseudo(hs, ":path") ?? "";
                s.Authority = Pseudo(hs, ":authority") ?? host;
                s.ReqType = Pseudo(hs, "content-type");
                s.ReqEnc = Pseudo(hs, "content-encoding");
                s.Live = s.Path.StartsWith("/v1/directives");
            }
            else if (s.RespHeaders == null)
            {
                s.RespHeaders = hs;
                s.Status = Pseudo(hs, ":status") ?? "";
                s.RespType = Pseudo(hs, "content-type");
                s.RespEnc = Pseudo(hs, "content-encoding");
                if ((s.RespType ?? "").Contains("multipart")) s.Live = true;
                if (s.Live) Entry(host, sid, RequestText(s, true) + ResponseHead(s, null));
                if (endStream) Done(host, sid, s, streams);
            }
            else if (endStream)                                                     // trailers
            {
                s.RespHeaders.AddRange(hs);
                Done(host, sid, s, streams);
            }
        }

        void OnData(string host, int sid, bool fromServer, byte[] p, int off, int n, bool endStream, Dictionary<int, H2Stream> streams)
        {
            H2Stream s;
            if (!streams.TryGetValue(sid, out s)) return;
            if (!fromServer) { s.ReqBody.Write(p, off, n); return; }
            if (s.Live)
            {
                // 開いたままの流れ: 届いた部分 (CIC の指示 1 件など) をそれぞれ 1 往復として書く
                if (n > 0)
                {
                    byte[] chunk = new byte[n];
                    Buffer.BlockCopy(p, off, chunk, 0, n);
                    StringBuilder sb = new StringBuilder();
                    sb.Append("> ").Append(s.Method).Append(' ').Append(s.Path).Append(" HTTP/2\r\n");
                    sb.Append("< HTTP/2 ").Append(s.Status).Append("  (part ").Append(++s.Parts).Append(")\r\n");
                    if (s.RespType != null) sb.Append("< Content-Type: ").Append(s.RespType).Append("\r\n");
                    AppendBody(sb, chunk, s.RespType, s.Path, "<");
                    Entry(host, sid, sb.ToString());
                }
                if (endStream) streams.Remove(sid);
                return;
            }
            s.RespBody.Write(p, off, n);
            if (endStream) Done(host, sid, s, streams);
        }

        void Done(string host, int sid, H2Stream s, Dictionary<int, H2Stream> streams)
        {
            if (!s.Live) FlushStream(host, sid, s, null);
            streams.Remove(sid);
        }

        static byte[] Unzip(byte[] data, string enc)
        {
            if (data.Length == 0 || enc == null || !enc.ToLowerInvariant().Contains("gzip")) return data;
            try
            {
                using (GZipStream gz = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
                using (MemoryStream o = new MemoryStream()) { gz.CopyTo(o); return o.ToArray(); }
            }
            catch (Exception) { return data; }
        }

        /// <summary>要求行とヘッダ。withBody なら本文も。</summary>
        string RequestText(H2Stream s, bool withBody)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("> ").Append(s.Method).Append(' ').Append(s.Path).Append(" HTTP/2\r\n");
            if (s.ReqHeaders != null)
                foreach (KeyValuePair<string, string> kv in s.ReqHeaders)
                    if (!kv.Key.StartsWith(":")) sb.Append("> ").Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            if (withBody) AppendBody(sb, Unzip(s.ReqBody.ToArray(), s.ReqEnc), s.ReqType, s.Path, ">");
            return sb.ToString();
        }

        static string ResponseHead(H2Stream s, string note)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("< HTTP/2 ").Append(s.Status).Append("\r\n");
            foreach (KeyValuePair<string, string> kv in s.RespHeaders)
                if (!kv.Key.StartsWith(":")) sb.Append("< ").Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            if (note != null) sb.Append("< ").Append(note).Append("\r\n");
            return sb.ToString();
        }

        /// <summary>終わったストリームを 1 往復として書く。応答が無いまま終わったときは note に理由。</summary>
        void FlushStream(string host, int sid, H2Stream s, string note)
        {
            if (s.Live) return;
            StringBuilder sb = new StringBuilder(RequestText(s, true));
            if (s.RespHeaders != null)
            {
                sb.Append(ResponseHead(s, null));
                AppendBody(sb, Unzip(s.RespBody.ToArray(), s.RespEnc), s.RespType, s.Path, "<");
            }
            if (note != null) sb.Append("< ").Append(note).Append("\r\n");
            Entry(host, sid, sb.ToString());
        }

        /// <summary>http.log に 1 件書く (見出し: 時刻、ホスト、ストリーム番号)。</summary>
        void Entry(string host, int sid, string body)
        {
            if (httpLog == null) return;
            try
            {
                string text = "\r\n" + DateTime.Now.ToString("HH:mm:ss.fff") + "  MITM  " + host + "  [TLS] h2 #" + sid + "\r\n" + body;
                lock (capLock) File.AppendAllText(httpLog, text, new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
