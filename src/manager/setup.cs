// 初回セットアップ: 実機ダンプから起動用の ramdisk とディスクイメージを作る (Python 版 tools\*.py の置き換え)。
//
// ui.ps1 / scripts\build.ps1 が core.cs の後ろにつなげて一緒にコンパイルする。using は core.cs のもの (C# 5)。
//   BootImage  boot.img (header v0、Qualcomm の追記 DTB) を kernel / ramdisk / dtb に分ける
//   Ramdisk    実機の ramdisk (newc cpio) を QEMU 用に書き換え、ramdisk_overlay\ を足す
//   GptDisk    パーティションのダンプから名前付き GPT のディスクイメージ (NTFS のスパースファイル) を組む
//   FsImage    cache / userdata に空の ext4 (images\template\*.fsimg) を書き込む
//   Setup      以上をまとめて実行する (VClovaDesk.exe の初回セットアップ画面と --setup)
// 出力は Python 版と同じ: ramdisk の cpio は同一、ディスクは同じ配置・GUID・内容になる。
namespace ClovaEmu
{
    /// <summary>進み具合の通知先。どれも null 可。裏のスレッドから呼ばれる。</summary>
    public class Report
    {
        public Action<string> Log;          // 記録 1 行
        public Action<string> Status;       // いまの作業 (画面の見出し)
        public Action<double> Progress;     // 0..1、負なら不定
        public void L(string s) { if (Log != null) Log(s); }
        public void S(string s) { if (Status != null) Status(s); L("== " + s); }
        public void P(double v) { if (Progress != null) Progress(v); }
    }

