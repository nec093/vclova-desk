// Clova Desk エミュレータ マネージャ: スマートフォン役の仮想 Bluetooth 機器 (BLE セントラル)
//
// ui.ps1 / manager.ps1 が core.cs の後ろにつなげて一緒にコンパイルする。そのため、このファイルには using を
// 書かない (core.cs の using がそのまま効く)。C# 5 までの構文で書くこと。
//
// netsimd の HCI ポート (127.0.0.1:6402、H4 over TCP) に接続すると、netsimd の中に仮想コントローラが 1 台
// 増える。ここではその上に BLE のホスト側を最小限だけ載せている:
//   HCI      コマンド / イベント、LE スキャン、LE 接続
//   L2CAP    固定チャネルのみ (ATT 0x0004、LE シグナリング 0x0005、SMP 0x0006)
//   ATT/GATT クライアント (サービス / 特性 / 記述子の探索、読み取り、書き込み、通知)
// ペアリング (SMP) は未対応で、相手から求められたら断る。相手からの ATT 要求には「該当なし」を返す。
namespace ClovaEmu
{
    class BleException : Exception
    {
        public BleException(string message) : base(message) { }
    }

    /// <summary>ATT の Error Response。</summary>
    class AttException : BleException
    {
        public readonly byte Code;

        public AttException(byte request, int handle, byte code)
            : base("ATT エラー: " + Describe(code) + "  要求 0x" + request.ToString("x2") + " ハンドル 0x" + handle.ToString("x4"))
        {
            Code = code;
        }

        static string Describe(byte code)
        {
            switch (code)
            {
                case 0x01: return "無効なハンドル";
                case 0x02: return "読み取り不可";
                case 0x03: return "書き込み不可";
                case 0x05: return "認証が必要 (ペアリング未対応)";
                case 0x06: return "未対応の要求";
                case 0x07: return "無効なオフセット";
                case 0x08: return "権限が必要";
                case 0x0A: return "該当する属性なし";
                case 0x0D: return "値の長さが不正";
                case 0x0F: return "暗号化が必要 (ペアリング未対応)";
                default: return (code >= 0x80 ? "アプリ定義のエラー 0x" : "エラー 0x") + code.ToString("x2");
            }
        }
    }

    static class BleUtil
    {
        public static int U16(byte[] d, int off)
        {
            return d[off] | d[off + 1] << 8;
        }

        public static byte[] Slice(byte[] d, int off)
        {
            return Slice(d, off, d.Length - off);
        }

        public static byte[] Slice(byte[] d, int off, int len)
        {
            if (len < 0) len = 0;
            byte[] r = new byte[len];
            Buffer.BlockCopy(d, off, r, 0, len);
            return r;
        }

        /// <summary>通信上の並び (下位バイトが先) のアドレスを、表記どおりの文字列にする。</summary>
        public static string Addr(byte[] a, int off)
        {
            StringBuilder sb = new StringBuilder(17);
            for (int i = 5; i >= 0; i--)
            {
                sb.Append(a[off + i].ToString("x2"));
                if (i > 0) sb.Append(':');
            }
            return sb.ToString();
        }

        public static string Hex(byte[] d)
        {
            StringBuilder sb = new StringBuilder(d.Length * 3);
            for (int i = 0; i < d.Length; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(d[i].ToString("x2"));
            }
            return sb.ToString();
        }

        /// <summary>"01 a2 ff" や "01a2ff"、"01:a2:ff" を受け付ける。</summary>
        public static byte[] ParseHex(string s)
        {
            StringBuilder digits = new StringBuilder();
            foreach (char c in s)
            {
                if (char.IsWhiteSpace(c) || c == ':' || c == ',' || c == '-') continue;
                if (!Uri.IsHexDigit(c)) throw new FormatException("16 進数ではない文字があります: " + c);
                digits.Append(c);
            }
            if (digits.Length % 2 != 0) throw new FormatException("16 進数の桁数が奇数です");
            byte[] r = new byte[digits.Length / 2];
            for (int i = 0; i < r.Length; i++) r[i] = Convert.ToByte(digits.ToString(i * 2, 2), 16);
            return r;
        }

        /// <summary>制御文字を含まない UTF-8 なら文字列、そうでなければ null。</summary>
        public static string Text(byte[] d)
        {
            if (d.Length == 0) return null;
            try
            {
                string s = new UTF8Encoding(false, true).GetString(d);
                foreach (char c in s) if (char.IsControl(c)) return null;
                return s;
            }
            catch (ArgumentException) { return null; }
        }

        /// <summary>16 ビット UUID は 4 桁、128 ビット UUID は通常の表記。</summary>
        public static string Uuid(byte[] d, int off, int len)
        {
            if (len == 2) return (d[off] | d[off + 1] << 8).ToString("x4");
            if (len != 16) return "?";
            StringBuilder sb = new StringBuilder(36);
            for (int i = 15; i >= 0; i--)
            {
                sb.Append(d[off + i].ToString("x2"));
                if (i == 12 || i == 10 || i == 8 || i == 6) sb.Append('-');
            }
            string s = sb.ToString();
            // Bluetooth 基底 UUID に載っているものは短い形で見せる
            if (s.StartsWith("0000") && s.EndsWith("-0000-1000-8000-00805f9b34fb")) return s.Substring(4, 4);
            return s;
        }

