// サードパーティ製ソフトウェアの取得: 公式の配布元から runtime\ へ (scripts\fetch-runtime.ps1 / 初回セットアップ画面)。
//
// ui.ps1 / scripts\build.ps1 が core.cs の後ろにつなげて一緒にコンパイルする。using は core.cs のもの (C# 5)。
// どれも版を固定し、ダウンロード後に決まったハッシュ値と照合する。PC へのインストールはしない
// (QEMU だけは、7-Zip が無ければ配布元のインストーラを runtime\qemu を指定して動かす)。
// 版を上げるときは URL とハッシュ値を同時に更新し、取得から起動までを確かめること (AGENTS.md)。
namespace ClovaEmu
{
    public class Fetch
    {
        public const string Qemu = "qemu", Netsimd = "netsimd", Prebuilt = "prebuilt", Frida = "frida", Phone = "phone";
        public static readonly string[] All = { Qemu, Netsimd, Prebuilt, Frida, Phone };

        // ---- 固定した取得元
        const string QemuFile = "qemu-w64-setup-20261213.exe";
        static readonly string[] QemuUrls = { "https://qemu.weilnetz.de/w64/2026/" + QemuFile, "https://qemu.weilnetz.de/w64/" + QemuFile };
        const string QemuSha512 = "ab1bfb3038718415ca20fe1243ed5af6cd5aabd9a20884af003a2398361ce57a238e05377b80a1b0e077886bb26d8dbd162f40b9bd582b0c3b0f2b8cbca73bee";
        const string EmuFile = "emulator-windows_x64-16970787.zip";            // Android Emulator 37.3.10 (netsimd)
        static readonly string[] EmuUrls = { "https://dl.google.com/android/repository/" + EmuFile };
        const string EmuSha256 = "d069eab462ea1da4a18e21b0887c4f95ea240ffba26a1760db056a6f1b0c0338";
        static readonly string[] NetsimFiles = { "netsimd.exe", "LICENSE", "NOTICE.txt", "source.properties", "concrt140.dll", "libabseil_dll.dll",
            "libandroid-emu-agents.dll", "libandroid-emu-base-logging.dll", "libandroid-emu-curl.dll", "libandroid-emu-metrics.dll",
            "libandroid-emu-protos.dll", "libglib2_windows_msvc-x86_64.dll", "liblibprotobuf.dll", "msvcp140.dll", "msvcp140_1.dll",
            "msvcp140_2.dll", "msvcp140_atomic_wait.dll", "msvcp140_codecvt_ids.dll", "vccorlib140.dll", "vcruntime140.dll",
            "vcruntime140_1.dll", "vcruntime140_threads.dll" };
        const string FridaVer = "15.2.2";
        static readonly string[][] FridaFiles = {
            new string[] { "frida-server-" + FridaVer + "-android-arm64.xz", "frida-server", "fc9013d92b04f8c7197005cba485cb5f368ab43c7a9873b1b05b4227fccf8bd2" },
            new string[] { "frida-gadget-" + FridaVer + "-android-arm64.so.xz", "frida-gadget.so", "dbb251150a544e3930e63393cc80f5a8740bfa20ab638670d886e67207b9c6bd" } };
        // Frida の常駐ドライバ (tools\frida15_gate.py) 用の Python。PC の Python は使わない。
        // PyPI の frida 15.2.2 は Windows 向けに Python 3.10 用の egg しか無いので、3.10 の埋め込み用 (最終のバイナリ配布 3.10.11)
        const string PyFile = "python-3.10.11-embed-amd64.zip";
        static readonly string[] PyUrls = { "https://www.python.org/ftp/python/3.10.11/" + PyFile };
        const string PySha256 = "608619f8619075629c9c69f361352a0da6ed7e62f83a0e19c63e0ea32eb7629d";
        const string EggFile = "frida-" + FridaVer + "-py3.10-win-amd64.egg";
        static readonly string[] EggUrls = { "https://files.pythonhosted.org/packages/4c/d2/9d5bc7941dfb2b7c168bf47f626434a6d54e3ed3d2590d8fe3153cc9a450/" + EggFile };
        const string EggSha256 = "62dc979344efd04a139f1c8546a6c17f14ffa5f7719b5c33577e243341fd994e";      // PyPI の公開値
        const string FridaPyd = "_frida.cp310-win_amd64.pyd";
        const string SysFile = "x86_64-34_r14.zip";                             // Android 14, Google APIs, x86_64
        static readonly string[] SysUrls = { "https://dl.google.com/android/repository/sys-img/google_apis/" + SysFile };
        const string SysSha256 = "783a40134baf4f3012d4464fbe1571b1612a0dbd2e7a44d14bd8328923443833";
        public const string DefaultRepo = "nec093/vclova-desk";

