// Clova Desk エミュレータ マネージャ (WPF 版): 操作 / セットアップ / シェル / 設定 のパネル。ui.cs の続き。ログは ui_log.cs。
namespace ClovaEmu.Wpf
{
    using System.Collections.ObjectModel;
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Documents;
    using System.Windows.Input;
    using System.Windows.Media;
    using System.Windows.Media.Effects;
    using Rectangle = System.Windows.Shapes.Rectangle;
    using Path = System.IO.Path;

    public class GattItem : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        string value = "";
        public string Handle { get; set; }
        public string Kind { get; set; }
        public string Uuid { get; set; }
        public string Props { get; set; }
        public string Value
        {
            get { return value; }
            set
            {
                this.value = value;
                if (PropertyChanged == null) return;
                PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs("Value"));
                PropertyChanged(this, new System.ComponentModel.PropertyChangedEventArgs("ValueVisible"));
            }
        }
        public Visibility ValueVisible { get { return value.Length == 0 ? Visibility.Collapsed : Visibility.Visible; } }
        internal GattCharacteristic Ch;
        internal int Id;
    }

    partial class Ui
    {
        const int NetsimHttpPort = 7681, HciPort = 6402;
        static readonly string[] PaneIds = { "ops", "log", "setup", "shell", "set" };
        static readonly string[] PaneNames = { "操作", "ログ", "セットアップ", "シェル", "設定" };
        static readonly string[] PaneElements = { "OpsPane", "LogPane", "SetupPane", "ShellPane", "SettingsPane" };

        string open;            // 開いているパネル (ひとつだけ)
        bool Docked { get { return open != null && Pinned(open); } }
        bool Pinned(string id) { return Get("pin." + id, id != "ops" && id != "set"); }

        // ---- 部品
        Style Res(string key) { return (Style)win.FindResource(key); }

        Button Btn(string text, Action a)
        {
            Button b = new Button();
            b.Style = Res("Btn");
            b.Content = text;
            b.Click += delegate { a(); };
            return b;
        }

        /// <summary>並んだ文字から 1 つ選ぶ部品。選択は Select で変える。</summary>
        class Seg
        {
            public readonly StackPanel Panel = new StackPanel();
            readonly string[] values;
            public string Value;

            public Seg(Ui u, string[] values, string[] labels, string value, Action<string> picked)
            {
                this.values = values;
                Panel.Orientation = Orientation.Horizontal;
                Panel.VerticalAlignment = VerticalAlignment.Center;
                for (int i = 0; i < values.Length; i++)
                {
                    string v = values[i];
                    Button b = new Button();
                    b.Style = u.Res("Seg");
                    b.Content = labels[i];
                    b.Click += delegate { picked(v); };
                    Panel.Children.Add(b);
                }
                Select(value);
            }

            public void Select(string v)
            {
                Value = v;
                for (int i = 0; i < values.Length; i++) ((Button)Panel.Children[i]).Tag = values[i] == v ? "on" : null;
            }
        }

        static readonly string[] OnOff = { "on", "off" };
        static readonly string[] OnOffText = { "ON", "OFF" };

        /// <summary>左に名前 (と状態)、右に選択肢の行。</summary>
        TextBlock Row(StackPanel owner, string name, UIElement right)
        {
            Border line = new Border();
            line.Height = 40;
            if (owner.Children.Count > 0) { line.BorderBrush = (Brush)win.FindResource("Hair"); line.BorderThickness = new Thickness(0, 1, 0, 0); }
            DockPanel d = new DockPanel();
            d.LastChildFill = false;
            DockPanel.SetDock(right, Dock.Right);
            ((FrameworkElement)right).Margin = new Thickness(0, 0, -8, 0);
            d.Children.Add(right);
            TextBlock t = new TextBlock();
            t.Text = name;
            t.VerticalAlignment = VerticalAlignment.Center;
            d.Children.Add(t);
            TextBlock s = new TextBlock();
            s.Opacity = 0.65;
            s.Margin = new Thickness(12, 0, 0, 0);
            s.VerticalAlignment = VerticalAlignment.Center;
            d.Children.Add(s);
            line.Child = d;
            owner.Children.Add(line);
            return s;
        }

        // ---- 開閉
        readonly Button[] tabs = new Button[5];
        Run crashCount;
        int crashes;

        void BuildPanels()
        {
            for (int i = 0; i < PaneIds.Length; i++)
            {
                string id = PaneIds[i];
                Button b = id == "set" ? F<Button>("SettingsButton") : new Button();
                tabs[i] = b;
                b.Click += delegate { Open(id, open != id); };
                if (id == "set") continue;
                b.Style = Res("Tab");
                b.ToolTip = "F" + (i + 1);
                TextBlock t = new TextBlock();
                t.Inlines.Add(new Run(PaneNames[i]));
                if (id == "log")
                {
                    crashCount = new Run("");
                    crashCount.Foreground = ErrorBrush;
                    t.Inlines.Add(crashCount);
                }
                b.Content = t;
                F<StackPanel>("Tabs").Children.Add(b);
            }
            Click("PinButton", TogglePin);
            Click("ClearButton", delegate { F<RichTextBox>("ShellOut").Document.Blocks.Clear(); });
            F<Border>("PaneBox").SizeChanged += delegate { UpdateBlur(); };
            BuildOps();
            BuildLog();
            BuildSetup();
            BuildShell();
            BuildSettings();
        }

        void TogglePin()
        {
            if (open == null) return;
            conf["pin." + open] = !Docked;
            Widen(Docked ? SideWidth(open) : 0);
            Layout();
        }

        void Open(string id, bool on)
        {
            if (id == "log" && on && logWin != null) { logWin.Activate(); return; }       // 切り離してあるときはそちらを前へ
            open = on ? id : null;
            Widen(Docked ? SideWidth(open) : 0);
            if (open == "log") { crashes = 0; crashCount.Text = ""; }
            Layout();
            if (open == "shell") Box("ShellInput").Focus();
            if (open == "log" && shotDir == null) log.Focus();
        }

        void Layout()
        {
            Border box = F<Border>("PaneBox");
            box.Visibility = Vis(open != null);
            for (int i = 0; i < PaneIds.Length; i++)
            {
                bool on = PaneIds[i] == open || (PaneIds[i] == "log" && logWin != null);
                tabs[i].Tag = on ? "on" : null;
                Show(PaneElements[i], on);
            }
            Show("LogHead", LogOpen);
            if (open == null) return;
            int at = Array.IndexOf(PaneIds, open);
            Txt("PaneTitle").Text = PaneNames[at];
            Show("PaneTitle", open != "log");
            Show("DetachButton", open == "log");
            Show("SetupState", open == "setup");
            Show("ClearButton", open == "shell");
            bool side = Docked, small = open == "ops" || open == "set";
            F<Rectangle>("PinMark").Fill = side ? Brushes.White : null;
            Grid.SetColumn(box, side ? 1 : 0);
            Grid.SetRow(box, 1);
            Grid.SetRowSpan(box, side ? 2 : 1);
            box.HorizontalAlignment = side ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;
            box.VerticalAlignment = side ? VerticalAlignment.Stretch : VerticalAlignment.Bottom;
            box.Margin = new Thickness(side ? 0 : 12);
            double room = Math.Max(300, F<Grid>("ScreenArea").ActualWidth - 24);
            box.Width = side ? double.NaN : Math.Min(room, small ? 330 : open == "log" ? 760 : 460);
            Show("SideGrip", side);
            box.Height = side || small ? double.NaN : open == "setup" ? Math.Max(380, F<Grid>("ScreenArea").ActualHeight - 24) : 380;
            box.MaxHeight = side ? double.PositiveInfinity : Math.Max(200, F<Grid>("ScreenArea").ActualHeight - 24);
            Border tint = F<Border>("PaneTint");
            tint.Background = new SolidColorBrush(side ? Color.FromArgb(0x40, 0x0a, 0x0d, 0x0e) : Color.FromArgb(0xb8, 0x14, 0x1a, 0x1b));
            tint.BorderThickness = side ? new Thickness(1, 1, 0, 0) : new Thickness(0);
            Show("PaneBlur", !side);
            ui.BeginInvoke((Action)UpdateBlur, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        /// <summary>重ねたパネルの後ろに、端末の画面の同じ場所をぼかして敷く。</summary>
        void UpdateBlur()
        {
            Border box = F<Border>("PaneBox");
            Grid clip = F<Grid>("PaneClip");
            Image img = F<Image>("Screen");
            if (open == null || Docked)
            {
                clip.Clip = null;
                return;
            }
            clip.Clip = new RectangleGeometry(new Rect(0, 0, box.ActualWidth, box.ActualHeight), 6, 6);
            Rectangle r = F<Rectangle>("PaneBlur");
            if (screen == null || img.ActualWidth < 1 || img.Visibility != Visibility.Visible) { r.Fill = null; return; }
            Point p = box.TranslatePoint(new Point(-24, -24), img);
            ImageBrush b = r.Fill as ImageBrush;
            if (b == null || b.ImageSource != screen)
            {
                b = new ImageBrush(screen);
                b.Stretch = Stretch.Fill;
                r.Fill = b;
                BlurEffect e = new BlurEffect();
                e.Radius = 22;
                e.RenderingBias = RenderingBias.Performance;
                r.Effect = e;
            }
            b.Viewbox = new Rect(p.X / img.ActualWidth, p.Y / img.ActualHeight, (box.ActualWidth + 48) / img.ActualWidth, (box.ActualHeight + 48) / img.ActualHeight);
        }

        void OnKey(object sender, KeyEventArgs e)
        {
            if (LogKey(e, sender == logWin)) { e.Handled = true; return; }
            int f = e.Key - Key.F1;
            if (f >= 0 && f < 4) { Open(PaneIds[f], open != PaneIds[f]); e.Handled = true; }
            else if (e.Key == Key.Escape)
            {
                Show("PowerMenu", false);
                if (open != null) Open(open, false);
                e.Handled = true;
            }
        }

        // ------------------------------------------------------------------ 操作
        Seg wifiSeg, apSeg, btSeg;
        TextBlock wifiText, apText, btText;
        string wifiState, btState;

        void BuildOps()
        {
            StackPanel rows = F<StackPanel>("OpsRows");
            wifiSeg = new Seg(this, OnOff, OnOffText, null, delegate(string v)
            {
                wifiSeg.Select(v);
                Serial("svc wifi " + (v == "on" ? "enable" : "disable") + "; sleep 8; echo driver=$(getprop wlan.driver.status); ip -o -4 addr show dev wlan0 2>/dev/null", 40, "");
            });
            wifiText = Row(rows, "Wi-Fi", wifiSeg.Panel);
            apSeg = new Seg(this, OnOff, new string[] { "圏内", "圏外" }, "on", delegate(string v)
            {
                Emu.Bg(delegate
                {
                    string err = null;
                    try { Emu.Hmp("set_link wifinic " + v); }
                    catch (Exception e) { err = e.Message; }
                    Do(delegate { if (err == null) apSeg.Select(v); else Info("AP を切り替えられません: " + err); });
                });
            });
            apText = Row(rows, "AP", apSeg.Panel);
            btSeg = new Seg(this, OnOff, OnOffText, null, delegate(string v)
            {
                btSeg.Select(v);
                // IBluetoothManager: 6 = enable(packageName), 8 = disable(packageName, persist)
                Serial((v == "on" ? "service call bluetooth_manager 6 s16 com.android.shell" : "service call bluetooth_manager 8 s16 com.android.shell i32 1")
                    + " > /dev/null; sleep 15; dumpsys bluetooth_manager 2>&1 | head -n 6", 60, "");
            });
            btText = Row(rows, "Bluetooth", btSeg.Panel);

            WrapPanel a = F<WrapPanel>("OpsActions");
            a.Children.Add(Btn("AP 設定", delegate
            {
                bool show = F<UIElement>("ApEdit").Visibility != Visibility.Visible;
                string ssid, pass;
                ReadAp(out ssid, out pass);
                Box("ApSsid").Text = ssid;
                Box("ApPass").Text = pass;
                Show("ApEdit", show);
            }));
            a.Children.Add(Btn("Clova に登録", delegate
            {
                Serial("sh /emu/ap_ctl.sh join; sleep 25; echo; echo wlan0=$(cat /sys/class/net/wlan0/operstate 2>/dev/null); ip -o -4 addr show dev wlan0 2>/dev/null", 90, "");
            }));
            a.Children.Add(Btn("Wi-Fi 画面", delegate { Serial("am start -a android.net.wifi.PICK_WIFI_NETWORK 2>&1 | tail -n 2", 40, ""); }));
            a.Children.Add(Btn("Bluetooth 画面", delegate { Serial("am start -a android.bluetooth.devicepicker.action.LAUNCH 2>&1 | tail -n 2", 40, ""); }));
            a.Children.Add(Btn("netsim 機器", NetsimDevices));
            a.Children.Add(Btn("PNG 保存", SaveScreenshot));
            a.Children.Add(Btn("Wi-Fi 状態", delegate
            {
                // dumpsys wifi は内部でログ収集まで走らせて重いので使わない
                Serial("sh /emu/ap_ctl.sh status; echo; echo mode=$(getprop emu.net) wifi_on=$(settings get global wifi_on) driver=$(getprop wlan.driver.status) "
                    + "supplicant=$(getprop init.svc.p2p_supplicant) wlan0=$(cat /sys/class/net/wlan0/operstate 2>/dev/null); "
                    + "ip -o -4 addr show dev wlan0 2>/dev/null; ping -c 1 -W 3 10.0.3.2 2>&1 | tail -n 2", 60, "");
            }));
            a.Children.Add(Btn("Bluetooth 状態", delegate
            {
                Serial("dumpsys bluetooth_manager 2>&1 | head -n 6; echo; echo firmware=$(getprop bluetooth.status) hciattach=$(getprop bluetooth.hciattach); "
                    + "P=/sys/module/emubt/parameters; echo controller: host=$(cat $P/host) connected=$(cat $P/connected) in_use=$(cat $P/external)", 40, "");
            }));
            a.Children.Add(Btn("音声状態", delegate
            {
                string tail = "";
                try { tail = ReadTail(audioLog, 900); } catch (IOException) { }
                Serial("cat /proc/asound/cards; cat /proc/asound/card0/pcm0p/sub0/status 2>/dev/null | head -n 3; echo; media volume --stream 3 --get 2>/dev/null | tail -n 1", 40, tail + "\n\n");
            }));
            a.Children.Add(Btn("端末情報", delegate
            {
                Serial("echo model=$(getprop ro.product.model) build=$(getprop ro.build.display.id); echo android=$(getprop ro.build.version.release) kernel=$(uname -r);"
                    + "echo boot_completed=$(getprop sys.boot_completed) gles=$(getprop qemu.gles); echo net=$(getprop emu.net) wlan.driver.status=$(getprop wlan.driver.status);"
                    + "ip -o -4 addr | grep -v ' lo '; echo; cat /proc/asound/cards 2>/dev/null; echo; grep -E 'MemTotal|MemAvailable' /proc/meminfo; uptime", 30, "");
            }));
            Click("ApApply", ApplyAp);
        }

        static string ReadTail(string path, int bytes)
        {
            using (FileStream f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                f.Seek(Math.Max(0, f.Length - bytes), SeekOrigin.Begin);
                byte[] b = new byte[bytes];
                string t = Encoding.UTF8.GetString(b, 0, f.Read(b, 0, b.Length));
                int nl = t.IndexOf('\n');
                return (nl >= 0 ? t.Substring(nl + 1) : t).Trim();
            }
        }

        void Info(string text)
        {
            TextBox t = Box("OpsOut");
            t.Text = text.Trim();
            t.Visibility = Vis(t.Text.Length > 0);
        }

        /// <summary>シリアルの root シェルで実行し、結果を操作パネルに出す。</summary>
        void Serial(string cmd, int timeoutSec, string head)
        {
            Info("実行中…");
            Emu.Bg(delegate
            {
                string o;
                try { o = Emu.SerialRun(cmd, timeoutSec); }
                catch (Exception e) { o = "実行できません: " + e.Message; }
                Do(delegate { Info(head + (o.Trim().Length == 0 && head.Length == 0 ? "完了" : o)); });
            });
        }

        void ResetRadio()
        {
            wifiState = btState = null;
            if (apSeg != null) apSeg.Select("on");
        }

        static readonly Regex BtChange = new Regex(@"MESSAGE_BLUETOOTH_STATE_CHANGE: \w+ > (\w+)", RegexOptions.Compiled);

        void TrackRadio(string line)
        {
            Match m = BtChange.Match(line);
            if (m.Success) btState = m.Groups[1].Value;
            else if (line.Contains("CTRL-EVENT-CONNECTED")) wifiState = "接続";
            else if (line.Contains("CTRL-EVENT-DISCONNECTED")) wifiState = "未接続";
            else if (line.Contains("setWifiEnabled: false")) wifiState = "OFF";
            else if (line.Contains("setWifiEnabled: true")) wifiState = "未接続";
            else return;
            RefreshRadio();
        }

        void RefreshRadio()
        {
            if (wifiSeg == null) return;
            string ssid, pass;
            ReadAp(out ssid, out pass);
            apText.Text = ssid;
            wifiText.Text = wifiState == "OFF" ? "" : wifiState ?? "";
            wifiSeg.Select(wifiState == null ? null : wifiState == "OFF" ? "off" : "on");
            btText.Text = btState == "TURNING_ON" || btState == "TURNING_OFF" ? "切り替え中" : "";
            btSeg.Select(btState == null ? null : btState.EndsWith("OFF") ? "off" : "on");
            bool live = state == "run" || state == "boot";
            wifiSeg.Panel.IsEnabled = apSeg.Panel.IsEnabled = btSeg.Panel.IsEnabled = live;
        }

        void ReadAp(out string ssid, out string password)
        {
            ssid = "ClovaEmu";          // run.ps1 の既定値
            password = "";
            try
            {
                string[] l = File.ReadAllLines(apFile, Encoding.UTF8);
                if (l.Length < 1 || l[0].Length == 0) return;
                ssid = l[0];
                password = l.Length >= 2 ? l[1] : "";
            }
            catch (IOException) { }
        }

        void ApplyAp()
        {
            string ssid = Box("ApSsid").Text, pass = Box("ApPass").Text;
            byte[] raw = Encoding.UTF8.GetBytes(ssid);
            if (raw.Length < 1 || raw.Length > 32) { Info("SSID は 1〜32 バイトで指定してください。"); return; }
            if (pass.Length != 0 && (pass.Length < 8 || pass.Length > 63)) { Info("パスワードは 8〜63 文字で指定してください。"); return; }
            try { File.WriteAllLines(apFile, new string[] { ssid, pass }, new UTF8Encoding(false)); }
            catch (IOException e) { Info(e.Message); return; }
            Show("ApEdit", false);
            RefreshRadio();
            if (!running) { Info("保存しました。次の起動から使われます。"); return; }
            Serial("sh /emu/ap_ctl.sh set " + Hex(raw, raw.Length) + " " + (pass.Length != 0 ? WpaPsk(raw, pass) : "open"), 30,
                "AP を切り替えました。つなぎ直すには「Clova に登録」を押してください。\n\n");
        }

        static string Hex(byte[] d, int n)
        {
            StringBuilder sb = new StringBuilder(n * 2);
            for (int i = 0; i < n; i++) sb.Append(d[i].ToString("x2"));
            return sb.ToString();
        }

        /// <summary>WPA2 の PSK = PBKDF2-HMAC-SHA1(パスワード, SSID, 4096 回, 32 バイト)。.NET の実装は 8 バイト未満の SSID を受け付けない。</summary>
        static string WpaPsk(byte[] ssid, string password)
        {
            using (HMACSHA1 h = new HMACSHA1(Encoding.UTF8.GetBytes(password)))
            {
                byte[] psk = new byte[40];
                for (int blk = 1; blk <= 2; blk++)
                {
                    byte[] s = new byte[ssid.Length + 4];
                    Buffer.BlockCopy(ssid, 0, s, 0, ssid.Length);
                    s[s.Length - 1] = (byte)blk;
                    byte[] u = h.ComputeHash(s), x = (byte[])u.Clone();
                    for (int i = 1; i < 4096; i++)
                    {
                        u = h.ComputeHash(u);
                        for (int j = 0; j < 20; j++) x[j] ^= u[j];
                    }
                    Buffer.BlockCopy(x, 0, psk, (blk - 1) * 20, 20);
                }
                return Hex(psk, 32);
            }
        }

        void SaveScreenshot()
        {
            string dir = Path.Combine(work, "screenshots");
            Directory.CreateDirectory(dir);
            string path = Path.Combine(dir, DateTime.Now.ToString("'clova-'yyyyMMdd-HHmmss'.png'"));
            Emu.Bg(delegate
            {
                string err;
                try { err = Emu.Screendump(path); }
                catch (Exception e) { err = e.Message; }
                Do(delegate { Info(err == null ? path : "保存できません: " + err); });
            });
        }

        static object Sub(object d, string key)
        {
            Dictionary<string, object> m = d as Dictionary<string, object>;
            object v;
            return m != null && m.TryGetValue(key, out v) ? v : null;
        }

        /// <summary>netsimd (PC 上の仮想 Bluetooth コントローラ) につながっている機器。</summary>
        void NetsimDevices()
        {
            Info("問い合わせ中…");
            Emu.Bg(delegate
            {
                StringBuilder sb = new StringBuilder();
                try
                {
                    string json;
                    using (WebClient wc = new WebClient())
                    {
                        wc.Encoding = Encoding.UTF8;
                        json = wc.DownloadString("http://127.0.0.1:" + NetsimHttpPort + "/v1/devices");
                    }
                    JavaScriptSerializer js = new JavaScriptSerializer();
                    js.MaxJsonLength = 16 * 1024 * 1024;
                    System.Collections.IEnumerable devs = Sub(js.DeserializeObject(json), "devices") as System.Collections.IEnumerable;
                    if (devs != null) foreach (object dev in devs)
                    {
                        sb.Append(Sub(dev, "name")).Append('\n');
                        System.Collections.IEnumerable chips = Sub(dev, "chips") as System.Collections.IEnumerable;
                        if (chips != null) foreach (object chip in chips)
                        {
                            object bt = Sub(Sub(chip, "variant"), "Bluetooth");
                            sb.Append("  ").Append(Sub(chip, "kind")).Append("  ").Append(Sub(bt, "address"));
                            if (bt != null) sb.Append("  LE ").Append(Sub(Sub(bt, "low_energy"), "tx_count")).Append('/').Append(Sub(Sub(bt, "low_energy"), "rx_count"))
                                .Append("  Classic ").Append(Sub(Sub(bt, "classic"), "tx_count")).Append('/').Append(Sub(Sub(bt, "classic"), "rx_count"));
                            sb.Append('\n');
                        }
                    }
                    if (sb.Length == 0) sb.Append("機器はありません");
                }
                catch (Exception e) { sb.Append("netsimd に接続できません: ").Append(e.Message); }
                Do(delegate { Info(sb.ToString()); });
            });
        }

        // ------------------------------------------------------------------ 通信の傍受 (一覧と詳細は ui_log.cs)
        bool captureOn, captureBusy, captureTried;

        /// <summary>端末の起動が済んだら 1 回だけ、傍受を自動で ON にする (設定「起動時に傍受」)。すでに ON なら表示を合わせるだけ。</summary>
        void AutoCapture()
        {
            if (captureTried || captureBusy || closing || shotDir != null || forced != null || state != "run") return;
            captureTried = true;
            captureBusy = true;
            bool want = Get("capture", true);
            Emu.Bg(delegate
            {
                string s = "";
                try { s = Emu.SerialRun("getprop ro.boot.emu_net; sh /emu/mitm_ctl.sh status; sh /emu/frida_srv.sh status", 40); } catch (Exception) { }
                bool on = s.Contains(":9443") && s.Contains("running pid=") && Listening(9443) && Listening(27099);
                bool wifi = Regex.IsMatch(s, @"(?m)^\s*wifi\s*$");        // 有線構成では転送先 10.0.3.2 に届かない
                Do(delegate
                {
                    captureBusy = false;
                    if (state != "run") return;
                    if (on) captureOn = true;
                    else if (want && wifi) Capture(true, true);
                });
            });
        }

        void SetCapture(bool mitm, bool gate)
        {
            F<Button>("CaptureButton").Content = captureOn ? "傍受を停止" : "傍受を開始";
            F<Button>("CaptureButton").IsEnabled = !captureBusy && state == "run";
            TextBlock t = Txt("CaptureState");
            t.Inlines.Clear();
            string[] names = { "MITM", "Frida", "Redirect" };
            bool[] on = { mitm, gate, captureOn };
            for (int i = 0; i < 3; i++)
            {
                Run r = new Run((i > 0 ? "   " : "") + names[i]);
                r.Foreground = on[i] ? Brushes.White : new SolidColorBrush(Color.FromArgb(0x66, 0xff, 0xff, 0xff));
                if (on[i]) r.FontWeight = FontWeights.SemiBold;
                t.Inlines.Add(r);
            }
        }

        void Hidden(string exe, string args)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.WorkingDirectory = root;
            Process.Start(psi);
        }

        /// <summary>傍受の ON は必ず「ピン留め回避の常駐 → 転送」の順。逆だと、拒否された再接続の負荷で端末が再起動する。</summary>
        void Capture(bool on, bool quiet = false)
        {
            captureBusy = true;
            if (!quiet) ShowHttp(on ? "開始しています…" : "停止しています…");
            Emu.Bg(delegate
            {
                string s = "";
                bool failed = false;
                try
                {
                    if (on)
                    {
                        if (!Listening(9443))
                        {
                            string exe = AppMain.SelfExe(root);
                            if (exe == null) throw new Exception("VClovaDesk.exe がありません (scripts\\build.ps1 で作成)");
                            Hidden(exe, "--mitm");
                        }
                        Emu.SerialRun("sh /emu/mitm_ctl.sh off", 45);       // 常駐を入れ替える間は転送しない
                        StopGate();                 // 前回の端末につながったままの常駐は使えない
                        string gateLog = Path.Combine(work, "frida_gate.log");
                        File.Delete(gateLog);
                        // 動いている frida-server は、終わりきるまで待たないと上書きできない
                        s += Emu.SerialRun("sh /emu/frida_srv.sh off; for i in 1 2 3 4 5 6 7 8 9 10; do pgrep -f frida-server >/dev/null || break; sleep 1; done; sh /emu/frida_srv.sh on", 60) + "\n";
                        string py = Fetch.FridaPython(root);
                        if (!File.Exists(py)) throw new Exception("Frida がありません。VClovaDesk.exe を開き直すと自動で入ります (" + py + ")");
                        Hidden("cmd.exe", "/c \"\"" + py + "\" -I \"" + Path.Combine(root, "tools\\frida15_gate.py") + "\" > \"" + gateLog
                            + "\" 2> \"" + Path.Combine(work, "frida_gate.err") + "\"\"");
                        if (!GateReady(gateLog, 260)) throw new Exception("ピン留め回避が準備できないため、転送は ON にしていません (work\\frida_gate.log)");
                        for (int i = 0; i < 60 && !Listening(9443); i++) Thread.Sleep(300);
                        if (!Listening(9443)) throw new Exception("MITM プロキシが起動していないため、転送は ON にしていません");
                        s += Emu.SerialRun("sh /emu/mitm_ctl.sh on 2>&1; sh /emu/mitm_ctl.sh status 2>&1 | head -n 3", 45);
                    }
                    else
                    {
                        s += Emu.SerialRun("sh /emu/mitm_ctl.sh off 2>&1; sh /emu/frida_srv.sh off 2>&1", 40);
                        StopGate();
                    }
                    captureOn = on;
                }
                catch (Exception e) { s += "\nエラー: " + e.Message; failed = true; }
                bool mitm = Listening(9443), gate = Listening(27099);
                Do(delegate { captureBusy = false; SetCapture(mitm, gate); if (!quiet || failed) ShowHttp(s.Trim()); });
            });
        }

        /// <summary>動作中のアプリへの注入まで終わるのを待つ (tools\frida15_gate.py が [ready] を出す)。</summary>
        bool GateReady(string log, int seconds)
        {
            DateTime end = DateTime.UtcNow.AddSeconds(seconds);
            while (!closing && DateTime.UtcNow < end)
            {
                try
                {
                    using (FileStream f = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (StreamReader r = new StreamReader(f))
                        if (r.ReadToEnd().Contains("[ready]")) return Listening(27099);
                }
                catch (IOException) { }
                Thread.Sleep(300);
            }
            return false;
        }

        void StopGate()
        {
            string pf = Path.Combine(work, "frida_gate.pid");
            try
            {
                if (!File.Exists(pf)) return;
                int pid;
                if (int.TryParse(File.ReadAllText(pf).Trim(), out pid))
                {
                    Process p = Process.GetProcessById(pid);
                    if (p.ProcessName.StartsWith("python", StringComparison.OrdinalIgnoreCase))        // 番号が使い回されていたら触らない
                    {
                        p.Kill();
                        p.WaitForExit(3000);
                        for (int i = 0; i < 20 && Listening(27099); i++) Thread.Sleep(100);
                        Thread.Sleep(300);          // ログを開いている親プロセスが閉じるまで
                    }
                }
                File.Delete(pf);
            }
            catch (Exception) { }
        }

        void CaptureStatus()
        {
            ShowHttp("確認中…");
            Emu.Bg(delegate
            {
                string s;
                try { s = Emu.SerialRun("echo iptables:; sh /emu/mitm_ctl.sh status 2>&1 | grep -i dpt || echo none; echo; echo frida-server:; sh /emu/frida_srv.sh status 2>&1", 40); }
                catch (Exception e) { s = e.Message; }
                Do(delegate { ShowHttp(s); });
            });
        }

        static void Folder(string path)
        {
            try { Directory.CreateDirectory(path); Process.Start("explorer.exe", "\"" + path + "\""); } catch (Exception) { }
        }

        // ------------------------------------------------------------------ セットアップ (仮想スマートフォン)
        BlePhone phone;
        DummyServer server;
        volatile bool phoneBusy;
        Button serverButton;
        Seg valueSeg;
        readonly List<AdvDevice> devices = new List<AdvDevice>();
        readonly ObservableCollection<GattItem> gatt = new ObservableCollection<GattItem>();

        void BuildSetup()
        {
            WrapPanel b = F<WrapPanel>("BleButtons");
            b.Children.Add(Btn("スキャン", delegate { PhoneRun(Scan); }));
            b.Children.Add(Btn("接続", ConnectSelected));
            b.Children.Add(Btn("切断", delegate { PhoneRun(delegate { if (phone != null) phone.Disconnect(); }); }));
            b.Children.Add(Btn("退出", delegate { PhoneRun(Leave); }));
            F<ListBox>("DeviceList").MouseDoubleClick += delegate { ConnectSelected(); };
            F<ListBox>("GattList").ItemsSource = gatt;
            valueSeg = new Seg(this, new string[] { "hex", "text" }, new string[] { "16 進", "文字列" }, "hex", delegate(string v) { valueSeg.Select(v); });
            F<StackPanel>("ValueForms").Children.Add(valueSeg.Panel);
            WrapPanel g = F<WrapPanel>("GattButtons");
            g.Children.Add(Btn("読み取り", ReadValue));
            g.Children.Add(Btn("書き込み", delegate { WriteValue(true); }));
            g.Children.Add(Btn("応答なし書き込み", delegate { WriteValue(false); }));
            g.Children.Add(Btn("通知 ON", delegate { Notify(true); }));
            g.Children.Add(Btn("通知 OFF", delegate { Notify(false); }));
            g.Children.Add(Btn("再探索", delegate { PhoneRun(Discover); }));
            string ssid, pass;
            ReadAp(out ssid, out pass);
            Box("SetupSsid").Text = ssid;
            Box("SetupPass").Text = pass;
            Box("SetupCode").Text = "emu-auth-code";
            WrapPanel s = F<WrapPanel>("SetupButtons");
            s.Children.Add(Btn("初期設定を実行", SetupAll));
            serverButton = Btn("ダミーサーバを起動", ToggleServer);
            s.Children.Add(serverButton);
            s.Children.Add(Btn("サーバ設定を端末に書く", delegate
            {
                PhoneRun(delegate
                {
                    string url = "https://10.0.3.2:" + DummyServer.DefaultPort + "/";
                    PhoneLog(Emu.SerialRun("sh /emu/server_ctl.sh set " + url + " " + url, 30).Trim());
                    PhoneLog("CIC の接続先は次の再起動で反映されます");
                });
            }));
            SetPhoneState();
            // 既定では動かさない。設定の「起動時にダミーサーバ」が ON なら最初から動かす (ペアリングに必要)
            if (shotDir == null && Get("server", false) && File.Exists(Path.Combine(work, "certs\\server.pfx"))) ToggleServer();
        }

        void ClosePanels()
        {
            if (server != null) server.Stop();
            if (phone != null) phone.Close();
        }

        void PhoneLog(string message)
        {
            Do(delegate
            {
                TextBox t = Box("SetupLog");
                if (t.Text.Length > 100000) t.Clear();
                t.AppendText(DateTime.Now.ToString("HH:mm:ss") + " " + message + "\n");
                t.ScrollToEnd();
            });
        }

        void SetPhoneState()
        {
            BlePhone p = phone;
            string s = p == null || !p.IsOpen ? "未参加" : p.IsConnected ? "接続中  MTU " + p.Mtu : "未接続";
            Do(delegate { Txt("SetupState").Text = s; });
        }

        /// <summary>時間のかかる操作を 1 つずつ、UI の外で実行する。</summary>
        void PhoneRun(Action a)
        {
            if (phoneBusy) { PhoneLog("前の操作が終わるまでお待ちください"); return; }
            phoneBusy = true;
            Emu.Bg(delegate
            {
                try { a(); }
                catch (Exception e) { PhoneLog(e.Message); }
                finally
                {
                    phoneBusy = false;
                    SetPhoneState();
                }
            });
        }

        /// <summary>netsimd に参加済みの仮想スマートフォン。まだなら参加する。</summary>
        BlePhone Phone()
        {
            if (phone != null && phone.IsOpen) return phone;
            BlePhone p = new BlePhone();
            p.Log += PhoneLog;
            p.DeviceFound += delegate { Do(RefreshDevices); };
            p.ValueReceived += delegate(int handle, byte[] v, bool indication)
            {
                PhoneLog((indication ? "指示" : "通知") + " 0x" + handle.ToString("x4") + ": " + ValueText(v));
                Do(delegate { SetValue(handle, v); });
            };
            p.ConnectionClosed += delegate(string why) { PhoneLog(why); SetPhoneState(); };
            p.Open("127.0.0.1", HciPort);
            phone = p;
            SetPhoneState();
            return p;
        }

        void Leave()
        {
            BlePhone p = phone;
            phone = null;
            if (p != null) p.Close();
            Do(delegate { devices.Clear(); F<ListBox>("DeviceList").Items.Clear(); gatt.Clear(); });
        }

        void Scan()
        {
            BlePhone p = Phone();
            p.StartScan();
            Thread.Sleep(4000);
            p.StopScan();
            Do(RefreshDevices);
            if (p.Devices().Count == 0) PhoneLog("機器が見つかりません");
        }

        void RefreshDevices()
        {
            BlePhone p = phone;
            if (p == null) return;
            ListBox list = F<ListBox>("DeviceList");
            string sel = list.SelectedIndex >= 0 && list.SelectedIndex < devices.Count ? devices[list.SelectedIndex].Key : null;
            List<AdvDevice> found = p.Devices();
            found.Sort(delegate(AdvDevice a, AdvDevice b)           // Clova の設定サービスを出している機器を先頭に
            {
                return a.IsClovaSetup != b.IsClovaSetup ? (a.IsClovaSetup ? -1 : 1) : string.CompareOrdinal(a.Key, b.Key);
            });
            devices.Clear();
            list.Items.Clear();
            foreach (AdvDevice d in found)
            {
                devices.Add(d);
                list.Items.Add(BleUtil.Addr(d.Addr, 0) + (d.Name.Length > 0 ? "  " + d.Name : "") + (d.IsClovaSetup ? "  Clova" : ""));
                if (d.Key == sel) list.SelectedIndex = devices.Count - 1;
            }
            if (list.SelectedIndex < 0 && devices.Count > 0) list.SelectedIndex = 0;
        }

        void ConnectSelected()
        {
            int i = F<ListBox>("DeviceList").SelectedIndex;
            if (i < 0 || i >= devices.Count) { PhoneLog("先にスキャンしてください"); return; }
            AdvDevice d = devices[i];
            PhoneRun(delegate
            {
                Phone().Connect(d);
                SetPhoneState();
                Discover();
            });
        }

        static GattItem Gatt(int handle, string kindName, string uuid, string props, GattCharacteristic c, bool service)
        {
            GattItem i = new GattItem();
            i.Handle = handle.ToString("x4");
            i.Kind = kindName;
            i.Uuid = uuid;
            i.Props = props;
            i.Ch = c;
            i.Id = service ? 0 : handle;
            return i;
        }

        void Discover()
        {
            List<GattService> found = Phone().Discover();
            Do(delegate
            {
                gatt.Clear();
                foreach (GattService s in found)
                {
                    gatt.Add(Gatt(s.StartHandle, "サービス", s.Uuid, "", null, true));
                    foreach (GattCharacteristic c in s.Characteristics)
                    {
                        gatt.Add(Gatt(c.ValueHandle, "特性", c.Uuid, BleUtil.Props(c.Props), c, false));
                        foreach (GattDescriptor d in c.Descriptors) gatt.Add(Gatt(d.Handle, "記述子", d.Uuid, "", null, false));
                    }
                }
            });
        }

        static string ValueText(byte[] v)
        {
            string t = BleUtil.Text(v);
            return v.Length == 0 ? "空" : BleUtil.Hex(v) + (t != null ? "  \"" + t + "\"" : "");
        }

        void SetValue(int handle, byte[] v)
        {
            foreach (GattItem i in gatt) if (i.Id == handle) i.Value = ValueText(v);
        }

        GattItem SelectedGatt()
        {
            GattItem i = F<ListBox>("GattList").SelectedItem as GattItem;
            if (i != null && i.Id != 0) return i;
            PhoneLog("特性か記述子を選んでください");
            return null;
        }

        void ReadValue()
        {
            GattItem i = SelectedGatt();
            if (i == null) return;
            bool text = valueSeg.Value == "text";
            PhoneRun(delegate
            {
                byte[] v = Phone().Read(i.Id);
                Do(delegate
                {
                    SetValue(i.Id, v);
                    string t = BleUtil.Text(v);
                    Box("ValueBox").Text = text && t != null ? t : BleUtil.Hex(v);
                });
            });
        }

        void WriteValue(bool response)
        {
            GattItem i = SelectedGatt();
            if (i == null) return;
            string input = Box("ValueBox").Text;
            bool text = valueSeg.Value == "text";
            PhoneRun(delegate
            {
                byte[] v = text ? Encoding.UTF8.GetBytes(input) : BleUtil.ParseHex(input);
                Phone().Write(i.Id, v, response);
                PhoneLog("書き込み 0x" + i.Handle + ": " + ValueText(v));
            });
        }

        void Notify(bool on)
        {
            GattItem i = SelectedGatt();
            if (i == null) return;
            if (i.Ch == null) { PhoneLog("特性を選んでください"); return; }
            PhoneRun(delegate
            {
                Phone().SetNotify(i.Ch, on);
                PhoneLog("通知 " + (on ? "ON" : "OFF") + " " + i.Uuid);
            });
        }

        void SetupAll()
        {
            string ssid = Box("SetupSsid").Text, pass = Box("SetupPass").Text, code = Box("SetupCode").Text;
            if (ssid.Length == 0 || code.Length == 0) { PhoneLog("SSID と Auth code を入力してください"); return; }
            if (!Listening(DummyServer.DefaultPort)) { PhoneLog("先にダミーサーバを起動してください"); return; }
            PhoneRun(delegate
            {
                ClovaSetupClient c = new ClovaSetupClient(Phone());
                c.Log += PhoneLog;
                c.RunFull(ssid, pass, code, "emu-state");
            });
        }

        void ToggleServer()
        {
            if (server != null && server.Running)
            {
                server.Stop();
                server = null;
                serverButton.Content = "ダミーサーバを起動";
                return;
            }
            string pfx = Path.Combine(work, "certs\\server.pfx");
            if (!File.Exists(pfx)) { PhoneLog("証明書がありません。初回セットアップをやり直すか、VClovaDesk.exe --certs で作成してください"); return; }
            try
            {
                DummyServer s = new DummyServer(pfx, "emu", DummyServer.DefaultPort);
                s.Log += PhoneLog;
                s.Start();
                server = s;
                serverButton.Content = "ダミーサーバを停止";
            }
            catch (Exception e) { PhoneLog("ダミーサーバを起動できません: " + e.Message); }
        }

        // ------------------------------------------------------------------ シェル
        readonly List<string> history = new List<string>();
        int histPos;

        void BuildShell()
        {
            F<RichTextBox>("ShellOut").Document.Blocks.Clear();
            TextBox input = Box("ShellInput");
            input.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter)
                {
                    string c = input.Text.Trim();
                    if (c.Length == 0) return;
                    history.Add(c);
                    histPos = history.Count;
                    input.Text = "";
                    ShellWrite("# " + c, MarkBrush);
                    Emu.Bg(delegate
                    {
                        string o;
                        try { o = Emu.SerialRun(c, 60); }
                        catch (Exception x) { o = "実行できません: " + x.Message; }
                        Do(delegate { if (o.Length > 0) ShellWrite(o, NormalBrush); });
                    });
                }
                else if (e.Key == Key.Up || e.Key == Key.Down)
                {
                    e.Handled = true;
                    if (history.Count == 0) return;
                    histPos = Math.Max(0, Math.Min(history.Count, histPos + (e.Key == Key.Up ? -1 : 1)));
                    input.Text = histPos < history.Count ? history[histPos] : "";
                    input.CaretIndex = input.Text.Length;
                }
            };
        }

        void ShellWrite(string text, Brush color)
        {
            RichTextBox o = F<RichTextBox>("ShellOut");
            Paragraph p = new Paragraph(new Run(text));
            p.Foreground = color;
            p.Margin = new Thickness(0, 0, 0, 2);
            o.Document.Blocks.Add(p);
            while (o.Document.Blocks.Count > 400) o.Document.Blocks.Remove(o.Document.Blocks.FirstBlock);
            o.ScrollToEnd();
        }

        // ------------------------------------------------------------------ 設定 (次の起動から)
        void BuildSettings()
        {
            StackPanel rows = F<StackPanel>("SettingsRows");
            Stepper(rows, "CPU", "cpus", 4, 1, 16, 1);
            Stepper(rows, "Memory MB", "memory", 3072, 1536, 8192, 512);
            Choice(rows, "Network", "network", "wifi", new string[] { "wifi", "eth" }, null);
            Choice(rows, "Bluetooth", "bluetooth", "netsim", new string[] { "netsim", "builtin", "off" }, null);
            Choice(rows, "画面", "display", "vnc", new string[] { "vnc", "window" }, new string[] { "埋め込み", "別ウィンドウ" });
            Switch(rows, "音声出力", "audio", true);
            Switch(rows, "マイク入力", "mic", false);
            Switch(rows, "Snapshot", "snapshot", false);
            Switch(rows, "起動時に傍受", "capture", true);
            Switch(rows, "起動時にダミーサーバ", "server", false);
            WrapPanel a = F<WrapPanel>("SettingsActions");
            a.Children.Add(Btn("作業フォルダ", delegate { Folder(work); }));
            a.Children.Add(Btn("初期化", delegate { Show("WipeConfirm", true); }));
            Click("WipeCancel", delegate { Show("WipeConfirm", false); });
            Click("WipeButton", delegate
            {
                Show("WipeConfirm", false);
                if (running) StopEmu(delegate { StartEmu("data"); });
                else StartEmu("data");
            });
        }

        void Choice(StackPanel rows, string name, string key, string def, string[] values, string[] labels)
        {
            Seg s = null;
            s = new Seg(this, values, labels ?? values, Get(key, def), delegate(string v)
            {
                conf[key] = v;
                s.Select(v);
                SaveConf();
                Refresh();
            });
            Row(rows, name, s.Panel);
        }

        void Switch(StackPanel rows, string name, string key, bool def)
        {
            Seg s = null;
            s = new Seg(this, OnOff, OnOffText, Get(key, def) ? "on" : "off", delegate(string v)
            {
                conf[key] = v == "on";
                s.Select(v);
                SaveConf();
            });
            Row(rows, name, s.Panel);
        }

        void Stepper(StackPanel rows, string name, string key, int def, int min, int max, int step)
        {
            StackPanel p = new StackPanel();
            p.Orientation = Orientation.Horizontal;
            p.VerticalAlignment = VerticalAlignment.Center;
            TextBlock t = new TextBlock();
            t.Text = Get(key, def).ToString();
            t.FontWeight = FontWeights.SemiBold;
            t.Width = 40;
            t.TextAlignment = TextAlignment.Center;
            t.VerticalAlignment = VerticalAlignment.Center;
            foreach (int sign in new int[] { -1, 1 })
            {
                int d = sign * step;
                Button b = new Button();
                b.Style = Res("Seg");
                b.Content = sign < 0 ? "−" : "+";
                b.Click += delegate
                {
                    int v = Math.Max(min, Math.Min(max, Get(key, def) + d));
                    conf[key] = v;
                    t.Text = v.ToString();
                    SaveConf();
                    Refresh();
                };
                if (sign > 0) p.Children.Add(t);
                p.Children.Add(b);
            }
            Row(rows, name, p);
        }
    }
}
