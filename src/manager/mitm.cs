// Clova Desk エミュレータ マネージャ: 端末全体の透過型 MITM プロキシ
//
// ゲストの iptables が 10.0.3.2 以外あての 443/80 をここ (PC の 9443/9080) へ転送する。
// このプロキシは TLS の SNI (または HTTP の Host) で本来の宛先を知り、信頼済み CA
// (work\certs\ca.pfx) でそのホスト用のサーバ証明書をその場で作って TLS を終端し、平文の
// 要求/応答を work\http.log と work\captures\ に記録してから、本物のサーバへ中継する。
// TLS は Schannel を直接使う (schannel.cs): 本物のサーバと先につなぎ、Desk が申し出たプロトコル (ALPN) のうち
// サーバが選んだものに Desk 側も合わせる。h2 に決まれば HTTP/2 のフレームをそのまま中継する (h2.cs)。
// Clova クラウド (ダミーサーバ、8443) はこのプロキシを通さないので従来どおり。
//
// ui.ps1 / manager.ps1 が他の .cs と一緒にコンパイルする。using は core.cs のもの (C# 5)。
namespace ClovaEmu
{
    /// <summary>先頭に読み込み済みのバイト列 (ClientHello) を返してから、内側のストリームに委譲する。</summary>
    class PrefixStream : Stream
    {
        readonly byte[] prefix;
        readonly Stream inner;
        int pos;

        public PrefixStream(byte[] prefix, Stream inner) { this.prefix = prefix; this.inner = inner; }

        public override bool CanRead { get { return true; } }
        public override bool CanWrite { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override long Length { get { throw new NotSupportedException(); } }
        public override long Position { get { throw new NotSupportedException(); } set { throw new NotSupportedException(); } }
        public override void Flush() { inner.Flush(); }
        public override long Seek(long o, SeekOrigin r) { throw new NotSupportedException(); }
        public override void SetLength(long v) { throw new NotSupportedException(); }
        public override void Write(byte[] b, int off, int count) { inner.Write(b, off, count); }

        public override int Read(byte[] b, int off, int count)
        {
            if (pos < prefix.Length)
            {
                int n = Math.Min(count, prefix.Length - pos);
                Buffer.BlockCopy(prefix, pos, b, off, n);
                pos += n;
                return n;
            }
            return inner.Read(b, off, count);
        }
    }

    public partial class MitmServer : IDisposable
    {
        public event Action<string> Log;
        public const int DefaultTlsPort = 9443, DefaultHttpPort = 9080;

        readonly X509Certificate2 ca;
        readonly RSA leafKey;
        readonly Dictionary<string, X509Certificate2> certCache = new Dictionary<string, X509Certificate2>(StringComparer.OrdinalIgnoreCase);
        readonly object cacheLock = new object();
        readonly int tlsPort, httpPort;
        readonly string httpLog;
        string capturesDir;
        static readonly object capLock = new object();
        static int capSeq;
        TcpListener tlsListener, httpListener;
        volatile bool stopping;

        public MitmServer(string caPfxPath, string password, int tlsPort, int httpPort, string workDir)
        {
            ca = new X509Certificate2(caPfxPath, password, X509KeyStorageFlags.Exportable);
            leafKey = RSA.Create(2048);
            this.tlsPort = tlsPort;
            this.httpPort = httpPort;
            httpLog = workDir != null ? Path.Combine(workDir, "http.log") : null;
        }

        public bool Running { get { return tlsListener != null && !stopping; } }

        void Say(string m)
        {
            Action<string> h = Log;
            if (h != null) h(m);
        }

        public void Start()
        {
            if (tlsListener != null) return;
            stopping = false;
            tlsListener = new TcpListener(IPAddress.Loopback, tlsPort);
            httpListener = new TcpListener(IPAddress.Loopback, httpPort);
            tlsListener.Start();
            httpListener.Start();
            Accept(tlsListener, true);
            Accept(httpListener, false);
            Say("MITM プロキシを開始しました: TLS 10.0.3.2:" + tlsPort + " / HTTP 10.0.3.2:" + httpPort);
        }

