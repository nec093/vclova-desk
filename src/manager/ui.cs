// Clova Desk エミュレータ マネージャ (WPF 版): ウィンドウ、端末の画面、起動 / 停止。
//
// ui.ps1 が core.cs などの後ろにつなげて一緒にコンパイルする。QMP / シリアル / ログの読み取り / BLE は
// そちらのクラスをそのまま使う。画面の配置は ui.xaml、各パネルの中身は ui_panels.cs と ui_log.cs。C# 5 までの構文で書くこと。
//
// 端末の画面は QEMU の VNC (127.0.0.1:5957、run.ps1 -Display vnc) から変化した部分だけ受け取る。
// VNC なしで動いている QEMU につないだときは、QMP の screendump を 1 秒ごとに読む。
namespace ClovaEmu.Wpf
{
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Input;
    using System.Windows.Interop;
    using System.Windows.Markup;
    using System.Windows.Media;
    using System.Windows.Media.Effects;
    using System.Windows.Media.Imaging;
    using System.Windows.Threading;
    using Rectangle = System.Windows.Shapes.Rectangle;
    using Path = System.IO.Path;

    public static class UiProgram
    {
        /// <summary>画面の配置。VClovaDesk.exe は埋め込んだもの、ui.ps1 から開いたときは src\manager\ui.xaml。</summary>
        static Stream UiXaml(string root)
        {
            Stream s = typeof(UiProgram).Assembly.GetManifestResourceStream("ui.xaml");
            return s ?? File.OpenRead(Path.Combine(root, "src\\manager\\ui.xaml"));
        }

        /// <param name="shotDir">null 以外なら、各状態の画像をそのフォルダに保存して終わる (表示の確認用)。</param>
        public static void Run(string root, string shotDir)
        {
            // 裏のスレッドの例外はダイアログも出ずにプロセスごと終わるので、記録を残す
            AppDomain.CurrentDomain.UnhandledException += delegate(object s, UnhandledExceptionEventArgs e)
            {
                try { File.AppendAllText(Path.Combine(root, "work\\ui_error.log"), DateTime.Now + " " + e.ExceptionObject + "\r\n\r\n"); } catch (Exception) { }
            };
            Application app = new Application();
            Window w;
            using (Stream f = UiXaml(root)) w = (Window)XamlReader.Load(f);
            new Ui(root, w, shotDir);
            app.Run(w);
        }
    }

    // ------------------------------------------------------------------ VNC (RFB 3.8、無圧縮)
    class VncClient
    {
        /// <summary>届いた変化 (画素 BGRX、幅、高さ、変化した範囲)。読み取りスレッドから呼ばれ、戻るまで次を要求しない。</summary>
        public Action<byte[], int, int, Int32Rect> Frame;
        public Func<bool> Paused;
        public volatile bool Connected;

        TcpClient tcp;
        NetworkStream s;
        readonly object writeLock = new object();
        byte[] pixels = new byte[0];
        int w, h;