        public string Root, RuntimeDir, CacheDir, Repo = DefaultRepo, Tag = "";
        public bool Force;
        readonly Report r;

        public Fetch(string root, Report report)
        {
            Root = root;
            RuntimeDir = Path.Combine(root, "runtime");
            CacheDir = Path.Combine(RuntimeDir, ".cache");
            r = report;
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        }

        /// <summary>取得済みか (展開先が揃っているか)。</summary>
        public bool Present(string c)
        {
            switch (c)
            {
                case Qemu: return File.Exists(Path.Combine(RuntimeDir, "qemu\\qemu-system-aarch64.exe"));
                case Netsimd: return File.Exists(Path.Combine(RuntimeDir, "netsimd\\netsimd.exe"));
                case Prebuilt: return File.Exists(Path.Combine(Root, "kernel\\Image")) && File.Exists(Path.Combine(Root, "kernel\\wlan.ko"));
                case Frida: return File.Exists(Path.Combine(RuntimeDir, "frida15\\frida-server")) && File.Exists(Path.Combine(RuntimeDir, "frida15\\frida-gadget.so"))
                                && File.Exists(FridaPython(Root)) && File.Exists(Path.Combine(RuntimeDir, "python\\Lib\\site-packages\\" + FridaPyd));
                case Phone: return File.Exists(Path.Combine(RuntimeDir, "phone\\sdk\\system-images\\android-34\\google_apis\\x86_64\\system.img"));
            }
            throw new ArgumentException("unknown component: " + c);
        }

        public void Run(IEnumerable<string> components)
        {
            Directory.CreateDirectory(CacheDir);
            foreach (string c in components)
            {
                if (Array.IndexOf(All, c) < 0) throw new ArgumentException("unknown component: " + c + " (" + string.Join(", ", All) + ")");
                if (Present(c) && !Force) { r.L(c + ": present (--force to fetch again)"); continue; }
                switch (c)
                {
                    case Qemu: GetQemu(); break;
                    case Netsimd: GetNetsimd(); break;
                    case Prebuilt: GetPrebuilt(); break;
                    case Frida: GetFrida(); break;
                    case Phone: GetPhone(); break;
                }
            }
        }

        // ------------------------------------------------------------------ 部品ごと
        void GetQemu()
        {
            r.S("QEMU をダウンロードしています");
            string inst = Get(QemuFile, QemuUrls, "SHA512", QemuSha512);
            string dir = Path.Combine(RuntimeDir, "qemu"), tmp = dir + ".tmp";
            ResetDir(tmp);
            string sz = Find7Zip();
            r.S("QEMU を展開しています");
            r.P(-1);
            if (sz != null)
            {
                Exec(sz, "x -y -bso0 -bsp0 \"-o" + tmp + "\" \"" + inst + "\"", false);
                foreach (string d in Directory.GetDirectories(tmp)) if (Path.GetFileName(d).StartsWith("$")) Directory.Delete(d, true);
            }
            else
            {
                // 7-Zip が無い: 配布元のインストーラを無人で動かす (管理者の確認が 1 回出る。/D は最後に、引用符なしで)
                r.L("7-Zip not found: running the QEMU installer (administrator approval needed)");
                Exec(inst, "/S /D=" + tmp, true);
            }
            if (!File.Exists(Path.Combine(tmp, "qemu-system-aarch64.exe"))) throw new Exception("展開後に qemu-system-aarch64.exe が見つかりません");
            Publish(tmp, dir);
            r.L("qemu: done (runtime\\qemu)");
        }

