// Clova Desk エミュレータ マネージャ: Clova Desk の初期設定 (スマートフォンアプリ役)
//
// phone.cs の BlePhone の上に、Clova の設定ウィザード (ai.clova.app.friendssetupwizard) が話す BLE の手順を載せる。
// 手順は同アプリの MainActivity / util の逆コンパイル結果と libecdh-native-lib.so の逆アセンブルから確定した:
//
//   GATT サービス 000001e0-0000-1000-8000-00805f9b34fb の特性 (UUID の 000001xx 部分):
//     e7 公開鍵交換   e8 プロトコル版   ed 機器確認 (ベルが鳴る)   e1 ファームウェア情報   e5 設定用情報
//     e2 接続中の Wi-Fi   e3 Wi-Fi 一覧   e4 Wi-Fi 設定   e6 認可コード (Clova のログイン)   e9 / ee ホットスポット / テザリング
//   書き込み: 内容を数十バイトずつ「応答なし書き込み」で積み、最後に長さ 0 の書き込みを送ると実行される。
//   応答    : 同じ特性の通知 (先頭の断片) → 続きを読み取りで 1 断片ずつ → 長さ 0 の読み取りで終わり。
//             e6 以外の本文は AES-256-CBC + Base64 で暗号化されている。
//   鍵交換  : Curve25519。スマホは任意の鍵ペアを作って公開鍵 32 バイトを e7 に書くと、デバイスは固定の公開鍵
//             (client_public_key) を返す。共有秘密 s = X25519(自分の秘密鍵, デバイスの公開鍵)、数値はすべて
//             ビッグエンディアン (mbedTLS の古い実装の流儀)。 h = SHA-512(dummyKey || s)、
//             AES 鍵 = h[32..64)、IV = h[8..24)。
namespace ClovaEmu
{
    /// <summary>Curve25519 (mbedTLS 旧版と同じく、点も秘密鍵もビッグエンディアンの整数として扱う)。</summary>
    static class X25519
    {
        static readonly BigInteger P = BigInteger.Pow(2, 255) - 19;
        static readonly BigInteger A24 = 121665;

        public static BigInteger FromBe(byte[] b)
        {
            byte[] le = new byte[b.Length + 1];
            for (int i = 0; i < b.Length; i++) le[i] = b[b.Length - 1 - i];
            return new BigInteger(le);
        }

        public static byte[] ToBe32(BigInteger n)
        {
            byte[] le = n.ToByteArray();
            byte[] r = new byte[32];
            for (int i = 0; i < 32 && i < le.Length; i++) r[31 - i] = le[i];
            return r;
        }

        /// <summary>モンゴメリのラダー: u 座標が u の点のスカラー倍 (k 倍) の u 座標。</summary>
        public static BigInteger Mul(BigInteger k, BigInteger u)
        {
            BigInteger x1 = u % P, x2 = 1, z2 = 0, x3 = x1, z3 = 1;
            bool swap = false;
            int bits = 0;
            for (BigInteger t = k; t > 0; t >>= 1) bits++;
            for (int i = bits - 1; i >= 0; i--)
            {
                bool bit = !((k >> i) & 1).IsZero;
                if (swap != bit)
                {
                    BigInteger a; a = x2; x2 = x3; x3 = a; a = z2; z2 = z3; z3 = a;
                }
                swap = bit;
                BigInteger A = (x2 + z2) % P, AA = A * A % P, B = (x2 - z2 + P) % P, BB = B * B % P, E = (AA - BB + P) % P;
                BigInteger C = (x3 + z3) % P, D = (x3 - z3 + P) % P, DA = D * A % P, CB = C * B % P;
                BigInteger s = (DA + CB) % P, d = (DA - CB + P) % P;
                x3 = s * s % P;
                z3 = x1 * (d * d % P) % P;
                x2 = AA * BB % P;
                z2 = E * ((AA + A24 * E) % P) % P;
            }
            if (swap)
            {
                BigInteger a; a = x2; x2 = x3; x3 = a; a = z2; z2 = z3; z3 = a;
            }
            return x2 * BigInteger.ModPow(z2, P - 2, P) % P;
        }

