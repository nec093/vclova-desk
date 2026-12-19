// VClovaDesk.exe の入口: 引数なしで管理 GUI (初回はセットアップ画面)、引数ありでコマンドとして動く。
//
// scripts\build.ps1 が src\manager\sources.txt の順に .cs をつなげてコンパイルする (C# 5)。
// 開発中は src\manager\ui.ps1 が同じものを PowerShell の中でコンパイルして GUI を開く。
//
//   VClovaDesk.exe                                  管理 GUI
//   VClovaDesk.exe --setup [--img <dir>] [--cache-mb N] [--userdata-mb N] [--rebuild-disk]
//   VClovaDesk.exe --prepare                         Frida が要るなら取得して ramdisk に入れる (管理画面の前と同じ)
//   VClovaDesk.exe --fetch [qemu,netsimd,prebuilt,frida,phone] [--cache <dir>] [--force] [--tag <tag>] [--repo <owner/name>]
//   VClovaDesk.exe --audio-bridge --port N [--mic] [--parent-pid N] [--log <file>]      (scripts\run.ps1 が使う)
//   VClovaDesk.exe --qemu-kick --port N [--timeout S] [--log <file>]                    (scripts\run.ps1 が使う)
//   VClovaDesk.exe --certs                          ダミーサーバ / MITM 用の証明書 (セットアップでも作る)
//   VClovaDesk.exe --mitm | --server                 MITM プロキシ / ダミー認証サーバ (画面なし)
//   VClovaDesk.exe --phone-check | --phone-info | --phone-prepare | --phone-setup [--ssid S --password P --code C --state T]
//   VClovaDesk.exe --shot <dir>                      GUI の各状態の画像を保存して終わる (表示の確認用)
//   VClovaDesk.exe --version | --check
namespace ClovaEmu.Wpf
{
    using System.Reflection;
    using System.Windows;
    using Path = System.IO.Path;

    public static class AppMain
    {
        public const string Version = "0.1.0";

        [DllImport("kernel32.dll")] static extern bool AttachConsole(int pid);

        /// <summary>リポジトリ (配布 zip) の最上位。exe の置き場所。</summary>
        public static string ExeRoot()
        {
            Assembly a = Assembly.GetEntryAssembly();
            return a == null ? null : Path.GetDirectoryName(a.Location);
        }

        /// <summary>VClovaDesk.exe のパス。ui.ps1 から開いたときは root に置かれたもの (無ければ null)。</summary>
        public static string SelfExe(string root)
        {
            string p = Path.Combine(root, "VClovaDesk.exe");
            return File.Exists(p) ? p : null;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            string root = ExeRoot();
            if (args.Length == 0) return Gui(root, null);
            AttachConsole(-1);          // 呼び出し元のコンソールへ書く (WinExe なので自前のコンソールは無い)
            try
            {
                int rc = Cli(root, new Args(args));
                Console.Out.Flush();
                return rc;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine("error: " + e.Message);
                return 1;
            }
        }

        /// <summary>管理 GUI。起動に必要なものが足りなければ、先にセットアップ画面を出す。</summary>
        public static int Gui(string root, string shotDir)
        {
            if (shotDir == null && new Setup(root).Missing().Count > 0)
            {
                if (!SetupWindow.Show(root)) return 0;
            }
            // 「起動時に傍受」が ON なのに Frida が無い / ramdisk に入っていない: 自動で入れてから開く
            if (shotDir == null && NeedsFrida(root)) SetupWindow.Prepare(root);
            UiProgram.Run(root, shotDir);
            return 0;
        }

        static bool NeedsFrida(string root)
        {
            Setup s = new Setup(root);
            return s.Missing().Count == 0 && s.CaptureWanted() && s.FridaNeeded();
        }

        class Args
        {
            readonly List<string> a;
            public Args(string[] args) { a = new List<string>(args); }
            public bool Has(string k) { return a.Contains(k); }
            public string Get(string k, string def)
            {
                int i = a.IndexOf(k);
                return i >= 0 && i + 1 < a.Count && !a[i + 1].StartsWith("--") ? a[i + 1] : def;
            }
            public int Int(string k, int def) { return int.Parse(Get(k, def.ToString())); }
            public string First { get { return a[0]; } }
        }

