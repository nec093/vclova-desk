// 音声ブリッジと QEMU の開始補助 (旧 tools\audio_bridge.py / tools\qemu_kick.py)。
//
// ui.ps1 / scripts\build.ps1 が core.cs の後ろにつなげて一緒にコンパイルする。using は core.cs のもの (C# 5)。
// どちらも scripts\run.ps1 が別プロセス (VClovaDesk.exe --audio-bridge / --qemu-kick) として起動する。
namespace ClovaEmu
{
    /// <summary>
    /// ゲストの仮想サウンドカード emusnd の PCM (S16LE / 48kHz / ステレオ) を、QEMU の virtio-serial ポート
    /// (TCP、127.0.0.1:port) から Windows の既定の再生デバイスへ流す。mic のときは既定の録音デバイスの音を
    /// port+1 へ送る。状態は log (work\audio_bridge.log、管理 GUI が表示) に書く。
    /// </summary>
    public class AudioBridge
    {
        const int Rate = 48000, Channels = 2, Bits = 16, Frame = Channels * Bits / 8;
        const int Chunk = Rate / 100 * Frame;   // 10 ms
        const int OutBuffers = 32;              // これ以上たまったら (320 ms) 新しいデータを捨てる
        const int OutCushion = 6;               // 再生開始 / アンダーラン後に入れる無音 (60 ms)
        const int InBuffers = 8;
        const uint WaveMapper = 0xFFFFFFFF;
        const int WhdrDone = 1, WhdrInqueue = 16;

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct WaveFormat { public ushort Tag, Channels; public uint Rate, AvgBytes; public ushort BlockAlign, Bits, Size; }

        [StructLayout(LayoutKind.Sequential)]
        struct WaveHdr { public IntPtr Data; public uint Length, Recorded; public IntPtr User; public uint Flags, Loops; public IntPtr Next, Reserved; }

