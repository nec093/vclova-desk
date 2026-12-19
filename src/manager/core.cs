// Clova Desk エミュレータ マネージャ: QEMU とのやり取りとログの読み取り (画面を持たない部分)
//
// ui.ps1 (管理 GUI) と manager.ps1 (画面なしの道具) が、起動のたびにこのファイルを先頭にして他の .cs とつなげて
// コンパイルする。using はここにまとめて書く。PowerShell 5.1 の Add-Type は C# 5 までなので、
// 文字列補間などそれ以降の構文は使わないこと。
//
// QEMU とのやり取り:
//   QMP    127.0.0.1:4557  画面の取得 (screendump)、タッチ / キー入力、NIC のリンク操作、終了
//   シリアル 127.0.0.1:4556  ゲストの root シェル (コマンドを 1 つずつ実行)
//   ファイル work\serial.log, work\logcat.log, work\net.pcap, work\audio_bridge.log を追いかけて表示
// そのほか: netsimd (仮想 Bluetooth コントローラ) の HTTP API 127.0.0.1:7681、
//           仮想 Wi-Fi AP の設定ファイル work\wifi_ap.txt (1 行目 SSID、2 行目パスワード。run.ps1 が読む)
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

// csc.exe には対象のフレームワークを指定する手段が無いので属性で示す。無いと .NET 4.0 向けとして扱われ、
// SslStream の既定が SSL3 / TLS 1.0 になる (MITM が本物のサーバへ中継できない)。4.8 なら OS の既定 (TLS 1.2 / 1.3)
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]

namespace ClovaEmu
{
    // ------------------------------------------------------------------ QEMU (QMP) / シリアル
    static class Emu
    {
        public const int SerialPort = 4556, QmpPort = 4557, AudioPort = 4558, AdbPort = 5555;
        public const int ScreenW = 1024, ScreenH = 600;

        static readonly object qmpLock = new object();      // QMP は同時に 1 接続しか相手にしない
        static readonly object serialLock = new object();
        static readonly BlockingCollection<object[]> inputQueue = new BlockingCollection<object[]>();

        static Emu()
        {
            Bg(delegate
            {
                // タッチ / キーは順序が大事なので 1 本のスレッドで順に送る
                foreach (object[] cmds in inputQueue.GetConsumingEnumerable())
                {
                    try { Qmp(3000, cmds); } catch (Exception) { }
                }
            });
        }

        public static void Bg(ThreadStart work)
        {
            Thread t = new Thread(work);
            t.IsBackground = true;
            t.Start();
        }

        static TcpClient Connect(int port, int timeoutMs)
        {
            TcpClient c = new TcpClient();
            try
            {
                IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
                    throw new IOException("127.0.0.1:" + port + " に接続できません");
                c.EndConnect(ar);
                c.NoDelay = true;
                return c;
            }
            catch
            {
                c.Close();
                throw;
            }
        }

        public static Dictionary<string, object> D(params object[] kv)
        {
            Dictionary<string, object> d = new Dictionary<string, object>();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[(string)kv[i]] = kv[i + 1];
            return d;
        }

        public static object Cmd(string name, Dictionary<string, object> args)
        {
            return args == null ? D("execute", name) : D("execute", name, "arguments", args);
        }

        /// <summary>QMP に接続してコマンドを順に実行し、応答のリストを返す (毎回つなぎ直す)。</summary>
        public static List<Dictionary<string, object>> Qmp(int timeoutMs, params object[] commands)
        {
            lock (qmpLock)
            {
                using (TcpClient c = Connect(QmpPort, 2000))
                {
                    c.ReceiveTimeout = timeoutMs;
                    c.SendTimeout = timeoutMs;
                    NetworkStream s = c.GetStream();
                    StreamReader r = new StreamReader(s, new UTF8Encoding(false));
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    js.MaxJsonLength = int.MaxValue;
                    if (r.ReadLine() == null) throw new IOException("QMP から応答がありません");   // greeting
                    QmpCall(s, r, js, Cmd("qmp_capabilities", null));
                    List<Dictionary<string, object>> results = new List<Dictionary<string, object>>();
                    foreach (object cmd in commands) results.Add(QmpCall(s, r, js, cmd));
                    return results;
                }
            }
        }