        /// <summary>ランダムな 32 バイトから、下位 3 ビットを 0、最上位を 0、その次を 1 にした秘密鍵の整数を作る。</summary>
        public static BigInteger NewPrivateKey()
        {
            byte[] r = new byte[32];
            using (RandomNumberGenerator g = RandomNumberGenerator.Create()) g.GetBytes(r);
            r[31] &= 0xF8;
            r[0] &= 0x7F;
            r[0] |= 0x40;
            return FromBe(r);
        }

        public static byte[] PublicKey(BigInteger priv)
        {
            return ToBe32(Mul(priv, 9));
        }

        public static byte[] Shared(BigInteger priv, byte[] peerPublic)
        {
            return ToBe32(Mul(priv, FromBe(peerPublic)));
        }

        /// <summary>RFC 7748 の試験値と、デバイスの固定公開鍵の整合を確かめる (起動時の自己診断用)。</summary>
        public static bool SelfTest()
        {
            BigInteger d = X25519.FromBe(BleUtil.ParseHex("57ee5b89f0fc0af93d36ae6f9d29796d333850afbe90a81849b9cde43e334d40"));
            return BleUtil.Hex(PublicKey(d)) == BleUtil.Hex(ClovaCrypto.DevicePublicKey);
        }
    }

    /// <summary>鍵交換のあとのセッション暗号 (AES-256-CBC + Base64)。</summary>
    class ClovaCrypto
    {
        // ai.clova.app.friendssetupwizard.util.Constants
        public static readonly byte[] DummyKey = BleUtil.ParseHex("0c d4 90 d0 40 21 72 4a 83 79 62 22 34 8c c9 44");
        public static readonly byte[] DevicePublicKey = BleUtil.ParseHex(
            "15 3c bc b6 17 4f e6 0b 0c d4 7c 0b d5 bb f5 52 8c a8 20 bd bf 66 76 bb ed 13 6d c2 60 3d 90 64");

        byte[] key, iv;

        public bool Ready
        {
            get { return key != null; }
        }

        public void Derive(byte[] shared)
        {
            byte[] input = new byte[DummyKey.Length + shared.Length];
            Buffer.BlockCopy(DummyKey, 0, input, 0, DummyKey.Length);
            Buffer.BlockCopy(shared, 0, input, DummyKey.Length, shared.Length);
            byte[] h;
            using (SHA512 sha = SHA512.Create()) h = sha.ComputeHash(input);
            key = BleUtil.Slice(h, 32, 32);
            iv = BleUtil.Slice(h, 8, 16);
        }

        Aes NewAes()
        {
            Aes a = Aes.Create();
            a.Mode = CipherMode.CBC;
            a.Padding = PaddingMode.PKCS7;
            a.Key = key;
            a.IV = iv;
            return a;
        }

        /// <summary>平文 → Base64 の文字を ASCII にしたバイト列 (そのまま GATT に書き込む形)。</summary>
        public byte[] Encrypt(string plain)
        {
            if (key == null) throw new BleException("鍵交換がまだです");
            using (Aes a = NewAes())
            using (ICryptoTransform enc = a.CreateEncryptor())
            {
                byte[] raw = Encoding.UTF8.GetBytes(plain);
                return Encoding.ASCII.GetBytes(Convert.ToBase64String(enc.TransformFinalBlock(raw, 0, raw.Length)));
            }
        }

        public string Decrypt(byte[] base64Ascii)
        {
            if (key == null) throw new BleException("鍵交換がまだです");
            byte[] cipher;
            try { cipher = Convert.FromBase64String(Encoding.ASCII.GetString(base64Ascii).Trim()); }
            catch (FormatException) { throw new BleException("応答が Base64 ではありません: " + BleUtil.Hex(base64Ascii)); }
            using (Aes a = NewAes())
            using (ICryptoTransform dec = a.CreateDecryptor())
            {
                try { return Encoding.UTF8.GetString(dec.TransformFinalBlock(cipher, 0, cipher.Length)); }
                catch (CryptographicException) { throw new BleException("応答を復号できません (鍵が合っていません)"); }
            }
        }
    }

    /// <summary>設定ウィザードが公開している BLE の設定サービスを、スマートフォンアプリの代わりに操作する。</summary>
    class ClovaSetupClient
    {
        public const string Service = "01e0";
        public const string CharPublicKey = "01e7", CharProtocol = "01e8", CharCheckDevice = "01ed", CharFirmware = "01e1",
            CharPrepareInfo = "01e5", CharIsConnected = "01e2", CharNetworkList = "01e3", CharSetNetwork = "01e4",
            CharSetPrepare = "01e6";

