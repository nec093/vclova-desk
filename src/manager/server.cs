// Clova Desk エミュレータ マネージャ: ダミーの認可 / CIC サーバ
//
// Clova の初期設定では、デバイスが認可コードを持って認可サーバへ GET /token を投げ、アクセストークンをもらう。
// 本物のサーバは終了しているので、同じ形で答える HTTPS サーバを PC に立てる。
// 仮想 Wi-Fi の中からは PC は 10.0.3.2 に見える。TLS の証明書は初回セットアップ (setup.cs の Certs) が作る (CA は端末の信頼ストアに入れる)。
//
// ui.ps1 / manager.ps1 が他の .cs と一緒にコンパイルする。using は core.cs のものを使う。
namespace ClovaEmu
{
    /// <summary>1 つの HTTP 要求。</summary>
    class HttpRequest
    {
        public string Method, Target, Path, Query, Version;
        public Dictionary<string, string> Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body = new byte[0];
        public bool WasChunked;     // Transfer-Encoding: chunked を読んでデコード済みか

        public string Header(string name)
        {
            string v;
            return Headers.TryGetValue(name, out v) ? v : "";
        }

        public override string ToString()
        {
            return Method + " " + Target;
        }

        // Transfer-Encoding: chunked の本文を読み切ってデコードする。
        public static byte[] ReadChunkedBody(Stream s)
        {
            MemoryStream outp = new MemoryStream();
            while (true)
            {
                string line = ReadLine(s);
                if (line == null) break;
                int semi = line.IndexOf(';');
                if (semi >= 0) line = line.Substring(0, semi);
                int size;
                if (!int.TryParse(line.Trim(), System.Globalization.NumberStyles.HexNumber, null, out size) || size <= 0)
                {
                    while (true) { string t = ReadLine(s); if (t == null || t.Length == 0) break; }   // 末尾チャンク / トレーラ
                    break;
                }
                byte[] buf = new byte[size];
                int got = 0;
                while (got < size) { int n = s.Read(buf, got, size - got); if (n <= 0) break; got += n; }
                outp.Write(buf, 0, got);
                ReadLine(s);   // チャンク後の CRLF
                if (outp.Length > 8 * 1024 * 1024) break;
            }
            return outp.ToArray();
        }

        static string ReadLine(Stream s)
        {
            StringBuilder sb = new StringBuilder();
            int b;
            while ((b = s.ReadByte()) >= 0)
            {
                if (b == 10) { if (sb.Length > 0 && sb[sb.Length - 1] == '\r') sb.Length--; return sb.ToString(); }
                sb.Append((char)b);
                if (sb.Length > 65536) break;
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }
    }

    public class DummyServer : IDisposable
    {
        public event Action<string> Log;
        public const int DefaultPort = 8443;

        readonly X509Certificate2 cert;
        readonly int port;
        readonly string httpLog;          // work\http.log: 全リクエスト/レスポンスの記録
        static readonly object logLock = new object();
        TcpListener listener;
        Thread acceptThread;
        volatile bool stopping;

        public int Port
        {
            get { return port; }
        }

        public bool Running
        {
            get { return listener != null && !stopping; }
        }

        public DummyServer(string pfxPath, string password, int port)
        {
            cert = new X509Certificate2(pfxPath, password);
            this.port = port;
            try
            {
                // pfx は <root>\work\certs\server.pfx: その 1 つ上 (<root>\work) に http.log を置く
                string dir = Path.GetDirectoryName(Path.GetFullPath(pfxPath));
                string work = Directory.GetParent(dir) != null ? Directory.GetParent(dir).FullName : dir;
                Directory.CreateDirectory(work);
                httpLog = Path.Combine(work, "http.log");
            }
            catch (Exception) { httpLog = null; }
        }

        static string BodyText(byte[] data)
        {
            try
            {
                string s = new UTF8Encoding(false, true).GetString(data);
                bool ctrl = false;
                foreach (char c in s) if (c < 9 || (c > 13 && c < 32)) { ctrl = true; break; }
                if (!ctrl) return s;
            }
            catch (Exception) { }
            StringBuilder h = new StringBuilder();
            for (int i = 0; i < data.Length && i < 2048; i += 16)
            {
                h.Append("    ");
                for (int j = i; j < i + 16 && j < data.Length; j++) h.Append(data[j].ToString("x2")).Append(' ');
                h.Append('\n');
            }
            return "(binary " + data.Length + " bytes)\n" + h;
        }

        string capturesDir;
        static readonly object capLock = new object();
        static int capSeq;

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

