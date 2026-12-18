// Clova Desk エミュレータ マネージャ: ログの表示部品 (選択、検索、絞り込み) とログのパネル。ui.cs / ui_panels.cs の続き。
//
// LogView は見えている行だけを自分で描く読み取り専用のテキスト表示。1 件 = 1 行で、文字単位・複数行の選択ができる。
// WPF の ListBox は行単位でしか選べず、TextBox は行が増えると追記が重いため、どちらも使わない。
namespace ClovaEmu.Wpf
{
    using System.Globalization;
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Controls.Primitives;
    using System.Windows.Input;
    using System.Windows.Interop;
    using System.Windows.Media;
    using System.Windows.Media.TextFormatting;
    using System.Windows.Shell;
    using System.Windows.Threading;
    using Path = System.IO.Path;

    // ------------------------------------------------------------------ 1 件
    class LogItem
    {
        const int MaxShown = 8000;      // これより長い行は表示だけ省く (Raw と Msg には全部残る)

        public string Text;             // 表示する 1 行
        public string Raw, Msg, Tag = "", Pid = "", Level = "";
        public Brush Brush;
        public bool Minor;              // 既定では隠す (avc denied、重要でないパケット)
        public HttpItem Http;

        public LogItem(string text, string raw, string msg, Brush brush)
        {
            text = text.Replace("\t", "    ").Replace("\r", "").Replace("\n", " ");
            Text = text.Length > MaxShown ? text.Substring(0, MaxShown) + " …" : text;
            Raw = raw;
            Msg = msg;
            Brush = brush;
        }
    }

    /// <summary>1 往復の HTTP 通信 (work\http.log の 1 かたまり)。</summary>
    class HttpItem
    {
        static readonly Regex Req = new Regex(@"^> (\S+) (\S+) HTTP/", RegexOptions.Compiled);
        static readonly Regex Resp = new Regex(@"^< HTTP/\S+ (\d{3})", RegexOptions.Compiled);
        static readonly Regex Saved = new Regex(@"^[<>] \[保存: captures\\(.+)\]$", RegexOptions.Compiled);

        public string Time = "", Method = "", Target = "", Host = "", Status = "", Full;
        public bool Tls, Dummy;
        public readonly List<string> ReqHead = new List<string>(), RespHead = new List<string>();     // 1 行目を含む
        public string ReqBody = "", RespBody = "", ReqFile, RespFile;                                  // File は work\captures\ の名前

        public string Url { get { return Target.Contains("://") ? Target : (Tls ? "https://" : "http://") + Host + Target; } }

        public HttpItem(string text)
        {
            Full = text.TrimEnd('\n') + "\n";
            string[] ls = text.Split('\n');
            string[] p = Regex.Split(ls[0], @"\s{2,}");
            Time = p[0];
            Dummy = p.Length > 1 && !p[1].StartsWith("MITM");
            if (p.Length > 2) Host = p[2];
            Tls = ls[0].Contains("[TLS]");
            StringBuilder req = new StringBuilder(), resp = new StringBuilder();
            bool answer = false, body = false;
            for (int i = 1; i < ls.Length; i++)
            {
                string l = ls[i].TrimEnd('\r');
                Match m;
                if (!answer && (m = Resp.Match(l)).Success) { answer = true; body = false; Status = m.Groups[1].Value; RespHead.Add(l.Substring(2)); continue; }
                if ((m = Saved.Match(l)).Success) { if (answer) RespFile = m.Groups[1].Value; else ReqFile = m.Groups[1].Value; continue; }
                if (body) { (answer ? resp : req).Append(l).Append('\n'); continue; }
                string mark = answer ? "<" : ">";
                if (l == mark) body = true;                                                           // 次の行から本文
                else if (l.StartsWith(mark + " (本文")) (answer ? resp : req).Append(l.Substring(2)).Append('\n');
                else if (l.StartsWith(mark + " "))
                {
                    if (!answer && (m = Req.Match(l)).Success) { Method = m.Groups[1].Value; Target = m.Groups[2].Value; }
                    (answer ? RespHead : ReqHead).Add(l.Substring(2));
                }
            }
            ReqBody = req.ToString().Trim('\n');
            RespBody = resp.ToString().Trim('\n');
        }

        /// <summary>片側を読みやすく並べた文字列 (JSON は整形する)。</summary>
        public string Show(bool answer)
        {
            StringBuilder sb = new StringBuilder();
            foreach (string h in answer ? RespHead : ReqHead) sb.Append(h).Append('\n');
            string body = answer ? RespBody : ReqBody, file = answer ? RespFile : ReqFile;
            if (body.Length > 0)
            {
                sb.Append('\n');
                foreach (string l in body.Split('\n')) sb.Append(Pretty(l) ?? l).Append('\n');         // multipart の中の JSON も 1 行で入っている
            }
            if (file != null) sb.Append("\ncaptures\\").Append(file).Append('\n');
            return sb.ToString();
        }