        [DllImport("winmm.dll")] static extern uint waveOutOpen(out IntPtr h, uint dev, ref WaveFormat f, IntPtr cb, IntPtr inst, uint flags);
        [DllImport("winmm.dll")] static extern uint waveOutPrepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutUnprepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutWrite(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveOutReset(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveOutClose(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveInOpen(out IntPtr h, uint dev, ref WaveFormat f, IntPtr cb, IntPtr inst, uint flags);
        [DllImport("winmm.dll")] static extern uint waveInPrepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveInUnprepareHeader(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveInAddBuffer(IntPtr h, IntPtr hdr, uint size);
        [DllImport("winmm.dll")] static extern uint waveInStart(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveInReset(IntPtr h);
        [DllImport("winmm.dll")] static extern uint waveInClose(IntPtr h);

        static readonly uint HdrSize = (uint)Marshal.SizeOf(typeof(WaveHdr));
        static readonly int FlagsOff = (int)Marshal.OffsetOf(typeof(WaveHdr), "Flags");
        static readonly int RecordedOff = (int)Marshal.OffsetOf(typeof(WaveHdr), "Recorded");

        readonly int port;
        readonly bool mic;
        readonly string logPath;
        readonly object logLock = new object();
        volatile bool stop;
        long outBytes, inBytes, outDropped;
        int outPeak;

        public AudioBridge(int port, bool mic, string logPath) { this.port = port; this.mic = mic; this.logPath = logPath; }

        /// <summary>parentPid (0 以外) のプロセスが終わるまで動く。</summary>
        public void Run(int parentPid)
        {
            if (logPath != null) File.WriteAllText(logPath, "");
            Process parent = null;
            if (parentPid != 0) { try { parent = Process.GetProcessById(parentPid); } catch (ArgumentException) { return; } }
            List<Thread> threads = new List<Thread>();
            threads.Add(new Thread(Playback));
            if (mic) threads.Add(new Thread(Capture));
            foreach (Thread t in threads) { t.IsBackground = true; t.Start(); }
            long lastOut = 0, lastIn = 0, lastDrop = 0;
            for (int n = 1; !stop; n++)
            {
                Thread.Sleep(1000);
                if (parent != null && parent.HasExited) break;
                if (n % 5 != 0) continue;
                long dOut = Interlocked.Read(ref outBytes) - lastOut, dIn = Interlocked.Read(ref inBytes) - lastIn, drop = Interlocked.Read(ref outDropped);
                if (dOut != 0 || dIn != 0 || drop != lastDrop)
                    Log(string.Format("stats: playback {0:0}% of realtime, peak {1}, dropped {2} chunks, mic {3:0}%",
                        dOut / 5.0 / (Rate * Frame) * 100, outPeak, drop - lastDrop, dIn / 5.0 / (Rate * Frame) * 100));
                lastOut += dOut; lastIn += dIn; lastDrop = drop;
                outPeak = 0;
            }
            stop = true;
            foreach (Thread t in threads) t.Join(3000);
        }

        void Log(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss ") + msg;
            lock (logLock)
            {
                if (logPath != null) { try { File.AppendAllText(logPath, line + "\n"); } catch (IOException) { } }
                else Console.WriteLine(line);
            }
        }

        static WaveFormat Format()
        {
            WaveFormat f = new WaveFormat();
            f.Tag = 1; f.Channels = Channels; f.Rate = Rate; f.AvgBytes = Rate * Frame; f.BlockAlign = Frame; f.Bits = Bits;
            return f;
        }

        /// <summary>QEMU 側 (server) へ接続できるまで待つ。</summary>
        TcpClient Connect(int p)
        {
            while (!stop)
            {
                TcpClient c = new TcpClient();
                try
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", p, null, null);
                    if (ar.AsyncWaitHandle.WaitOne(2000)) { c.EndConnect(ar); c.NoDelay = true; return c; }
                }
                catch (SocketException) { }
                c.Close();
                Thread.Sleep(1000);
            }
            return null;
        }

        /// <summary>WAVEHDR とデータ領域。キューに入っている間は動かせないので、どちらもアンマネージドに置く。</summary>
        class Pool : IDisposable
        {
            public IntPtr[] Hdr, Data;
            public Pool(int count)
            {
                Hdr = new IntPtr[count];
                Data = new IntPtr[count];
                for (int i = 0; i < count; i++)
                {
                    Data[i] = Marshal.AllocHGlobal(Chunk);
                    WaveHdr h = new WaveHdr();
                    h.Data = Data[i];
                    h.Length = Chunk;
                    Hdr[i] = Marshal.AllocHGlobal((int)HdrSize);
                    Marshal.StructureToPtr(h, Hdr[i], false);
                }
            }
            public int Flags(int i) { return Marshal.ReadInt32(Hdr[i], FlagsOff); }
            public void SetFlags(int i, int v) { Marshal.WriteInt32(Hdr[i], FlagsOff, v); }
            public void Dispose()
            {
                for (int i = 0; i < Hdr.Length; i++) { Marshal.FreeHGlobal(Hdr[i]); Marshal.FreeHGlobal(Data[i]); }
            }
        }

        static int Peak(byte[] b, int n)
        {
            int m = 0;
            for (int i = 1; i < n; i += 64)         // 上位バイトだけ、間引いて見る
            {
                int v = b[i];
                v = v > 127 ? 256 - v : v;
                if (v > m) m = v;
            }
            return Math.Min(32767, m * 256);
        }

        void Playback()
        {
            byte[] silence = new byte[Chunk];
            while (!stop)
            {
                TcpClient sock = Connect(port);
                if (sock == null) return;
                IntPtr hwo;
                WaveFormat fmt = Format();
                uint rc = waveOutOpen(out hwo, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (rc != 0)
                {
                    Log("playback: waveOutOpen failed (" + rc + "); no playback device? retry in 5 s");
                    sock.Close();
                    Thread.Sleep(5000);
                    continue;
                }
                Log("playback: connected to 127.0.0.1:" + port);
                using (Pool pool = new Pool(OutBuffers))
                {
                    for (int i = 0; i < OutBuffers; i++) waveOutPrepareHeader(hwo, pool.Hdr[i], HdrSize);
                    Action<byte[], int> submit = null;
                    submit = delegate(byte[] buf, int off)
                    {
                        int queued = 0;
                        for (int i = 0; i < OutBuffers; i++) if ((pool.Flags(i) & WhdrInqueue) != 0) queued++;
                        if (queued == 0 && buf != silence)          // 開始 / アンダーラン: 少し無音を先に入れる
                            for (int k = 0; k < OutCushion; k++) submit(silence, 0);
                        for (int i = 0; i < OutBuffers; i++)
                        {
                            if ((pool.Flags(i) & WhdrInqueue) != 0) continue;
                            Marshal.Copy(buf, off, pool.Data[i], Chunk);
                            pool.SetFlags(i, pool.Flags(i) & ~WhdrDone);
                            waveOutWrite(hwo, pool.Hdr[i], HdrSize);
                            return;
                        }
                        Interlocked.Increment(ref outDropped);      // 空きがない: 320 ms 遅れているので捨てる
                    };
                    byte[] pending = new byte[Chunk * 64];
                    int have = 0;
                    try
                    {
                        NetworkStream s = sock.GetStream();
                        s.ReadTimeout = 1000;
                        byte[] rbuf = new byte[65536];
                        while (!stop)
                        {
                            int n;
                            try { n = s.Read(rbuf, 0, rbuf.Length); }
                            catch (IOException e)
                            {
                                SocketException se = e.InnerException as SocketException;
                                if (se != null && se.SocketErrorCode == SocketError.TimedOut) continue;
                                break;
                            }
                            if (n <= 0) break;
                            Interlocked.Add(ref outBytes, n);
                            outPeak = Math.Max(outPeak, Peak(rbuf, n));
                            if (have + n > pending.Length) Array.Resize(ref pending, have + n);
                            Buffer.BlockCopy(rbuf, 0, pending, have, n);
                            have += n;
                            int used = 0;
                            while (have - used >= Chunk) { submit(pending, used); used += Chunk; }
                            Buffer.BlockCopy(pending, used, pending, 0, have - used);
                            have -= used;
                        }
                    }
                    catch (Exception) { }
                    Log("playback: disconnected");
                    waveOutReset(hwo);
                    for (int i = 0; i < OutBuffers; i++) waveOutUnprepareHeader(hwo, pool.Hdr[i], HdrSize);
                    waveOutClose(hwo);
                }
                sock.Close();
                Thread.Sleep(1000);
            }
        }

        void Capture()
        {
            while (!stop)
            {
                TcpClient sock = Connect(port + 1);
                if (sock == null) return;
                IntPtr hwi;
                WaveFormat fmt = Format();
                uint rc = waveInOpen(out hwi, WaveMapper, ref fmt, IntPtr.Zero, IntPtr.Zero, 0);
                if (rc != 0)
                {
                    Log("mic: waveInOpen failed (" + rc + "); no recording device? retry in 5 s");
                    sock.Close();
                    Thread.Sleep(5000);
                    continue;
                }
                Log("mic: connected to 127.0.0.1:" + (port + 1));
                using (Pool pool = new Pool(InBuffers))
                {
                    for (int i = 0; i < InBuffers; i++) { waveInPrepareHeader(hwi, pool.Hdr[i], HdrSize); waveInAddBuffer(hwi, pool.Hdr[i], HdrSize); }
                    waveInStart(hwi);
                    byte[] buf = new byte[Chunk];
                    int next = 0;
                    try
                    {
                        NetworkStream s = sock.GetStream();
                        while (!stop)
                        {
                            if ((pool.Flags(next) & WhdrDone) == 0) { Thread.Sleep(3); continue; }
                            int n = Marshal.ReadInt32(pool.Hdr[next], RecordedOff);
                            Marshal.Copy(pool.Data[next], buf, 0, n);
                            s.Write(buf, 0, n);
                            Interlocked.Add(ref inBytes, n);
                            pool.SetFlags(next, pool.Flags(next) & ~WhdrDone);
                            waveInAddBuffer(hwi, pool.Hdr[next], HdrSize);
                            next = (next + 1) % InBuffers;
                        }
                    }
                    catch (Exception) { }
                    Log("mic: disconnected");
                    waveInReset(hwi);
                    for (int i = 0; i < InBuffers; i++) waveInUnprepareHeader(hwi, pool.Hdr[i], HdrSize);
                    waveInClose(hwi);
                }
                sock.Close();
                Thread.Sleep(1000);
            }
        }
    }

    /// <summary>
    /// QEMU を -S (一時停止) で起動した直後に、ポインタ (タブレット) を QMP 経由で先に有効化してから実行を始める。
    /// SDL 表示 (scripts\run.ps1 -Display window) のときだけ使う。ゲストがタブレットを有効化した瞬間に
    /// マウスがウィンドウ上にあると、SDL のタイトル書き換えと vCPU のロックが互いを待って止まるため。
    /// </summary>
    public static class QemuKick
    {
        public static int Run(int port, int timeoutSec, string logPath)
        {
            DateTime end = DateTime.Now.AddSeconds(timeoutSec);
            Exception err = null;
            while (DateTime.Now < end)
            {
                try { Session(port, logPath); return 0; }
                catch (Exception e) { err = e; Thread.Sleep(200); }
            }
            Log(logPath, "gave up: " + (err == null ? "timeout" : err.Message));
            return 1;
        }

        static void Log(string logPath, string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss ") + msg;
            if (logPath == null) { Console.WriteLine(line); return; }
            try { File.AppendAllText(logPath, line + "\n"); } catch (IOException) { }
        }

        static void Session(int port, string logPath)
        {
            using (TcpClient c = new TcpClient("127.0.0.1", port))
            {
                c.ReceiveTimeout = 10000;
                NetworkStream ns = c.GetStream();
                StreamReader rd = new StreamReader(ns, new UTF8Encoding(false));
                StreamWriter wr = new StreamWriter(ns, new UTF8Encoding(false));
                wr.NewLine = "\n";
                if (rd.ReadLine() == null) throw new IOException("no greeting");
                JavaScriptSerializer js = new JavaScriptSerializer();
                Func<string, Dictionary<string, object>, Dictionary<string, object>> call = delegate(string exec, Dictionary<string, object> args)
                {
                    Dictionary<string, object> o = new Dictionary<string, object>();
                    o["execute"] = exec;
                    if (args != null) o["arguments"] = args;
                    wr.WriteLine(js.Serialize(o));
                    wr.Flush();
                    while (true)
                    {
                        string line = rd.ReadLine();
                        if (line == null) throw new IOException("QMP connection closed");
                        Dictionary<string, object> resp = js.Deserialize<Dictionary<string, object>>(line);
                        if (resp.ContainsKey("return") || resp.ContainsKey("error")) return resp;
                    }
                };
                Func<string, Dictionary<string, object>> hmp = delegate(string cmd)
                {
                    Dictionary<string, object> a = new Dictionary<string, object>();
                    a["command-line"] = cmd;
                    return call("human-monitor-command", a);
                };
                call("qmp_capabilities", null);
                try
                {
                    object ret;
                    string mice = hmp("info mice").TryGetValue("return", out ret) ? ret as string ?? "" : "";
                    List<string[]> ids = new List<string[]>();
                    foreach (Match m in Regex.Matches(mice, @"Mouse #(\d+): ([^\r\n]*)")) ids.Add(new string[] { m.Groups[1].Value, m.Groups[2].Value });
                    // 絶対座標のデバイス (タブレット) を最後に有効化して、それが「現在のマウス」になるようにする
                    List<string[]> ordered = new List<string[]>();
                    foreach (string[] m in ids) if (!m[1].Contains("absolute")) ordered.Add(m);
                    foreach (string[] m in ids) if (m[1].Contains("absolute")) ordered.Add(m);
                    foreach (string[] m in ordered)
                    {
                        Dictionary<string, object> resp = hmp("mouse_set " + m[0]);
                        Log(logPath, "mouse_set " + m[0] + " (" + m[1].Trim() + "): " + js.Serialize(resp.ContainsKey("return") ? resp["return"] : resp["error"]));
                    }
                    if (ids.Count == 0) Log(logPath, "no pointer device found: " + mice);
                }
                finally
                {
                    Log(logPath, "cont: " + js.Serialize(call("cont", null)));      // 何があってもゲストは必ず走らせる
                }
            }
        }
    }
}