        public event Action<string> Log;
        readonly BlePhone phone;
        readonly ClovaCrypto crypto = new ClovaCrypto();
        readonly Dictionary<string, int> handles = new Dictionary<string, int>();
        AdvDevice target;

        public ClovaSetupClient(BlePhone phone)
        {
            this.phone = phone;
        }

        void Say(string message)
        {
            Action<string> h = Log;
            if (h != null) h(message);
        }

        public bool HasKey
        {
            get { return crypto.Ready; }
        }

        // ---- 接続
        /// <summary>Clova の広告を探して接続し、GATT の特性を読み出す。</summary>
        public void ConnectToClova(int scanSeconds)
        {
            if (phone.IsConnected)
            {
                try { phone.Disconnect(); } catch (BleException) { }
                DateTime end = DateTime.UtcNow.AddSeconds(5);
                while (phone.IsConnected && DateTime.UtcNow < end) Thread.Sleep(100);
            }
            Say("Clova Desk を探しています…");
            AdvDevice d = phone.FindClova(6000);
            if (d == null)
            {
                // 起動直後は、設定ウィザードが前面に出るまで BLE の広告が始まらないことがある。
                // 端末のシリアル シェルから前面に出して、もう一度探す (使えなければ何もしない)。
                try
                {
                    Say("広告が見つかりません。設定ウィザードを前面に出します…");
                    Emu.SerialRun("am start -n ai.clova.app.friendssetupwizard/.MainActivity", 30);
                }
                catch (Exception e) { Say("設定ウィザードを起動できません: " + e.Message); }
                d = phone.FindClova(scanSeconds * 1000);
            }
            if (d == null) throw new BleException("Clova Desk の広告が見つかりません。Bluetooth が ON で、設定画面 (CLOVA 앱으로 시작하기) が出ているか確認してください。");
            target = d;
            phone.Connect(d);
            LoadDatabase();
        }

        void LoadDatabase()
        {
            handles.Clear();
            foreach (GattService s in phone.Discover())
            {
                if (s.Uuid != Service) continue;
                foreach (GattCharacteristic c in s.Characteristics) handles[c.Uuid] = c.ValueHandle;
            }
            if (handles.Count == 0) throw new BleException("設定サービス " + Service + " が見つかりません");
            Say("設定サービスの特性 " + handles.Count + " 個");
        }

        int Handle(string uuid)
        {
            int h;
            if (!handles.TryGetValue(uuid, out h)) throw new BleException("この機器には特性 " + uuid + " がありません");
            return h;
        }

        // ---- 1 回のやり取り
        /// <summary>内容を断片に分けて書き、最後に長さ 0 の書き込みを送る。</summary>
        void SendMessage(string uuid, byte[] data)
        {
            int h = Handle(uuid);
            int chunk = Math.Max(20, Math.Min(phone.Mtu - 3, 128));
            for (int off = 0; off < data.Length; off += chunk)
            {
                phone.Write(h, BleUtil.Slice(data, off, Math.Min(chunk, data.Length - off)), false);
                Thread.Sleep(15);
            }
            phone.Write(h, new byte[0], false);
        }

        string NameOf(int handle)
        {
            foreach (KeyValuePair<string, int> kv in handles) if (kv.Value == handle) return kv.Key;
            return "0x" + handle.ToString("x4");
        }

        /// <summary>通知の先頭の断片を受け取ったあと、続きを長さ 0 の読み取りが返るまで読む。</summary>
        byte[] ReadRest(int handle, byte[] first)
        {
            List<byte> all = new List<byte>(first);
            for (int i = 0; i < 200; i++)
            {
                byte[] c = phone.ReadOnce(handle);
                if (c.Length == 0) break;
                all.AddRange(c);
            }
            return all.ToArray();
        }

        string Describe(string uuid, byte[] msg)
        {
            if (msg.Length == 0) return "(空)";
            if (uuid == CharSetPrepare) return Encoding.UTF8.GetString(msg);
            try { return crypto.Decrypt(msg); }
            catch (BleException) { return BleUtil.Hex(msg); }
        }