        void GetNetsimd()
        {
            r.S("netsimd をダウンロードしています");
            string zip = Get(EmuFile, EmuUrls, "SHA256", EmuSha256);
            string dir = Path.Combine(RuntimeDir, "netsimd"), tmp = dir + ".tmp";
            ResetDir(tmp);
            int n = 0;
            using (ZipArchive z = ZipFile.OpenRead(zip))
            {
                foreach (ZipArchiveEntry e in z.Entries)
                {
                    if (!e.FullName.StartsWith("emulator/") || Array.IndexOf(NetsimFiles, e.FullName.Substring(9)) < 0) continue;
                    e.ExtractToFile(Path.Combine(tmp, e.FullName.Substring(9)), true);
                    n++;
                }
            }
            if (n != NetsimFiles.Length) throw new Exception(EmuFile + " に必要なファイルがそろっていません (" + n + "/" + NetsimFiles.Length + ")");
            Publish(tmp, dir);
            r.L("netsimd: done (runtime\\netsimd, " + n + " files)");
        }

        void GetPhone()
        {
            r.S("Android のシステムイメージをダウンロードしています");
            string zip = Get(SysFile, SysUrls, "SHA256", SysSha256);
            string dir = Path.Combine(RuntimeDir, "phone\\sdk\\system-images\\android-34\\google_apis\\x86_64"), tmp = dir + ".tmp";
            ResetDir(tmp);
            r.S("Android のシステムイメージを展開しています");
            r.P(-1);
            // 4 GB を超えるファイル (ZIP64) を含み、.NET Framework の ZipArchive では読めないので tar.exe を使う
            Exec(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tar.exe"), "-xf \"" + zip + "\" -C \"" + tmp + "\"", false);
            Publish(Path.Combine(tmp, "x86_64"), dir);
            Directory.Delete(tmp, true);
            r.L("phone: done (runtime\\phone\\sdk\\...\\x86_64)");
        }

        /// <summary>Frida の常駐ドライバを動かす Python (runtime\python)。</summary>
        public static string FridaPython(string root) { return Path.Combine(root, "runtime\\python\\python.exe"); }