        static bool IsText(byte[] data)
        {
            if (data.Length == 0) return true;
            try
            {
                string s = new UTF8Encoding(false, true).GetString(data);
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
            return IsTextHint(ct) ? "txt" : "bin";
        }

        static bool IsTextHint(string ct) { return ct.StartsWith("text/") || ct.Contains("json") || ct.Contains("xml"); }

        /// <summary>ボディを work\captures\ に実体ファイルとして保存し、ファイル名を返す。</summary>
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

        void AppendBody(StringBuilder sb, byte[] data, string ct, string urlPath, string arrow)
        {
            if (data == null || data.Length == 0) return;
            bool text = IsText(data);
            // バイナリ、または大きい本文は captures\ に実体保存して取り出せるようにする
            string saved = (!text || data.Length > 1024) ? SaveBody(data, ct, urlPath) : null;
            if (text && data.Length <= 4096) sb.Append(arrow).Append('\n').Append(BodyText(data)).Append('\n');
            else sb.Append(arrow).Append(" (本文 ").Append(data.Length).Append(text ? " バイト)\n" : " バイト, バイナリ)\n");
            if (saved != null) sb.Append(arrow).Append(" [保存: captures\\").Append(saved).Append("]\n");
        }

        /// <summary>1 つの要求と応答を work\http.log に全文記録する。</summary>
        void Tap(HttpRequest r, string respLine, string respCT, byte[] respBody)
        {
            if (httpLog == null) return;
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.Append('\n').Append(DateTime.Now.ToString("HH:mm:ss.fff")).Append("  ダミーサーバ(Clova クラウド)  10.0.3.2:").Append(port).Append("  [TLS]\n");
                sb.Append("> ").Append(r.Method).Append(' ').Append(r.Target).Append(' ').Append(r.Version).Append('\n');
                foreach (KeyValuePair<string, string> h in r.Headers) sb.Append("> ").Append(h.Key).Append(": ").Append(h.Value).Append('\n');
                AppendBody(sb, r.Body, r.Header("Content-Type"), r.Path, ">");
                sb.Append("< ").Append(respLine).Append('\n');
                if (respCT != null) sb.Append("< Content-Type: ").Append(respCT).Append('\n');
                AppendBody(sb, respBody, respCT, r.Path, "<");
                lock (logLock) File.AppendAllText(httpLog, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e) { Say("http.log 書き込み失敗: " + e.GetType().Name + " " + e.Message); }
        }

        void Say(string message)
        {
            Action<string> h = Log;
            if (h != null) h(message);
        }

        public void Start()
        {
            if (listener != null) return;
            // 仮想 Wi-Fi の 10.0.3.2 への接続は QEMU がホストの 127.0.0.1 へつなぐ
            listener = new TcpListener(IPAddress.Loopback, port);
            try { listener.Start(); }
            catch (SocketException e)
            {
                listener = null;
                throw new BleException("ポート " + port + " で待ち受けられません: " + e.Message);
            }
            stopping = false;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
            Say("ダミーサーバを開始しました: https://10.0.3.2:" + port + "/ (PC の 127.0.0.1:" + port + ")");
        }

        public void Stop()
        {
            stopping = true;
            TcpListener l = listener;
            listener = null;
            if (l != null)
            {
                try { l.Stop(); } catch (SocketException) { }
                Say("ダミーサーバを停止しました");
            }
        }

        public void Dispose()
        {
            Stop();
        }

        /// <summary>画面なしで動かす (manager.ps1 -Server): 記録を標準出力へ。Enter または標準入力の終了で止まる。</summary>
        public static void RunConsole(string pfxPath, string password, int port)
        {
            using (DummyServer s = new DummyServer(pfxPath, password, port))
            {
                s.Log += delegate(string m) { Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + m); Console.Out.Flush(); };
                s.Start();
                while (s.Running) Thread.Sleep(500);
            }
        }

        void AcceptLoop()
        {
            while (!stopping)
            {
                TcpClient c;
                try { c = listener.AcceptTcpClient(); }
                catch (SocketException) { break; }
                catch (InvalidOperationException) { break; }
                catch (NullReferenceException) { break; }
                Thread t = new Thread(delegate() { Serve(c); });
                t.IsBackground = true;
                t.Start();
            }
        }