        /// <summary>つないで、切れるまで受信し続ける。つながらなければすぐ戻る。</summary>
        public void Run(int port)
        {
            tcp = new TcpClient();
            try
            {
                IAsyncResult ar = tcp.BeginConnect("127.0.0.1", port, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(500)) return;
                tcp.EndConnect(ar);
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 5000;
                s = tcp.GetStream();
                Read(12);
                Send(Encoding.ASCII.GetBytes("RFB 003.008\n"));
                byte[] types = Read(Read(1)[0]);
                if (Array.IndexOf(types, (byte)1) < 0) throw new IOException("VNC: 認証なしの接続が許可されていません");
                Send(new byte[] { 1 });
                if (U32(Read(4), 0) != 0) throw new IOException("VNC: 接続を拒否されました");
                Send(new byte[] { 1 });                         // 他の接続と共有
                byte[] init = Read(24);
                Read((int)U32(init, 20));
                Resize(U16(init, 0), U16(init, 2));
                Send(new byte[] { 0, 0, 0, 0, 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });      // BGRX
                Send(new byte[] { 2, 0, 0, 2, 0, 0, 0, 0, 0xff, 0xff, 0xff, 0x21 });                            // Raw, DesktopSize
                tcp.ReceiveTimeout = 0;                         // 画面が止まっている間は何も届かない
                Connected = true;
                Request(false);
                while (true) Message();
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (ObjectDisposedException) { }
            finally
            {
                Connected = false;
                tcp.Close();
            }
        }

        public void Close()
        {
            TcpClient c = tcp;
            if (c != null) c.Close();
        }

        public void Pointer(int x, int y, bool down)
        {
            x = Math.Max(0, Math.Min(w - 1, x));
            y = Math.Max(0, Math.Min(h - 1, y));
            try { Send(new byte[] { 5, (byte)(down ? 1 : 0), (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y }); }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        void Message()
        {
            int type = Read(1)[0];
            if (type == 0)
            {
                int n = U16(Read(3), 1);
                int x0 = int.MaxValue, y0 = int.MaxValue, x1 = 0, y1 = 0;
                bool resized = false;
                for (int i = 0; i < n; i++)
                {
                    byte[] r = Read(12);
                    int x = U16(r, 0), y = U16(r, 2), rw = U16(r, 4), rh = U16(r, 6), enc = (int)U32(r, 8);
                    if (enc == -223) { Resize(rw, rh); resized = true; x0 = y0 = int.MaxValue; x1 = y1 = 0; continue; }
                    if (enc != 0 || x + rw > w || y + rh > h) throw new IOException("VNC: 想定外のデータ");
                    for (int row = 0; row < rh; row++) ReadInto(pixels, ((y + row) * w + x) * 4, rw * 4);
                    if (rw == 0 || rh == 0) continue;
                    x0 = Math.Min(x0, x); y0 = Math.Min(y0, y); x1 = Math.Max(x1, x + rw); y1 = Math.Max(y1, y + rh);
                }
                if (x1 > 0) Frame(pixels, w, h, new Int32Rect(x0, y0, x1 - x0, y1 - y0));
                while (Paused()) Thread.Sleep(100);
                Request(!resized);
            }
            else if (type == 1) Read(U16(Read(5), 3) * 6);
            else if (type == 3) Read((int)U32(Read(7), 3));
            else if (type != 2) throw new IOException("VNC: 想定外のメッセージ");
        }

        void Resize(int nw, int nh)
        {
            w = nw;
            h = nh;
            pixels = new byte[w * h * 4];
        }

        void Request(bool incremental)
        {
            Send(new byte[] { 3, (byte)(incremental ? 1 : 0), 0, 0, 0, 0, (byte)(w >> 8), (byte)w, (byte)(h >> 8), (byte)h });
        }

        void Send(byte[] b)
        {
            NetworkStream n = s;
            if (n == null) return;
            lock (writeLock) n.Write(b, 0, b.Length);
        }

        byte[] Read(int n)
        {
            byte[] b = new byte[n];
            ReadInto(b, 0, n);
            return b;
        }

        void ReadInto(byte[] b, int off, int n)
        {
            while (n > 0)
            {
                int k = s.Read(b, off, n);
                if (k <= 0) throw new IOException("VNC: 切断");
                off += k;
                n -= k;
            }
        }

        static int U16(byte[] b, int o) { return b[o] << 8 | b[o + 1]; }
        static uint U32(byte[] b, int o) { return (uint)b[o] << 24 | (uint)b[o + 1] << 16 | (uint)b[o + 2] << 8 | b[o + 3]; }
    }

    // ------------------------------------------------------------------ メインウィンドウ
    partial class Ui
    {
        const int VncPort = 5957;
        const double Bars = 92;
        const double Aspect = 1024.0 / 600.0;

        readonly Window win;
        readonly Dispatcher ui;
        readonly string root, work, serialLog, logcatLog, audioLog, apFile, shotDir;
        readonly VncClient vnc = new VncClient();
        readonly DispatcherTimer pump = new DispatcherTimer(DispatcherPriority.Background);
        readonly AutoResetEvent frameDone = new AutoResetEvent(false);

        // 状態
        volatile bool closing, running, minimized;
        bool known, starting, stopping, booted, frameSeen;
        int bootStep;
        string failure, state, forced;
        DateTime startedAt = DateTime.Now;
        double lastBoot = 180;
        WriteableBitmap screen;
        bool touching;
        DateTime lastMove = DateTime.MinValue;

        // 設定
        Dictionary<string, object> conf = new Dictionary<string, object>();

        T F<T>(string name) where T : class { return (T)win.FindName(name); }
        TextBlock Txt(string name) { return F<TextBlock>(name); }
        TextBox Box(string name) { return F<TextBox>(name); }
        static Visibility Vis(bool on) { return on ? Visibility.Visible : Visibility.Collapsed; }
        void Show(string name, bool on) { F<UIElement>(name).Visibility = Vis(on); }
        void Click(string name, Action a) { F<Button>(name).Click += delegate { a(); }; }

        /// <summary>UI スレッドで実行する。閉じたあとは何もしない。</summary>
        void Do(Action a)
        {
            if (!closing) ui.BeginInvoke(a);
        }

        public Ui(string root, Window w, string shotDir)
        {
            this.root = root;
            this.shotDir = shotDir;
            win = w;
            ui = w.Dispatcher;
            work = Path.Combine(root, "work");
            Directory.CreateDirectory(work);
            serialLog = Path.Combine(work, "serial.log");
            logcatLog = Path.Combine(work, "logcat.log");
            audioLog = Path.Combine(work, "audio_bridge.log");
            apFile = Path.Combine(work, "wifi_ap.txt");
            LoadConf();

            win.SourceInitialized += delegate { SetupGlass(); };
            win.StateChanged += delegate
            {
                minimized = win.WindowState == WindowState.Minimized;
                // 最大化すると枠の分だけ画面の外にはみ出すので、内側に寄せる
                F<Grid>("Root").Margin = new Thickness(win.WindowState == WindowState.Maximized ? 7 : 0);
            };
            win.Closing += delegate { closing = true; if (logWin != null) logWin.Close(); SaveConf(); };
            win.Closed += delegate { vnc.Close(); ClosePanels(); };
            win.PreviewKeyDown += OnKey;
            Click("MinButton", delegate { win.WindowState = WindowState.Minimized; });
            Click("MaxButton", delegate { win.WindowState = win.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; });
            Click("CloseButton", win.Close);
            F<System.Windows.Controls.Primitives.Thumb>("SideGrip").DragDelta += delegate(object s, System.Windows.Controls.Primitives.DragDeltaEventArgs e) { DragSide(e.HorizontalChange); };

            BuildPower();
            BuildScreen();
            BuildPanels();
            Refresh();

            Rect area = SystemParameters.WorkArea;
            double sw = Math.Min(900, Math.Min(area.Width - 40, (area.Height - 40 - Bars) * Aspect));
            win.Width = sw;
            win.Height = sw / Aspect + Bars;

            pump.Interval = TimeSpan.FromMilliseconds(150);
            pump.Tick += delegate { Pump(); Tick(); };
            pump.Start();
            Emu.Bg(ProbeLoop);
            Emu.Bg(ScreenLoop);
            if (shotDir != null)
            {
                win.ShowActivated = false;
                win.Topmost = true;
                win.ContentRendered += delegate { Emu.Bg(TakeShots); };
            }
        }

        // ---- 設定の保存 (work\ui.json)
        void LoadConf()
        {
            try { conf = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(work, "ui.json"))) ?? conf; }
            catch (IOException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            lastBoot = Math.Max(10, Get("bootSeconds", 180));
        }

        void SaveConf()
        {
            if (shotDir != null) return;
            try { File.WriteAllText(Path.Combine(work, "ui.json"), new JavaScriptSerializer().Serialize(conf)); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        TV Get<TV>(string key, TV def)
        {
            object v;
            if (!conf.TryGetValue(key, out v) || v == null) return def;
            try { return (TV)Convert.ChangeType(v, typeof(TV)); }
            catch (Exception) { return def; }
        }

        // ---- 透けるウィンドウ (Windows 11 のアクリル)
        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
        [DllImport("user32.dll")]
        static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("user32.dll")]
        static extern int SetWindowLong(IntPtr hwnd, int index, int value);
        [DllImport("user32.dll")]
        static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")]
        static extern IntPtr DefWindowProc(IntPtr hwnd, int msg, IntPtr w, IntPtr l);
        [StructLayout(LayoutKind.Sequential)]
        struct RECT { public int L, T, R, B; }

        IntPtr hwnd;

        double Scale
        {
            get
            {
                PresentationSource p = PresentationSource.FromVisual(win);
                return p == null ? 1 : p.CompositionTarget.TransformToDevice.M11;
            }
        }

        static readonly Brush OpaqueGlass = new SolidColorBrush(Color.FromRgb(0x22, 0x28, 0x2a));

        /// <summary>ウィンドウの背景を透かす。対応していない Windows では false (濃い色で塗ること)。</summary>
        static bool Glass(Window w)
        {
            IntPtr h = new WindowInteropHelper(w).Handle;
            HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor = Colors.Transparent;
            SetWindowLong(h, -16, GetWindowLong(h, -16) & ~0x80000);            // WS_SYSMENU を外し、標準の閉じるボタンなどを描かせない
            int on = 1, acrylic = 3;
            DwmSetWindowAttribute(h, 20, ref on, 4);                            // ダーク
            return DwmSetWindowAttribute(h, 38, ref acrylic, 4) == 0;           // DWMWA_SYSTEMBACKDROP_TYPE
        }

        /// <summary>WM_NCACTIVATE: ほかのウィンドウを使っている間も透けたままにする。</summary>
        static IntPtr KeepActive(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg != 0x0086) return IntPtr.Zero;
            handled = true;
            return DefWindowProc(h, msg, new IntPtr(1), new IntPtr(-1));
        }

        void SetupGlass()
        {
            hwnd = new WindowInteropHelper(win).Handle;
            if (!Glass(win)) F<Grid>("Root").Background = OpaqueGlass;
            HwndSource.FromHwnd(hwnd).AddHook(Hook);
            HwndSource.FromHwnd(hwnd).AddHook(KeepActive);
        }

        double side;            // 横のパネルの幅 (出していなければ 0)
        double grown;           // そのためにウィンドウを広げた量
        double shifted;         // 右端に収めるために左へずらした量
        double gripScreen;      // 大きさを変え始めたときの、端末の画面側の幅

        double SideWidth(string id) { return Math.Max(360, Get("width." + id, id == "log" ? 680.0 : 470.0)); }

        void SetSide(double w)
        {
            side = w;
            F<ColumnDefinition>("PaneColumn").Width = new GridLength(w);
        }

        IntPtr Hook(IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x0231) gripScreen = win.ActualWidth - side;     // WM_ENTERSIZEMOVE
            if (msg == 0x0232)                                          // WM_EXITSIZEMOVE
            {
                shifted = 0;
                if (open != null && side > 0) conf["width." + open] = side;
            }
            if (msg != 0x0214) return IntPtr.Zero;                      // WM_SIZING
            RECT r = (RECT)Marshal.PtrToStructure(l, typeof(RECT));
            double s = Scale, bars = Bars * s;
            int edge = w.ToInt32();
            if (side > 0)
            {
                // パネルが横にあるとき: 右の端はパネルの幅、ほかの端は端末の画面の側を変える。高さは自由
                if (edge != 2 && edge != 5 && edge != 8) return IntPtr.Zero;
                double to = Math.Max(360, (r.R - r.L) / s - gripScreen);
                r.R = r.L + (int)Math.Round((gripScreen + to) * s);
                grown += to - side;
                SetSide(to);
            }
            else if (edge == 3 || edge == 6) r.R = r.L + (int)Math.Round((r.B - r.T - bars) * Aspect);      // 端末の画面の縦横比を保つ
            else
            {
                int height = (int)Math.Round((r.R - r.L) / Aspect + bars);
                if (edge == 4 || edge == 5) r.T = r.B - height; else r.B = r.T + height;
            }
            Marshal.StructureToPtr(r, l, false);
            handled = true;
            return new IntPtr(1);
        }

        /// <summary>パネルと端末の画面の境目を動かす。ウィンドウの大きさは変えない。</summary>
        void DragSide(double dx)
        {
            double to = Math.Max(360, Math.Min(win.ActualWidth - 360, side - dx));
            SetSide(to);
            if (open != null) conf["width." + open] = to;
        }

        /// <summary>横のパネルの分だけウィンドウを広げる / 戻す (to = 0 でなし)。端末の画面の大きさと位置はできるだけ変えない。</summary>
        void Widen(double to)
        {
            if (to == side) return;
            SetSide(to);
            if (win.WindowState != WindowState.Normal) return;
            Rect area = SystemParameters.WorkArea;
            double left = win.Left + shifted, height = win.ActualHeight > 0 ? win.ActualHeight : win.Height;
            double own = (win.ActualWidth > 0 ? win.ActualWidth : win.Width) - grown, width = own + to;
            shifted = 0;
            if (to > 0)
            {
                bool inside = left >= area.Left - 8 && left < area.Right;       // 別のモニターにあるときは動かさない
                if (inside && width > area.Width) width = area.Width;
                double x = inside ? Math.Max(area.Left, Math.Min(left, area.Right - width)) : left;
                shifted = left - x;
                left = x;
            }
            else
            {
                width = Math.Max(win.MinWidth, own);
                height = width / Aspect + Bars;
            }
            grown = width - own;
            if (hwnd == IntPtr.Zero) { win.Width = width; win.Height = height; return; }
            double s = Scale;
            SetWindowPos(hwnd, IntPtr.Zero, (int)Math.Round(left * s), (int)Math.Round(win.Top * s), (int)Math.Round(width * s), (int)Math.Round(height * s), 0x14);
        }

        // ---- 電源
        void BuildPower()
        {
            Click("PowerButton", delegate { Show("PowerMenu", F<UIElement>("PowerMenu").Visibility != Visibility.Visible); });
            Click("RebootButton", delegate { StopEmu(delegate { StartEmu(null); }); });
            Click("StopButton", delegate { StopEmu(null); });
            Click("StartButton", delegate { StartEmu(null); });
            Click("RetryButton", delegate { StartEmu(null); });
            Click("ErrorLogButton", delegate { Open("log", true); });
            Click("SpecButton", delegate { Open("set", true); });
            win.PreviewMouseDown += delegate(object s, MouseButtonEventArgs e)
            {
                DependencyObject d = e.OriginalSource as DependencyObject;
                UIElement menu = F<UIElement>("PowerMenu");
                if (menu.Visibility == Visibility.Visible && !Within(d, menu) && !Within(d, F<UIElement>("PowerButton"))) Show("PowerMenu", false);
            };
        }

        static bool Within(DependencyObject d, DependencyObject parent)
        {
            while (d != null && d != parent) d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d != null;
        }

        /// <param name="wipe">null 以外なら起動時に初期化する (run.ps1 -Wipe)。</param>
        void StartEmu(string wipe)
        {
            if (running || starting) return;
            failure = null;
            string q = "\"";
            StringBuilder a = new StringBuilder();
            a.Append("powershell.exe -NoProfile -ExecutionPolicy Bypass -File ").Append(q).Append(Path.Combine(root, "scripts\\run.ps1")).Append(q);
            a.Append(" -SerialLog ").Append(q).Append(serialLog).Append(q);
            a.Append(" -SerialTcpPort ").Append(Emu.SerialPort).Append(" -QmpPort ").Append(Emu.QmpPort);
            a.Append(" -AudioPort ").Append(Emu.AudioPort).Append(" -AdbPort ").Append(Emu.AdbPort).Append(" -NoLogWindow");
            a.Append(" -Cpus ").Append(Get("cpus", 4)).Append(" -MemoryMB ").Append(Get("memory", 3072));
            a.Append(" -Network ").Append(Get("network", "wifi")).Append(" -Bluetooth ").Append(Get("bluetooth", "netsim"));
            a.Append(" -NetsimHttpPort ").Append(NetsimHttpPort);
            a.Append(Get("display", "vnc") == "window" ? " -Display window" : " -Display vnc -VncPort " + VncPort);
            if (Get("snapshot", false)) a.Append(" -Snapshot");
            // 「起動時にダミーサーバ」が ON のときだけ、Clova の認証 / CIC をダミーサーバへ向ける (既定は本物のサーバ)
            if (Get("server", false)) a.Append(" -DummyServerUrl https://10.0.3.2:").Append(DummyServer.DefaultPort).Append("/");
            if (!Get("audio", true)) a.Append(" -NoAudio");
            if (Get("mic", false)) a.Append(" -Mic");
            if (wipe != null) a.Append(" -Wipe ").Append(wipe);
            string err = Path.Combine(work, "qemu.err");
            a.Append(" > ").Append(q).Append(Path.Combine(work, "qemu.out")).Append(q).Append(" 2> ").Append(q).Append(err).Append(q);
            Process p;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + a + "\"");
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.WorkingDirectory = root;
                p = Process.Start(psi);
                File.WriteAllText(Path.Combine(work, "qemu.launcher.pid"), p.Id.ToString());
            }
            catch (Exception e)
            {
                failure = e.Message;
                Refresh();
                return;
            }
            starting = true;
            ResetBoot();
            startedAt = DateTime.Now;
            Refresh();
            Emu.Bg(delegate
            {
                // QMP が開けば起動できている。その前にスクリプトが終わったら失敗
                while (!closing && !p.HasExited)
                {
                    if (Emu.IsRunning()) return;
                    Thread.Sleep(500);
                }
                string text = "";
                try { text = File.ReadAllText(err, Encoding.Default).Trim(); } catch (IOException) { }
                int cut = text.IndexOf("\r\n   ", StringComparison.Ordinal);        // PowerShell の発生位置の表示は省く
                if (cut > 0) text = text.Substring(0, cut);
                if (text.Length > 600) text = text.Substring(text.Length - 600);
                Do(delegate
                {
                    if (running) return;
                    starting = false;
                    failure = text.Length > 0 ? text : "終了コード " + p.ExitCode;
                    Refresh();
                });
            });
        }