        /// <summary>
        /// 指定した特性の応答を待つ。待っている間に別の特性の通知 (接続の進み具合など) が来たら、
        /// それも最後まで読んで記録する (読み切らないとデバイスは次の通知を出せない)。
        /// </summary>
        byte[] ReceiveMessage(string uuid, int timeoutMs)
        {
            int want = Handle(uuid);
            List<int> all = new List<int>(handles.Values);
            DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            for (;;)
            {
                int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
                int h;
                byte[] first;
                if (left <= 0 || !phone.WaitAnyValue(all, left, out h, out first))
                    throw new BleException("特性 " + uuid + " からの応答がありません (" + timeoutMs / 1000 + " 秒)");
                byte[] msg = ReadRest(h, first);
                if (h == want) return msg;
                string other = NameOf(h);
                Say("通知 " + other + ": " + Describe(other, msg));
            }
        }

        /// <summary>暗号化した要求を送り、暗号化された応答を復号して返す (plain が null なら本文なしの要求)。</summary>
        public string Request(string uuid, string plain, int timeoutMs)
        {
            byte[] body = plain == null ? new byte[0] : crypto.Encrypt(plain);
            phone.ClearInbox();
            SendMessage(uuid, body);
            byte[] resp = ReceiveMessage(uuid, timeoutMs);
            return crypto.Decrypt(resp);
        }

        // ---- 手順
        public void ExchangeKeys()
        {
            if (!X25519.SelfTest()) throw new BleException("内部エラー: Curve25519 の自己診断に失敗しました");
            BigInteger priv = X25519.NewPrivateKey();
            byte[] pub = X25519.PublicKey(priv);
            phone.ClearInbox();
            SendMessage(CharPublicKey, pub);
            byte[] devPub = ReceiveMessage(CharPublicKey, 10000);
            if (devPub.Length != 32) throw new BleException("デバイスの公開鍵が 32 バイトではありません: " + BleUtil.Hex(devPub));
            if (BleUtil.Hex(devPub) != BleUtil.Hex(ClovaCrypto.DevicePublicKey))
                Say("注意: デバイスの公開鍵が既知の値と違います: " + BleUtil.Hex(devPub));
            crypto.Derive(X25519.Shared(priv, devPub));
            Say("鍵交換が完了しました");
        }

        public string ProtocolVersion()
        {
            return Request(CharProtocol, null, 10000);
        }

        public string CheckDevice()
        {
            return Request(CharCheckDevice, null, 10000);
        }

        public string FirmwareInfo()
        {
            return Request(CharFirmware, null, 10000);
        }

        public string PrepareInfo()
        {
            return Request(CharPrepareInfo, null, 10000);
        }

        public string IsConnected()
        {
            return Request(CharIsConnected, null, 30000);
        }

        public string NetworkList()
        {
            return Request(CharNetworkList, null, 40000);
        }