        public static string Props(byte p)
        {
            List<string> l = new List<string>();
            if ((p & 0x02) != 0) l.Add("読み取り");
            if ((p & 0x08) != 0) l.Add("書き込み");
            if ((p & 0x04) != 0) l.Add("応答なし書き込み");
            if ((p & 0x10) != 0) l.Add("通知");
            if ((p & 0x20) != 0) l.Add("指示");
            if ((p & 0x01) != 0) l.Add("ブロードキャスト");
            return string.Join(" / ", l.ToArray());
        }
    }

    /// <summary>スキャンで見つかった機器。</summary>
    class AdvDevice
    {
        public byte AddrType;                       // 0 = パブリック、1 = ランダム
        public byte[] Addr = new byte[6];
        public string Name = "";
        public List<string> Uuids = new List<string>();
        public int Rssi;
        public bool Connectable;

        public string Key
        {
            get { return AddrType + "/" + BleUtil.Addr(Addr, 0); }
        }

        /// <summary>Clova Desk の初期設定サービス (0x01E0) を出しているか。</summary>
        public bool IsClovaSetup
        {
            get { return Uuids.Contains("01e0"); }
        }

        public override string ToString()
        {
            string s = BleUtil.Addr(Addr, 0) + (AddrType == 0 ? " public" : " random");
            if (Name.Length > 0) s += "  " + Name;
            if (Uuids.Count > 0) s += "  UUID " + string.Join(",", Uuids.ToArray());
            if (IsClovaSetup) s += "  ← Clova の設定サービス";
            return s;
        }
    }

    class GattDescriptor
    {
        public int Handle;
        public string Uuid;
    }

    class GattCharacteristic
    {
        public int DeclHandle, ValueHandle, EndHandle;
        public byte Props;
        public string Uuid;
        public List<GattDescriptor> Descriptors = new List<GattDescriptor>();

        /// <summary>通知 / 指示の ON / OFF を書き込む記述子 (0x2902)。無ければ 0。</summary>
        public int CccdHandle
        {
            get
            {
                foreach (GattDescriptor d in Descriptors) if (d.Uuid == "2902") return d.Handle;
                return 0;
            }
        }
    }

    class GattService
    {
        public int StartHandle, EndHandle;
        public string Uuid;
        public List<GattCharacteristic> Characteristics = new List<GattCharacteristic>();
    }

    /// <summary>netsimd の中の仮想スマートフォン (BLE セントラル)。メソッドは UI 以外のスレッドから呼ぶこと。</summary>
    class BlePhone : IDisposable
    {
        const int OurMtu = 247;

        /// <summary>通信の記録。任意のスレッドから呼ばれる。</summary>
        public event Action<string> Log;
        public event Action<AdvDevice> DeviceFound;
        /// <summary>通知 / 指示を受け取った (値ハンドル、値、指示かどうか)。</summary>
        public event Action<int, byte[], bool> ValueReceived;
        /// <summary>BLE の接続が切れた、または netsimd との接続が切れた。</summary>
        public event Action<string> ConnectionClosed;

        public byte[] OwnAddress = new byte[6];

        TcpClient tcp;
        NetworkStream stream;
        Thread reader, worker;
        volatile bool closing;
        readonly object writeLock = new object();
        readonly BlockingCollection<Action> work = new BlockingCollection<Action>();

        // 実行中の HCI コマンド
        readonly object cmdLock = new object();
        readonly ManualResetEvent cmdDone = new ManualResetEvent(false);
        volatile int cmdOpcode = -1;
        byte cmdStatus;
        byte[] cmdReturn;

        // 接続
        volatile int connHandle = -1;
        readonly ManualResetEvent connEvent = new ManualResetEvent(false);
        byte connStatus;
        readonly object creditLock = new object();
        int aclMtu = 27, aclCredits = 1;
        volatile int attMtu = 23;
        byte[] rxBuf;
        int rxLen;

        // 実行中の ATT 要求
        readonly object attLock = new object();
        readonly ManualResetEvent attDone = new ManualResetEvent(false);
        volatile bool attWaiting;
        byte[] attResponse;

        readonly Dictionary<string, AdvDevice> devices = new Dictionary<string, AdvDevice>();

        // 通知 / 指示の受信箱 (値ハンドルごとに取り出せる)
        readonly List<KeyValuePair<int, byte[]>> inbox = new List<KeyValuePair<int, byte[]>>();

        public void ClearInbox()
        {
            lock (inbox) inbox.Clear();
        }

        /// <summary>指定ハンドルのどれかの通知が届くまで待つ。タイムアウトなら false。接続が切れたら例外。</summary>
        public bool WaitAnyValue(ICollection<int> handles, int timeoutMs, out int handle, out byte[] value)
        {
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            lock (inbox)
            {
                for (;;)
                {
                    for (int i = 0; i < inbox.Count; i++)
                    {
                        if (!handles.Contains(inbox[i].Key)) continue;
                        handle = inbox[i].Key;
                        value = inbox[i].Value;
                        inbox.RemoveAt(i);
                        return true;
                    }
                    if (connHandle < 0 || closing) throw new BleException("BLE の接続が切れました");
                    int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0)
                    {
                        handle = 0;
                        value = null;
                        return false;
                    }
                    Monitor.Wait(inbox, Math.Min(left, 500));
                }
            }
        }