        void StopEmu(Action then)
        {
            Show("PowerMenu", false);
            if (stopping) return;
            stopping = true;
            if (screen != null) F<Image>("Screen").Source = new FormatConvertedBitmap(screen.Clone(), PixelFormats.Gray8, null, 0);
            Refresh();
            Emu.Bg(delegate
            {
                bool alive = true;
                try { Emu.SerialRun("sync", 8); } catch (Exception) { }          // ext4 をきれいに閉じるため、まず書き出す
                try { Emu.Qmp(5000, Emu.Cmd("quit", null)); } catch (Exception) { }
                for (int i = 0; i < 50 && (alive = Emu.IsRunning()); i++) Thread.Sleep(200);
                Do(delegate
                {
                    stopping = false;
                    starting = false;
                    running = alive;
                    if (!alive) ResetBoot();
                    F<Image>("Screen").Source = screen;
                    Refresh();
                    if (!alive && then != null) then();
                });
            });
        }

        void ResetBoot()
        {
            booted = false;
            frameSeen = false;
            bootStep = 0;
            captureOn = captureTried = false;       // 転送の設定は端末と一緒に消える
            ResetRadio();
        }

        void ProbeLoop()
        {
            while (!closing)
            {
                bool r = Emu.IsRunning();
                bool mitm = Listening(9443), gate = Listening(27099);
                Do(delegate { SetRunning(r); SetCapture(mitm, gate); });
                Do(AutoCapture);
                if (r) ConfirmBoot();
                Thread.Sleep(r || starting ? 2000 : 1000);
            }
        }