        /// <summary>1 行の JSON に改行と字下げを入れる。値は書き換えない。JSON でなければ null。</summary>
        public static string Pretty(string s)
        {
            s = s.Trim();
            if (s.Length < 2 || (s[0] != '{' && s[0] != '[')) return null;
            StringBuilder sb = new StringBuilder();
            Stack<char> open = new Stack<char>();
            bool str = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (str)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < s.Length) sb.Append(s[++i]);
                    else if (c == '"') str = false;
                }
                else if (c == '"') { sb.Append(c); str = true; }
                else if (c == '{' || c == '[')
                {
                    char end = c == '{' ? '}' : ']';
                    sb.Append(c);
                    int j = i + 1;
                    while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                    if (j < s.Length && s[j] == end) { sb.Append(end); i = j; continue; }
                    open.Push(end);
                    sb.Append('\n').Append(' ', open.Count * 2);
                }
                else if (c == '}' || c == ']')
                {
                    if (open.Count == 0 || open.Pop() != c) return null;
                    sb.Append('\n').Append(' ', open.Count * 2).Append(c);
                }
                else if (c == ',') sb.Append(",\n").Append(' ', open.Count * 2);
                else if (c == ':') sb.Append(": ");
                else if (!char.IsWhiteSpace(c)) sb.Append(c);
            }
            return open.Count == 0 && !str ? sb.ToString() : null;
        }

        static string Quote(string s) { return "'" + s.Replace("'", "'\\''") + "'"; }

        /// <summary>同じ要求を送る curl コマンド (bash 用)。</summary>
        public string Curl(string captures)
        {
            StringBuilder sb = new StringBuilder("curl ").Append(Quote(Url));
            if (Method != "GET") sb.Append(" \\\n  -X ").Append(Method);
            if (Dummy) sb.Append(" \\\n  -k --connect-to ").Append(Quote(Host + ":127.0.0.1:" + DummyServer.DefaultPort));    // 10.0.3.2 は端末から見た PC
            for (int i = 1; i < ReqHead.Count; i++)
            {
                string name = ReqHead[i].Split(':')[0].Trim().ToLowerInvariant();
                if (name == "host" || name == "content-length" || name == "transfer-encoding" || name == "connection") continue;      // curl が付ける
                if (name == "accept-encoding") { sb.Append(" \\\n  --compressed"); continue; }
                sb.Append(" \\\n  -H ").Append(Quote(ReqHead[i]));
            }
            // 保存したファイルがあれば、改行も含めて元のままのそちらを使う
            if (ReqFile != null) sb.Append(" \\\n  --data-binary ").Append(Quote("@" + Path.Combine(captures, ReqFile).Replace('\\', '/')));
            else if (ReqBody.Length > 0) sb.Append(" \\\n  --data-binary ").Append(Quote(ReqBody));
            return sb.ToString();
        }
    }

    // ------------------------------------------------------------------ 絞り込み
    /// <summary>
    /// 空白区切りで、すべてに合う行を残す。
    ///   tag:OkHttp  -tag:wpa_supplicant  tag:Clova*  pid:1394  level:W  (Frida では host:)
    ///   ほかの語は正規表現。-語 で除外、"…" で空白を含む文字をそのまま探す。tag / pid / host を複数書くと、どれかに合えばよい。
    /// </summary>
    static class LogFilter
    {
        const string Levels = "VDIWEF";
        static readonly Regex Token = new Regex("(-?)(?:(tag|host|pid|level):)?(?:\"([^\"]*)\"?|(\\S+))", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static Func<LogItem, bool> Parse(string text, string minLevel)
        {
            List<Regex> words = new List<Regex>(), noWords = new List<Regex>(), tags = new List<Regex>(), noTags = new List<Regex>();
            HashSet<string> pids = new HashSet<string>(), noPids = new HashSet<string>();
            int min = Math.Max(0, Levels.IndexOf(minLevel));
            foreach (Match m in Token.Matches(text))
            {
                bool not = m.Groups[1].Length > 0, quoted = m.Groups[3].Success;
                string key = m.Groups[2].Value.ToLowerInvariant(), v = quoted ? m.Groups[3].Value : m.Groups[4].Value;
                if (v.Length == 0) continue;
                if (key == "tag" || key == "host") (not ? noTags : tags).Add(new Regex("^" + Regex.Escape(v).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase));
                else if (key == "pid") (not ? noPids : pids).Add(v);
                else if (key == "level") min = Math.Max(min, Levels.IndexOf(char.ToUpperInvariant(v[0])));
                else (not ? noWords : words).Add(Word(v, quoted));
            }
            return delegate(LogItem i)
            {
                if (min > 0 && i.Level.Length > 0 && Levels.IndexOf(i.Level[0]) < min) return false;
                if (tags.Count > 0 && !tags.Exists(delegate(Regex r) { return r.IsMatch(i.Tag); })) return false;
                if (noTags.Exists(delegate(Regex r) { return r.IsMatch(i.Tag); })) return false;
                if (pids.Count > 0 && !pids.Contains(i.Pid)) return false;
                if (noPids.Contains(i.Pid)) return false;
                return words.TrueForAll(delegate(Regex r) { return r.IsMatch(i.Text); }) && !noWords.Exists(delegate(Regex r) { return r.IsMatch(i.Text); });
            };
        }

        /// <summary>正規表現。入力の途中などで正しくなければ、ただの文字列として探す。</summary>
        public static Regex Word(string s, bool literal)
        {
            if (!literal)
                try { return new Regex(s, RegexOptions.IgnoreCase); } catch (ArgumentException) { }
            return new Regex(Regex.Escape(s), RegexOptions.IgnoreCase);
        }
    }

    // ------------------------------------------------------------------ 表示部品
    class LogView : Grid
    {
        const double RowH = 18, PadX = 12, PadY = 6;

        // ---- 文字の組み立て (TextFormatter に渡すもの)
        class Props : TextRunProperties
        {
            readonly Typeface face;
            readonly Brush brush;
            public Props(Typeface f, Brush b) { face = f; brush = b; }
            public override Typeface Typeface { get { return face; } }
            public override double FontRenderingEmSize { get { return 12.5; } }
            public override double FontHintingEmSize { get { return 12.5; } }
            public override TextDecorationCollection TextDecorations { get { return null; } }
            public override Brush ForegroundBrush { get { return brush; } }
            public override Brush BackgroundBrush { get { return null; } }
            public override CultureInfo CultureInfo { get { return CultureInfo.InvariantCulture; } }
            public override TextEffectCollection TextEffects { get { return null; } }
        }

        class Para : TextParagraphProperties
        {
            readonly Props p;
            readonly bool wrap;
            public Para(Props p, bool wrap) { this.p = p; this.wrap = wrap; }
            public override FlowDirection FlowDirection { get { return FlowDirection.LeftToRight; } }
            public override TextAlignment TextAlignment { get { return TextAlignment.Left; } }
            public override double LineHeight { get { return RowH; } }
            public override bool FirstLineInParagraph { get { return true; } }
            public override TextRunProperties DefaultTextRunProperties { get { return p; } }
            public override TextWrapping TextWrapping { get { return wrap ? TextWrapping.Wrap : TextWrapping.NoWrap; } }
            public override TextMarkerProperties TextMarkerProperties { get { return null; } }
            public override double Indent { get { return 0; } }
        }

        class Source : TextSource
        {
            readonly string s;
            readonly Props p;
            public Source(string s, Props p) { this.s = s; this.p = p; }
            public override TextRun GetTextRun(int i)
            {
                return i >= s.Length ? (TextRun)new TextEndOfParagraph(1) : new TextCharacters(s, i, s.Length - i, p);
            }
            public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int i)
            {
                return new TextSpan<CultureSpecificCharacterBufferRange>(0, new CultureSpecificCharacterBufferRange(CultureInfo.InvariantCulture, CharacterBufferRange.Empty));
            }
            public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int i) { return i; }
        }

        class Canvas2 : FrameworkElement
        {
            public LogView Owner;
            protected override void OnRender(DrawingContext dc) { Owner.Draw(dc); }
        }

        struct Row { public LogItem Item; public int Line, Start, Length; public bool Last; public TextLine T; public double Y; }
        struct Pos
        {
            public int Line, Ch;
            public Pos(int l, int c) { Line = l; Ch = c; }
            public static int Cmp(Pos a, Pos b) { return a.Line != b.Line ? a.Line.CompareTo(b.Line) : a.Ch.CompareTo(b.Ch); }
        }

        static Brush Frozen(byte a, byte r, byte g, byte b)
        {
            SolidColorBrush s = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            s.Freeze();
            return s;
        }
        static readonly Brush SelBrush = Frozen(0x80, 0x4f, 0x8f, 0x9d), CurBrush = Frozen(0x14, 0xff, 0xff, 0xff), HitBrush = Frozen(0x70, 0xc9, 0x9a, 0x2e);

        readonly TextFormatter formatter = TextFormatter.Create(TextFormattingMode.Display);
        readonly Typeface face = new Typeface("BIZ UDGothic, MS Gothic");
        readonly Dictionary<Brush, Props> props = new Dictionary<Brush, Props>();
        readonly Canvas2 canvas = new Canvas2();
        readonly ScrollBar vbar = new ScrollBar(), hbar = new ScrollBar();
        readonly DispatcherTimer drag = new DispatcherTimer();
        readonly List<Row> rows = new List<Row>();
        List<LogItem> items = new List<LogItem>();

        int top, topSub;                // いちばん上の行と、折り返した中の何段目か
        bool follow = true, wrap, queued, setting;
        double hoff, cell;
        int maxCells;
        Pos anchor, caret;
        int cur = -1;                   // 最後に押した行
        int missed, hits;
        Regex search;

        public Button Latest;           // 「最新へ」。置き場所と見た目は使う側が決める
        public Action<LogItem> Picked;
        public Action<LogItem, ContextMenu> FillMenu;
        public Action StateChanged;

        public LogView()
        {
            Focusable = true;
            FocusVisualStyle = null;
            ClipToBounds = true;
            ColumnDefinitions.Add(new ColumnDefinition());
            ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            RowDefinitions.Add(new RowDefinition());
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            canvas.Owner = this;
            canvas.ClipToBounds = true;
            canvas.Cursor = Cursors.IBeam;
            Children.Add(canvas);
            SetColumn(vbar, 1);
            Children.Add(vbar);
            hbar.Orientation = Orientation.Horizontal;
            SetRow(hbar, 1);
            Children.Add(hbar);
            vbar.ValueChanged += delegate
            {
                if (setting) return;
                follow = false;
                top = (int)Math.Round(vbar.Value);
                topSub = 0;
                if (vbar.Value >= vbar.Maximum - 0.5) ToEnd(); else Refresh();
            };
            hbar.ValueChanged += delegate { if (!setting) { hoff = hbar.Value; Refresh(); } };
            canvas.SizeChanged += delegate { Refresh(); };
            IsVisibleChanged += delegate { Refresh(); };

            canvas.MouseLeftButtonDown += OnDown;
            canvas.MouseMove += delegate(object s, MouseEventArgs e) { if (canvas.IsMouseCaptured) Extend(e.GetPosition(canvas)); };
            canvas.MouseLeftButtonUp += delegate { canvas.ReleaseMouseCapture(); };
            canvas.LostMouseCapture += delegate { drag.Stop(); };
            canvas.MouseRightButtonUp += OnMenu;
            drag.Interval = TimeSpan.FromMilliseconds(40);
            drag.Tick += delegate
            {
                Point p = Mouse.GetPosition(canvas);
                int n = p.Y < 0 ? -1 - (int)(-p.Y / 30) : p.Y > canvas.ActualHeight ? 1 + (int)((p.Y - canvas.ActualHeight) / 30) : 0;
                if (n != 0) { ScrollRows(n); Relayout(); }
                if (!wrap && p.X < 0) hoff = Math.Max(0, hoff - 24);
                else if (!wrap && p.X > canvas.ActualWidth) hoff = Math.Min(hbar.Maximum, hoff + 24);
                else if (n == 0) return;
                Extend(p);
            };
        }

        // ---- 使う側から見たもの
        public int Count { get { return items.Count; } }
        public List<LogItem> Items { get { return items; } }
        public bool Following { get { return follow; } }
        public int Hits { get { return hits; } }
        public bool HasSelection { get { return Pos.Cmp(anchor, caret) != 0; } }
        public LogItem Current { get { return cur >= 0 && cur < items.Count ? items[cur] : null; } }

        public bool Wrap
        {
            get { return wrap; }
            set { wrap = value; hoff = 0; topSub = 0; Refresh(); }
        }

        /// <summary>中身を入れ替える。見ていた行が残っていれば、その行を見せたままにする。</summary>
        public void Set(List<LogItem> list)
        {
            LogItem seen = !follow && top < items.Count ? items[top] : null, picked = Current;
            items = list;
            maxCells = 0;
            hits = 0;
            foreach (LogItem i in list) Measure(i, 1);
            missed = 0;
            anchor = caret = new Pos(0, 0);
            cur = picked == null ? -1 : list.IndexOf(picked);
            topSub = 0;
            int at = seen == null ? -1 : list.IndexOf(seen);
            if (at >= 0) top = at;
            else if (cur >= 0 && !follow) top = Math.Max(0, cur - rows.Count / 2);
            else { top = 0; follow = true; }
            Refresh();
        }

        public void Append(List<LogItem> add, int max)
        {
            if (add.Count == 0) return;
            items.AddRange(add);
            foreach (LogItem i in add) Measure(i, 1);
            if (!follow) missed += add.Count;
            if (items.Count > max + 1000)
            {
                int n = items.Count - max;
                if (search != null) for (int i = 0; i < n; i++) Measure(items[i], -1);
                items.RemoveRange(0, n);
                top -= n; cur = Math.Max(-1, cur - n);
                if (top < 0) { top = 0; topSub = 0; }
                anchor = anchor.Line < n ? new Pos(0, 0) : new Pos(anchor.Line - n, anchor.Ch);
                caret = caret.Line < n ? new Pos(0, 0) : new Pos(caret.Line - n, caret.Ch);
            }
            Refresh();
        }

        void Measure(LogItem i, int sign)
        {
            if (sign > 0)
            {
                int n = 0;
                foreach (char c in i.Text) n += c > 0x2e7f ? 2 : 1;
                if (n > maxCells) maxCells = n;
            }
            if (search != null && search.IsMatch(i.Text)) hits += sign;
        }

        public void ToEnd()
        {
            follow = true;
            missed = 0;
            Refresh();
        }

        public void ClearSelection() { anchor = caret; Refresh(); }

        public void SelectAll()
        {
            if (items.Count == 0) return;
            Hold();
            anchor = new Pos(0, 0);
            caret = new Pos(items.Count - 1, items[items.Count - 1].Text.Length);
            Refresh();
        }

        void Range(out Pos a, out Pos b)
        {
            bool fwd = Pos.Cmp(anchor, caret) <= 0;
            a = fwd ? anchor : caret;
            b = fwd ? caret : anchor;
        }

        /// <summary>選んだ文字。選んでいなければ最後に押した行。</summary>
        public string SelectedText()
        {
            if (!HasSelection) return Current == null ? "" : Current.Text;
            Pos a, b;
            Range(out a, out b);
            if (a.Line == b.Line) return items[a.Line].Text.Substring(a.Ch, b.Ch - a.Ch);
            StringBuilder sb = new StringBuilder(items[a.Line].Text.Substring(a.Ch));
            for (int i = a.Line + 1; i < b.Line; i++) sb.Append("\r\n").Append(items[i].Text);
            return sb.Append("\r\n").Append(items[b.Line].Text.Substring(0, b.Ch)).ToString();
        }

        /// <summary>選択にかかっている行 (なければ最後に押した行)。</summary>
        public List<LogItem> SelectedItems()
        {
            if (!HasSelection) return Current == null ? new List<LogItem>() : new List<LogItem> { Current };
            Pos a, b;
            Range(out a, out b);
            int last = b.Ch == 0 && b.Line > a.Line ? b.Line - 1 : b.Line;
            return items.GetRange(a.Line, last - a.Line + 1);
        }

        public void SetSearch(Regex r)
        {
            search = r;
            hits = 0;
            if (r != null) foreach (LogItem i in items) if (r.IsMatch(i.Text)) hits++;
            Refresh();
        }

        /// <summary>今の位置から次 (dir = 1) / 前 (-1) の一致を選ぶ。端まで行ったら反対側から続ける。</summary>
        public bool Find(int dir)
        {
            if (search == null || items.Count == 0) return false;
            if (queued) Relayout();
            Pos a, b;
            Range(out a, out b);
            // まだ何も選んでいなければ、見えている範囲から探し始める
            if (!HasSelection) a = b = dir > 0 ? new Pos(Math.Min(top, items.Count - 1), 0) : new Pos(rows.Count > 0 ? rows[rows.Count - 1].Line : items.Count - 1, int.MaxValue);
            int line = dir > 0 ? b.Line : a.Line;
            for (int n = 0; n <= items.Count; n++)
            {
                Match best = null;
                foreach (Match m in search.Matches(items[line].Text))
                {
                    if (m.Length == 0) continue;
                    if (n == 0 && (dir > 0 ? m.Index < b.Ch : m.Index + m.Length > a.Ch)) continue;
                    best = m;
                    if (dir > 0) break;
                }
                if (best != null)
                {
                    Hold();
                    anchor = new Pos(line, best.Index);
                    caret = new Pos(line, best.Index + best.Length);
                    cur = line;
                    Reveal(line, best.Index, best.Length);
                    return true;
                }
                line = (line + dir + items.Count) % items.Count;
            }
            return false;
        }

        /// <summary>選んでいる一致が何行目の一致か (1 から)。</summary>
        public int HitIndex()
        {
            if (search == null || !HasSelection) return 0;
            int n = 0;
            for (int i = 0; i <= Math.Min(caret.Line, items.Count - 1); i++) if (search.IsMatch(items[i].Text)) n++;
            return n;
        }

        // ---- スクロール
        /// <summary>自動で追いかけるのをやめ、今の表示位置に留まる。</summary>
        void Hold()
        {
            if (!follow) return;
            if (queued) Relayout();
            follow = false;
            missed = 0;
        }

        int RowsPerPage { get { return Math.Max(1, (int)((canvas.ActualHeight - PadY) / RowH)); } }

        void ScrollRows(int n)
        {
            if (items.Count == 0) return;
            Hold();
            topSub += n;
            while (topSub < 0 && top > 0) topSub += RowCount(--top);
            if (topSub < 0) topSub = 0;
            while (topSub > 0 && top < items.Count - 1)
            {
                int c = RowCount(top);
                if (topSub < c) break;
                topSub -= c;
                top++;
            }
            Refresh();
        }

        void Reveal(int line, int ch, int len)
        {
            if (line < top || line > top + RowsPerPage - 1 || rows.Count == 0 || line > rows[rows.Count - 1].Line || line < rows[0].Line)
            {
                top = Math.Max(0, line - RowsPerPage / 2);
                topSub = 0;
            }
            if (!wrap)
            {
                double x0 = ch * Cell, x1 = (ch + len) * Cell, w = canvas.ActualWidth - PadX * 2;
                if (x0 < hoff || x1 > hoff + w) hoff = Math.Max(0, x1 < w ? 0 : x0 - w / 3);
            }
            Refresh();
        }

        void MoveCurrent(int line)
        {
            if (items.Count == 0) return;
            Hold();
            cur = Math.Max(0, Math.Min(items.Count - 1, line));
            anchor = caret = new Pos(cur, 0);
            if (rows.Count > 0 && cur < rows[0].Line) { top = cur; topSub = 0; }
            else if (cur > top + RowsPerPage - 1 || (rows.Count > 0 && cur > rows[rows.Count - 1].Line)) { top = Math.Max(0, cur - RowsPerPage + 1); topSub = 0; }
            Refresh();
            if (Picked != null) Picked(items[cur]);
        }

        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && !wrap) { hoff = Math.Max(0, Math.Min(hbar.Maximum, hoff - e.Delta)); Refresh(); }
            else ScrollRows(-Math.Sign(e.Delta) * Math.Max(1, Math.Abs(e.Delta) * 3 / 120));
            e.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            e.Handled = true;
            if (ctrl && e.Key == Key.C) Copy(SelectedText());
            else if (ctrl && e.Key == Key.A) SelectAll();
            else if (e.Key == Key.PageUp) ScrollRows(-RowsPerPage + 1);
            else if (e.Key == Key.PageDown) ScrollRows(RowsPerPage - 1);
            else if (e.Key == Key.Up) MoveCurrent(cur < 0 ? top : cur - 1);
            else if (e.Key == Key.Down) MoveCurrent(cur < 0 ? top : cur + 1);
            else if (e.Key == Key.Left && !wrap) { hoff = Math.Max(0, hoff - 40); Refresh(); }
            else if (e.Key == Key.Right && !wrap) { hoff = Math.Min(hbar.Maximum, hoff + 40); Refresh(); }
            else if (e.Key == Key.Home) { Hold(); top = topSub = 0; hoff = 0; Refresh(); }
            else if (e.Key == Key.End) { ClearSelection(); ToEnd(); }
            else e.Handled = false;
            base.OnKeyDown(e);
        }

        /// <summary>クリップボードへ。ほかのアプリが使用中で失敗することがあるので、少し粘る。</summary>
        public static void Copy(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            for (int i = 0; i < 5; i++)
            {
                try { Clipboard.SetDataObject(s, true); return; }
                catch (ExternalException) { Thread.Sleep(30); }
            }
        }

        // ---- マウス
        void OnDown(object sender, MouseButtonEventArgs e)
        {
            Focus();
            if (items.Count == 0) return;
            Relayout();
            Pos p = Hit(e.GetPosition(canvas));
            string t = items[p.Line].Text;
            if (e.ClickCount == 2)
            {
                int a = p.Ch, b = p.Ch;
                while (a > 0 && IsWord(t[a - 1])) a--;
                while (b < t.Length && IsWord(t[b])) b++;
                Hold();
                anchor = new Pos(p.Line, a);
                caret = new Pos(p.Line, b);
            }
            else if (e.ClickCount >= 3)
            {
                Hold();
                anchor = new Pos(p.Line, 0);
                caret = new Pos(p.Line, t.Length);
            }
            else
            {
                if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0) anchor = p; else Hold();
                caret = p;
                canvas.CaptureMouse();
                drag.Start();
            }
            bool changed = cur != p.Line;
            cur = p.Line;
            Refresh();
            if (Picked != null && (changed || e.ClickCount == 1)) Picked(items[cur]);
            e.Handled = true;
        }

        static bool IsWord(char c) { return char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-' || c == '$'; }

        void Extend(Point p)
        {
            if (items.Count == 0) return;
            Pos n = Hit(p);
            if (Pos.Cmp(n, caret) == 0) return;
            Hold();             // 選び始めたら、流れていかないように止める
            caret = n;
            Refresh();
        }

        void OnMenu(object sender, MouseButtonEventArgs e)
        {
            Focus();
            e.Handled = true;
            if (items.Count == 0 || FillMenu == null) return;
            Pos p = Hit(e.GetPosition(canvas)), a, b;
            Range(out a, out b);
            if (!HasSelection || Pos.Cmp(p, a) < 0 || Pos.Cmp(p, b) > 0) anchor = caret = p;
            cur = p.Line;
            Hold();
            Refresh();
            ContextMenu m = new ContextMenu();
            FillMenu(items[cur], m);
            m.PlacementTarget = canvas;
            m.Resources = Window.GetWindow(this).Resources;
            m.IsOpen = true;
        }

        Pos Hit(Point p)
        {
            if (queued) Relayout();
            if (rows.Count == 0) return new Pos(0, 0);
            int i = 0;
            while (i < rows.Count - 1 && p.Y >= rows[i + 1].Y) i++;
            if (p.Y < rows[0].Y) return new Pos(rows[0].Line, rows[0].Start);
            Row r = rows[i];
            int len = items[r.Line].Text.Length;
            if (p.Y >= r.Y + RowH) return new Pos(r.Line, len);
            CharacterHit h = r.T.GetCharacterHitFromDistance(p.X - PadX + hoff);
            return new Pos(r.Line, Math.Max(0, Math.Min(len, h.FirstCharacterIndex + h.TrailingLength)));
        }

        // ---- 配置と描画
        double Cell
        {
            get
            {
                if (cell == 0) using (TextLine t = Format("0123456789", NormalProps(Brushes.White), 0, false)) cell = t.WidthIncludingTrailingWhitespace / 10;
                return cell;
            }
        }

        Props NormalProps(Brush b)
        {
            Props p;
            if (!props.TryGetValue(b, out p)) props[b] = p = new Props(face, b);
            return p;
        }

        TextLine Format(string text, Props p, int start, bool wrapped)
        {
            return formatter.FormatLine(new Source(text, p), start, wrapped ? Math.Max(80, canvas.ActualWidth - PadX * 2) : 0, new Para(p, wrapped), null);
        }

        List<Row> FormatItem(int line)
        {
            List<Row> r = new List<Row>();
            LogItem it = items[line];
            Props p = NormalProps(it.Brush);
            int at = 0;
            do
            {
                Row w = new Row();
                w.Item = it;
                w.Line = line;
                w.Start = at;
                w.T = Format(it.Text, p, at, wrap);
                w.Length = Math.Min(w.T.Length, it.Text.Length - at);
                at += Math.Max(1, w.T.Length);
                w.Last = at >= it.Text.Length;
                r.Add(w);
            } while (at < it.Text.Length);
            return r;
        }

        int RowCount(int line)
        {
            if (!wrap) return 1;
            List<Row> r = FormatItem(line);
            foreach (Row w in r) w.T.Dispose();
            return r.Count;
        }

        /// <summary>表示を作り直す予約。何度呼んでも 1 回にまとまる。</summary>
        void Refresh()
        {
            if (queued) return;
            queued = true;
            Dispatcher.BeginInvoke((Action)delegate { if (queued) Relayout(); }, DispatcherPriority.Render);
        }

        public void Relayout()
        {
            queued = false;
            foreach (Row r in rows) r.T.Dispose();
            rows.Clear();
            double height = canvas.ActualHeight;
            if (!IsVisible || height < RowH) return;
            int page = RowsPerPage;
            bool bottom = follow;
            if (!follow && items.Count > 0)
            {
                top = Math.Max(0, Math.Min(items.Count - 1, top));
                int line = top, skip = topSub;
                while (line < items.Count && rows.Count < page + 1)
                {
                    foreach (Row r in FormatItem(line))
                    {
                        if (line == top && skip > 0) { skip--; r.T.Dispose(); } else rows.Add(r);
                    }
                    line++;
                }
                // 下まで来ていたら、いちばん下にそろえる
                if (line >= items.Count && rows.Count <= page)
                {
                    bottom = true;
                    foreach (Row r in rows) r.T.Dispose();
                    rows.Clear();
                    missed = 0;
                    if (!HasSelection) follow = true;
                }
            }
            if (bottom)
            {
                int line = items.Count - 1;
                while (line >= 0 && rows.Count < page) rows.InsertRange(0, FormatItem(line--));
                int extra = Math.Max(0, rows.Count - page);
                for (int i = 0; i < extra; i++) rows[i].T.Dispose();
                rows.RemoveRange(0, extra);
                top = rows.Count > 0 ? rows[0].Line : 0;
                topSub = 0;
                if (rows.Count > 0 && rows[0].Start > 0) topSub = RowCount(top) - rows.FindAll(delegate(Row r) { return r.Line == top; }).Count;
            }
            for (int i = 0; i < rows.Count; i++)
            {
                Row r = rows[i];
                r.Y = PadY + i * RowH;
                rows[i] = r;
            }
            setting = true;
            int shownLines = rows.Count == 0 ? 0 : rows[Math.Min(rows.Count, page) - 1].Line - rows[0].Line + 1;
            vbar.Maximum = Math.Max(0, items.Count - shownLines);
            vbar.ViewportSize = Math.Max(1, shownLines);
            vbar.Value = bottom ? vbar.Maximum : top;
            vbar.Visibility = vbar.Maximum > 0 ? Visibility.Visible : Visibility.Hidden;
            double view = Math.Max(1, canvas.ActualWidth - PadX * 2), extent = maxCells * Cell;
            hbar.Maximum = wrap ? 0 : Math.Max(0, extent - view);
            hbar.ViewportSize = view;
            hbar.LargeChange = view;
            hoff = Math.Min(hoff, hbar.Maximum);
            hbar.Value = hoff;
            hbar.Visibility = hbar.Maximum > 0 ? Visibility.Visible : Visibility.Collapsed;
            setting = false;
            if (Latest != null)
            {
                Latest.Visibility = !follow && (missed > 0 || !bottom) ? Visibility.Visible : Visibility.Collapsed;
                Latest.Content = missed > 0 ? "最新へ  " + missed + " 件" : "最新へ";
            }
            canvas.InvalidateVisual();
            if (StateChanged != null) StateChanged();
        }

        void Boxes(DrawingContext dc, Row r, int from, int to, Brush b)
        {
            from = Math.Max(from, r.Start);
            to = Math.Min(to, r.Start + r.Length);
            if (to <= from) return;
            foreach (TextBounds t in r.T.GetTextBounds(from, to - from))
                dc.DrawRectangle(b, null, new Rect(PadX - hoff + t.Rectangle.X, r.Y, t.Rectangle.Width, RowH));
        }

        void Draw(DrawingContext dc)
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, canvas.ActualWidth, canvas.ActualHeight));
            Pos a, b;
            Range(out a, out b);
            bool sel = HasSelection;
            foreach (Row r in rows)
            {
                string t = r.Item.Text;        // 並べ直す前に描かれることがあるので、items は見ない
                if (r.Line == cur) dc.DrawRectangle(CurBrush, null, new Rect(0, r.Y, canvas.ActualWidth, RowH));
                if (search != null)
                    foreach (Match m in search.Matches(t)) if (m.Length > 0) Boxes(dc, r, m.Index, m.Index + m.Length, HitBrush);
                if (sel && r.Line >= a.Line && r.Line <= b.Line)
                {
                    Boxes(dc, r, r.Line == a.Line ? a.Ch : 0, r.Line == b.Line ? b.Ch : t.Length, SelBrush);
                    if (r.Last && r.Line < b.Line)          // 改行も選ばれていることを示す
                        dc.DrawRectangle(SelBrush, null, new Rect(PadX - hoff + r.T.WidthIncludingTrailingWhitespace, r.Y, 6, RowH));
                }
                r.T.Draw(dc, new Point(PadX - hoff, r.Y), InvertAxes.None);
            }
        }
    }

    // ------------------------------------------------------------------ パネル
    partial class Ui
    {
        static Brush Solid(byte r, byte g, byte b)
        {
            SolidColorBrush s = new SolidColorBrush(Color.FromRgb(r, g, b));
            s.Freeze();
            return s;
        }

        static readonly Brush NormalBrush = Solid(0xe6, 0xea, 0xe9), DimBrush = Solid(0xa3, 0xac, 0xab), WarnBrush = Solid(0xf0, 0xc5, 0x6a),
            ErrorBrush = Solid(0xff, 0x93, 0x83), MarkBrush = Solid(0x9f, 0xd8, 0xea);
        static readonly Regex LogcatLine = new Regex(@"^\d\d-\d\d (\d\d:\d\d:\d\d\.\d+)\s+(\d+)\s+\d+ ([VDIWEF]) (.*?)\s*: (.*)$", RegexOptions.Compiled);
        static readonly Regex SerialBad = new Regex("panic|oops|unhandled|fatal|killed by signal", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        static readonly Regex HttpHead = new Regex(@"^\d\d:\d\d:\d\d\S*\s{2,}(MITM|ダミーサーバ)", RegexOptions.Compiled);
        static readonly string[] Kinds = { "logcat", "serial", "net", "Frida" };
        const int MaxKept = 20000;

        readonly Dictionary<string, List<LogItem>> kept = new Dictionary<string, List<LogItem>>();
        readonly Dictionary<string, string> filters = new Dictionary<string, string>();
        readonly LogView log = new LogView();
        readonly StringBuilder httpCur = new StringBuilder();
        DateTime httpAt;
        LogTail logcatTail, serialTail, httpTail;
        PcapTail netTail;
        Seg kindSeg, levelSeg, sideSeg;
        Button minorButton, wrapButton;
        string kind = "logcat";
        Func<LogItem, bool> pass;
        HttpItem picked;
        Window logWin;              // 切り離したログのウィンドウ
        int skipCrash = 2;          // 起動時に読む過去の分は数えない
        double detailHeight = 240;

        bool LogOpen { get { return open == "log" || logWin != null; } }

        Button Small(string text, Action a)
        {
            Button b = new Button();
            b.Style = Res("Seg");
            b.Content = text;
            b.VerticalAlignment = VerticalAlignment.Center;
            b.Click += delegate { a(); };
            return b;
        }

        void BuildLog()
        {
            foreach (string k in Kinds) { kept[k] = new List<LogItem>(); filters[k] = Get("filter." + k, ""); }
            logcatTail = new LogTail(logcatLog, 2000000);
            serialTail = new LogTail(serialLog, 2000000);
            httpTail = new LogTail(Path.Combine(work, "http.log"), 2000000);
            netTail = new PcapTail(Path.Combine(work, "net.pcap"));

            StackPanel head = F<StackPanel>("LogHead");
            kindSeg = new Seg(this, Kinds, Kinds, kind, PickLog);
            head.Children.Add(kindSeg.Panel);
            wrapButton = Small("折り返し", delegate { SetWrap(!log.Wrap); });
            wrapButton.Margin = new Thickness(14, 0, 0, 0);
            head.Children.Add(wrapButton);
            head.Children.Add(Small("クリア", delegate { kept[kind].Clear(); picked = null; ShowDetail(false); RebuildLog(); }));

            string[] levels = { "V", "D", "I", "W", "E" };
            levelSeg = new Seg(this, levels, levels, Get("level", "V"), delegate(string v) { conf["level"] = v; levelSeg.Select(v); RebuildLog(); });
            minorButton = Small("", delegate { minorButton.Tag = (string)minorButton.Tag == "on" ? null : "on"; RebuildLog(); });
            StackPanel opt = F<StackPanel>("LogOptions");
            opt.Children.Add(levelSeg.Panel);
            opt.Children.Add(minorButton);
            opt.Children.Add(Small("検索", delegate { ShowSearch(F<UIElement>("SearchBar").Visibility != Visibility.Visible); }));
            Box("LogFilter").TextChanged += delegate
            {
                filters[kind] = Box("LogFilter").Text;
                conf["filter." + kind] = filters[kind];
                RebuildLog();
            };

            log.Latest = F<Button>("LatestButton");
            Click("LatestButton", delegate { log.ClearSelection(); log.ToEnd(); });
            log.Picked = delegate(LogItem i) { if (i.Http != null) { picked = i.Http; ShowPicked(); } };
            log.FillMenu = LogMenu;
            log.StateChanged = ShowHits;
            F<Border>("LogHost").Child = log;
            SetWrap(Get("wrap", false));

            Box("SearchBox").TextChanged += delegate
            {
                string s = Box("SearchBox").Text;
                log.SetSearch(s.Length == 0 ? null : LogFilter.Word(s, false));
            };
            Box("SearchBox").PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key != Key.Enter) return;
                log.Find((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
                e.Handled = true;
            };
            Click("SearchPrev", delegate { log.Find(-1); });
            Click("SearchNext", delegate { log.Find(1); });
            Click("SearchClose", delegate { ShowSearch(false); });

            sideSeg = new Seg(this, new string[] { "req", "resp" }, new string[] { "要求", "応答" }, "resp", delegate(string v) { sideSeg.Select(v); ShowPicked(); });
            F<StackPanel>("HttpSides").Children.Add(sideSeg.Panel);
            StackPanel copy = F<StackPanel>("HttpCopy");
            copy.Children.Add(Small("URL をコピー", delegate { LogView.Copy(picked.Url); }));
            copy.Children.Add(Small("本文をコピー", delegate { LogView.Copy(BodyOf(picked, sideSeg.Value == "resp")); }));
            copy.Children.Add(Small("curl をコピー", delegate { LogView.Copy(CurlOf(picked)); }));
            F<GridSplitter>("DetailGrip").DragCompleted += delegate { detailHeight = Math.Max(80, F<RowDefinition>("DetailRow").ActualHeight); };

            Click("CaptureButton", delegate { Capture(!captureOn); });
            Click("CaptureStatusButton", CaptureStatus);
            Click("CaptureFolderButton", delegate { Folder(Path.Combine(work, "captures")); });
            Click("DetachButton", Detach);
            PickLog(kind);
        }

        void SetWrap(bool on)
        {
            log.Wrap = on;
            conf["wrap"] = on;
            wrapButton.Tag = on ? "on" : null;
        }

        void PickLog(string k)
        {
            kind = k;
            kindSeg.Select(k);
            bool h = k == "Frida";
            levelSeg.Panel.Visibility = Vis(k == "logcat");
            minorButton.Visibility = Vis(!h);
            minorButton.Content = k == "net" ? "全パケット" : "avc";
            Box("LogFilter").Tag = k == "logcat" ? "絞り込み   tag:OkHttp  -tag:wpa_supplicant  pid:1394" : h ? "絞り込み   host:*.clova.ai  -ping" : "絞り込み";
            Show("HttpTools", h);
            ShowDetail(h && picked != null);
            log.Set(new List<LogItem>());
            log.ToEnd();
            if (Box("LogFilter").Text != filters[k]) Box("LogFilter").Text = filters[k];
            RebuildLog();
        }

        List<LogItem> Visible(List<LogItem> items)
        {
            bool minor = (string)minorButton.Tag == "on";
            return items.FindAll(delegate(LogItem i) { return (minor || !i.Minor) && pass(i); });
        }

        void RebuildLog()
        {
            pass = LogFilter.Parse(filters[kind], kind == "logcat" ? levelSeg.Value : "V");
            log.Set(Visible(kept[kind]));
        }

        void AddLog(string k, List<LogItem> items)
        {
            if (items.Count == 0) return;
            List<LogItem> all = kept[k];
            all.AddRange(items);
            if (all.Count > MaxKept + 2000) all.RemoveRange(0, all.Count - MaxKept);
            if (k == kind) log.Append(Visible(items), MaxKept);
        }

        // ---- 検索
        void ShowSearch(bool on)
        {
            Show("SearchBar", on);
            if (!on)
            {
                Box("SearchBox").Text = "";
                log.Focus();
                return;
            }
            string s = log.HasSelection ? log.SelectedText() : "";
            if (s.Length > 0 && s.Length < 200 && !s.Contains("\n")) Box("SearchBox").Text = Regex.Escape(s).Replace("\\ ", " ");
            Box("SearchBox").Focus();
            Box("SearchBox").SelectAll();
        }

        void ShowHits()
        {
            if (F<UIElement>("SearchBar").Visibility != Visibility.Visible) return;
            if (Box("SearchBox").Text.Length == 0) { Txt("SearchCount").Text = ""; return; }
            int at = log.HitIndex();
            Txt("SearchCount").Text = at > 0 ? at + " / " + log.Hits + " 行" : log.Hits + " 行";
        }

        /// <summary>ログに関するキー。処理したら true。</summary>
        bool LogKey(KeyEventArgs e, bool inLogWindow)
        {
            if (!inLogWindow && open != "log") return false;
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (ctrl && e.Key == Key.F) ShowSearch(true);
            else if (e.Key == Key.F3 && F<UIElement>("SearchBar").Visibility == Visibility.Visible) log.Find((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            else if (e.Key == Key.Escape && F<UIElement>("SearchBar").Visibility == Visibility.Visible) ShowSearch(false);
            else if (e.Key == Key.Escape && log.IsKeyboardFocusWithin && log.HasSelection) log.ClearSelection();
            else return false;
            return true;
        }

        // ---- 右クリック
        void LogMenu(LogItem i, ContextMenu m)
        {
            Action<string, string, Action> add = delegate(string text, string key, Action a)
            {
                MenuItem it = new MenuItem();
                it.Header = text;
                it.InputGestureText = key;
                it.Click += delegate { a(); };
                m.Items.Add(it);
            };
            List<LogItem> sel = log.SelectedItems();
            add("コピー", "Ctrl+C", delegate { LogView.Copy(log.SelectedText()); });
            if (i.Http != null)
            {
                add("URL をコピー", "", delegate { LogView.Copy(i.Http.Url); });
                add("curl をコピー", "", delegate { LogView.Copy(CurlOf(i.Http)); });
                add("全文をコピー", "", delegate { LogView.Copy(Join(sel, true)); });
            }
            else
            {
                add("元の行をコピー", "", delegate { LogView.Copy(Join(sel, true)); });
                if (kind == "logcat") add("メッセージだけコピー", "", delegate { LogView.Copy(Join(sel, false)); });
            }
            if (i.Tag.Length > 0)
            {
                string key = i.Http != null ? "host:" : "tag:", name = i.Http != null ? "ホスト" : "タグ";
                m.Items.Add(new Separator());
                add("この" + name + "だけ", "", delegate { Only(key, i.Tag); });
                add("この" + name + "を除外", "", delegate { AddFilter("-" + key + Quoted(i.Tag)); });
                if (i.Pid.Length > 0) add("この PID だけ", "", delegate { Only("pid:", i.Pid); });
            }
            m.Items.Add(new Separator());
            add("すべて選択", "Ctrl+A", log.SelectAll);
            add("表示中をファイルに保存…", "", SaveLog);
        }

        static string Quoted(string s) { return s.Contains(" ") ? "\"" + s + "\"" : s; }

        void AddFilter(string term)
        {
            string f = filters[kind].Trim();
            if ((" " + f + " ").Contains(" " + term + " ")) return;
            Box("LogFilter").Text = (f + " " + term).Trim();
        }

        /// <summary>同じ種類の指定を置き換える。</summary>
        void Only(string key, string value)
        {
            string f = Regex.Replace(filters[kind], "(?<!\\S)-?" + key + "(\"[^\"]*\"|\\S+)", "").Trim();
            Box("LogFilter").Text = Regex.Replace(f + " " + key + Quoted(value), @"\s+", " ").Trim();
        }

        static string Join(List<LogItem> items, bool raw)
        {
            List<string> l = new List<string>();
            foreach (LogItem i in items) l.Add(raw ? i.Raw : i.Msg);
            return string.Join("\r\n", l.ToArray());
        }

        void SaveLog()
        {
            Microsoft.Win32.SaveFileDialog d = new Microsoft.Win32.SaveFileDialog();
            d.FileName = kind.ToLowerInvariant() + DateTime.Now.ToString("'-'yyyyMMdd-HHmmss") + ".txt";
            d.Filter = "テキスト|*.txt|すべて|*.*";
            d.InitialDirectory = work;
            List<LogItem> items = new List<LogItem>(log.Items);
            if (d.ShowDialog(logWin ?? win) != true) return;
            try { File.WriteAllText(d.FileName, Join(items, true) + "\r\n", new UTF8Encoding(false)); }
            catch (Exception e) { MessageBox.Show(logWin ?? win, e.Message, "保存できません"); }
        }

        // ---- 別ウィンドウ
        static void MoveTo(UIElement e, Panel to, int at)
        {
            ((Panel)VisualTreeHelper.GetParent(e) ?? (Panel)LogicalTreeHelper.GetParent(e)).Children.Remove(e);
            to.Children.Insert(at, e);
        }

        Button Caption(string shape, string name, Action a)
        {
            Button b = new Button();
            b.Width = 46;
            b.Padding = new Thickness(0);
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            b.ToolTip = name;
            System.Windows.Shapes.Path p = new System.Windows.Shapes.Path();
            p.Data = Geometry.Parse(shape);
            p.Stroke = NormalBrush;
            p.Width = p.Height = 10;
            b.Content = p;
            b.Click += delegate { a(); };
            DockPanel.SetDock(b, Dock.Right);
            return b;
        }

        void Detach()
        {
            if (logWin != null) { logWin.Activate(); return; }
            if (open == "log") Open("log", false);
            StackPanel head = F<StackPanel>("LogHead");
            DockPanel body = F<DockPanel>("LogPane");
            Panel headHome = (Panel)LogicalTreeHelper.GetParent(head), bodyHome = (Panel)LogicalTreeHelper.GetParent(body);
            int headAt = headHome.Children.IndexOf(head), bodyAt = bodyHome.Children.IndexOf(body);

            Window w = new Window();
            w.Title = "ログ - Clova Desk";
            w.Resources = win.Resources;
            w.Background = Brushes.Transparent;
            w.Foreground = win.Foreground;
            w.FontFamily = win.FontFamily;
            w.FontSize = win.FontSize;
            w.UseLayoutRounding = true;
            w.SnapsToDevicePixels = true;
            TextOptions.SetTextRenderingMode(w, TextRenderingMode.Grayscale);
            WindowChrome c = new WindowChrome();
            c.CaptionHeight = 46;
            c.GlassFrameThickness = new Thickness(-1);
            c.ResizeBorderThickness = new Thickness(6);
            c.UseAeroCaptionButtons = false;
            c.CornerRadius = new CornerRadius(0);
            WindowChrome.SetWindowChrome(w, c);
            w.MinWidth = 420;
            w.MinHeight = 240;
            w.Width = Get("logWidth", 1100.0);
            w.Height = Get("logHeight", 720.0);
            double left = Get("logLeft", double.NaN), top = Get("logTop", double.NaN);
            Rect all = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (all.Contains(new Point(left + 60, top + 20))) { w.Left = left; w.Top = top; }       // 外したモニターの位置なら使わない
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;

            Grid g = new Grid();
            g.Background = F<Grid>("Root").Background;
            g.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
            g.RowDefinitions.Add(new RowDefinition());
            DockPanel bar = new DockPanel();
            bar.LastChildFill = false;
            bar.Margin = new Thickness(10, 0, 0, 0);
            bar.Children.Add(Caption("M0,0 L10,10 M10,0 L0,10", "閉じる", w.Close));
            bar.Children.Add(Caption("M0.5,0.5 H9.5 V9.5 H0.5 Z", "最大化", delegate { w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }));
            bar.Children.Add(Caption("M0,5 H10", "最小化", delegate { w.WindowState = WindowState.Minimized; }));
            Button back = Small("戻す", delegate { w.Close(); Open("log", true); });
            back.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(back, Dock.Right);
            bar.Children.Add(back);
            g.Children.Add(bar);
            Grid host = new Grid();
            Grid.SetRow(host, 1);
            g.Children.Add(host);
            MoveTo(head, bar, 0);
            MoveTo(body, host, 0);
            w.Content = g;

            w.SourceInitialized += delegate
            {
                if (!Glass(w)) g.Background = OpaqueGlass;
                HwndSource.FromHwnd(new WindowInteropHelper(w).Handle).AddHook(KeepActive);
            };
            w.StateChanged += delegate { g.Margin = new Thickness(w.WindowState == WindowState.Maximized ? 7 : 0); };
            w.PreviewKeyDown += OnKey;
            w.Closing += delegate
            {
                Rect r = w.RestoreBounds;
                conf["logLeft"] = r.Left; conf["logTop"] = r.Top; conf["logWidth"] = r.Width; conf["logHeight"] = r.Height;
                MoveTo(head, headHome, headAt);
                MoveTo(body, bodyHome, bodyAt);
                logWin = null;
                if (!closing) { SaveConf(); Layout(); }
            };
            logWin = w;
            crashes = 0;
            crashCount.Text = "";
            Layout();
            if (shotDir != null) { w.ShowActivated = false; w.Topmost = true; }
            w.Show();
        }

        // ---- ファイルから読む
        static LogItem Mark() { return new LogItem("──────── 再起動 ────────", "---- 再起動 ----", "---- 再起動 ----", MarkBrush); }

        static LogItem LogcatItem(string line)
        {
            Match m = LogcatLine.Match(line);
            LogItem i;
            if (m.Success)
            {
                string lv = m.Groups[3].Value, tag = m.Groups[4].Value, pid = m.Groups[2].Value;
                i = new LogItem(m.Groups[1].Value + "  " + lv + "  " + pid.PadLeft(5) + "  " + tag.PadRight(22) + "  " + m.Groups[5].Value, line, m.Groups[5].Value,
                    lv == "E" || lv == "F" ? ErrorBrush : lv == "W" ? WarnBrush : lv == "I" ? NormalBrush : DimBrush);
                i.Level = lv; i.Tag = tag; i.Pid = pid;
            }
            else i = new LogItem(line, line, line, NormalBrush);
            i.Minor = line.Contains("avc:") && line.Contains("denied");
            return i;
        }

        static LogItem HttpLine(string text)
        {
            HttpItem h = new HttpItem(text);
            bool bad = h.Status.StartsWith("4") || h.Status.StartsWith("5");
            LogItem i = new LogItem(h.Time.PadRight(12) + "  " + h.Status.PadRight(3) + "  " + h.Method.PadRight(6) + "  " + h.Host.PadRight(28) + "  " + h.Target, h.Full, h.Url, bad ? ErrorBrush : NormalBrush);
            i.Http = h;
            i.Tag = h.Host;
            i.Level = bad ? "E" : "I";
            return i;
        }

        void Pump()
        {
            bool again;
            List<LogItem> items = new List<LogItem>();
            List<string> lines = logcatTail.Read(out again);
            if (again)
            {
                if (!stopping && forced == null) { ResetBoot(); if (running) startedAt = DateTime.Now; }
                items.Add(Mark());
            }
            bool wasBooted = booted;
            int bad = 0;
            foreach (string line in lines)
            {
                Track(line);
                LogItem i = LogcatItem(line);
                if (i.Level == "F" || line.Contains("FATAL EXCEPTION")) bad++;
                items.Add(i);
            }
            AddLog("logcat", items);
            if (booted != wasBooted) Refresh();

            items = new List<LogItem>();
            lines = serialTail.Read(out again);
            if (again) items.Add(Mark());
            foreach (string line in lines)
            {
                LogItem i = new LogItem(line, line, line, SerialBad.IsMatch(line) ? ErrorBrush : NormalBrush);
                i.Minor = line.Contains("avc:") && line.Contains("denied");
                if (line.Contains("Kernel panic")) bad++;
                items.Add(i);
            }
            AddLog("serial", items);

            items = new List<LogItem>();
            List<PcapTail.Packet> packets = netTail.Read(out again);
            if (again) items.Add(Mark());
            foreach (PcapTail.Packet p in packets)
            {
                LogItem i = new LogItem(p.Text, p.Text, p.Text, p.Kind == PacketKind.KError || p.Kind == PacketKind.KFatal ? ErrorBrush
                    : p.Kind == PacketKind.KWarn ? WarnBrush : p.Kind == PacketKind.KDim ? DimBrush : NormalBrush);
                i.Minor = !p.Interesting;
                items.Add(i);
            }
            AddLog("net", items);

            items = new List<LogItem>();
            foreach (string line in httpTail.Read(out again))
            {
                httpAt = DateTime.UtcNow;
                bool first = HttpHead.IsMatch(line);
                if (first && httpCur.Length > 0) { items.Add(HttpLine(httpCur.ToString())); httpCur.Length = 0; }
                if (first || httpCur.Length > 0) httpCur.Append(line).Append('\n');
            }
            // 次の通信が来なくても、書き込みが止まったら最後の 1 件を出す
            if (httpCur.Length > 0 && (DateTime.UtcNow - httpAt).TotalSeconds > 1) { items.Add(HttpLine(httpCur.ToString())); httpCur.Length = 0; }
            AddLog("Frida", items);

            // 見ていない間に落ちたアプリの数を「ログ」の横に出す
            if (skipCrash > 0) skipCrash--;
            else if (bad > 0 && !LogOpen)
            {
                crashes += bad;
                crashCount.Text = "  " + crashes;
            }
        }

        // ---- 通信の詳細
        string CurlOf(HttpItem h) { return h.Curl(Path.Combine(work, "captures")); }

        /// <summary>コピー用の本文。記録が省略されていれば、保存したファイルから読む (文字として読めるものだけ)。</summary>
        string BodyOf(HttpItem h, bool answer)
        {
            string file = answer ? h.RespFile : h.ReqFile, body = answer ? h.RespBody : h.ReqBody;
            if (file == null || body.Contains("バイナリ)")) return file == null ? body : Path.Combine(work, "captures", file);
            try { return File.ReadAllText(Path.Combine(work, "captures", file), Encoding.UTF8); } catch (IOException) { return body; }
        }

        void ShowDetail(bool on)
        {
            F<RowDefinition>("DetailRow").Height = new GridLength(on ? detailHeight : 0);
            Show("DetailGrip", on);
            Show("HttpDetail", on);
        }

        void ShowPicked()
        {
            if (picked == null) return;
            Show("HttpHeadBar", true);
            Box("HttpText").Text = picked.Show(sideSeg.Value == "resp");
            Box("HttpText").ScrollToHome();
            ShowDetail(true);
        }

        /// <summary>傍受の開始 / 停止などの結果を、詳細の欄に出す。</summary>
        void ShowHttp(string text)
        {
            Show("HttpHeadBar", false);
            Box("HttpText").Text = text;
            Box("HttpText").ScrollToHome();
            ShowDetail(true);
        }
    }
}