        public void Stop()
        {
            stopping = true;
            TcpListener a = tlsListener, b = httpListener;
            tlsListener = httpListener = null;
            try { if (a != null) a.Stop(); } catch (SocketException) { }
            try { if (b != null) b.Stop(); } catch (SocketException) { }
            Say("MITM プロキシを停止しました");
        }

        public void Dispose() { Stop(); }

        void Accept(TcpListener listener, bool tls)
        {
            Thread t = new Thread(delegate()
            {
                while (!stopping)
                {
                    TcpClient c;
                    try { c = listener.AcceptTcpClient(); }
                    catch (SocketException) { break; }
                    catch (InvalidOperationException) { break; }
                    TcpClient cc = c;
                    Thread w = new Thread(delegate() { if (tls) ServeTls(cc); else ServeHttp(cc); });
                    w.IsBackground = true;
                    w.Start();
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        // ---- ホスト別のサーバ証明書 (CA 署名、キャッシュ) ----
        X509Certificate2 CertFor(string host)
        {
            lock (cacheLock)
            {
                X509Certificate2 c;
                if (certCache.TryGetValue(host, out c)) return c;
                CertificateRequest req = new CertificateRequest("CN=" + host, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
                san.AddDnsName(host);
                req.CertificateExtensions.Add(san.Build());
                req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
                byte[] serial = new byte[9];
                new Random(host.GetHashCode() ^ Environment.TickCount).NextBytes(serial);
                serial[0] &= 0x7f;
                X509Certificate2 pub = req.Create(ca, new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero),
                    new DateTimeOffset(2038, 1, 1, 0, 0, 0, TimeSpan.Zero), serial);
                X509Certificate2 withKey = RSACertificateExtensions.CopyWithPrivateKey(pub, leafKey);
                // SslStream がサーバ証明書として使えるよう、一度 PFX に書き出して読み直す
                X509Certificate2 usable = new X509Certificate2(withKey.Export(X509ContentType.Pfx), (string)null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.MachineKeySet);
                certCache[host] = usable;
                return usable;
            }
        }

        // ---- TLS 接続を終端し、本物へ中継 ----
        void ServeTls(TcpClient c)
        {
            string host = null;
            TcpClient up = null;
            SchannelStream us = null, ds = null;
            try
            {
                using (c)
                {
                    c.ReceiveTimeout = c.SendTimeout = 60000;
                    NetworkStream raw = c.GetStream();
                    byte[] buffered;
                    List<string> offered;
                    host = PeekSni(raw, out buffered, out offered);
                    if (host == null)
                    {
                        Say("MITM: SNI を取得できず切断");
                        return;
                    }
                    // 本物のサーバと先に TLS をつなぎ、Desk が申し出たプロトコルのうちサーバが選んだものを知る
                    string proto = null;
                    try
                    {
                        up = new TcpClient();
                        up.Connect(host, 443);
                        up.ReceiveTimeout = up.SendTimeout = 60000;
                        us = SchannelStream.Client(up.GetStream(), host, offered.Count > 0 ? offered.ToArray() : new string[] { "http/1.1" });
                        proto = us.Protocol;
                    }
                    catch (Exception e)
                    {
                        Say("MITM: " + host + " へ TLS でつなげません: " + e.Message);
                        if (us != null) us.Dispose();
                        if (up != null) up.Close();
                        us = null;
                        up = null;
                    }
                    string[] accept = proto != null && offered.Contains(proto) ? new string[] { proto } : null;
                    try { ds = SchannelStream.Server(new PrefixStream(buffered, raw), CertFor(host), accept); }
                    catch (Exception e) { Say("MITM: " + host + " の TLS 終端に失敗: " + e.Message); return; }
                    if (us != null && proto == "h2" && ds.Protocol == "h2")
                    {
                        // 開いたままの接続 (CIC の /v1/directives など) があるので、無通信で切らない
                        c.ReceiveTimeout = c.SendTimeout = 0;
                        up.ReceiveTimeout = up.SendTimeout = 0;
                        RelayH2(ds, us, host);
                        return;
                    }
                    HttpRequest req = ReadRequest(ds);
                    if (req != null) Forward(req, host, 443, true, ds, us);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            catch (Exception e) { Say("MITM(TLS " + (host ?? "?") + "): " + e.Message); }
            finally
            {
                if (ds != null) ds.Dispose();
                if (us != null) us.Dispose();
                if (up != null) up.Close();
            }
        }

        // ---- 平文 HTTP (ポート 9080) ----
        void ServeHttp(TcpClient c)
        {
            try
            {
                using (c)
                {
                    c.ReceiveTimeout = c.SendTimeout = 60000;
                    NetworkStream s = c.GetStream();
                    HttpRequest req = ReadRequest(s);
                    if (req == null) return;
                    string host = req.Header("Host");
                    int colon = host.IndexOf(':');
                    if (colon > 0) host = host.Substring(0, colon);
                    if (host.Length == 0) { Say("MITM(HTTP): Host 無しで切断"); return; }
                    Forward(req, host, 80, false, s);
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
            catch (Exception e) { Say("MITM(HTTP): " + e.Message); }
        }

        // ---- 本物のサーバへ中継し、全文を記録 ----
        /// <param name="upstream">TLS でつないだ本物のサーバ (ServeTls)。null ならここでつなぐ。</param>
        void Forward(HttpRequest req, string host, int port, bool tls, Stream client, Stream upstream = null)
        {
            byte[] respHead; byte[] respBody, logBody; string respLine = "", respCT = null;
            try
            {
                using (TcpClient up = upstream == null ? new TcpClient() : null)
                {
                    Stream us = upstream;
                    if (us == null)
                    {
                        up.Connect(host, port);
                        up.ReceiveTimeout = up.SendTimeout = 60000;
                        us = up.GetStream();
                        if (tls) us = SchannelStream.Client(us, host, null);
                    }
                    // 要求を本物へ (Connection: close にして応答終端を単純化、Accept-Encoding はそのまま)
                    byte[] reqBytes = BuildRequest(req, host);
                    us.Write(reqBytes, 0, reqBytes.Length);
                    if (req.Body != null && req.Body.Length > 0) us.Write(req.Body, 0, req.Body.Length);
                    us.Flush();
                    // 応答を全部読む (close まで)
                    byte[] all = ReadAll(us);
                    int sep = IndexOf(all, 0);
                    if (sep < 0) { respHead = all; respBody = new byte[0]; }
                    else { respHead = Sub(all, 0, sep); respBody = Sub(all, sep + 4, all.Length - sep - 4); }
                    logBody = respBody;
                    string headText = Encoding.ASCII.GetString(respHead);
                    string[] hl = headText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
                    respLine = hl.Length > 0 ? hl[0] : "";
                    bool chunked = false;
                    for (int i = 1; i < hl.Length; i++)
                    {
                        int ci = hl[i].IndexOf(':');
                        if (ci <= 0) continue;
                        string hk = hl[i].Substring(0, ci).Trim().ToLowerInvariant();
                        string hv = hl[i].Substring(ci + 1).Trim();
                        if (hk == "content-type") respCT = hv;
                        else if (hk == "transfer-encoding" && hv.ToLowerInvariant().Contains("chunked")) chunked = true;
                    }
                    if (chunked) logBody = DeChunk(respBody);
                    // クライアントへそのまま返す
                    byte[] outHead = Encoding.ASCII.GetBytes(headText + "\r\n\r\n");
                    client.Write(outHead, 0, outHead.Length);
                    if (respBody.Length > 0) client.Write(respBody, 0, respBody.Length);
                    client.Flush();
                }
            }
            catch (Exception e)
            {
                respLine = "(中継失敗: " + e.Message + ")";
                respBody = logBody = new byte[0];
                try
                {
                    byte[] err = Encoding.ASCII.GetBytes("HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n");
                    client.Write(err, 0, err.Length); client.Flush();
                }
                catch (Exception) { }
            }
            Tap(req, host, tls, respLine, respCT, logBody);
        }

        static byte[] DeChunk(byte[] data)
        {
            try
            {
                MemoryStream outp = new MemoryStream();
                int i = 0;
                while (i < data.Length)
                {
                    int nl = -1;
                    for (int j = i; j + 1 < data.Length; j++) if (data[j] == 13 && data[j + 1] == 10) { nl = j; break; }
                    if (nl < 0) break;
                    string sizeLine = Encoding.ASCII.GetString(data, i, nl - i).Split(';')[0].Trim();
                    int size;
                    if (sizeLine.Length == 0 || !int.TryParse(sizeLine, System.Globalization.NumberStyles.HexNumber, null, out size)) break;
                    if (size == 0) break;
                    i = nl + 2;
                    if (i + size > data.Length) size = data.Length - i;
                    outp.Write(data, i, size);
                    i += size + 2;
                }
                return outp.ToArray();
            }
            catch (Exception) { return data; }
        }

        static byte[] BuildRequest(HttpRequest req, string host)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append(req.Method).Append(' ').Append(req.Target).Append(" HTTP/1.1\r\n");
            bool haveHost = false, haveClose = false;
            foreach (KeyValuePair<string, string> h in req.Headers)
            {
                string k = h.Key.ToLowerInvariant();
                if (k == "connection" || k == "proxy-connection") continue;     // 接続は close に統一
                if (req.WasChunked && (k == "transfer-encoding" || k == "content-length")) continue;  // デコード済みなので付け直す
                if (k == "host") haveHost = true;
                sb.Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
            }
            if (req.WasChunked) sb.Append("Content-Length: ").Append(req.Body != null ? req.Body.Length : 0).Append("\r\n");
            if (!haveHost) sb.Append("Host: ").Append(host).Append("\r\n");
            if (!haveClose) sb.Append("Connection: close\r\n");
            sb.Append("\r\n");
            return Encoding.ASCII.GetBytes(sb.ToString());
        }

        // ---- ユーティリティ ----
        static byte[] ReadAll(Stream s)
        {
            MemoryStream ms = new MemoryStream();
            byte[] buf = new byte[16384];
            int n;
            try { while ((n = s.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, n); }
            catch (IOException) { }
            return ms.ToArray();
        }

        static int IndexOf(byte[] data, int from)
        {
            for (int i = from; i + 3 < data.Length; i++)
                if (data[i] == 13 && data[i + 1] == 10 && data[i + 2] == 13 && data[i + 3] == 10) return i;
            return -1;
        }

        static byte[] Sub(byte[] d, int off, int len)
        {
            if (len < 0) len = 0;
            byte[] r = new byte[len];
            Buffer.BlockCopy(d, off, r, 0, len);
            return r;
        }

        static HttpRequest ReadRequest(Stream s)
        {
            StringBuilder head = new StringBuilder();
            int b, last4 = 0;
            while ((b = s.ReadByte()) >= 0)
            {
                head.Append((char)b);
                last4 = (last4 << 8) | b;
                if (last4 == 0x0d0a0d0a) break;
                if (head.Length > 65536) return null;
            }
            if (b < 0) return null;
            string[] lines = head.ToString().Split(new string[] { "\r\n" }, StringSplitOptions.None);
            string[] first = lines[0].Split(' ');
            if (first.Length < 3) return null;
            HttpRequest r = new HttpRequest();
            r.Method = first[0];
            r.Target = first[1];
            r.Version = first[2];
            int q = r.Target.IndexOf('?');
            r.Path = q >= 0 ? r.Target.Substring(0, q) : r.Target;
            r.Query = q >= 0 ? r.Target.Substring(q + 1) : "";
            for (int i = 1; i < lines.Length; i++)
            {
                int c = lines[i].IndexOf(':');
                if (c > 0) r.Headers[lines[i].Substring(0, c).Trim()] = lines[i].Substring(c + 1).Trim();
            }
            int len;
            if (int.TryParse(r.Header("Content-Length"), out len) && len > 0)
            {
                byte[] body = new byte[len];
                int got = 0;
                while (got < len)
                {
                    int n = s.Read(body, got, len - got);
                    if (n <= 0) break;
                    got += n;
                }
                r.Body = body;
            }
            else if (r.Header("Transfer-Encoding").ToLowerInvariant().Contains("chunked"))
            {
                r.Body = HttpRequest.ReadChunkedBody(s);   // chunked 本文を読み切ってデコード
                r.WasChunked = true;
            }
            return r;
        }

        // ---- TLS ClientHello から SNI を読む (読んだバイトは buffered に残す) ----
        static string PeekSni(Stream s, out byte[] buffered, out List<string> alpn)
        {
            buffered = new byte[0];
            alpn = new List<string>();
            string sni = null;
            byte[] hdr = ReadN(s, 5);
            if (hdr == null) return null;
            buffered = hdr;
            if (hdr[0] != 0x16) return null;              // handshake でない
            int recLen = (hdr[3] << 8) | hdr[4];
            if (recLen <= 0 || recLen > 65536) return null;
            byte[] rec = ReadN(s, recLen);
            if (rec == null) return null;
            buffered = Concat(hdr, rec);
            try
            {
                int p = 0;
                if (rec[p] != 0x01) return null;          // ClientHello
                p += 4;                                    // handshake type(1) + length(3)
                p += 2 + 32;                               // client version + random
                int sidLen = rec[p]; p += 1 + sidLen;      // session id
                int csLen = (rec[p] << 8) | rec[p + 1]; p += 2 + csLen;     // cipher suites
                int compLen = rec[p]; p += 1 + compLen;    // compression methods
                if (p + 2 > rec.Length) return null;
                int extLen = (rec[p] << 8) | rec[p + 1]; p += 2;
                int end = p + extLen;
                while (p + 4 <= end && p + 4 <= rec.Length)
                {
                    int type = (rec[p] << 8) | rec[p + 1];
                    int len = (rec[p + 2] << 8) | rec[p + 3];
                    p += 4;
                    if (type == 0x0000)                    // server_name
                    {
                        int listLen = (rec[p] << 8) | rec[p + 1];
                        int q = p + 2;
                        while (q + 3 <= p + 2 + listLen)
                        {
                            int nameType = rec[q];
                            int nameLen = (rec[q + 1] << 8) | rec[q + 2];
                            q += 3;
                            if (nameType == 0 && q + nameLen <= rec.Length && sni == null)
                                sni = Encoding.ASCII.GetString(rec, q, nameLen);
                            q += nameLen;
                        }
                    }
                    else if (type == 0x0010 && len >= 2)        // application_layer_protocol_negotiation
                    {
                        int q = p + 2, qend = Math.Min(p + 2 + ((rec[p] << 8) | rec[p + 1]), rec.Length);
                        while (q < qend)
                        {
                            int n = rec[q];
                            if (q + 1 + n > qend) break;
                            alpn.Add(Encoding.ASCII.GetString(rec, q + 1, n));
                            q += 1 + n;
                        }
                    }
                    p += len;
                }
            }
            catch (Exception) { }
            return sni;
        }

        static byte[] ReadN(Stream s, int n)
        {
            byte[] buf = new byte[n];
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) return null;
                got += r;
            }
            return buf;
        }

        static byte[] Concat(byte[] a, byte[] b)
        {
            byte[] r = new byte[a.Length + b.Length];
            Buffer.BlockCopy(a, 0, r, 0, a.Length);
            Buffer.BlockCopy(b, 0, r, a.Length, b.Length);
            return r;
        }

        // ---- 記録 (work\http.log + work\captures\) ----
        void EnsureCaptures()
        {
            if (capturesDir != null || httpLog == null) return;
            try
            {
                capturesDir = Path.Combine(Path.GetDirectoryName(httpLog), "captures");
                Directory.CreateDirectory(capturesDir);
            }
            catch (Exception) { }
        }

        static bool IsText(byte[] d)
        {
            if (d.Length == 0) return true;
            try
            {
                string s = new UTF8Encoding(false, true).GetString(d);
                foreach (char c in s) if (c < 9 || (c > 13 && c < 32)) return false;
                return true;
            }
            catch (Exception) { return false; }
        }

        static string ExtFor(string ct, string urlPath)
        {
            ct = (ct ?? "").ToLowerInvariant();
            if (ct.Contains("zip")) return "zip";
            if (ct.Contains("gzip") || ct.Contains("x-gzip")) return "gz";
            if (ct.Contains("json")) return "json";
            if (ct.Contains("png")) return "png";
            if (ct.Contains("jpeg") || ct.Contains("jpg")) return "jpg";
            if (ct.Contains("xml")) return "xml";
            if (ct.StartsWith("audio/")) return ct.Substring(6).Split(';')[0].Trim();
            if (ct.Contains("octet-stream")) return "bin";
            if (ct.StartsWith("text/")) return "txt";
            try
            {
                int slash = urlPath.LastIndexOf('/'), dot = urlPath.LastIndexOf('.');
                if (dot > slash && dot >= 0 && urlPath.Length - dot <= 6) return urlPath.Substring(dot + 1);
            }
            catch (Exception) { }
            return "bin";
        }

        string SaveBody(byte[] data, string ct, string urlPath)
        {
            EnsureCaptures();
            if (capturesDir == null) return null;
            try
            {
                string name;
                lock (capLock) name = DateTime.Now.ToString("HHmmss") + "_" + (++capSeq) + "." + ExtFor(ct, urlPath);
                File.WriteAllBytes(Path.Combine(capturesDir, name), data);
                return name;
            }
            catch (Exception) { return null; }
        }

        static string BodyText(byte[] data)
        {
            if (IsText(data) && data.Length <= 4096) return Encoding.UTF8.GetString(data);
            return "(本文 " + data.Length + (IsText(data) ? " バイト)" : " バイト, バイナリ)");
        }

        void AppendBody(StringBuilder sb, byte[] data, string ct, string urlPath, string arrow)
        {
            if (data == null || data.Length == 0) return;
            bool text = IsText(data);
            string saved = (!text || data.Length > 1024) ? SaveBody(data, ct, urlPath) : null;
            sb.Append(arrow).Append(text && data.Length <= 4096 ? "\r\n" : " ").Append(BodyText(data)).Append("\r\n");
            if (saved != null) sb.Append(arrow).Append(" [保存: captures\\").Append(saved).Append("]\r\n");
        }

        void Tap(HttpRequest r, string host, bool tls, string respLine, string respCT, byte[] respBody)
        {
            if (httpLog == null) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append("\r\n").Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  MITM  ")
                  .Append(host).Append(tls ? "  [TLS]" : "  [HTTP]").Append("\r\n");
                sb.Append("> ").Append(r.Method).Append(' ').Append(r.Target).Append(' ').Append(r.Version).Append("\r\n");
                foreach (KeyValuePair<string, string> h in r.Headers) sb.Append("> ").Append(h.Key).Append(": ").Append(h.Value).Append("\r\n");
                AppendBody(sb, r.Body, r.Header("Content-Type"), r.Path, ">");
                sb.Append("< ").Append(respLine).Append("\r\n");
                if (respCT != null) sb.Append("< Content-Type: ").Append(respCT).Append("\r\n");
                AppendBody(sb, respBody, respCT, r.Path, "<");
                lock (capLock) File.AppendAllText(httpLog, sb.ToString(), new UTF8Encoding(false));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        /// <summary>画面なしで動かす (manager.ps1 -Mitm)。</summary>
        public static void RunConsole(string caPfxPath, string password, int tlsPort, int httpPort, string workDir)
        {
            using (MitmServer s = new MitmServer(caPfxPath, password, tlsPort, httpPort, workDir))
            {
                s.Log += delegate(string m) { Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + m); Console.Out.Flush(); };
                s.Start();
                while (s.Running) Thread.Sleep(500);
            }
        }
    }
}