        static Dictionary<string, object> QmpCall(Stream s, StreamReader r, JavaScriptSerializer js, object cmd)
        {
            byte[] b = Encoding.UTF8.GetBytes(js.Serialize(cmd) + "\n");
            s.Write(b, 0, b.Length);
            while (true)
            {
                string line = r.ReadLine();
                if (line == null) throw new IOException("QMP の接続が閉じられました");
                Dictionary<string, object> d = js.Deserialize<Dictionary<string, object>>(line);
                if (d.ContainsKey("return") || d.ContainsKey("error")) return d;      // それ以外は非同期イベント
            }
        }

        public static string ErrorOf(Dictionary<string, object> r)
        {
            if (!r.ContainsKey("error")) return null;
            Dictionary<string, object> e = r["error"] as Dictionary<string, object>;
            return e != null && e.ContainsKey("desc") ? Convert.ToString(e["desc"]) : "error";
        }

        /// <summary>QMP ポートが開いていれば動作中とみなす。</summary>
        public static bool IsRunning()
        {
            lock (qmpLock)
            {
                try
                {
                    Connect(QmpPort, 500).Close();
                    return true;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>HMP (人間向けモニタ) コマンドを QMP 経由で実行して出力を返す。</summary>
        public static string Hmp(string commandLine)
        {
            Dictionary<string, object> r = Qmp(10000, Cmd("human-monitor-command", D("command-line", commandLine)))[0];
            string err = ErrorOf(r);
            if (err != null) throw new IOException(err);
            return Convert.ToString(r["return"]);
        }

        public static string Screendump(string path)
        {
            Dictionary<string, object> r = Qmp(10000, Cmd("screendump", D("filename", path, "format", "png")))[0];
            return ErrorOf(r);
        }

        static object InputEvents(params object[] events)
        {
            return Cmd("input-send-event", D("events", events));
        }

        public static void SendKey(string qcode)
        {
            object key = D("type", "qcode", "data", qcode);
            inputQueue.Add(new object[] {
                InputEvents(D("type", "key", "data", D("down", true, "key", key))),
                InputEvents(D("type", "key", "data", D("down", false, "key", key))) });
        }

        /// <summary>x, y は画面座標 (0..1023, 0..599)。down: 1 = タッチ開始, 0 = 終了, -1 = 移動のみ。</summary>
        public static void SendTouch(int x, int y, int down)
        {
            int ax = Math.Max(0, Math.Min(0x7FFF, x * 0x7FFF / (ScreenW - 1)));
            int ay = Math.Max(0, Math.Min(0x7FFF, y * 0x7FFF / (ScreenH - 1)));
            List<object> ev = new List<object>();
            ev.Add(D("type", "abs", "data", D("axis", "x", "value", ax)));
            ev.Add(D("type", "abs", "data", D("axis", "y", "value", ay)));
            if (down >= 0) ev.Add(D("type", "btn", "data", D("down", down == 1, "button", "left")));
            inputQueue.Add(new object[] { InputEvents(ev.ToArray()) });
        }

        static void Send(Stream s, string text)
        {
            byte[] b = Encoding.UTF8.GetBytes(text);
            s.Write(b, 0, b.Length);
        }

        /// <summary>シリアルコンソールの root シェルでコマンドを実行して出力を返す。</summary>
        public static string SerialRun(string command, int timeoutSec)
        {
            string tag = "EOC" + Guid.NewGuid().ToString("N").Substring(0, 8);
            MemoryStream buf = new MemoryStream();
            bool timedOut = true;
            lock (serialLock)
            {
                using (TcpClient c = Connect(SerialPort, 5000))
                {
                    NetworkStream s = c.GetStream();
                    byte[] tmp = new byte[65536];
                    Send(s, "\nset +o emacs +o vi 2>/dev/null\n");      // 行編集を切る (長いコマンドの再描画を防ぐ)
                    Thread.Sleep(300);
                    DateTime quiet = DateTime.UtcNow.AddMilliseconds(400);
                    while (DateTime.UtcNow < quiet)                      // たまっている出力とプロンプトを捨てる
                    {
                        if (s.DataAvailable)
                        {
                            if (s.Read(tmp, 0, tmp.Length) <= 0) break;
                            quiet = DateTime.UtcNow.AddMilliseconds(400);
                        }
                        else Thread.Sleep(20);
                    }
                    // 終端の目印はエコーバックされた行と区別できるよう、'' を挟んで送る
                    Send(s, command + "; echo " + tag.Substring(0, 3) + "''" + tag.Substring(3) + "\n");
                    DateTime end = DateTime.UtcNow.AddSeconds(timeoutSec);
                    while (DateTime.UtcNow < end)
                    {
                        if (!s.DataAvailable)
                        {
                            if (c.Client.Poll(100000, SelectMode.SelectRead) && c.Client.Available == 0) break;   // 切断
                            continue;
                        }
                        int n = s.Read(tmp, 0, tmp.Length);
                        if (n <= 0) break;
                        buf.Write(tmp, 0, n);
                        if (Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length).Contains(tag))
                        {
                            timedOut = false;
                            break;
                        }
                    }
                    if (timedOut) Send(s, "\u0003\n");     // 固まったコマンドを止めておく
                }
            }
            string text = Encoding.UTF8.GetString(buf.GetBuffer(), 0, (int)buf.Length).Replace("\r", "");
            int at = text.IndexOf(tag, StringComparison.Ordinal);
            if (at >= 0) text = text.Substring(0, at);
            StringBuilder sb = new StringBuilder();
            string mark = tag.Substring(3);
            foreach (string line in text.Split('\n'))
            {
                if (line.Contains(mark) || line.Contains("binder: ")) continue;
                sb.Append(line).Append('\n');
            }
            return sb.ToString().Trim('\n') + (timedOut ? "\n[タイムアウト]" : "");
        }
    }

    // ------------------------------------------------------------------ ファイルの追跡 (tail -f)
    /// <summary>テキストログを追いかける。QEMU が作り直しても追従する (開きっぱなしにしない)。</summary>
    class LogTail
    {
        static readonly Regex Ansi = new Regex(@"\x1b\[[0-9;?]*[A-Za-z]|[\x00-\x08\x0b-\x1f]", RegexOptions.Compiled);
        readonly string path;
        readonly int tail;
        long pos = -1;
        byte[] pending = new byte[0];

        public LogTail(string path, int tail)
        {
            this.path = path;
            this.tail = tail;
        }

        public List<string> Read(out bool restarted)
        {
            restarted = false;
            List<string> lines = new List<string>();
            byte[] data;
            try
            {
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long size = f.Length;
                    if (pos < 0) pos = Math.Max(0, size - tail);
                    if (size < pos)
                    {
                        pos = 0;
                        pending = new byte[0];
                        restarted = true;
                    }
                    if (size == pos) return lines;
                    f.Seek(pos, SeekOrigin.Begin);
                    data = new byte[(int)Math.Min(size - pos, 1 << 19)];
                    int n = f.Read(data, 0, data.Length);
                    if (n <= 0) return lines;
                    Array.Resize(ref data, n);
                }
            }
            catch (IOException)
            {
                if (!File.Exists(path)) pos = 0;
                return lines;
            }
            catch (UnauthorizedAccessException)
            {
                return lines;
            }
            pos += data.Length;
            byte[] all = new byte[pending.Length + data.Length];
            Buffer.BlockCopy(pending, 0, all, 0, pending.Length);
            Buffer.BlockCopy(data, 0, all, pending.Length, data.Length);
            int start = 0;
            for (int i = 0; i < all.Length; i++)
            {
                if (all[i] != (byte)'\n') continue;
                lines.Add(Ansi.Replace(Encoding.UTF8.GetString(all, start, i - start), ""));
                start = i + 1;
            }
            pending = new byte[all.Length - start];
            Buffer.BlockCopy(all, start, pending, 0, pending.Length);
            return lines;
        }
    }