        void GetFrida()
        {
            // 1. 埋め込み用 Python (展開するだけ。インストールしない)。Lib\site-packages を検索パスに加える
            r.S("Frida 用の Python をダウンロードしています");
            string pyZip = Get(PyFile, PyUrls, "SHA256", PySha256);
            string pyDir = Path.Combine(RuntimeDir, "python"), tmp = pyDir + ".tmp";
            ResetDir(tmp);
            ZipFile.ExtractToDirectory(pyZip, tmp);
            string pth = Path.Combine(tmp, "python310._pth");
            File.WriteAllText(pth, File.ReadAllText(pth).TrimEnd() + "\r\nLib\\site-packages\r\n");
            string site = Path.Combine(tmp, "Lib\\site-packages");
            Directory.CreateDirectory(site);

            // 2. frida 15.2.2 (PyPI の egg) から、パッケージ本体と拡張モジュールだけを取り出す。
            //    egg の _frida.py は setuptools 用の読み込み補助で、.pyd が優先されるため不要
            r.S("Frida をダウンロードしています");
            string egg = Get(EggFile, EggUrls, "SHA256", EggSha256);
            int n = 0;
            using (ZipArchive z = ZipFile.OpenRead(egg))
            {
                foreach (ZipArchiveEntry e in z.Entries)
                {
                    bool pkg = e.FullName.StartsWith("frida/") && e.FullName.EndsWith(".py") && !e.FullName.Contains("__pycache__");
                    if (!pkg && e.FullName != FridaPyd) continue;
                    string dst = Path.Combine(site, e.FullName.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    e.ExtractToFile(dst, true);
                    n++;
                }
            }
            if (!File.Exists(Path.Combine(site, FridaPyd))) throw new Exception(EggFile + " に " + FridaPyd + " がありません");
            Publish(tmp, pyDir);
            string py = FridaPython(Root);
            Exec(py, "-I -c \"import frida, sys; sys.exit(0 if frida.__version__ == '" + FridaVer + "' else 1)\"", false);
            r.L("frida: python " + FridaVer + " ready (runtime\\python, " + n + " files)");

            // 3. 端末側の frida-server / gadget (.xz を同じ Python で展開)
            string dir = Path.Combine(RuntimeDir, "frida15");
            Directory.CreateDirectory(dir);
            foreach (string[] f in FridaFiles)
            {
                string xz = Get(f[0], new string[] { "https://github.com/frida/frida/releases/download/" + FridaVer + "/" + f[0] }, "SHA256", f[2]);
                string outPath = Path.Combine(dir, f[1]);
                Exec(py, "-I -c \"import lzma,shutil,sys; shutil.copyfileobj(lzma.open(sys.argv[1]), open(sys.argv[2], 'wb'))\" \"" + xz + "\" \"" + outPath + ".part\"", false);
                if (File.Exists(outPath)) File.Delete(outPath);
                File.Move(outPath + ".part", outPath);
            }
            r.L("frida: done (runtime\\python, runtime\\frida15)");
        }

        /// <summary>GitHub リリースの VClovaDesk-*-win64.zip から、ビルド済みのもの (MANIFEST.json の binaries) だけを取り出す。</summary>
        void GetPrebuilt()
        {
            r.S("ビルド済みバイナリを取得しています");
            string api = "https://api.github.com/repos/" + Repo + "/releases/" + (Tag.Length > 0 ? "tags/" + Tag : "latest");
            Dictionary<string, object> rel;
            try { rel = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(DownloadString(api)); }
            catch (WebException e) { throw new Exception("リリースが見つかりません (" + api + "): " + e.Message); }
            string zipUrl = null, zipName = null, shaUrl = null;
            foreach (object o in (System.Collections.ArrayList)rel["assets"])
            {
                Dictionary<string, object> a = (Dictionary<string, object>)o;
                string n = (string)a["name"];
                if (n.StartsWith("VClovaDesk-") && n.EndsWith("-win64.zip")) { zipName = n; zipUrl = (string)a["browser_download_url"]; }
            }
            foreach (object o in (System.Collections.ArrayList)rel["assets"])
            {
                Dictionary<string, object> a = (Dictionary<string, object>)o;
                if (zipName != null && (string)a["name"] == zipName + ".sha256") shaUrl = (string)a["browser_download_url"];
            }
            if (zipUrl == null || shaUrl == null) throw new Exception("リリース " + rel["tag_name"] + " に VClovaDesk-*-win64.zip と .sha256 がありません");
            string sha = DownloadString(shaUrl).Trim().Split(' ', '\t')[0].ToLowerInvariant();
            string zip = Get(zipName, new string[] { zipUrl }, "SHA256", sha);
            int n2 = ExtractBinaries(zip, Root);
            r.L("prebuilt: done (" + n2 + " files from " + zipName + ", release " + rel["tag_name"] + ")");
        }

        /// <summary>パッケージの MANIFEST.json にある binaries を照合しながら root に取り出す。</summary>
        public static int ExtractBinaries(string zip, string root)
        {
            using (ZipArchive z = ZipFile.OpenRead(zip))
            {
                ZipArchiveEntry me = null;
                foreach (ZipArchiveEntry e in z.Entries) if (e.FullName.EndsWith("/MANIFEST.json") && e.FullName.Split('/').Length == 2) me = e;
                if (me == null) throw new Exception("MANIFEST.json がありません: " + zip);
                string top = me.FullName.Substring(0, me.FullName.IndexOf('/') + 1);
                Dictionary<string, object> m;
                using (StreamReader sr = new StreamReader(me.Open(), Encoding.UTF8)) m = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(sr.ReadToEnd());
                int n = 0;
                foreach (object o in (System.Collections.ArrayList)m["binaries"])
                {
                    Dictionary<string, object> f = (Dictionary<string, object>)o;
                    string rel = (string)f["path"];
                    ZipArchiveEntry e = z.GetEntry(top + rel);
                    if (e == null) throw new Exception("パッケージに " + rel + " がありません");
                    string dst = Path.Combine(root, rel.Replace('/', '\\'));
                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                    e.ExtractToFile(dst + ".part", true);
                    if (Hash(dst + ".part", "SHA256") != (string)f["sha256"]) { File.Delete(dst + ".part"); throw new Exception("SHA-256 が一致しません: " + rel); }
                    if (File.Exists(dst)) File.Delete(dst);
                    File.Move(dst + ".part", dst);
                    n++;
                }
                return n;
            }
        }

        // ------------------------------------------------------------------ 共通
        /// <summary>キャッシュ (取得済みのファイルも探す) にあればそれを、無ければダウンロードして照合したパスを返す。</summary>
        string Get(string file, string[] urls, string algo, string hash)
        {
            string dst = Path.Combine(CacheDir, file);
            if (File.Exists(dst) && Hash(dst, algo) == hash) { r.L("cached " + file); return dst; }
            string part = dst + ".part";
            Exception last = null;
            foreach (string u in urls)
            {
                try
                {
                    r.L("get " + u);
                    Download(u, part);
                    last = null;
                    break;
                }
                catch (Exception e) { last = e; }
            }
            if (last != null) throw new Exception(file + " をダウンロードできません: " + last.Message);
            r.P(-1);
            if (Hash(part, algo) != hash)
            {
                File.Delete(part);
                throw new Exception(file + " の " + algo + " が一致しません (ダウンロードが壊れているか、配布元のファイルが変わっています)");
            }
            if (File.Exists(dst)) File.Delete(dst);
            File.Move(part, dst);
            r.L("ok " + file + " (" + algo + " verified)");
            return dst;
        }

        /// <summary>途中まで落とした .part があれば続きから。</summary>
        void Download(string url, string part)
        {
            long have = File.Exists(part) ? new FileInfo(part).Length : 0;
            HttpWebRequest q = (HttpWebRequest)WebRequest.Create(url);
            q.UserAgent = "VClovaDesk";
            q.Timeout = 30000;
            q.ReadWriteTimeout = 60000;
            if (have > 0) q.AddRange(have);
            HttpWebResponse resp;
            try { resp = (HttpWebResponse)q.GetResponse(); }
            catch (WebException e)
            {
                HttpWebResponse er = e.Response as HttpWebResponse;
                if (er != null && (int)er.StatusCode == 416) { er.Close(); return; }      // すでに全部ある
                throw;
            }
            using (resp)
            {
                bool append = have > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                if (!append) have = 0;
                long total = resp.ContentLength > 0 ? resp.ContentLength + have : -1;
                using (Stream s = resp.GetResponseStream())
                using (FileStream o = new FileStream(part, append ? FileMode.Append : FileMode.Create))
                {
                    byte[] buf = new byte[1 << 16];
                    int n;
                    long got = have;
                    DateTime next = DateTime.MinValue;
                    while ((n = s.Read(buf, 0, buf.Length)) > 0)
                    {
                        o.Write(buf, 0, n);
                        got += n;
                        if (DateTime.Now >= next)
                        {
                            r.P(total > 0 ? (double)got / total : -1);
                            next = DateTime.Now.AddMilliseconds(200);
                        }
                    }
                }
            }
        }

        static string DownloadString(string url)
        {
            using (WebClient c = new WebClient())
            {
                c.Headers["User-Agent"] = "VClovaDesk";
                c.Encoding = Encoding.UTF8;
                return c.DownloadString(url);
            }
        }

        public static string Hash(string path, string algo)
        {
            using (HashAlgorithm h = algo == "SHA512" ? (HashAlgorithm)SHA512.Create() : SHA256.Create())
            using (FileStream f = File.OpenRead(path))
                return BitConverter.ToString(h.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
        }

        static void ResetDir(string d)
        {
            if (Directory.Exists(d)) Directory.Delete(d, true);
            Directory.CreateDirectory(d);
        }

        /// <summary>tmp に作り終えてから置き換える (中断しても作りかけが残らない)。</summary>
        static void Publish(string tmp, string dir)
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
            Directory.CreateDirectory(Path.GetDirectoryName(dir));
            Directory.Move(tmp, dir);
        }

        void Exec(string exe, string args, bool elevate)
        {
            ProcessStartInfo psi = new ProcessStartInfo(exe, args);
            if (elevate) { psi.UseShellExecute = true; psi.Verb = "runas"; }
            else { psi.UseShellExecute = false; psi.CreateNoWindow = true; }
            using (Process p = Process.Start(psi))
            {
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception(Path.GetFileName(exe) + " が失敗しました (終了コード " + p.ExitCode + ")");
            }
        }

        static string Find7Zip()
        {
            foreach (string d in new string[] { Environment.GetEnvironmentVariable("ProgramFiles"), Environment.GetEnvironmentVariable("ProgramFiles(x86)"), Environment.GetEnvironmentVariable("ProgramW6432") })
                if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "7-Zip\\7z.exe"))) return Path.Combine(d, "7-Zip\\7z.exe");
            return OnPath("7z.exe");
        }

        static string OnPath(string exe)
        {
            foreach (string d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try { if (d.Length > 0 && File.Exists(Path.Combine(d.Trim(), exe))) return Path.Combine(d.Trim(), exe); }
                catch (ArgumentException) { }
            }
            return null;
        }
    }
}