        /// <summary>Read Request を 1 回だけ (続きの Read Blob はしない)。</summary>
        public byte[] ReadOnce(int handle)
        {
            byte[] r = Att(new byte[] { 0x0A, (byte)handle, (byte)(handle >> 8) });
            return BleUtil.Slice(r, 1);
        }

        public bool IsOpen
        {
            get { return tcp != null && !closing; }
        }

        public bool IsConnected
        {
            get { return connHandle >= 0; }
        }

        public int Mtu
        {
            get { return attMtu; }
        }

        void Emit(string message)
        {
            Action<string> h = Log;
            if (h != null) h(message);
        }

        // ---- netsimd との接続
        public void Open(string host, int port)
        {
            if (tcp != null) throw new BleException("すでに netsimd に参加しています");
            TcpClient c = new TcpClient();
            c.NoDelay = true;
            try { c.Connect(host, port); }
            catch (SocketException e)
            {
                throw new BleException("netsimd " + host + ":" + port + " に接続できません: " + e.Message
                    + "\r\nエミュレータを Bluetooth = netsim で起動すると netsimd も起動します。");
            }
            tcp = c;
            stream = c.GetStream();
            closing = false;
            reader = new Thread(ReadLoop);
            reader.IsBackground = true;
            reader.Start();
            worker = new Thread(WorkLoop);
            worker.IsBackground = true;
            worker.Start();

            Command(0x0C03, null);                                                      // Reset
            byte[] r = Command(0x1009, null);                                           // Read BD_ADDR
            Buffer.BlockCopy(r, 0, OwnAddress, 0, 6);
            Command(0x0C01, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x3F });   // Set Event Mask
            Command(0x2001, new byte[] { 0x1F, 0, 0, 0, 0, 0, 0, 0 });                  // LE Set Event Mask
            r = Command(0x2002, null);                                                  // LE Read Buffer Size
            int len = BleUtil.U16(r, 0), num = r[2];
            if (len == 0)
            {
                r = Command(0x1005, null);                                              // Read Buffer Size
                len = BleUtil.U16(r, 0);
                num = BleUtil.U16(r, 3);
            }
            aclMtu = Math.Max(27, len);
            lock (creditLock) aclCredits = Math.Max(1, num);
            Emit("netsimd に参加しました。自分のアドレス " + BleUtil.Addr(OwnAddress, 0));
        }

        public void Dispose()
        {
            Close();
        }

        public void Close()
        {
            if (tcp == null) return;
            closing = true;
            try
            {
                // 広告やスキャン、接続を止めてから抜ける
                byte[] reset = { 1, 0x03, 0x0C, 0 };
                lock (writeLock) stream.Write(reset, 0, reset.Length);
            }
            catch (Exception) { }
            try { tcp.Close(); } catch (Exception) { }
            tcp = null;
            connHandle = -1;
            ReleaseWaiters();
        }

        void ReleaseWaiters()
        {
            lock (inbox) Monitor.PulseAll(inbox);
            attResponse = null;
            attDone.Set();
            cmdDone.Set();
            connEvent.Set();
            lock (creditLock) Monitor.PulseAll(creditLock);
        }

        void Send(byte[] packet)
        {
            NetworkStream s = stream;
            if (s == null || closing) throw new BleException("netsimd に参加していません");
            try
            {
                lock (writeLock) s.Write(packet, 0, packet.Length);
            }
            catch (IOException e) { throw new BleException("netsimd への送信に失敗: " + e.Message); }
        }

        void WorkLoop()
        {
            foreach (Action a in work.GetConsumingEnumerable())
            {
                if (closing) continue;
                try { a(); }
                catch (BleException e) { Emit("エラー: " + e.Message); }
            }
        }

        bool ReadFully(byte[] buf, int n)
        {
            int done = 0;
            while (done < n)
            {
                int r = stream.Read(buf, done, n - done);
                if (r <= 0) return false;
                done += r;
            }
            return true;
        }

        void ReadLoop()
        {
            byte[] hdr = new byte[4];
            string reason = "netsimd との接続が切れました";
            try
            {
                for (;;)
                {
                    if (!ReadFully(hdr, 1)) break;
                    int type = hdr[0];
                    if (type == 4)
                    {
                        if (!ReadFully(hdr, 2)) break;
                        byte code = hdr[0];
                        byte[] p = new byte[hdr[1]];
                        if (!ReadFully(p, p.Length)) break;
                        OnEvent(code, p);
                    }
                    else if (type == 2)
                    {
                        if (!ReadFully(hdr, 4)) break;
                        int h = BleUtil.U16(hdr, 0);
                        byte[] d = new byte[BleUtil.U16(hdr, 2)];
                        if (!ReadFully(d, d.Length)) break;
                        OnAcl(h, d);
                    }
                    else
                    {
                        reason = "netsimd から想定外のパケット種別 " + type + " を受信しました";
                        break;
                    }
                }
            }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
            catch (NullReferenceException) { }      // Close() が先に進んだ
            bool wasClosing = closing;
            closing = true;
            connHandle = -1;
            ReleaseWaiters();
            if (!wasClosing)
            {
                try { if (tcp != null) tcp.Close(); } catch (Exception) { }
                tcp = null;
                Action<string> h = ConnectionClosed;
                if (h != null) h(reason);
            }
        }

        // ---- HCI
        byte[] Command(int opcode, byte[] p)
        {
            if (p == null) p = new byte[0];
            lock (cmdLock)
            {
                byte[] pkt = new byte[4 + p.Length];
                pkt[0] = 1;
                pkt[1] = (byte)opcode;
                pkt[2] = (byte)(opcode >> 8);
                pkt[3] = (byte)p.Length;
                Buffer.BlockCopy(p, 0, pkt, 4, p.Length);
                cmdDone.Reset();
                cmdReturn = null;
                cmdOpcode = opcode;
                Send(pkt);
                bool ok = cmdDone.WaitOne(5000);
                cmdOpcode = -1;
                if (closing) throw new BleException("netsimd との接続が切れました");
                if (!ok) throw new BleException("HCI コマンド 0x" + opcode.ToString("x4") + " に応答がありません");
                if (cmdStatus != 0)
                    throw new BleException("HCI コマンド 0x" + opcode.ToString("x4") + " が失敗しました: 状態 0x" + cmdStatus.ToString("x2"));
                return cmdReturn ?? new byte[0];
            }
        }

        void OnEvent(byte code, byte[] p)
        {
            switch (code)
            {
                case 0x0E:      // Command Complete
                    if (p.Length >= 3 && (p[1] | p[2] << 8) == cmdOpcode)
                    {
                        cmdStatus = p.Length > 3 ? p[3] : (byte)0;
                        cmdReturn = p.Length > 4 ? BleUtil.Slice(p, 4) : new byte[0];
                        cmdDone.Set();
                    }
                    break;
                case 0x0F:      // Command Status
                    if (p.Length >= 4 && (p[2] | p[3] << 8) == cmdOpcode)
                    {
                        cmdStatus = p[0];
                        cmdReturn = new byte[0];
                        cmdDone.Set();
                    }
                    break;
                case 0x05:      // Disconnection Complete
                    if (p.Length >= 4 && p[0] == 0 && BleUtil.U16(p, 1) == connHandle)
                    {
                        connHandle = -1;
                        rxBuf = null;
                        attResponse = null;
                        attDone.Set();
                        lock (inbox) Monitor.PulseAll(inbox);
                        lock (creditLock) Monitor.PulseAll(creditLock);
                        string why = p[3] == 0x13 ? "相手が切断" : p[3] == 0x16 ? "こちらから切断" : p[3] == 0x08 ? "接続タイムアウト"
                            : "理由 0x" + p[3].ToString("x2");
                        Action<string> h = ConnectionClosed;
                        if (h != null) h("BLE の接続が切れました: " + why);
                    }
                    break;
                case 0x13:      // Number Of Completed Packets
                    if (p.Length >= 1)
                    {
                        int total = 0;
                        for (int i = 0; i < p[0] && 1 + i * 4 + 4 <= p.Length; i++) total += BleUtil.U16(p, 1 + i * 4 + 2);
                        lock (creditLock)
                        {
                            aclCredits += total;
                            Monitor.PulseAll(creditLock);
                        }
                    }
                    break;
                case 0x3E:      // LE Meta
                    if (p.Length >= 1) OnLeMeta(p);
                    break;
            }
        }

        void OnLeMeta(byte[] p)
        {
            if (p[0] == 0x01 && p.Length >= 19)             // LE Connection Complete
            {
                connStatus = p[1];
                if (p[1] == 0)
                {
                    attMtu = 23;
                    rxBuf = null;
                    connHandle = BleUtil.U16(p, 2);
                }
                connEvent.Set();
            }
            else if (p[0] == 0x02 && p.Length >= 2)         // LE Advertising Report
            {
                int off = 2;
                for (int i = 0; i < p[1] && off + 9 <= p.Length; i++)
                {
                    int evt = p[off], dlen = p[off + 8];
                    if (off + 9 + dlen + 1 > p.Length) break;
                    AdvDevice d;
                    string key = p[off + 1] + "/" + BleUtil.Addr(p, off + 2);
                    lock (devices)
                    {
                        if (!devices.TryGetValue(key, out d))
                        {
                            d = new AdvDevice();
                            d.AddrType = p[off + 1];
                            Buffer.BlockCopy(p, off + 2, d.Addr, 0, 6);
                            devices[key] = d;
                        }
                        if (evt == 0 || evt == 1) d.Connectable = true;
                        d.Rssi = (sbyte)p[off + 9 + dlen];
                        ParseAdvData(d, p, off + 9, dlen);
                    }
                    Action<AdvDevice> h = DeviceFound;
                    if (h != null) h(d);
                    off += 10 + dlen;
                }
            }
        }

        static void ParseAdvData(AdvDevice d, byte[] p, int off, int len)
        {
            int end = off + len;
            while (off + 1 < end)
            {
                int l = p[off];
                if (l == 0 || off + 1 + l > end) break;
                int type = p[off + 1];
                int v = off + 2, vl = l - 1;
                if (type == 0x08 || type == 0x09)
                {
                    try { d.Name = Encoding.UTF8.GetString(p, v, vl); } catch (ArgumentException) { }
                }
                else if (type == 0x02 || type == 0x03)
                {
                    for (int i = 0; i + 2 <= vl; i += 2) AddUuid(d, BleUtil.Uuid(p, v + i, 2));
                }
                else if (type == 0x06 || type == 0x07)
                {
                    for (int i = 0; i + 16 <= vl; i += 16) AddUuid(d, BleUtil.Uuid(p, v + i, 16));
                }
                off += 1 + l;
            }
        }

        static void AddUuid(AdvDevice d, string uuid)
        {
            if (!d.Uuids.Contains(uuid)) d.Uuids.Add(uuid);
        }

        // ---- スキャン / 接続
        public void StartScan()
        {
            lock (devices) devices.Clear();
            try { Command(0x200C, new byte[] { 0, 0 }); } catch (BleException) { }
            Command(0x200B, new byte[] { 1, 0x60, 0x00, 0x60, 0x00, 0, 0 });    // アクティブスキャン、60 ms 間隔で連続
            Command(0x200C, new byte[] { 1, 0 });
            Emit("スキャンを開始しました");
        }

        public void StopScan()
        {
            Command(0x200C, new byte[] { 0, 0 });
            Emit("スキャンを停止しました");
        }

        /// <summary>スキャンしながら Clova の設定サービス (01e0) を出している機器が見つかるのを待つ。</summary>
        public AdvDevice FindClova(int timeoutMs)
        {
            lock (devices) devices.Clear();
            try { Command(0x200C, new byte[] { 0, 0 }); } catch (BleException) { }
            Command(0x200B, new byte[] { 1, 0x60, 0x00, 0x60, 0x00, 0, 0 });
            Command(0x200C, new byte[] { 1, 0 });
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            try
            {
                while (DateTime.UtcNow < end)
                {
                    foreach (AdvDevice d in Devices()) if (d.IsClovaSetup && d.Connectable) return d;
                    Thread.Sleep(100);
                }
                return null;
            }
            finally
            {
                try { Command(0x200C, new byte[] { 0, 0 }); } catch (BleException) { }
            }
        }

        public List<AdvDevice> Devices()
        {
            lock (devices) return new List<AdvDevice>(devices.Values);
        }

        public void Connect(AdvDevice d)
        {
            if (connHandle >= 0) throw new BleException("すでに接続しています");
            try { Command(0x200C, new byte[] { 0, 0 }); } catch (BleException) { }
            byte[] p = new byte[25];
            p[0] = 0x60;                // スキャン間隔 60 ms
            p[2] = 0x30;                // スキャン窓 30 ms
            p[5] = d.AddrType;
            Buffer.BlockCopy(d.Addr, 0, p, 6, 6);
            p[13] = 0x18;               // 接続間隔 30〜50 ms
            p[15] = 0x28;
            p[19] = 0xF4;               // 監視タイムアウト 5 秒
            p[20] = 0x01;
            connEvent.Reset();
            Command(0x200D, p);         // LE Create Connection
            bool ok = connEvent.WaitOne(10000);
            if (closing) throw new BleException("netsimd との接続が切れました");
            if (!ok)
            {
                try { Command(0x200E, null); } catch (BleException) { }
                throw new BleException("接続できません: 相手が応答しません");
            }
            if (connStatus != 0) throw new BleException("接続できません: 状態 0x" + connStatus.ToString("x2"));
            Emit("接続しました: " + BleUtil.Addr(d.Addr, 0));
            try
            {
                byte[] r = Att(new byte[] { 0x02, (byte)OurMtu, (byte)(OurMtu >> 8) });       // Exchange MTU
                if (r.Length >= 3) attMtu = Math.Max(23, Math.Min(OurMtu, BleUtil.U16(r, 1)));
                Emit("MTU " + attMtu);
            }
            catch (AttException) { }        // 未対応なら 23 のまま
        }

        public void Disconnect()
        {
            int h = connHandle;
            if (h < 0) return;
            Command(0x0406, new byte[] { (byte)h, (byte)(h >> 8), 0x13 });
        }

        // ---- L2CAP
        void SendL2cap(int cid, byte[] payload)
        {
            int h = connHandle;
            if (h < 0) throw new BleException("BLE で接続していません");
            byte[] frame = new byte[4 + payload.Length];
            frame[0] = (byte)payload.Length;
            frame[1] = (byte)(payload.Length >> 8);
            frame[2] = (byte)cid;
            frame[3] = (byte)(cid >> 8);
            Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
            int off = 0;
            while (off < frame.Length)
            {
                int n = Math.Min(aclMtu, frame.Length - off);
                lock (creditLock)
                {
                    // コントローラの送信バッファが空くのを待つ (Number Of Completed Packets)
                    if (aclCredits <= 0) Monitor.Wait(creditLock, 2000);
                    aclCredits--;
                }
                int hf = h | (off == 0 ? 0x0000 : 0x1000);
                byte[] pkt = new byte[5 + n];
                pkt[0] = 2;
                pkt[1] = (byte)hf;
                pkt[2] = (byte)(hf >> 8);
                pkt[3] = (byte)n;
                pkt[4] = (byte)(n >> 8);
                Buffer.BlockCopy(frame, off, pkt, 5, n);
                Send(pkt);
                off += n;
            }
        }

        void OnAcl(int header, byte[] d)
        {
            if ((header & 0x0FFF) != connHandle) return;
            if (((header >> 12) & 3) != 1)      // 先頭の断片
            {
                if (d.Length < 4) return;
                rxBuf = new byte[BleUtil.U16(d, 0) + 4];
                rxLen = 0;
            }
            if (rxBuf == null) return;
            int n = Math.Min(d.Length, rxBuf.Length - rxLen);
            Buffer.BlockCopy(d, 0, rxBuf, rxLen, n);
            rxLen += n;
            if (rxLen < rxBuf.Length) return;
            byte[] f = rxBuf;
            rxBuf = null;
            byte[] pl = BleUtil.Slice(f, 4);
            if (pl.Length == 0) return;
            switch (BleUtil.U16(f, 2))
            {
                case 4: OnAtt(pl); break;
                case 5: OnSignaling(pl); break;
                case 6: OnSmp(pl); break;
            }
        }

        // 受信スレッドからは直接送らず (送信の空き待ちが受信に依存するため)、作業スレッドに回す
        void Reply(int cid, byte[] payload)
        {
            work.Add(delegate { SendL2cap(cid, payload); });
        }

        void OnSignaling(byte[] pl)
        {
            if (pl[0] != 0x12 || pl.Length < 12) return;        // Connection Parameter Update Request
            byte id = pl[1];
            byte[] want = BleUtil.Slice(pl, 4, 8);
            int h = connHandle;
            work.Add(delegate
            {
                SendL2cap(5, new byte[] { 0x13, id, 2, 0, 0, 0 });      // 受け入れる
                byte[] p = new byte[14];
                p[0] = (byte)h;
                p[1] = (byte)(h >> 8);
                Buffer.BlockCopy(want, 0, p, 2, 8);
                try { Command(0x2013, p); } catch (BleException) { }    // LE Connection Update
            });
        }

        void OnSmp(byte[] pl)
        {
            if (pl[0] == 0x0B)          // Security Request
            {
                Emit("相手がペアリングを求めてきました (未対応のため断ります)");
                Reply(6, new byte[] { 0x05, 0x05 });        // Pairing Failed: Pairing Not Supported
            }
        }

        // ---- ATT
        void OnAtt(byte[] pl)
        {
            byte op = pl[0];
            switch (op)
            {
                case 0x1B:      // Handle Value Notification
                case 0x1D:      // Handle Value Indication
                    if (pl.Length >= 3)
                    {
                        if (op == 0x1D) Reply(4, new byte[] { 0x1E });
                        int vh = BleUtil.U16(pl, 1);
                        byte[] vv = BleUtil.Slice(pl, 3);
                        lock (inbox)
                        {
                            inbox.Add(new KeyValuePair<int, byte[]>(vh, vv));
                            Monitor.PulseAll(inbox);
                        }
                        Action<int, byte[], bool> h = ValueReceived;
                        if (h != null) h(vh, vv, op == 0x1D);
                    }
                    break;
                case 0x02:      // 相手からの Exchange MTU Request
                    if (pl.Length >= 3) attMtu = Math.Max(23, Math.Min(OurMtu, BleUtil.U16(pl, 1)));
                    Reply(4, new byte[] { 0x03, (byte)OurMtu, (byte)(OurMtu >> 8) });
                    break;
                case 0x04: case 0x06: case 0x08: case 0x0A: case 0x0C: case 0x0E: case 0x10:
                case 0x12: case 0x16: case 0x18:
                    {
                        // こちらは GATT サーバを持たない: 探索には「該当なし」、それ以外には「未対応」
                        int handle = pl.Length >= 3 ? BleUtil.U16(pl, 1) : 0;
                        byte code = (op == 0x04 || op == 0x06 || op == 0x08 || op == 0x10) ? (byte)0x0A : (byte)0x06;
                        Reply(4, new byte[] { 0x01, op, (byte)handle, (byte)(handle >> 8), code });
                    }
                    break;
                case 0x52: case 0xD2:
                    break;      // 書き込みコマンド: 応答不要
                default:
                    if (attWaiting)
                    {
                        attResponse = pl;
                        attDone.Set();
                    }
                    break;
            }
        }

        /// <summary>ATT の要求を送り、応答を返す。Error Response は AttException。</summary>
        byte[] Att(byte[] request)
        {
            lock (attLock)
            {
                attDone.Reset();
                attResponse = null;
                attWaiting = true;
                try
                {
                    SendL2cap(4, request);
                    if (!attDone.WaitOne(20000))
                        throw new BleException("ATT 要求 0x" + request[0].ToString("x2") + " に応答がありません");
                }
                finally { attWaiting = false; }
                byte[] r = attResponse;
                if (r == null) throw new BleException("接続が切れました");
                if (r[0] == 0x01 && r.Length >= 5) throw new AttException(r[1], BleUtil.U16(r, 2), r[4]);
                return r;
            }
        }

        static byte[] Request(byte op, int a, int b, int uuid16)
        {
            return new byte[] { op, (byte)a, (byte)(a >> 8), (byte)b, (byte)(b >> 8), (byte)uuid16, (byte)(uuid16 >> 8) };
        }

        /// <summary>相手の GATT データベース (サービス、特性、記述子) を全部読む。</summary>
        public List<GattService> Discover()
        {
            List<GattService> services = new List<GattService>();
            int start = 1;
            while (start <= 0xFFFF)
            {
                byte[] r;
                try { r = Att(Request(0x10, start, 0xFFFF, 0x2800)); }      // Read By Group Type: プライマリサービス
                catch (AttException e) { if (e.Code == 0x0A) break; throw; }
                int each = r[1];
                if (each < 6) break;
                int last = start;
                for (int off = 2; off + each <= r.Length; off += each)
                {
                    GattService s = new GattService();
                    s.StartHandle = BleUtil.U16(r, off);
                    s.EndHandle = BleUtil.U16(r, off + 2);
                    s.Uuid = BleUtil.Uuid(r, off + 4, each - 4);
                    services.Add(s);
                    last = s.EndHandle;
                }
                if (last >= 0xFFFF) break;
                start = last + 1;
            }
            foreach (GattService s in services)
            {
                start = s.StartHandle;
                while (start <= s.EndHandle)
                {
                    byte[] r;
                    try { r = Att(Request(0x08, start, s.EndHandle, 0x2803)); }     // Read By Type: 特性の宣言
                    catch (AttException e) { if (e.Code == 0x0A) break; throw; }
                    int each = r[1];
                    if (each < 7) break;
                    int last = start;
                    for (int off = 2; off + each <= r.Length; off += each)
                    {
                        GattCharacteristic c = new GattCharacteristic();
                        c.DeclHandle = BleUtil.U16(r, off);
                        c.Props = r[off + 2];
                        c.ValueHandle = BleUtil.U16(r, off + 3);
                        c.Uuid = BleUtil.Uuid(r, off + 5, each - 5);
                        s.Characteristics.Add(c);
                        last = c.DeclHandle;
                    }
                    if (last >= s.EndHandle) break;
                    start = last + 1;
                }
                for (int i = 0; i < s.Characteristics.Count; i++)
                {
                    GattCharacteristic c = s.Characteristics[i];
                    c.EndHandle = i + 1 < s.Characteristics.Count ? s.Characteristics[i + 1].DeclHandle - 1 : s.EndHandle;
                    start = c.ValueHandle + 1;
                    while (start <= c.EndHandle)
                    {
                        byte[] r;
                        try { r = Att(new byte[] { 0x04, (byte)start, (byte)(start >> 8), (byte)c.EndHandle, (byte)(c.EndHandle >> 8) }); }  // Find Information
                        catch (AttException e) { if (e.Code == 0x0A) break; throw; }
                        int each = r[1] == 1 ? 4 : 18;
                        int last = start;
                        for (int off = 2; off + each <= r.Length; off += each)
                        {
                            GattDescriptor d = new GattDescriptor();
                            d.Handle = BleUtil.U16(r, off);
                            d.Uuid = BleUtil.Uuid(r, off + 2, each - 2);
                            c.Descriptors.Add(d);
                            last = d.Handle;
                        }
                        if (last >= c.EndHandle) break;
                        start = last + 1;
                    }
                }
            }
            return services;
        }

        public byte[] Read(int handle)
        {
            byte[] r = Att(new byte[] { 0x0A, (byte)handle, (byte)(handle >> 8) });
            List<byte> value = new List<byte>(BleUtil.Slice(r, 1));
            // MTU いっぱいまで返ってきたら続きがあるかもしれない
            while (r.Length == attMtu && value.Count < 512)
            {
                int off = value.Count;
                try { r = Att(new byte[] { 0x0C, (byte)handle, (byte)(handle >> 8), (byte)off, (byte)(off >> 8) }); }      // Read Blob
                catch (AttException) { break; }
                if (r.Length <= 1) break;
                value.AddRange(BleUtil.Slice(r, 1));
            }
            return value.ToArray();
        }

        public void Write(int handle, byte[] value, bool withResponse)
        {
            if (!withResponse)
            {
                if (value.Length > attMtu - 3) throw new BleException("応答なし書き込みは " + (attMtu - 3) + " バイトまでです");
                byte[] c = new byte[3 + value.Length];
                c[0] = 0x52;
                c[1] = (byte)handle;
                c[2] = (byte)(handle >> 8);
                Buffer.BlockCopy(value, 0, c, 3, value.Length);
                SendL2cap(4, c);
                return;
            }
            if (value.Length <= attMtu - 3)
            {
                byte[] q = new byte[3 + value.Length];
                q[0] = 0x12;
                q[1] = (byte)handle;
                q[2] = (byte)(handle >> 8);
                Buffer.BlockCopy(value, 0, q, 3, value.Length);
                Att(q);
                return;
            }
            // 長い値: Prepare Write を重ねてから Execute Write
            for (int off = 0; off < value.Length;)
            {
                int n = Math.Min(attMtu - 5, value.Length - off);
                byte[] q = new byte[5 + n];
                q[0] = 0x16;
                q[1] = (byte)handle;
                q[2] = (byte)(handle >> 8);
                q[3] = (byte)off;
                q[4] = (byte)(off >> 8);
                Buffer.BlockCopy(value, off, q, 5, n);
                Att(q);
                off += n;
            }
            Att(new byte[] { 0x18, 0x01 });
        }

        /// <summary>通知 (または指示) を ON / OFF する。</summary>
        public void SetNotify(GattCharacteristic c, bool on)
        {
            if (c.CccdHandle == 0) throw new BleException("この特性には通知を設定する記述子 (2902) がありません");
            int v = !on ? 0 : (c.Props & 0x10) != 0 ? 1 : 2;
            Write(c.CccdHandle, new byte[] { (byte)v, 0 }, true);
        }
    }

    /// <summary>画面なしの初期設定の確認 (manager.ps1 -PhoneInfo / -PhoneSetup)。</summary>
    public static class PhoneSetupCheck
    {
        static void Stamp(string message)
        {
            Console.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + " " + message);
        }

        public static void Run(string host, int port, bool full, string ssid, string password, string code, string state)
        {
            using (BlePhone p = new BlePhone())
            {
                p.Log += Stamp;
                p.ConnectionClosed += Stamp;
                p.Open(host, port);
                ClovaSetupClient c = new ClovaSetupClient(p);
                c.Log += Stamp;
                if (full)
                {
                    c.RunFull(ssid, password, code, state);
                    return;
                }
                if (code == "-")        // 認可コードの段階だけ (Wi-Fi はそのまま)
                {
                    c.ConnectToClova(15);
                    c.ExchangeKeys();
                    Console.WriteLine("認可コード: " + (c.SetPrepare("emu-auth-code", "emu-state") ?? "成功"));
                    return;
                }
                c.ConnectToClova(15);
                c.ExchangeKeys();
                Console.WriteLine("プロトコル版: " + c.ProtocolVersion());
                Console.WriteLine("機器確認: [" + c.CheckDevice() + "]");
                Console.WriteLine("ファームウェア: " + c.FirmwareInfo());
                Console.WriteLine("設定用情報: " + c.PrepareInfo());
                Console.WriteLine("接続中の Wi-Fi: " + c.IsConnected());
                Console.WriteLine("Wi-Fi 一覧: " + c.NetworkList());
                p.Disconnect();
                Thread.Sleep(500);
            }
        }
    }

    /// <summary>画面なしの動作確認 (manager.ps1 -PhoneCheck): スキャン → Clova に接続 → GATT を一覧 → 読める値を読む。</summary>
    public static class PhoneCheck
    {
        public static void Run(string host, int port)
        {
            using (BlePhone p = new BlePhone())
            {
                p.Log += Console.WriteLine;
                p.ValueReceived += delegate(int h, byte[] v, bool ind) { Console.WriteLine("notify 0x" + h.ToString("x4") + ": " + BleUtil.Hex(v)); };
                p.ConnectionClosed += Console.WriteLine;
                p.Open(host, port);
                p.StartScan();
                Thread.Sleep(4000);
                p.StopScan();
                AdvDevice target = null;
                foreach (AdvDevice d in p.Devices())
                {
                    Console.WriteLine("device " + d);
                    if (d.IsClovaSetup && d.Connectable) target = d;
                }
                if (target == null)
                {
                    Console.WriteLine("no device with the Clova setup service (01e0) found");
                    return;
                }
                p.Connect(target);
                foreach (GattService s in p.Discover())
                {
                    Console.WriteLine("service " + s.Uuid + "  0x" + s.StartHandle.ToString("x4") + "-0x" + s.EndHandle.ToString("x4"));
                    foreach (GattCharacteristic c in s.Characteristics)
                    {
                        string line = "  char 0x" + c.ValueHandle.ToString("x4") + " " + c.Uuid + "  [" + BleUtil.Props(c.Props) + "]";
                        if ((c.Props & 0x02) != 0)
                        {
                            try
                            {
                                byte[] v = p.Read(c.ValueHandle);
                                string t = BleUtil.Text(v);
                                line += "  = " + BleUtil.Hex(v) + (t != null ? "  \"" + t + "\"" : "");
                            }
                            catch (BleException e) { line += "  read: " + e.Message; }
                        }
                        Console.WriteLine(line);
                        foreach (GattDescriptor d in c.Descriptors) Console.WriteLine("    desc 0x" + d.Handle.ToString("x4") + " " + d.Uuid);
                    }
                }
                p.Disconnect();
                Thread.Sleep(500);
            }
        }
    }
}