    /// <summary>QEMU の filter-dump が書く pcap (work\net.pcap) を追いかけて 1 パケット = 1 行に要約する。</summary>
    class PcapTail
    {
        readonly string path;
        long pos = -1;
        byte[] pending = new byte[0];
        bool headerDone;
        long tsFix = long.MinValue;     // 記録された時刻に足す補正 (秒)。未決定 = MinValue

        public PcapTail(string path)
        {
            this.path = path;
        }

        static readonly DateTime Epoch = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        public struct Packet
        {
            public string Text;
            public int Kind;            // PacketKind.K*
            public bool Interesting;    // false = ACK のみ / データの続き
        }

        public List<Packet> Read(out bool restarted)
        {
            restarted = false;
            List<Packet> list = new List<Packet>();
            byte[] data;
            try
            {
                using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long size = f.Length;
                    if (pos < 0) pos = 0;
                    if (size < pos)
                    {
                        pos = 0;
                        pending = new byte[0];
                        headerDone = false;
                        tsFix = long.MinValue;
                        restarted = true;
                    }
                    if (size == pos) return list;
                    f.Seek(pos, SeekOrigin.Begin);
                    data = new byte[(int)Math.Min(size - pos, 1 << 20)];
                    int n = f.Read(data, 0, data.Length);
                    if (n <= 0) return list;
                    Array.Resize(ref data, n);
                }
            }
            catch (IOException)
            {
                if (!File.Exists(path)) pos = 0;
                return list;
            }
            catch (UnauthorizedAccessException)
            {
                return list;
            }
            pos += data.Length;
            byte[] all = new byte[pending.Length + data.Length];
            Buffer.BlockCopy(pending, 0, all, 0, pending.Length);
            Buffer.BlockCopy(data, 0, all, pending.Length, data.Length);
            int o = 0;
            if (!headerDone)
            {
                if (all.Length < 24)
                {
                    pending = all;
                    return list;
                }
                o = 24;                 // magic, version, zone, sigfigs, snaplen, linktype (QEMU: リトルエンディアン, Ethernet)
                headerDone = true;
            }
            while (all.Length - o >= 16)
            {
                uint sec = BitConverter.ToUInt32(all, o), usec = BitConverter.ToUInt32(all, o + 4);
                int caplen = (int)BitConverter.ToUInt32(all, o + 8), len = (int)BitConverter.ToUInt32(all, o + 12);
                if (caplen < 0 || caplen > 262144)
                {
                    o = all.Length;     // 壊れている: 読み捨てる
                    break;
                }
                if (all.Length - o - 16 < caplen) break;
                byte[] p = new byte[caplen];
                Buffer.BlockCopy(all, o + 16, p, 0, caplen);
                o += 16 + caplen;
                Packet pk = new Packet();
                try
                {
                    pk.Interesting = NetDecode.Decode(p, len, out pk.Text, out pk.Kind);
                }
                catch (Exception)
                {
                    pk.Text = "解析できないパケット " + len + " bytes";
                    pk.Kind = PacketKind.KDim;
                    pk.Interesting = true;
                }
                // QEMU が書く時刻は「起動時の UTC を現地時刻として解釈した値 + 仮想マシンの経過時間」なので、
                // UTC 以外の地域ではタイムゾーンの分だけずれる (日本なら 9 時間前)。ファイルの更新時刻より
                // 未来にならない範囲で補正する。古い QEMU は起動からの経過秒だけを書く。
                if (tsFix == long.MinValue)
                {
                    tsFix = 0;
                    long off = (long)TimeZoneInfo.Local.GetUtcOffset(DateTime.Now).TotalSeconds;
                    long written = (long)(File.GetLastWriteTimeUtc(path) - Epoch).TotalSeconds;
                    if (off > 0 && sec + off <= written + 120) tsFix = off;
                    else if (off < 0 && sec > written + 120) tsFix = off;
                }
                string ts = sec > 1000000000
                    ? Epoch.AddSeconds(sec + tsFix).AddMilliseconds(usec / 1000).ToLocalTime().ToString("HH:mm:ss.fff")
                    : string.Format("{0,5}.{1:000}", sec, usec / 1000);
                pk.Text = ts + " " + pk.Text;
                list.Add(pk);
            }
            pending = new byte[all.Length - o];
            Buffer.BlockCopy(all, o, pending, 0, pending.Length);
            return list;
        }
    }