        static string JsonString(string s)
        {
            StringBuilder sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        /// <summary>
        /// Wi-Fi を設定する。デバイスは接続の試行中に GATT を閉じ、結果が出たら広告を再開するので、
        /// 切断を待って 10 秒以内に再接続し、同じ特性を長さ 0 で書いて結果を受け取る。
        /// 成功なら null、失敗なら理由の JSON を返す。
        /// </summary>
        public string SetNetwork(string ssid, string password)
        {
            long now = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            string json = "{\"ssid\":" + JsonString(ssid) + ",\"psk\":" + JsonString(password ?? "")
                + ",\"key_mgmt\":" + (string.IsNullOrEmpty(password) ? 0 : 4)
                + ",\"frequency\":2437,\"signal_level\":-50,\"hidden\":false,\"isNetworkOnly\":false,\"isConnected\":false"
                + ",\"id\":\"\",\"eap\":\"\",\"currentTime\":" + now + "}";
            byte[] body = crypto.Encrypt(json);
            phone.ClearInbox();
            SendMessage(CharSetNetwork, body);
            Say("Wi-Fi の設定「" + ssid + "」を送りました。デバイスが接続するまで待ちます…");

            // デバイスは GATT サーバを閉じて切断を試みるが、同じリンクを別の GATT クライアントが使っているため
            // 自分では切り切れない。スマートフォン側から切断する。
            Thread.Sleep(2000);
            if (phone.IsConnected)
            {
                try { phone.Disconnect(); } catch (BleException) { }
                DateTime end = DateTime.UtcNow.AddSeconds(10);
                while (phone.IsConnected && DateTime.UtcNow < end) Thread.Sleep(100);
                if (phone.IsConnected) throw new BleException("切断できません");
            }

            // 結果が出ると広告が再開する。再開から 10 秒以内に書き込まないとデバイスは設定を打ち切る。
            // アドレスは広告のたびに変わるので、アドレスではなくサービスで見つける。
            Say("切断されました。再接続を待っています…");
            DateTime until = DateTime.UtcNow.AddSeconds(90);
            AdvDevice d = null;
            while (d == null && DateTime.UtcNow < until) d = phone.FindClova(5000);
            if (d == null) throw new BleException("Wi-Fi 接続後の広告が見つかりません (接続に失敗した可能性があります)");
            target = d;
            phone.Connect(d);
            Say("再接続しました");
            // デバイスは広告を再開した直後に GATT サーバを作り直す。出来上がる前に書き込むと捨てられるので、
            // サービスが見えるまで探索し直してから書く (再接続から 10 秒以内)。
            for (int i = 0; i < 8; i++)
            {
                try
                {
                    LoadDatabase();
                    if (handles.ContainsKey(CharSetNetwork)) break;
                }
                catch (BleException e)
                {
                    if (!phone.IsConnected) throw;
                    Say("サービスの探索をやり直します: " + e.Message);
                }
                Thread.Sleep(300);
            }
            phone.ClearInbox();
            SendMessage(CharSetNetwork, new byte[0]);
            byte[] resp = ReceiveMessage(CharSetNetwork, 90000);
            string text = resp.Length == 0 ? "" : crypto.Decrypt(resp);
            return text.Length == 0 ? null : text;
        }

        /// <summary>
        /// Clova のログイン (認可コード) を送る。デバイスが認可サーバへ接続して結果を返す。
        /// 成功なら null、失敗なら理由の JSON を返す。この応答だけは暗号化されない。
        /// </summary>
        public string SetPrepare(string code, string state)
        {
            string json = "{\"clovaAuthCode\":" + JsonString(code) + ",\"clovaAuthState\":" + JsonString(state)
                + ",\"isClearUserData\":false}";
            phone.ClearInbox();
            SendMessage(CharSetPrepare, crypto.Encrypt(json));
            Say("認可コードを送りました。デバイスの認証を待ちます…");
            byte[] resp = ReceiveMessage(CharSetPrepare, 90000);
            string text = Encoding.UTF8.GetString(resp);
            return text.Length == 0 ? null : text;
        }

        /// <summary>
        /// 同じ SSID がデバイスに保存済みだと、デバイスの Wi-Fi 設定処理 (WifiConfiguration の突き合わせ) が失敗してエラー 3 になる。
        /// 保存を先に消しておく (端末のシリアル シェル経由。使えなければ何もしない)。
        /// </summary>
        void ForgetSavedNetwork(string ssid)
        {
            try
            {
                byte[] raw = Encoding.UTF8.GetBytes(ssid);
                Say("保存済みの同名ネットワークがあれば消します…");
                string r = Emu.SerialRun("sh /emu/ap_ctl.sh forget " + BleUtil.Hex(raw).Replace(" ", ""), 150);
                Say(r.Trim());
                Thread.Sleep(5000);
            }
            catch (Exception e)
            {
                Say("保存済みネットワークの確認をスキップします: " + e.Message);
            }
        }

        /// <summary>初期設定を最初から最後まで行う。</summary>
        public void RunFull(string ssid, string password, string code, string state)
        {
            ForgetSavedNetwork(ssid);
            ConnectToClova(15);
            ExchangeKeys();
            Say("プロトコル版: " + ProtocolVersion());
            Say("ファームウェア: " + FirmwareInfo());
            Say("設定用情報: " + PrepareInfo());
            string cur = IsConnected();
            Say("接続中の Wi-Fi: " + (cur.Length == 0 ? "なし" : cur));
            string err = SetNetwork(ssid, password);
            if (err != null) throw new BleException("Wi-Fi の設定に失敗しました: " + err);
            Say("Wi-Fi の設定に成功しました");
            string fail = SetPrepare(code, state);
            if (fail != null) throw new BleException("Clova のログインに失敗しました: " + fail);
            Say("初期設定が完了しました");
        }
    }
}