        void Serve(TcpClient c)
        {
            try
            {
                using (c)
                using (SslStream ssl = new SslStream(c.GetStream(), false))
                {
                    c.ReceiveTimeout = c.SendTimeout = 60000;
                    try { ssl.AuthenticateAsServer(cert, false, SslProtocols.Tls12 | SslProtocols.Tls11 | SslProtocols.Tls, false); }
                    catch (Exception e)
                    {
                        // 端末が CA を信頼していないと、ここで握手が切られる
                        Say("TLS の握手に失敗: " + e.Message + (e.InnerException != null ? " / " + e.InnerException.Message : ""));
                        return;
                    }
                    HttpRequest req;
                    while ((req = ReadRequest(ssl)) != null)
                    {
                        Func<bool> alive = delegate
                        {
                            try { return c.Connected && !(c.Client.Poll(0, SelectMode.SelectRead) && c.Client.Available == 0); }
                            catch (ObjectDisposedException) { return false; }
                            catch (SocketException) { return false; }
                        };
                        if (!Handle(req, ssl, alive)) break;
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        static int ReadByte(Stream s)
        {
            int b = s.ReadByte();
            return b;
        }

        /// <summary>要求行とヘッダ、Content-Length までの本文を読む。接続が閉じていれば null。</summary>
        static HttpRequest ReadRequest(Stream s)
        {
            StringBuilder head = new StringBuilder();
            int b, last4 = 0;
            while ((b = ReadByte(s)) >= 0)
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

        static string UrlDecode(string s)
        {
            return Uri.UnescapeDataString(s.Replace('+', ' '));
        }

        public static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> d = new Dictionary<string, string>();
            foreach (string part in query.Split(new char[] { '&' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq < 0) d[UrlDecode(part)] = "";
                else d[UrlDecode(part.Substring(0, eq))] = UrlDecode(part.Substring(eq + 1));
            }
            return d;
        }

        static void Respond(Stream s, int status, string reason, string contentType, string body)
        {
            byte[] b = Encoding.UTF8.GetBytes(body);
            string head = "HTTP/1.1 " + status + " " + reason + "\r\nContent-Type: " + contentType + "\r\nContent-Length: " + b.Length
                + "\r\nConnection: close\r\n\r\n";
            byte[] h = Encoding.ASCII.GetBytes(head);
            s.Write(h, 0, h.Length);
            s.Write(b, 0, b.Length);
            s.Flush();
        }

        static void RespondNoContent(Stream s)
        {
            byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n");
            s.Write(h, 0, h.Length);
            s.Flush();
        }

        /// <summary>1 つの要求に答える。接続を続けるなら true。</summary>
        bool Handle(HttpRequest r, Stream s, Func<bool> alive)
        {
            // ---- CIC (会話サーバ) の最小の模擬: 接続を保って何も指示を出さない
            if (r.Path == "/ping")
            {
                Say("CIC: " + r.Method + " /ping → 204");
                Tap(r, "HTTP/1.1 204 No Content", null, null);
                RespondNoContent(s);
                return false;
            }
            if (r.Method == "POST" && r.Path == "/v1/capabilities")
            {
                Say("CIC: POST /v1/capabilities (本文 " + r.Body.Length + " バイト) → 204");
                Tap(r, "HTTP/1.1 204 No Content", null, null);
                RespondNoContent(s);
                return false;
            }
            if (r.Method == "POST" && r.Path == "/v1/events")
            {
                string body = Encoding.UTF8.GetString(r.Body);
                Match m = Regex.Match(body, "\"name\"\\s*:\\s*\"([^\"]+)\"");
                Say("CIC: POST /v1/events " + (m.Success ? m.Groups[1].Value : "") + " (本文 " + r.Body.Length + " バイト) → 204");
                Tap(r, "HTTP/1.1 204 No Content", null, null);
                RespondNoContent(s);
                return false;
            }
            if (r.Method == "GET" && r.Path == "/v1/directives")
            {
                // ダウンチャンネル: multipart の本文を開いたままにして、サーバからの指示は何も送らない
                Say("CIC: GET /v1/directives → ダウンチャンネルを開きました");
                Tap(r, "HTTP/1.1 200 OK (multipart ダウンチャンネル、開いたまま)", "multipart/related", null);
                byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: multipart/related; boundary=emu-boundary\r\n"
                    + "Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
                s.Write(h, 0, h.Length);
                s.Flush();
                while (!stopping && alive()) Thread.Sleep(500);
                Say("CIC: ダウンチャンネルが閉じました");
                return false;
            }

            if (r.Method == "GET" && r.Path == "/token")
            {
                // GET /token?grant_type=authorization_code&client_id=..&model_id=..&device_id=..&client_secret=..&code=..
                Dictionary<string, string> p = ParseQuery(r.Query);
                string code = p.ContainsKey("code") ? p["code"] : "";
                string grant = p.ContainsKey("grant_type") ? p["grant_type"] : "";
                Say("認可サーバ: " + r.Method + " /token  grant_type=" + grant + " code=" + code
                    + " device_id=" + (p.ContainsKey("device_id") ? p["device_id"] : "") + " → トークンを発行");
                string json = "{\"access_token\":\"emu-access-" + Guid.NewGuid().ToString("N") + "\",\"token_type\":\"Bearer\","
                    + "\"expires_in\":\"31536000\",\"refresh_token\":\"emu-refresh-" + Guid.NewGuid().ToString("N") + "\"}";
                Tap(r, "HTTP/1.1 200 OK", "application/json", Encoding.UTF8.GetBytes(json));
                Respond(s, 200, "OK", "application/json", json);
                return false;
            }
            Say("未対応の要求: " + r + "  (本文 " + r.Body.Length + " バイト)");
            Tap(r, "HTTP/1.1 404 Not Found", "application/json", Encoding.UTF8.GetBytes("{\"error\":\"not_found\"}"));
            Respond(s, 404, "Not Found", "application/json", "{\"error\":\"not_found\"}");
            return false;
        }
    }
}