    /// <summary>Ethernet フレームの要約 (ARP / IPv4 / IPv6, TCP / UDP / ICMP, DNS / DHCP / HTTP / TLS の SNI)。</summary>
    static class NetDecode
    {
        public static string GuestMac = "52:54:00:c1:0a:01";

        static int U16(byte[] p, int o) { return (p[o] << 8) | p[o + 1]; }
        static string Ip(byte[] p, int o) { return p[o] + "." + p[o + 1] + "." + p[o + 2] + "." + p[o + 3]; }

        static string Ip6(byte[] p, int o)
        {
            byte[] a = new byte[16];
            Buffer.BlockCopy(p, o, a, 0, 16);
            return new System.Net.IPAddress(a).ToString();
        }

        static string Mac(byte[] p, int o)
        {
            return string.Format("{0:x2}:{1:x2}:{2:x2}:{3:x2}:{4:x2}:{5:x2}", p[o], p[o + 1], p[o + 2], p[o + 3], p[o + 4], p[o + 5]);
        }

        static string Line(bool sent, string src, string dst, string proto, string info)
        {
            return string.Format("{0} {1,-21} > {2,-21} {3,-5} {4}", sent ? "送" : "受", src, dst, proto, info);
        }

        public static bool Decode(byte[] p, int origLen, out string text, out int kind)
        {
            kind = PacketKind.KNormal;
            if (p.Length < 14)
            {
                text = "短すぎるフレーム";
                kind = PacketKind.KDim;
                return true;
            }
            bool sent = Mac(p, 6) == GuestMac;
            int type = U16(p, 12);
            if (type == 0x0806 && p.Length >= 42)
            {
                kind = PacketKind.KDim;
                string spa = Ip(p, 28), tpa = Ip(p, 38);
                text = U16(p, 20) == 1
                    ? Line(sent, spa, tpa, "ARP", tpa + " の MAC アドレスは?")
                    : Line(sent, spa, tpa, "ARP", spa + " は " + Mac(p, 22));
                return true;
            }
            if (type == 0x86DD && p.Length >= 54)
            {
                kind = PacketKind.KDim;
                int nh = p[20], o6 = 54;
                if (nh == 0 && p.Length >= 62)          // hop-by-hop オプション (MLD など) を読み飛ばす
                {
                    nh = p[54];
                    o6 = 54 + 8 * (p[55] + 1);
                }
                string info = nh == 6 ? "TCP" : nh == 17 ? "UDP" : "next header " + nh;
                if (nh == 58 && p.Length > o6)
                {
                    int t = p[o6];
                    info = t == 133 ? "ルータ要請" : t == 134 ? "ルータ広告" : t == 135 ? "近隣要請" : t == 136 ? "近隣広告"
                        : t == 143 || t == 131 ? "マルチキャスト参加" : "ICMPv6 type " + t;
                }
                text = Line(sent, Ip6(p, 22), Ip6(p, 38), "IPv6", info);
                return true;
            }
            if (type != 0x0800 || p.Length < 34)
            {
                text = Line(sent, Mac(p, 6), Mac(p, 0), "ETH", "ethertype 0x" + type.ToString("x4") + ", " + origLen + " bytes");
                kind = PacketKind.KDim;
                return true;
            }

            int ihl = (p[14] & 0x0f) * 4, total = U16(p, 16), proto = p[23];
            string src = Ip(p, 26), dst = Ip(p, 30);
            int l4 = 14 + ihl;
            if ((U16(p, 20) & 0x1fff) != 0)
            {
                text = Line(sent, src, dst, "IP", "フラグメントの続き");
                return false;
            }
            if (proto == 1 && p.Length >= l4 + 2)
            {
                int t = p[l4];
                kind = t == 3 || t == 11 ? PacketKind.KWarn : PacketKind.KDim;
                string info = t == 8 ? "ping 要求" : t == 0 ? "ping 応答" : t == 3 ? "到達不能 (code " + p[l4 + 1] + ")"
                    : t == 11 ? "TTL 超過" : "type " + t;
                text = Line(sent, src, dst, "ICMP", info);
                return true;
            }
            if (proto == 17 && p.Length >= l4 + 8)
            {
                int sp = U16(p, l4), dp = U16(p, l4 + 4 - 2), pay = l4 + 8;
                string s = src + ":" + sp, d = dst + ":" + dp;
                if (sp == 53 || dp == 53 || sp == 5353 || dp == 5353)
                {
                    kind = PacketKind.KInfo;
                    text = Line(sent, s, d, sp == 5353 || dp == 5353 ? "mDNS" : "DNS", Dns(p, pay));
                    return true;
                }
                if (sp == 67 || sp == 68)
                {
                    kind = PacketKind.KDim;
                    text = Line(sent, s, d, "DHCP", Dhcp(p, pay));
                    return true;
                }
                string name = dp == 123 || sp == 123 ? "NTP" : dp == 1900 ? "SSDP" : dp == 443 || sp == 443 ? "QUIC" : "UDP";
                text = Line(sent, s, d, name, (U16(p, l4 + 4) - 8) + " bytes");
                return true;
            }
            if (proto == 6 && p.Length >= l4 + 20)
            {
                int sp = U16(p, l4), dp = U16(p, l4 + 2), flags = p[l4 + 13], doff = (p[l4 + 12] >> 4) * 4;
                int pay = l4 + doff, payLen = total - ihl - doff;
                string s = src + ":" + sp, d = dst + ":" + dp;
                List<string> fl = new List<string>();
                if ((flags & 0x02) != 0) fl.Add("SYN");
                if ((flags & 0x01) != 0) fl.Add("FIN");
                if ((flags & 0x04) != 0) fl.Add("RST");
                if ((flags & 0x10) != 0 && fl.Count > 0) fl.Add("ACK");
                string f = fl.Count > 0 ? "[" + string.Join(",", fl.ToArray()) + "] " : "";
                if ((flags & 0x04) != 0) kind = PacketKind.KWarn;
                bool interesting = fl.Count > 0;
                string info = f;
                if ((flags & 0x02) != 0) info += (flags & 0x10) != 0 ? "接続を受け付け" : "接続開始";
                else if ((flags & 0x04) != 0) info += "接続を拒否 / リセット";
                else if ((flags & 0x01) != 0) info += "切断";
                if (payLen > 0 && pay < p.Length)
                {
                    string app = TcpPayload(p, pay, ref kind);
                    if (app != null)
                    {
                        info += app;
                        interesting = true;
                    }
                    else info += "データ " + payLen + " bytes";
                }
                else if (fl.Count == 0) info += "ACK";
                text = Line(sent, s, d, "TCP", info);
                return interesting;
            }
            text = Line(sent, src, dst, "IP", "protocol " + proto + ", " + total + " bytes");
            return true;
        }