    static class Bin
    {
        public static uint U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        public static uint U32BE(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
        public static void Put16(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        public static void Put32(byte[] b, int o, uint v) { for (int i = 0; i < 4; i++) b[o + i] = (byte)(v >> (8 * i)); }
        public static void Put64(byte[] b, int o, ulong v) { for (int i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }

        public static int IndexOf(byte[] hay, byte[] needle, int from)
        {
            for (int i = Math.Max(0, from); i <= hay.Length - needle.Length; i++)
            {
                int j = 0;
                while (j < needle.Length && hay[i + j] == needle[j]) j++;
                if (j == needle.Length) return i;
            }
            return -1;
        }

        public static bool AllZero(byte[] b, int n)
        {
            for (int i = 0; i < n; i++) if (b[i] != 0) return false;
            return true;
        }

        public static void ReadExact(Stream s, byte[] buf, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(buf, got, n - got);
                if (r <= 0) throw new EndOfStreamException();
                got += r;
            }
        }

        static uint[] crcTable;
        /// <summary>zlib.crc32 と同じ CRC-32。</summary>
        public static uint Crc32(byte[] b, int off, int len)
        {
            if (crcTable == null)
            {
                uint[] t = new uint[256];
                for (uint n = 0; n < 256; n++)
                {
                    uint c = n;
                    for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
                    t[n] = c;
                }
                crcTable = t;
            }
            uint crc = 0xFFFFFFFFu;
            for (int i = off; i < off + len; i++) crc = crcTable[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            return crc ^ 0xFFFFFFFFu;
        }

        /// <summary>Python の uuid.uuid5(ns, name).bytes_le と同じ 16 バイト (GPT の書式)。</summary>
        public static byte[] Uuid5Le(Guid ns, string name)
        {
            byte[] nsBe = GuidToBe(ns);
            byte[] nm = Encoding.UTF8.GetBytes(name);
            byte[] all = new byte[nsBe.Length + nm.Length];
            Buffer.BlockCopy(nsBe, 0, all, 0, 16);
            Buffer.BlockCopy(nm, 0, all, 16, nm.Length);
            byte[] h;
            using (SHA1 sha = SHA1.Create()) h = sha.ComputeHash(all);
            byte[] be = new byte[16];
            Buffer.BlockCopy(h, 0, be, 0, 16);
            be[6] = (byte)((be[6] & 0x0F) | 0x50);
            be[8] = (byte)((be[8] & 0x3F) | 0x80);
            return BeToLe(be);
        }

        /// <summary>Guid.ToByteArray() は bytes_le。RFC 4122 の並び (bytes) に直す。</summary>
        static byte[] GuidToBe(Guid g) { return BeToLe(g.ToByteArray()); }

        /// <summary>先頭 3 フィールドのバイト順を入れ替える (bytes と bytes_le は互いにこの変換)。</summary>
        static byte[] BeToLe(byte[] b)
        {
            byte[] r = (byte[])b.Clone();
            Array.Reverse(r, 0, 4);
            Array.Reverse(r, 4, 2);
            Array.Reverse(r, 6, 2);
            return r;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, out uint returned, IntPtr ov);

        /// <summary>0 の領域が実ディスクを消費しないようにする (NTFS)。失敗しても続ける。</summary>
        public static bool SetSparse(FileStream f)
        {
            uint ret;
            return DeviceIoControl(f.SafeFileHandle.DangerousGetHandle(), 0x900C4, IntPtr.Zero, 0, IntPtr.Zero, 0, out ret, IntPtr.Zero);
        }
    }

    // ------------------------------------------------------------------ boot.img
    public static class BootImage
    {
        static readonly byte[] FdtMagic = { 0xd0, 0x0d, 0xfe, 0xed };

        /// <summary>boot.img を outDir に Image / ramdisk.cpio.gz / dtbN.dtb / info.json として書き出す。</summary>
        public static void Unpack(string src, string outDir, Report r)
        {
            Directory.CreateDirectory(outDir);
            byte[] kernel, ramdisk, hdr = new byte[4096];
            uint ks, ka, rs, ra, ta, ps, osv;
            string cmdline;
            using (FileStream f = File.OpenRead(src))
            {
                Bin.ReadExact(f, hdr, hdr.Length);
                if (Encoding.ASCII.GetString(hdr, 0, 8) != "ANDROID!") throw new Exception("Android の boot.img ではありません: " + src);
                ks = Bin.U32(hdr, 8); ka = Bin.U32(hdr, 12); rs = Bin.U32(hdr, 16); ra = Bin.U32(hdr, 20);
                ta = Bin.U32(hdr, 32); ps = Bin.U32(hdr, 36); osv = Bin.U32(hdr, 44);
                int cl = 0;
                while (cl < 512 && hdr[0x40 + cl] != 0) cl++;
                cmdline = Encoding.UTF8.GetString(hdr, 0x40, cl);
                long koff = ps, roff = koff + (ks + ps - 1) / ps * ps;
                kernel = new byte[ks];
                ramdisk = new byte[rs];
                f.Seek(koff, SeekOrigin.Begin);
                Bin.ReadExact(f, kernel, kernel.Length);
                f.Seek(roff, SeekOrigin.Begin);
                Bin.ReadExact(f, ramdisk, ramdisk.Length);
            }

            // Qualcomm の "UNCOMPRESSED_IMG" ラッパ (16 バイトの印 + 4 バイトのサイズ) を外す
            bool wrapped = kernel.Length >= 20 && Encoding.ASCII.GetString(kernel, 0, 16) == "UNCOMPRESSED_IMG";
            object wrapSize = null;
            byte[] body = kernel;
            if (wrapped)
            {
                wrapSize = Bin.U32(kernel, 16);
                body = new byte[kernel.Length - 20];
                Buffer.BlockCopy(kernel, 20, body, 0, body.Length);
            }

            // 追記 DTB を探す
            List<int[]> dtbs = new List<int[]>();
            int pos = 0;
            while (true)
            {
                pos = Bin.IndexOf(body, FdtMagic, pos);
                if (pos < 0) break;
                uint total = pos + 24 <= body.Length ? Bin.U32BE(body, pos + 4) : 0;
                uint version = pos + 24 <= body.Length ? Bin.U32BE(body, pos + 20) : 0;
                if (total > 0x100 && total <= body.Length - pos && version == 17)
                {
                    dtbs.Add(new int[] { pos, (int)total });
                    pos += (int)total;
                }
                else pos += 4;
            }

            int imageEnd = dtbs.Count > 0 ? dtbs[0][0] : body.Length;
            using (FileStream o = File.Create(Path.Combine(outDir, "Image"))) o.Write(body, 0, imageEnd);
            File.WriteAllBytes(Path.Combine(outDir, "ramdisk.cpio.gz"), ramdisk);
            List<object> dtbInfo = new List<object>();
            for (int i = 0; i < dtbs.Count; i++)
            {
                using (FileStream o = File.Create(Path.Combine(outDir, "dtb" + i + ".dtb"))) o.Write(body, dtbs[i][0], dtbs[i][1]);
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["offset"] = "0x" + dtbs[i][0].ToString("x");
                d["size"] = dtbs[i][1];
                dtbInfo.Add(d);
            }
            Dictionary<string, object> info = new Dictionary<string, object>();
            info["source"] = Path.GetFileName(src);
            info["kernel_addr"] = "0x" + ka.ToString("x");
            info["ramdisk_addr"] = "0x" + ra.ToString("x");
            info["tags_addr"] = "0x" + ta.ToString("x");
            info["page_size"] = ps;
            info["kernel_size"] = ks;
            info["ramdisk_size"] = rs;
            info["os_version"] = ((osv >> 25) & 0x7f) + "." + ((osv >> 18) & 0x7f) + "." + ((osv >> 11) & 0x7f);
            info["os_patch"] = (((osv >> 4) & 0x7f) + 2000) + "-" + (osv & 0xf).ToString("00");
            info["cmdline"] = cmdline;
            info["uncompressed_img_wrapper"] = wrapped;
            info["wrapper_size_field"] = wrapSize;
            info["image_size"] = imageEnd;
            info["dtbs"] = dtbInfo;
            File.WriteAllText(Path.Combine(outDir, "info.json"), new JavaScriptSerializer().Serialize(info));
            r.L("boot.img: kernel " + imageEnd + " bytes, ramdisk " + rs + " bytes, " + dtbs.Count + " dtb");
        }
    }

    // ------------------------------------------------------------------ ramdisk
    public static class Ramdisk
    {
        class Entry
        {
            public string Name;
            public uint Mode, Uid, Gid, Nlink, Mtime, Dmaj, Dmin, Rmaj, Rmin;
            public byte[] Data;
            public Entry(string name, uint mode, uint nlink, byte[] data) { Name = name; Mode = mode; Nlink = nlink; Data = data; }
            public Entry() { }
        }

        const uint DirMode = 0x41ED;      // 0o040755
        const uint ExecMode = 0x81E8;     // 0o100750
        const uint FileMode = 0x81A4;     // 0o100644
        static readonly Encoding Utf8 = new UTF8Encoding(false);

        static List<Entry> ReadCpio(byte[] d)
        {
            List<Entry> ents = new List<Entry>();
            int pos = 0;
            while (true)
            {
                if (Encoding.ASCII.GetString(d, pos, 6) != "070701") throw new Exception("cpio の形式が違います (位置 " + pos + ")");
                uint[] f = new uint[13];
                for (int i = 0; i < 13; i++) f[i] = Convert.ToUInt32(Encoding.ASCII.GetString(d, pos + 6 + i * 8, 8), 16);
                int nsize = (int)f[11], fsize = (int)f[6];
                string name = Utf8.GetString(d, pos + 110, nsize - 1);
                pos = (pos + 110 + nsize + 3) & ~3;
                byte[] body = new byte[fsize];
                Buffer.BlockCopy(d, pos, body, 0, fsize);
                pos = (pos + fsize + 3) & ~3;
                if (name == "TRAILER!!!") break;
                Entry e = new Entry();
                e.Name = name; e.Mode = f[1]; e.Uid = f[2]; e.Gid = f[3]; e.Nlink = f[4]; e.Mtime = f[5];
                e.Dmaj = f[7]; e.Dmin = f[8]; e.Rmaj = f[9]; e.Rmin = f[10]; e.Data = body;
                ents.Add(e);
            }
            return ents;
        }

        static byte[] WriteCpio(List<Entry> ents)
        {
            MemoryStream o = new MemoryStream();
            for (int i = 0; i < ents.Count; i++) Emit(o, (uint)(300000 + i), ents[i]);
            Emit(o, 0, new Entry("TRAILER!!!", 0, 1, new byte[0]));
            while (o.Length % 512 != 0) o.WriteByte(0);
            return o.ToArray();
        }

        static void Emit(MemoryStream o, uint ino, Entry e)
        {
            byte[] name = Utf8.GetBytes(e.Name + "\0");
            StringBuilder h = new StringBuilder("070701");
            foreach (uint v in new uint[] { ino, e.Mode, e.Uid, e.Gid, e.Nlink, e.Mtime, (uint)e.Data.Length,
                                            e.Dmaj, e.Dmin, e.Rmaj, e.Rmin, (uint)name.Length, 0 })
                h.Append(v.ToString("X8"));
            byte[] hb = Encoding.ASCII.GetBytes(h.ToString());
            o.Write(hb, 0, hb.Length);
            o.Write(name, 0, name.Length);
            while ((o.Length & 3) != 0) o.WriteByte(0);
            o.Write(e.Data, 0, e.Data.Length);
            while ((o.Length & 3) != 0) o.WriteByte(0);
        }

        static string SetProps(string text, List<KeyValuePair<string, string>> props)
        {
            List<string> lines = new List<string>(text.Split('\n'));
            HashSet<string> seen = new HashSet<string>();
            Regex key = new Regex(@"^([A-Za-z0-9_.\-]+)=");
            for (int i = 0; i < lines.Count; i++)
            {
                Match m = key.Match(lines[i]);
                if (!m.Success) continue;
                foreach (KeyValuePair<string, string> p in props)
                {
                    if (p.Key != m.Groups[1].Value) continue;
                    lines[i] = p.Key + "=" + p.Value;
                    seen.Add(p.Key);
                }
            }
            List<string> extra = new List<string>();
            foreach (KeyValuePair<string, string> p in props) if (!seen.Contains(p.Key)) extra.Add(p.Key + "=" + p.Value);
            if (extra.Count > 0)
            {
                lines.AddRange(new string[] { "#", "# CLOVA DESK EMULATOR", "#" });
                lines.AddRange(extra);
                lines.Add("");
            }
            return string.Join("\n", lines);
        }

        static List<KeyValuePair<string, string>> Props(params string[] kv)
        {
            List<KeyValuePair<string, string>> l = new List<KeyValuePair<string, string>>();
            for (int i = 0; i < kv.Length; i += 2) l.Add(new KeyValuePair<string, string>(kv[i], kv[i + 1]));
            return l;
        }

        /// <summary>srcGz (実機の ramdisk) を書き換えて dstGz に出す。extra は (ramdisk 内の名前, PC 上のパス)。無いものは飛ばす。</summary>
        public static void Build(string srcGz, string overlay, string dstGz, List<KeyValuePair<string, string>> extra, Report r)
        {
            List<Entry> ents;
            using (FileStream f = File.OpenRead(srcGz))
            using (GZipStream gz = new GZipStream(f, CompressionMode.Decompress))
            using (MemoryStream m = new MemoryStream())
            {
                gz.CopyTo(m);
                ents = ReadCpio(m.ToArray());
            }
            Dictionary<string, Entry> byName = new Dictionary<string, Entry>();
            foreach (Entry e in ents) byName[e.Name] = e;

            Action<string, Func<string, string>> edit = delegate(string name, Func<string, string> fn)
            {
                Entry e = byName[name];
                byte[] now = Utf8.GetBytes(fn(Utf8.GetString(e.Data)));
                if (Convert.ToBase64String(now) == Convert.ToBase64String(e.Data)) r.L("warning: " + name + " unchanged");
                e.Data = now;
            };

            // fstab: system の dm-verity と userdata の強制暗号化を外す
            edit("fstab.qcom", delegate(string t)
            {
                t = Regex.Replace(t, @"(by-name/system\s.*\s)wait,verify\b", "${1}wait");
                return t.Replace("forceencrypt=footer", "encryptable=footer");
            });

            // default.prop (理由は tools の旧 make_ramdisk.py と同じ。docs/architecture.md)
            edit("default.prop", delegate(string t)
            {
                return SetProps(t, Props(
                    "ro.secure", "1",
                    "ro.adb.secure", "1",
                    "ro.debuggable", "1",
                    "persist.sys.usb.config", "adb",
                    "service.adb.tcp.port", "5555",
                    "ro.hardware.gralloc", "default",
                    "ro.hardware.audio.primary", "default",
                    "ro.hardware.keystore", "default",
                    "ro.emu.clova", "1",
                    "dalvik.vm.image-dex2oat-flags", "--no-watch-dog",
                    "dalvik.vm.dex2oat-flags", "--no-watch-dog"));
            });

            // init.rc: エミュレータ用 rc を読み込む / シリアルコンソールのシェルを root にする
            edit("init.rc", delegate(string t)
            {
                int i = t.IndexOf("import /init.usb.rc\n", StringComparison.Ordinal);
                if (i >= 0) t = t.Substring(0, i) + "import /init.usb.rc\nimport /init.emu.rc\n" + t.Substring(i + "import /init.usb.rc\n".Length);
                Regex console = new Regex("(service console /system/bin/sh\n(?:    .*\n)*?)    user shell\n    group shell log readproc\n");
                return console.Replace(t, "${1}    user root\n    group root shell log readproc\n", 1);
            });

            // 純正 adbd の USB 設定トリガを外す (adbd は init.emu.rc の adbd-emu が TCP で動かす)
            List<string> rcs = new List<string>();
            foreach (string n in byName.Keys) if (n.EndsWith(".rc", StringComparison.Ordinal) && (byName[n].Mode & 0xF000) == 0x8000) rcs.Add(n);
            rcs.Sort(StringComparer.Ordinal);
            Regex adbd = new Regex(@"^[ \t]+(?:start|stop|restart) adbd[ \t]*\n", RegexOptions.Multiline);
            foreach (string rc in rcs)
            {
                string old = Utf8.GetString(byName[rc].Data);
                string now = adbd.Replace(old, "");
                if (now == old) continue;
                byName[rc].Data = Utf8.GetBytes(now);
                r.L(rc + ": removed adbd start/stop triggers");
            }

            // overlay (os.walk と同じ順: そのフォルダのファイル、次にサブフォルダ)
            AddOverlay(overlay, overlay, ents, byName, r);

            foreach (KeyValuePair<string, string> x in extra)
            {
                if (!File.Exists(x.Value)) { r.L("extra: " + x.Value + " not found, skipped (" + x.Key + ")"); continue; }
                byte[] data = File.ReadAllBytes(x.Value);
                AddParents(x.Key, ents, byName);
                if (byName.ContainsKey(x.Key)) byName[x.Key].Data = data;
                else Add(new Entry(x.Key, FileMode, 1, data), ents, byName);
                r.L("extra: add " + x.Key + " (" + data.Length + " bytes)");
            }

            byte[] raw = WriteCpio(ents);
            using (FileStream o = File.Create(dstGz))
            using (GZipStream gz = new GZipStream(o, CompressionLevel.Optimal)) gz.Write(raw, 0, raw.Length);
            r.L("wrote " + dstGz + ": " + ents.Count + " entries, " + new FileInfo(dstGz).Length + " bytes");
        }

        static void AddOverlay(string top, string dir, List<Entry> ents, Dictionary<string, Entry> byName, Report r)
        {
            foreach (string full in Directory.GetFiles(dir))
            {
                string fn = Path.GetFileName(full);
                string name = full.Substring(top.Length).TrimStart('\\', '/').Replace('\\', '/');
                byte[] data = File.ReadAllBytes(full);
                if (Ends(fn, ".rc") || Ends(fn, ".sh") || Ends(fn, ".prop") || Ends(fn, ".txt") || name.StartsWith("fstab", StringComparison.Ordinal))
                    data = StripCr(data);
                uint mode = Ends(fn, ".rc") || Ends(fn, ".sh") || ("/" + name).Contains("/bin/") ? ExecMode : FileMode;
                if (byName.ContainsKey(name))
                {
                    byName[name].Data = data;
                    r.L("overlay: replace " + name);
                }
                else
                {
                    AddParents(name, ents, byName);
                    Add(new Entry(name, mode, 1, data), ents, byName);
                    r.L("overlay: add " + name + " (" + data.Length + " bytes)");
                }
            }
            foreach (string sub in Directory.GetDirectories(dir)) AddOverlay(top, sub, ents, byName, r);
        }

        static bool Ends(string s, string suffix) { return s.EndsWith(suffix, StringComparison.Ordinal); }

        /// <summary>CR LF を LF に (バイト列のまま。文字コードに依らない)。</summary>
        static byte[] StripCr(byte[] d)
        {
            MemoryStream o = new MemoryStream(d.Length);
            for (int i = 0; i < d.Length; i++)
            {
                if (d[i] == '\r' && i + 1 < d.Length && d[i + 1] == '\n') continue;
                o.WriteByte(d[i]);
            }
            return o.ToArray();
        }

        static void AddParents(string name, List<Entry> ents, Dictionary<string, Entry> byName)
        {
            string[] parts = name.Split('/');
            for (int i = 1; i < parts.Length; i++)
            {
                string d = string.Join("/", parts, 0, i);
                if (!byName.ContainsKey(d)) Add(new Entry(d, DirMode, 2, new byte[0]), ents, byName);
            }
        }

        static void Add(Entry e, List<Entry> ents, Dictionary<string, Entry> byName)
        {
            ents.Add(e);
            byName[e.Name] = e;
        }
    }

    // ------------------------------------------------------------------ GPT ディスク
    public static class GptDisk
    {
        const int Sector = 512, Align = 1024 * 1024, Chunk = 4 * 1024 * 1024, NumEntries = 128, EntrySize = 128;
        static readonly Guid TypeLinux = new Guid("0FC63DAF-8483-4772-8E79-3D69D8477DE4");
        static readonly Guid Ns = new Guid("6f0e3c1a-9d0b-4c55-9d4e-c10a7a5de5c0");

        public class Part
        {
            public int Index;
            public string Name, Source;
            public long Offset, Size;
        }

        static long AlignUp(long x, long a) { return (x + a - 1) / a * a; }

        /// <summary>imgDir の N.name.img から outPath を作り、配置を outPath + ".json" に書く。imgDir は読むだけ。</summary>
        public static List<Part> Build(string imgDir, string outPath, int cacheMb, int userdataMb, Report r)
        {
            SortedDictionary<int, string[]> dumps = new SortedDictionary<int, string[]>();
            Regex re = new Regex(@"^(\d+)\.(.+)\.img$");
            foreach (string full in Directory.GetFiles(imgDir))
            {
                Match m = re.Match(Path.GetFileName(full));
                if (m.Success) dumps[int.Parse(m.Groups[1].Value)] = new string[] { m.Groups[2].Value, full };
            }
            if (dumps.Count == 0) throw new Exception("パーティションのダンプ (N.name.img) が見つかりません: " + imgDir);

            int last = 0;
            foreach (int k in dumps.Keys) last = Math.Max(last, k);
            List<Part> table = new List<Part>();
            long off = Align, srcTotal = 0;
            for (int i = 0; i <= last + 1; i++)
            {
                string name, src = null;
                long size;
                if (i == last + 1) { name = "userdata"; size = (long)userdataMb * 1024 * 1024; }
                else if (dumps.ContainsKey(i)) { name = dumps[i][0]; src = dumps[i][1]; size = new FileInfo(src).Length; srcTotal += size; }
                else
                {
                    // ダンプに欠けている番号。Clova Desk では 26 番 = cache
                    r.L("note: partition #" + i + " missing in dump -> empty 'cache' (" + cacheMb + " MiB)");
                    name = "cache"; size = (long)cacheMb * 1024 * 1024;
                }
                Part p = new Part();
                p.Index = table.Count; p.Name = name; p.Source = src; p.Offset = off; p.Size = AlignUp(size, Sector);
                table.Add(p);
                off = AlignUp(off + p.Size, Align);
            }
            long total = off + Align;               // 末尾にバックアップ GPT 用の余白
            long totalLba = total / Sector;

            byte[] entries = new byte[NumEntries * EntrySize];
            byte[] typeLe = TypeLinux.ToByteArray();
            foreach (Part p in table)
            {
                int o = p.Index * EntrySize;
                Buffer.BlockCopy(typeLe, 0, entries, o, 16);
                Buffer.BlockCopy(Bin.Uuid5Le(Ns, "part-" + p.Name), 0, entries, o + 16, 16);
                Bin.Put64(entries, o + 32, (ulong)(p.Offset / Sector));
                Bin.Put64(entries, o + 40, (ulong)((p.Offset + p.Size) / Sector - 1));
                byte[] nm = Encoding.Unicode.GetBytes(p.Name);
                Buffer.BlockCopy(nm, 0, entries, o + 56, Math.Min(nm.Length, 72));
            }
            uint entriesCrc = Bin.Crc32(entries, 0, entries.Length);
            long entriesLbas = entries.Length / Sector;
            byte[] diskGuid = Bin.Uuid5Le(Ns, "clova-desk-emmc");

            Func<long, long, long, byte[]> header = delegate(long my, long alt, long entriesLba)
            {
                byte[] h = new byte[Sector];
                Encoding.ASCII.GetBytes("EFI PART", 0, 8, h, 0);
                Bin.Put32(h, 8, 0x00010000); Bin.Put32(h, 12, 92);
                Bin.Put64(h, 24, (ulong)my); Bin.Put64(h, 32, (ulong)alt);
                Bin.Put64(h, 40, (ulong)(2 + entriesLbas)); Bin.Put64(h, 48, (ulong)(totalLba - 2 - entriesLbas));
                Buffer.BlockCopy(diskGuid, 0, h, 56, 16);
                Bin.Put64(h, 72, (ulong)entriesLba); Bin.Put32(h, 80, NumEntries); Bin.Put32(h, 84, EntrySize); Bin.Put32(h, 88, entriesCrc);
                Bin.Put32(h, 16, Bin.Crc32(h, 0, 92));
                return h;
            };

            // protective MBR
            byte[] mbr = new byte[Sector];
            mbr[446] = 0; mbr[447] = 0x00; mbr[448] = 0x02; mbr[449] = 0x00;
            mbr[450] = 0xEE; mbr[451] = 0xFF; mbr[452] = 0xFF; mbr[453] = 0xFF;
            Bin.Put32(mbr, 454, 1); Bin.Put32(mbr, 458, (uint)Math.Min(totalLba - 1, 0xFFFFFFFFL));
            mbr[510] = 0x55; mbr[511] = 0xAA;

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath)));
            long done = 0;
            using (FileStream o = new FileStream(outPath, FileMode.Create, FileAccess.ReadWrite))
            {
                if (!Bin.SetSparse(o)) r.L("warning: FSCTL_SET_SPARSE failed; image will not be sparse");
                // 注意: SetLength は拡張部分を実際に 0 で埋めることがあるので使わない。末尾のバックアップ GPT でサイズを決める
                o.Write(mbr, 0, mbr.Length);
                byte[] h1 = header(1, totalLba - 1, 2);
                o.Write(h1, 0, h1.Length);
                o.Write(entries, 0, entries.Length);
                byte[] buf = new byte[Chunk];
                foreach (Part p in table)
                {
                    if (p.Source == null) continue;
                    long written = 0, pos = p.Offset;
                    using (FileStream s = File.OpenRead(p.Source))
                    {
                        int n;
                        while ((n = s.Read(buf, 0, Chunk)) > 0)
                        {
                            if (!Bin.AllZero(buf, n))
                            {
                                o.Seek(pos, SeekOrigin.Begin);
                                o.Write(buf, 0, n);
                                written += n;
                            }
                            pos += n;
                            done += n;
                            r.P((double)done / Math.Max(1, srcTotal));
                        }
                    }
                    r.L(string.Format("  {0,3} {1,-14} off=0x{2:x10} size={3,11} written={4}", p.Index + 1, p.Name, p.Offset, p.Size, written));
                }
                o.Seek((totalLba - 1 - entriesLbas) * Sector, SeekOrigin.Begin);
                o.Write(entries, 0, entries.Length);
                byte[] h2 = header(totalLba - 1, 1, totalLba - 1 - entriesLbas);
                o.Write(h2, 0, h2.Length);
            }

            // 配置 (format_data.py / FsImage が読む)
            StringBuilder j = new StringBuilder();
            JavaScriptSerializer js = new JavaScriptSerializer();
            j.Append("{\n  \"disk\": ").Append(js.Serialize(Path.GetFullPath(outPath))).Append(",\n  \"size\": ").Append(total)
             .Append(",\n  \"sector\": ").Append(Sector).Append(",\n  \"partitions\": [");
            for (int i = 0; i < table.Count; i++)
            {
                Part p = table[i];
                j.Append(i == 0 ? "\n" : ",\n").Append("    {\"index\": ").Append(p.Index).Append(", \"name\": ").Append(js.Serialize(p.Name))
                 .Append(", \"offset\": ").Append(p.Offset).Append(", \"size\": ").Append(p.Size)
                 .Append(", \"first_lba\": ").Append(p.Offset / Sector).Append(", \"last_lba\": ").Append((p.Offset + p.Size) / Sector - 1)
                 .Append(", \"source\": ").Append(p.Source == null ? "null" : js.Serialize(p.Source)).Append("}");
            }
            j.Append("\n  ]\n}\n");
            File.WriteAllText(outPath + ".json", j.ToString(), new UTF8Encoding(false));
            r.L(string.Format("disk: {0}  size={1:0.00} GiB, {2} partitions", outPath, total / 1073741824.0, table.Count));
            return table;
        }