        DateTime bootAsked = DateTime.MinValue;

        /// <summary>
        /// 起動中は logcat が行を取りこぼすことがあり、「Boot is finished」が届かないと「起動中」のまま進めない。
        /// system_server が動き出した後 (その行も落ちたときは 60 秒後から) は、端末にも直接たずねる。
        /// </summary>
        void ConfirmBoot()
        {
            if (booted || stopping || closing || !known || forced != null || shotDir != null) return;
            if (bootStep < 2 && (DateTime.Now - startedAt).TotalSeconds < 60) return;
            if ((DateTime.UtcNow - bootAsked).TotalSeconds < 5) return;
            string o;
            try { o = Emu.SerialRun("getprop sys.boot_completed", 10); } catch (Exception) { o = ""; }
            bootAsked = DateTime.UtcNow;
            if (!Regex.IsMatch(o, @"(?m)^\s*1\s*$")) return;
            Do(delegate
            {
                if (booted || stopping || !running) return;
                booted = true;
                Refresh();
            });
        }

        static bool Listening(int port)
        {
            try
            {
                using (TcpClient c = new TcpClient())
                {
                    IAsyncResult ar = c.BeginConnect("127.0.0.1", port, null, null);
                    return ar.AsyncWaitHandle.WaitOne(300) && c.Connected;
                }
            }
            catch (Exception) { return false; }
        }