        static string TcpPayload(byte[] p, int o, ref int kind)
        {
            int n = p.Length - o;
            if (n >= 6 && p[o] == 0x16 && p[o + 1] == 3)        // TLS handshake
            {
                kind = PacketKind.KMark;
                if (p[o + 5] == 1)
                {
                    string sni = Sni(p, o);
                    return "TLS ClientHello" + (sni != null ? "  接続先: " + sni : "");
                }
                if (p[o + 5] == 2) return "TLS ServerHello";
                return null;
            }
            if (n >= 8)
            {
                string head = Encoding.ASCII.GetString(p, o, Math.Min(n, 600));
                if (Regex.IsMatch(head, "^(GET|POST|PUT|HEAD|DELETE|OPTIONS|PATCH|CONNECT) "))
                {
                    kind = PacketKind.KMark;
                    int eol = head.IndexOf('\r');
                    string first = eol > 0 ? head.Substring(0, eol) : head;
                    Match m = Regex.Match(head, "\r\nHost: *([^\r\n]+)", RegexOptions.IgnoreCase);
                    return "HTTP " + first + (m.Success ? "  Host: " + m.Groups[1].Value : "");
                }
                if (head.StartsWith("HTTP/1.", StringComparison.Ordinal))
                {
                    kind = PacketKind.KMark;
                    int eol = head.IndexOf('\r');
                    return "HTTP 応答 " + (eol > 0 ? head.Substring(0, eol) : head);
                }
            }
            return null;
        }