        /// <summary>outPath + ".json" の配置を読む。</summary>
        public static List<Part> Load(string diskPath)
        {
            Dictionary<string, object> meta = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(diskPath + ".json"));
            List<Part> l = new List<Part>();
            foreach (object o in (System.Collections.ArrayList)meta["partitions"])
            {
                Dictionary<string, object> d = (Dictionary<string, object>)o;
                Part p = new Part();
                p.Index = Convert.ToInt32(d["index"]); p.Name = (string)d["name"];
                p.Offset = Convert.ToInt64(d["offset"]); p.Size = Convert.ToInt64(d["size"]);
                p.Source = d["source"] as string;
                l.Add(p);
            }
            return l;
        }
    }

    // ------------------------------------------------------------------ 空の ext4 (tools\fsimage.py make が作る .fsimg)
    public static class FsImage
    {
        /// <summary>.fsimg を disk の該当パーティションへ書き込む。パーティションの大きさが違えば例外。</summary>
        public static void Apply(string disk, string[] templates, Report r)
        {
            Dictionary<string, GptDisk.Part> parts = new Dictionary<string, GptDisk.Part>();
            foreach (GptDisk.Part p in GptDisk.Load(disk)) parts[p.Name] = p;
            using (FileStream o = new FileStream(disk, FileMode.Open, FileAccess.ReadWrite))
            {
                foreach (string t in templates)
                {
                    using (FileStream f = File.OpenRead(t))
                    using (GZipStream gz = new GZipStream(f, CompressionMode.Decompress))
                    {
                        byte[] magic = new byte[6];
                        Bin.ReadExact(gz, magic, 6);
                        if (Encoding.ASCII.GetString(magic) != "VCFS1\n") throw new Exception(".fsimg ではありません: " + t);
                        MemoryStream line = new MemoryStream();
                        int c;
                        while ((c = gz.ReadByte()) >= 0 && c != '\n') line.WriteByte((byte)c);
                        Dictionary<string, object> h = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(Encoding.UTF8.GetString(line.ToArray()));
                        string name = (string)h["name"];
                        if (!parts.ContainsKey(name)) throw new Exception(t + ": パーティション " + name + " がディスクにありません");
                        GptDisk.Part p = parts[name];
                        if (p.Size != Convert.ToInt64(h["part_size"]))
                            throw new Exception(t + ": " + h["part_size"] + " バイト用ですが、" + name + " は " + p.Size + " バイトです");
                        byte[] rec = new byte[12], buf = new byte[0];
                        long written = 0;
                        while (true)
                        {
                            Bin.ReadExact(gz, rec, 12);
                            long off = (long)BitConverter.ToUInt64(rec, 0);
                            int n = (int)BitConverter.ToUInt32(rec, 8);
                            if (n == 0) break;
                            if (buf.Length < n) buf = new byte[n];
                            Bin.ReadExact(gz, buf, n);
                            o.Seek(p.Offset + off, SeekOrigin.Begin);
                            o.Write(buf, 0, n);
                            written += n;
                        }
                        r.L("formatted " + name + ": " + h["blocks"] + " blocks at offset 0x" + p.Offset.ToString("x") + " (" + written + " bytes)");
                    }
                }
            }
        }
    }

    // ------------------------------------------------------------------ 証明書
    /// <summary>
    /// ダミーサーバと MITM 用の証明書 (旧 tools\make_certs.sh)。一度作ったものは作り直さない。
    ///   work\certs\ca.pfx, ca.crt        自前の CA (MITM がホストごとの証明書をその場で作る。パスワード emu)
    ///   work\certs\server.pfx            ダミーサーバの証明書 (パスワード emu)
    ///   ramdisk_overlay\emu\ca\&lt;hash&gt;.0  Android のシステム信頼ストアの形式の CA (起動時に overlayfs で重ねる)
    /// 有効期間は 2020 年から: ゲストの時計が遅れても通る。
    /// </summary>
    public static class Certs
    {
        static readonly string[] SanDns = { "localhost", "auth.clova.ai", "prod-ni-cic.clova.ai", "clova-authgw.line-apps.com", "clova-cic.line-apps.com" };
        static readonly string[] SanIp = { "10.0.3.2", "127.0.0.1" };     // 10.0.3.2: 仮想 Wi-Fi から見た PC

        public static void Ensure(string root, Report r)
        {
            string dir = Path.Combine(root, "work\\certs"), overlay = Path.Combine(root, "ramdisk_overlay\\emu\\ca");
            string caPfx = Path.Combine(dir, "ca.pfx"), srvPfx = Path.Combine(dir, "server.pfx");
            if (File.Exists(caPfx) && File.Exists(srvPfx) && Directory.Exists(overlay) && Directory.GetFiles(overlay, "*.0").Length > 0)
            {
                r.L("certificates: present (work\\certs)");
                return;
            }
            Directory.CreateDirectory(dir);
            Directory.CreateDirectory(overlay);
            DateTimeOffset from = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

            using (RSA caKey = new RSACng(2048))
            using (RSA srvKey = new RSACng(2048))
            {
                CertificateRequest caReq = new CertificateRequest("CN=Clova Emulator CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
                caReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
                X509SubjectKeyIdentifierExtension ski = new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false);
                caReq.CertificateExtensions.Add(ski);
                using (X509Certificate2 ca = caReq.CreateSelfSigned(from, new DateTimeOffset(2040, 1, 1, 0, 0, 0, TimeSpan.Zero)))
                {
                    CertificateRequest srvReq = new CertificateRequest("CN=clova-emulator", srvKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
                    foreach (string ip in SanIp) san.AddIpAddress(IPAddress.Parse(ip));
                    foreach (string d in SanDns) san.AddDnsName(d);
                    srvReq.CertificateExtensions.Add(san.Build());
                    srvReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
                    srvReq.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
                    OidCollection eku = new OidCollection();
                    eku.Add(new Oid("1.3.6.1.5.5.7.3.1"));                  // serverAuth
                    srvReq.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
                    srvReq.CertificateExtensions.Add(AuthorityKeyId(ski.SubjectKeyIdentifier));
                    byte[] serial = new byte[16];
                    using (RandomNumberGenerator rng = RandomNumberGenerator.Create()) rng.GetBytes(serial);
                    serial[0] &= 0x7F;
                    using (X509Certificate2 srvPub = srvReq.Create(ca, from, new DateTimeOffset(2038, 1, 1, 0, 0, 0, TimeSpan.Zero), serial))
                    using (X509Certificate2 srv = srvPub.CopyWithPrivateKey(srvKey))
                    {
                        X509Certificate2Collection chain = new X509Certificate2Collection();
                        chain.Add(srv);
                        chain.Add(new X509Certificate2(ca.RawData));
                        File.WriteAllBytes(srvPfx, chain.Export(X509ContentType.Pfx, "emu"));
                    }
                    File.WriteAllBytes(caPfx, ca.Export(X509ContentType.Pfx, "emu"));
                    string pem = Pem(ca.RawData);
                    File.WriteAllText(Path.Combine(dir, "ca.crt"), pem, Encoding.ASCII);
                    foreach (string old in Directory.GetFiles(overlay, "*.0")) File.Delete(old);
                    string hash = SubjectHashOld(ca.SubjectName.RawData);
                    File.WriteAllText(Path.Combine(overlay, hash + ".0"), pem, Encoding.ASCII);
                    r.L("certificates: created (work\\certs, CA hash " + hash + ")");
                }
            }
        }

        /// <summary>authorityKeyIdentifier (2.5.29.35): SEQUENCE { [0] keyIdentifier }。.NET Framework には組み立て用のクラスが無い。</summary>
        static X509Extension AuthorityKeyId(string skiHex)
        {
            byte[] id = new byte[skiHex.Length / 2];
            for (int i = 0; i < id.Length; i++) id[i] = Convert.ToByte(skiHex.Substring(i * 2, 2), 16);
            byte[] der = new byte[4 + id.Length];
            der[0] = 0x30; der[1] = (byte)(2 + id.Length); der[2] = 0x80; der[3] = (byte)id.Length;
            Buffer.BlockCopy(id, 0, der, 4, id.Length);
            return new X509Extension(new Oid("2.5.29.35"), der, false);
        }

        /// <summary>openssl x509 -subject_hash_old と同じ値 (Android 7 の信頼ストアのファイル名)。</summary>
        public static string SubjectHashOld(byte[] subjectDer)
        {
            byte[] md;
            using (MD5 m = MD5.Create()) md = m.ComputeHash(subjectDer);
            return ((uint)(md[0] | md[1] << 8 | md[2] << 16 | md[3] << 24)).ToString("x8");
        }

        static string Pem(byte[] der)
        {
            string b = Convert.ToBase64String(der);
            StringBuilder s = new StringBuilder("-----BEGIN CERTIFICATE-----\n");
            for (int i = 0; i < b.Length; i += 64) s.Append(b.Substring(i, Math.Min(64, b.Length - i))).Append('\n');
            return s.Append("-----END CERTIFICATE-----\n").ToString();
        }
    }

    // ------------------------------------------------------------------ まとめ
    public class Setup
    {
        public string Root, ImgDir;
        public int CacheMB = 256, UserdataMB = 8192;
        public bool RebuildDisk;

        public string Kernel { get { return Path.Combine(Root, "kernel\\Image"); } }
        public string WlanKo { get { return Path.Combine(Root, "kernel\\wlan.ko"); } }
        public string Disk { get { return Path.Combine(Root, "images\\emmc.img"); } }
        public string RamdiskOut { get { return Path.Combine(Root, "images\\ramdisk-emu.cpio.gz"); } }
        public string Qemu { get { return Path.Combine(Root, "runtime\\qemu\\qemu-system-aarch64.exe"); } }

        public Setup(string root) { Root = root; ImgDir = Path.Combine(root, "img"); }

        /// <summary>起動に必要なものが揃っているか。足りないものの一覧 (空なら揃っている)。</summary>
        public List<string> Missing()
        {
            List<string> m = new List<string>();
            foreach (string p in new string[] { Qemu, Kernel, WlanKo, RamdiskOut, Disk })
                if (!File.Exists(p)) m.Add(p.Substring(Root.Length + 1));
            return m;
        }

        /// <summary>ダンプのフォルダとして使えるか。だめなら理由、よければ null。</summary>
        public static string CheckImgDir(string dir)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return "フォルダがありません";
            foreach (string f in new string[] { "22.boot.img", "25.system.img" })
                if (!File.Exists(Path.Combine(dir, f))) return f + " がありません";
            return null;
        }

        public void Run(Report r)
        {
            string bad = CheckImgDir(ImgDir);
            if (bad != null) throw new Exception("実機ダンプ " + ImgDir + ": " + bad);
            if (!File.Exists(Kernel) || !File.Exists(WlanKo))
                throw new Exception("kernel\\Image または kernel\\wlan.ko がありません。リリース版を使うか、"
                    + "scripts\\fetch-runtime.ps1 -Only prebuilt で取得するか、docs/build.md の手順でビルドしてください");
            string work = Path.Combine(Root, "work"), images = Path.Combine(Root, "images");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(images);

            r.S("boot.img を展開しています");
            r.P(-1);
            BootImage.Unpack(Path.Combine(ImgDir, "22.boot.img"), Path.Combine(work, "boot"), r);

            BuildRamdisk(r);

            if (!RebuildDisk && File.Exists(Disk))
            {
                r.L("disk image exists, kept (rebuilding wipes userdata)");
                r.P(1);
                return;
            }
            BuildDisk(r);
        }

        /// <summary>証明書と ramdisk (work\boot に展開済みの boot.img が要る)。Frida を後から入れたときも呼ぶ。</summary>
        public void BuildRamdisk(Report r)
        {
            string work = Path.Combine(Root, "work");
            if (!File.Exists(Path.Combine(work, "boot\\ramdisk.cpio.gz"))) throw new Exception("work\\boot がありません。初回セットアップをやり直してください");
            r.S("証明書を確認しています");
            Certs.Ensure(Root, r);          // CA は ramdisk に入るので、ramdisk より先に

            r.S("ramdisk を作成しています");
            List<KeyValuePair<string, string>> extra = new List<KeyValuePair<string, string>>();
            extra.Add(new KeyValuePair<string, string>("emu/wlan.ko", WlanKo));
            // frida 15.2.2 (任意、通信傍受): 取得済みのときだけ入れる
            foreach (string[] fr in new string[][] { new string[] { "emu/frida-server", "frida-server" }, new string[] { "emu/frida-gadget.so", "frida-gadget.so" } })
            {
                string p = Path.Combine(Root, "runtime\\frida15\\" + fr[1]);
                if (File.Exists(p)) extra.Add(new KeyValuePair<string, string>(fr[0], p));
            }
            Ramdisk.Build(Path.Combine(work, "boot\\ramdisk.cpio.gz"), Path.Combine(Root, "ramdisk_overlay"), RamdiskOut, extra, r);
        }

        /// <summary>管理画面の「起動時に傍受」(work\ui.json の capture、既定は ON)。</summary>
        public bool CaptureWanted()
        {
            try
            {
                Dictionary<string, object> conf = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(Root, "work\\ui.json")));
                object v;
                if (conf != null && conf.TryGetValue("capture", out v) && v is bool) return (bool)v;
            }
            catch (Exception) { }
            return true;
        }

        /// <summary>Frida が無いか、ramdisk が Frida より古い (後から入れて、まだ ramdisk に入っていない)。</summary>
        public bool FridaNeeded()
        {
            if (!new Fetch(Root, new Report()).Present(Fetch.Frida)) return true;
            string server = Path.Combine(Root, "runtime\\frida15\\frida-server");
            return File.Exists(RamdiskOut) && File.GetLastWriteTimeUtc(RamdiskOut) < File.GetLastWriteTimeUtc(server);
        }

        void BuildDisk(Report r)
        {
            string images = Path.Combine(Root, "images");
            r.S("ディスクイメージを作成しています");
            if (File.Exists(Disk)) File.Delete(Disk);
            GptDisk.Build(ImgDir, Disk, CacheMB, UserdataMB, r);

            r.S("cache と userdata を初期化しています");
            string[] tpl = { Path.Combine(images, "template\\cache-" + CacheMB + ".fsimg"), Path.Combine(images, "template\\userdata-" + UserdataMB + ".fsimg") };
            if (File.Exists(tpl[0]) && File.Exists(tpl[1])) FsImage.Apply(Disk, tpl, r);
            else FormatWithWsl(r);
            r.P(1);
        }

        /// <summary>空の ext4 の型が無いとき (独自のサイズ、ソースからの利用): WSL の mke2fs で作る。</summary>
        void FormatWithWsl(Report r)
        {
            string wsl = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "wsl.exe");
            if (!File.Exists(wsl))
                throw new Exception("images\\template に cache-" + CacheMB + " / userdata-" + UserdataMB + " の .fsimg が無く、WSL もありません。"
                    + "既定のサイズを使うか、WSL を入れてください");
            r.L("no ext4 template for these sizes: formatting with mke2fs in WSL");
            ProcessStartInfo psi = new ProcessStartInfo(wsl, "-- python3 \"" + WslPath(Path.Combine(Root, "tools\\format_data.py")) + "\" \"" + WslPath(Disk) + "\"");
            psi.UseShellExecute = false;
            psi.CreateNoWindow = true;
            psi.RedirectStandardOutput = true;
            psi.RedirectStandardError = true;
            using (Process p = Process.Start(psi))
            {
                string err = p.StandardError.ReadToEndAsync().Result;
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null) r.L(line);
                p.WaitForExit();
                if (p.ExitCode != 0) throw new Exception("WSL での初期化に失敗しました: " + err.Trim());
            }
        }

        static string WslPath(string p)
        {
            string full = Path.GetFullPath(p);
            return "/mnt/" + char.ToLowerInvariant(full[0]) + full.Substring(2).Replace('\\', '/');
        }
    }
}