        void SetRunning(bool r)
        {
            if (stopping) return;
            bool attach = r && !running && !starting;
            if (r) starting = false;
            else if (running) ResetBoot();
            running = r;
            if (attach)
            {
                // こちらで起動していない QEMU: 開始時刻はプロセスから、起動が済んでいるかはログ全体から
                known = false;
                failure = null;
                Emu.Bg(ScanLogcat);
            }
            else if (!r) known = true;
            Refresh();
        }

        /// <summary>この QMP ポートで動いている QEMU の開始時刻。検証用など別の QEMU があっても取り違えない。</summary>
        static DateTime? QemuStart()
        {
            try
            {
                using (System.Management.ManagementObjectSearcher q = new System.Management.ManagementObjectSearcher(
                    "SELECT CreationDate, CommandLine FROM Win32_Process WHERE Name = 'qemu-system-aarch64.exe'"))
                foreach (System.Management.ManagementBaseObject p in q.Get())
                    if (Convert.ToString(p["CommandLine"]).Contains("tcp:127.0.0.1:" + Emu.QmpPort + ","))
                        return System.Management.ManagementDateTimeConverter.ToDateTime((string)p["CreationDate"]);
            }
            catch (Exception) { }
            return null;
        }

        void ScanLogcat()
        {
            DateTime? began = QemuStart();
            List<string> lines = new List<string>();
            try
            {
                using (FileStream f = new FileStream(logcatLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader r = new StreamReader(f, Encoding.UTF8))
                {
                    string line;
                    while ((line = r.ReadLine()) != null) if (Tracked.IsMatch(line)) lines.Add(line);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Do(delegate
            {
                if (began != null) startedAt = began.Value;
                foreach (string l in lines) Track(l);
                if ((DateTime.Now - startedAt).TotalMinutes > 15) booted = true;        // 古い行が流れて判定できないとき
                known = true;
                Refresh();
            });
        }

        static readonly Regex Tracked = new Regex("Boot is finished|Entered the Android system server|MESSAGE_BLUETOOTH_STATE_CHANGE|wlan0: CTRL-EVENT-|WifiService: setWifiEnabled", RegexOptions.Compiled);
        static readonly Regex BootMs = new Regex(@"Boot is finished \((\d+) ms\)", RegexOptions.Compiled);

        /// <summary>logcat の 1 行から起動の進み具合と無線の状態を拾う。</summary>
        void Track(string line)
        {
            if (bootStep < 1) bootStep = 1;
            if (!Tracked.IsMatch(line)) return;
            if (line.Contains("Entered the Android system server")) bootStep = 2;
            else if (line.Contains("Boot is finished"))
            {
                booted = true;
                Match m = BootMs.Match(line);
                if (m.Success) conf["bootSeconds"] = lastBoot = double.Parse(m.Groups[1].Value) / 1000;
            }
            else TrackRadio(line);
        }

        static string Clock(double sec)
        {
            int n = Math.Max(0, (int)sec);
            return n >= 3600 ? (n / 3600) + ":" + (n / 60 % 60).ToString("00") + ":" + (n % 60).ToString("00") : (n / 60) + ":" + (n % 60).ToString("00");
        }

        /// <summary>今の状態を画面に出す。</summary>
        void Refresh()
        {
            string s = forced != null ? forced : stopping ? "stop" : running ? (!known ? "wait" : booted ? "run" : "boot")
                : starting ? "boot" : failure != null ? "error" : known ? "off" : "wait";
            if (s == "run" || s == "boot") known = true;
            state = s;
            Txt("StateText").Text = s == "run" ? "動作中" : s == "boot" ? "起動中" : s == "stop" ? "停止処理中" : s == "wait" ? "確認中" : "停止中";
            bool live = s == "run" || s == "boot" || s == "wait";
            F<Button>("PowerButton").IsHitTestVisible = s == "run" || s == "boot";
            if (!F<Button>("PowerButton").IsHitTestVisible) Show("PowerMenu", false);
            bool veil = s == "off" || s == "error" || (s == "boot" && !frameSeen);
            Show("Veil", veil);
            Show("OffView", s == "off");
            Show("BootView", s == "boot");
            Show("ErrorView", s == "error");
            Show("Dim", s == "stop");
            Show("BootLine", s == "boot");
            F<Image>("Screen").Visibility = veil ? Visibility.Hidden : Visibility.Visible;
            if (s == "error") Box("ErrorText").Text = failure ?? "";
            foreach (UIElement k in F<StackPanel>("Keys").Children) k.IsEnabled = live && s != "wait";
            F<Button>("SpecButton").Content = Get("cpus", 4) + " CPU      " + Get("memory", 3072) + " MB      " + Get("network", "wifi") + "      " + Get("bluetooth", "netsim");
            RefreshRadio();
            Tick();
        }

        void Tick()
        {
            double sec = (DateTime.Now - startedAt).TotalSeconds;
            Txt("UpText").Text = state == "run" || (state == "boot" && frameSeen) ? Clock(sec) : "";
            if (state != "boot") return;
            Txt("BootTime").Text = Clock(sec);
            UIElementCollection steps = F<StackPanel>("BootSteps").Children;
            for (int i = 0; i < steps.Count; i++) steps[i].Opacity = i <= bootStep ? 1 : 0.4;
            F<Border>("BootLine").Width = F<Grid>("ScreenArea").ActualWidth * Math.Min(1, sec / lastBoot);
        }

        // ---- 端末の画面
        void BuildScreen()
        {
            Grid area = F<Grid>("ScreenArea");
            Image img = F<Image>("Screen");
            area.MouseDown += delegate(object s, MouseButtonEventArgs e)
            {
                if (open != null && !Docked)          // 重ねたパネルは画面を押すと消える。この押下は端末へ送らない
                {
                    Open(open, false);
                    return;
                }
                if (!img.IsMouseOver || img.Visibility != Visibility.Visible) return;
                if (e.ChangedButton == MouseButton.Right) Emu.SendKey("ac_back");
                else if (e.ChangedButton == MouseButton.Middle) Emu.SendKey("ac_home");
                else if (e.ChangedButton == MouseButton.Left)
                {
                    touching = true;
                    area.CaptureMouse();
                    Touch(e.GetPosition(img), 1);
                }
            };
            area.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (!touching || (DateTime.UtcNow - lastMove).TotalMilliseconds < (vnc.Connected ? 12 : 30)) return;
                lastMove = DateTime.UtcNow;
                Touch(e.GetPosition(img), -1);
            };
            area.MouseUp += delegate(object s, MouseButtonEventArgs e)
            {
                if (e.ChangedButton != MouseButton.Left) return;
                if (touching)
                {
                    touching = false;
                    Touch(e.GetPosition(img), 0);
                    area.ReleaseMouseCapture();
                }
            };
            area.LostMouseCapture += delegate
            {
                if (!touching) return;
                touching = false;
                Touch(Mouse.GetPosition(img), 0);
            };
            img.SizeChanged += delegate { UpdateBlur(); };

            string[] names = { "Back", "Home", "Menu", "Vol −", "Vol +", "Mute", "Power" };
            string[] codes = { "ac_back", "ac_home", "menu", "volumedown", "volumeup", "audiomute", "power" };
            for (int i = 0; i < names.Length; i++)
            {
                string code = codes[i];
                Button b = new Button();
                b.Content = names[i];
                b.Padding = new Thickness(12, 0, 12, 0);
                b.Focusable = false;
                b.Click += delegate { Emu.SendKey(code); };
                F<StackPanel>("Keys").Children.Add(b);
            }
        }

        /// <param name="down">1 = 触れた、0 = 離した、-1 = 動いた</param>
        void Touch(Point p, int down)
        {
            Image img = F<Image>("Screen");
            if (img.ActualWidth < 1 || screen == null) return;
            double x = p.X / img.ActualWidth, y = p.Y / img.ActualHeight;
            if (vnc.Connected) vnc.Pointer((int)(x * screen.PixelWidth), (int)(y * screen.PixelHeight), down != 0);
            else Emu.SendTouch((int)(x * Emu.ScreenW), (int)(y * Emu.ScreenH), down);
        }

        void ScreenLoop()
        {
            vnc.Paused = delegate { return minimized && !closing; };
            vnc.Frame = delegate(byte[] px, int w, int h, Int32Rect r)
            {
                if (closing) return;
                frameDone.Reset();
                ui.BeginInvoke((Action)delegate
                {
                    try { Draw(px, w, h, r); }
                    finally { frameDone.Set(); }
                }, DispatcherPriority.Render);
                frameDone.WaitOne(2000);
            };
            string png = Path.Combine(work, "ui_preview.png");
            while (!closing)
            {
                vnc.Run(VncPort);               // つながっている間は戻らない
                if (closing) return;
                if (running && !minimized && !stopping)
                {
                    try
                    {
                        if (Emu.Screendump(png) == null)
                        {
                            // WPF の画像部品は裏のスレッドで作ると終了時に問題を起こすので、GDI+ で読む
                            using (MemoryStream ms = new MemoryStream(File.ReadAllBytes(png)))
                            using (System.Drawing.Bitmap b = new System.Drawing.Bitmap(ms))
                            {
                                int w = b.Width, h = b.Height;
                                byte[] px = new byte[w * h * 4];
                                System.Drawing.Imaging.BitmapData d = b.LockBits(new System.Drawing.Rectangle(0, 0, w, h),
                                    System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
                                Marshal.Copy(d.Scan0, px, 0, px.Length);
                                b.UnlockBits(d);
                                vnc.Frame(px, w, h, new Int32Rect(0, 0, w, h));
                            }
                        }
                    }
                    catch (Exception) { }
                }
                Thread.Sleep(700);
            }
        }

        void Draw(byte[] px, int w, int h, Int32Rect r)
        {
            if (screen == null || screen.PixelWidth != w || screen.PixelHeight != h)
            {
                screen = new WriteableBitmap(w, h, 96, 96, PixelFormats.Bgr32, null);
                r = new Int32Rect(0, 0, w, h);
                if (!stopping) F<Image>("Screen").Source = screen;
                UpdateBlur();
            }
            screen.WritePixels(r, px, w * 4, r.X, r.Y);
            // 起動中は、端末が何か描くまで経過時間を出しておく (QEMU の初期表示は大きさが違う)
            if (!frameSeen && w == Emu.ScreenW && h == Emu.ScreenH)
            {
                int lit = 0;
                for (int i = 0; i + 2 < px.Length; i += 4 * 997) if (px[i] + px[i + 1] + px[i + 2] > 120) lit++;
                if (lit > 2)
                {
                    frameSeen = true;
                    Refresh();
                }
            }
        }

        // ---- 表示の確認用
        void TakeShots()
        {
            Directory.CreateDirectory(shotDir);
            for (int i = 0; i < 100 && (screen == null || !known); i++) Thread.Sleep(100);
            Action<string, Action> shot = delegate(string name, Action prepare)
            {
                ui.Invoke(prepare);
                Thread.Sleep(500);
                ui.Invoke((Action)delegate
                {
                    Window v = logWin ?? win;
                    double s = Scale;
                    int w = (int)(v.ActualWidth * s), h = (int)(v.ActualHeight * s);
                    using (System.Drawing.Bitmap b = new System.Drawing.Bitmap(w, h))
                    using (System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(b))
                    {
                        g.CopyFromScreen((int)(v.Left * s), (int)(v.Top * s), 0, 0, new System.Drawing.Size(w, h));
                        b.Save(Path.Combine(shotDir, name + ".png"));
                    }
                });
            };
            shot("run", delegate { });
            foreach (string id in new string[] { "ops", "log", "setup", "shell", "set" })
            {
                string k = id;
                shot(k, delegate { Open(k, true); });
            }
            shot("http", delegate { Open("log", true); PickLog("Frida"); picked = kept["Frida"].Count > 0 ? kept["Frida"][kept["Frida"].Count - 1].Http : null; ShowPicked(); });
            shot("log-search", delegate { PickLog("logcat"); Show("SearchBar", true); Box("SearchBox").Text = "SIGNAL_POLL"; log.Find(-1); });
            ContextMenu menu = null;
            shot("log-menu", delegate
            {
                menu = new ContextMenu();
                if (log.Current == null) return;        // ログが 1 行も無い環境 (配布直後など)
                LogMenu(log.Current, menu);
                menu.Resources = win.Resources;
                menu.PlacementTarget = log;
                menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
                menu.IsOpen = true;
            });
            shot("log-filter", delegate { menu.IsOpen = false; ShowSearch(false); log.ToEnd(); Box("LogFilter").Text = "-tag:wpa_supplicant"; SetWrap(true); });
            shot("log-wide", delegate { SetWrap(false); DragSide(-200); });
            shot("log-window", Detach);
            shot("log-over", delegate { logWin.Close(); Open("log", true); TogglePin(); });
            shot("off", delegate { Open(open, false); forced = "off"; Refresh(); });
            shot("boot", delegate { forced = "boot"; frameSeen = false; Refresh(); });
            shot("error", delegate { forced = "error"; failure = "not found: images\\emmc.img"; Refresh(); });
            ui.Invoke((Action)win.Close);
        }
    }
}