        static string Sni(byte[] p, int o)
        {
            int q = o + 5 + 4 + 2 + 32;                          // record, handshake header, version, random
            if (q >= p.Length) return null;
            q += 1 + p[q];                                       // session id
            if (q + 2 > p.Length) return null;
            q += 2 + U16(p, q);                                  // cipher suites
            if (q + 1 > p.Length) return null;
            q += 1 + p[q];                                       // compression methods
            if (q + 2 > p.Length) return null;
            int end = Math.Min(p.Length, q + 2 + U16(p, q));
            q += 2;
            while (q + 4 <= end)
            {
                int et = U16(p, q), el = U16(p, q + 2);
                q += 4;
                if (et == 0 && q + 5 <= end)
                {
                    int nl = U16(p, q + 3);
                    if (q + 5 + nl <= p.Length) return Encoding.ASCII.GetString(p, q + 5, nl);
                    return null;
                }
                q += el;
            }
            return null;
        }

        static string DnsName(byte[] p, ref int o, int msg)
        {
            StringBuilder sb = new StringBuilder();
            int q = o, jumps = 0;
            bool jumped = false;
            while (q < p.Length)
            {
                int l = p[q];
                if (l == 0)
                {
                    q++;
                    break;
                }
                if ((l & 0xc0) == 0xc0)
                {
                    if (q + 1 >= p.Length || ++jumps > 8) break;
                    if (!jumped) o = q + 2;
                    jumped = true;
                    q = msg + (((l & 0x3f) << 8) | p[q + 1]);
                    continue;
                }
                if (q + 1 + l > p.Length) break;
                if (sb.Length > 0) sb.Append('.');
                sb.Append(Encoding.ASCII.GetString(p, q + 1, l));
                q += 1 + l;
            }
            if (!jumped) o = q;
            return sb.Length > 0 ? sb.ToString() : ".";
        }