        static Report ConsoleReport()
        {
            Report r = new Report();
            r.Log = delegate(string s) { Console.WriteLine(s); };
            return r;
        }

        static int Cli(string root, Args a)
        {
            string work = Path.Combine(root, "work");
            switch (a.First)
            {
                case "--version": Console.WriteLine("VClovaDesk " + Version); return 0;
                case "--check": Console.WriteLine("ok"); return 0;
                case "--shot": return Gui(root, Path.GetFullPath(a.Get("--shot", "work\\shots")));
                case "--prepare":
                    if (NeedsFrida(root)) SetupWindow.Prepare(root);
                    return 0;
                case "--setup-shot": SetupWindow.Shot(root, Path.GetFullPath(a.Get("--setup-shot", "work\\setup.png"))); return 0;

                case "--setup":
                {
                    Setup s = new Setup(root);
                    s.ImgDir = Path.GetFullPath(a.Get("--img", s.ImgDir));
                    s.CacheMB = a.Int("--cache-mb", s.CacheMB);
                    s.UserdataMB = a.Int("--userdata-mb", s.UserdataMB);
                    s.RebuildDisk = a.Has("--rebuild-disk");
                    s.Run(ConsoleReport());
                    Console.WriteLine("done. start VClovaDesk.exe (or scripts\\run.ps1)");
                    return 0;
                }

                case "--fetch":
                {
                    Fetch f = new Fetch(root, ConsoleReport());
                    string list = a.Get("--fetch", "");
                    f.CacheDir = Path.GetFullPath(a.Get("--cache", f.CacheDir));
                    f.Force = a.Has("--force");
                    f.Tag = a.Get("--tag", "");
                    f.Repo = a.Get("--repo", Fetch.DefaultRepo);
                    List<string> c = new List<string>();
                    if (list.Length > 0) { foreach (string x in list.Split(',')) if (x.Trim().Length > 0) c.Add(x.Trim().ToLowerInvariant()); }
                    else
                    {
                        c.Add(Fetch.Qemu);
                        c.Add(Fetch.Netsimd);
                        c.Add(Fetch.Frida);
                        if (!f.Present(Fetch.Prebuilt)) c.Add(Fetch.Prebuilt);
                    }
                    f.Run(c);
                    // frida-server / gadget は ramdisk に入る: セットアップ済みなら作り直す
                    Setup s = new Setup(root);
                    if (c.Contains(Fetch.Frida) && File.Exists(s.RamdiskOut) && s.FridaNeeded()) s.BuildRamdisk(ConsoleReport());
                    Console.WriteLine("done.");
                    return 0;
                }

                case "--certs": Certs.Ensure(root, ConsoleReport()); return 0;

                case "--audio-bridge":
                    new AudioBridge(a.Int("--port", Emu.AudioPort), a.Has("--mic"), a.Get("--log", null)).Run(a.Int("--parent-pid", 0));
                    return 0;

                case "--qemu-kick":
                    return QemuKick.Run(a.Int("--port", Emu.QmpPort), a.Int("--timeout", 60), a.Get("--log", null));

                case "--mitm":
                    MitmServer.RunConsole(Path.Combine(work, "certs\\ca.pfx"), "emu", a.Int("--tls-port", 9443), a.Int("--http-port", 9080), a.Get("--log-dir", work));
                    return 0;
                case "--server":
                    DummyServer.RunConsole(Path.Combine(work, "certs\\server.pfx"), "emu", 8443);
                    return 0;
                case "--phone-check": PhoneCheck.Run("127.0.0.1", 6402); return 0;
                case "--phone-prepare": PhoneSetupCheck.Run("127.0.0.1", 6402, false, "", "", "-", ""); return 0;
                case "--phone-info":
                case "--phone-setup":
                    PhoneSetupCheck.Run("127.0.0.1", 6402, a.First == "--phone-setup", a.Get("--ssid", "ClovaEmu"), a.Get("--password", ""),
                        a.Get("--code", "emu-auth-code"), a.Get("--state", "emu-state"));
                    return 0;
            }
            Console.Error.WriteLine("unknown option: " + a.First + "  (see the top of src\\manager\\app.cs)");
            return 2;
        }
    }
}