        static string Dns(byte[] p, int o)
        {
            if (p.Length < o + 12) return "途中まで";
            int flags = U16(p, o + 2), qd = U16(p, o + 4), an = U16(p, o + 6);
            bool response = (flags & 0x8000) != 0;
            int q = o + 12;
            string name = "?", qtype = "";
            if (qd > 0)
            {
                name = DnsName(p, ref q, o);
                if (q + 4 <= p.Length)
                {
                    int t = U16(p, q);
                    qtype = t == 1 ? "A" : t == 28 ? "AAAA" : t == 12 ? "PTR" : t == 5 ? "CNAME" : t == 16 ? "TXT" : t == 33 ? "SRV" : t == 65 ? "HTTPS" : "type" + t;
                }
                q += 4;
            }
            if (!response) return "問い合わせ " + qtype + " " + name;
            int rcode = flags & 0x0f;
            if (rcode != 0) return "応答 " + name + ": " + (rcode == 3 ? "存在しない名前" : rcode == 2 ? "サーバ側の失敗" : "rcode " + rcode);
            List<string> addrs = new List<string>();
            for (int i = 0; i < an && q < p.Length && addrs.Count < 4; i++)
            {
                DnsName(p, ref q, o);
                if (q + 10 > p.Length) break;
                int t = U16(p, q), rl = U16(p, q + 8);
                q += 10;
                if (q + rl > p.Length) break;
                if (t == 1 && rl == 4) addrs.Add(Ip(p, q));
                else if (t == 28 && rl == 16) addrs.Add(Ip6(p, q));
                else if (t == 5 || t == 12)
                {
                    int r = q;
                    addrs.Add(DnsName(p, ref r, o));
                }
                q += rl;
            }
            return "応答 " + qtype + " " + name + " = " + (addrs.Count > 0 ? string.Join(", ", addrs.ToArray()) : "該当なし");
        }

        static string Dhcp(byte[] p, int o)
        {
            if (p.Length < o + 240) return "";
            string yi = Ip(p, o + 16);
            int q = o + 240, mt = 0;
            while (q + 2 <= p.Length && p[q] != 255)
            {
                if (p[q] == 0)
                {
                    q++;
                    continue;
                }
                if (p[q] == 53 && q + 2 < p.Length) mt = p[q + 2];
                q += 2 + p[q + 1];
            }
            string[] names = { "", "DISCOVER", "OFFER", "REQUEST", "DECLINE", "ACK", "NAK", "RELEASE", "INFORM" };
            string n = mt > 0 && mt < names.Length ? names[mt] : "type " + mt;
            return (mt == 2 || mt == 5) && yi != "0.0.0.0" ? n + " 割り当て " + yi : n;
        }
    }

    /// <summary>通信ログ 1 行の種類 (色分け用)。</summary>
    static class PacketKind
    {
        public const int KNormal = 0, KDim = 1, KWarn = 2, KError = 3, KFatal = 4, KMark = 5, KInfo = 6;
    }
}
