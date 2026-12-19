// 初回セットアップ画面: 実機ダンプの場所を選び、ランタイムの取得と起動イメージの生成をまとめて行う。
//
// scripts\build.ps1 / ui.ps1 が他の .cs と一緒にコンパイルする (C# 5)。処理は fetch.cs (Fetch) と setup.cs (Setup)。
// 起動に必要なもの (Setup.Missing) が足りないとき、VClovaDesk.exe が管理 GUI の前に開く。
namespace ClovaEmu.Wpf
{
    using System.Windows;
    using System.Windows.Controls;
    using System.Windows.Markup;
    using System.Windows.Media;
    using System.Windows.Media.Imaging;
    using Path = System.IO.Path;

    public class SetupWindow
    {
        const string Xaml = @"
<Window xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
        Title='VClovaDesk 初回セットアップ' Width='640' SizeToContent='Height' ResizeMode='NoResize' WindowStartupLocation='CenterScreen'
        Background='#1E2124' Foreground='#F4F6F5' FontFamily='Segoe UI Variable Text, Segoe UI, Yu Gothic UI' FontSize='13'
        UseLayoutRounding='True' TextOptions.TextRenderingMode='Grayscale'>
  <Window.Resources>
    <Style x:Key='Btn' TargetType='Button'>
      <Setter Property='Foreground' Value='#F4F6F5'/>
      <Setter Property='Background' Value='Transparent'/>
      <Setter Property='Height' Value='30'/>
      <Setter Property='MinWidth' Value='84'/>
      <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
      <Setter Property='Template'>
        <Setter.Value>
          <ControlTemplate TargetType='Button'>
            <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='#3DFFFFFF' BorderThickness='1' CornerRadius='3' Padding='14,0'>
              <ContentPresenter VerticalAlignment='Center' HorizontalAlignment='Center'/>
            </Border>
            <ControlTemplate.Triggers>
              <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='#1CFFFFFF'/></Trigger>
              <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#FFFFFF'/></Trigger>
              <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.35'/></Trigger>
            </ControlTemplate.Triggers>
          </ControlTemplate>
        </Setter.Value>
      </Setter>
    </Style>
    <Style TargetType='TextBox'>
      <Setter Property='Background' Value='#2A2E32'/>
      <Setter Property='Foreground' Value='#F4F6F5'/>
      <Setter Property='BorderBrush' Value='#3DFFFFFF'/>
      <Setter Property='CaretBrush' Value='#F4F6F5'/>
      <Setter Property='Padding' Value='6,4'/>
    </Style>
    <Style TargetType='CheckBox'>
      <Setter Property='Foreground' Value='#F4F6F5'/>
      <Setter Property='Margin' Value='0,10,0,0'/>
    </Style>
    <Style x:Key='Note' TargetType='TextBlock'>
      <Setter Property='Foreground' Value='#9AA3A8'/>
      <Setter Property='FontSize' Value='12'/>
      <Setter Property='TextWrapping' Value='Wrap'/>
    </Style>
  </Window.Resources>
  <StackPanel Margin='28,24,28,24'>
    <TextBlock x:Name='Head' Text='初回セットアップ' FontSize='22' Margin='0,0,0,4'/>
    <TextBlock x:Name='Lead' Style='{StaticResource Note}' Text='初回のみ、起動に必要なものを準備します。ダウンロードは公式の配布元から行い、内容を照合します。'/>

    <StackPanel x:Name='Options'>
    <TextBlock Text='実機ダンプ' Margin='0,22,0,6'/>
    <Grid>
      <Grid.ColumnDefinitions><ColumnDefinition/><ColumnDefinition Width='Auto'/></Grid.ColumnDefinitions>
      <TextBox x:Name='ImgBox'/>
      <Button x:Name='BrowseBtn' Grid.Column='1' Style='{StaticResource Btn}' Content='参照' Margin='8,0,0,0'/>
    </Grid>
    <TextBlock x:Name='ImgState' Style='{StaticResource Note}' Margin='0,6,0,0'/>

    <CheckBox x:Name='PhoneBox' Content='スマートフォン' Margin='0,18,0,0'/>
    <TextBlock Style='{StaticResource Note}' Margin='22,2,0,0' Text='実物の CLOVA アプリでペアリングを試すための Android イメージ。約 1.5 GB'/>
    <CheckBox x:Name='CaptureBox' Content='通信傍受'/>
    <TextBlock Style='{StaticResource Note}' Margin='22,2,0,0' Text='HTTPS 通信の傍受に使う Frida と、その実行に使う Python。約 40 MB'/>
    </StackPanel>

    <TextBlock x:Name='StatusText' Margin='0,22,0,6' TextWrapping='Wrap'/>
    <ProgressBar x:Name='Bar' Height='4' Background='#2A2E32' BorderThickness='0' Foreground='#8AB4F8'/>
    <TextBox x:Name='LogBox' Height='150' Margin='0,10,0,0' IsReadOnly='True' FontFamily='BIZ UDGothic, MS Gothic' FontSize='11'
             VerticalScrollBarVisibility='Auto' HorizontalScrollBarVisibility='Auto' TextWrapping='NoWrap'/>

    <StackPanel Orientation='Horizontal' HorizontalAlignment='Right' Margin='0,18,0,0'>
      <Button x:Name='StartBtn' Style='{StaticResource Btn}' Content='開始' Margin='0,0,8,0'/>
      <Button x:Name='CloseBtn' Style='{StaticResource Btn}' Content='閉じる'/>
    </StackPanel>
  </StackPanel>
</Window>";

        readonly string root;
        readonly Window w;
        bool busy, ready;

        T F<T>(string name) where T : class { return (T)w.FindName(name); }

        SetupWindow(string root)
        {
            this.root = root;
            w = (Window)XamlReader.Parse(Xaml);
            Setup s = new Setup(root);
            F<TextBox>("ImgBox").Text = s.ImgDir;
            F<TextBox>("ImgBox").TextChanged += delegate { CheckImg(); };
            F<Button>("BrowseBtn").Click += delegate { Browse(); };
            F<Button>("StartBtn").Click += delegate { if (ready) { w.DialogResult = true; w.Close(); } else Start(); };
            F<Button>("CloseBtn").Click += delegate { w.Close(); };
            w.Closing += delegate(object o, System.ComponentModel.CancelEventArgs e) { if (busy) e.Cancel = true; };
            Fetch f = new Fetch(root, new Report());
            F<CheckBox>("PhoneBox").IsChecked = f.Present(Fetch.Phone);
            F<CheckBox>("CaptureBox").IsChecked = f.Present(Fetch.Frida) || s.CaptureWanted();
            List<string> missing = s.Missing();
            Status(missing.Count == 0 ? "準備はできています。作り直す場合は開始を押してください" : "開始を押すと準備を始めます", false);
            CheckImg();
        }

        /// <summary>セットアップを終えて起動に進むなら true。</summary>
        public static bool Show(string root)
        {
            SetupWindow s = new SetupWindow(root);
            return s.w.ShowDialog() == true;
        }

        /// <summary>
        /// 通信傍受の準備: Frida を取得して ramdisk に入れる。管理画面の「起動時に傍受」が ON なのに足りないとき、
        /// 管理画面の前に自動で行う。選ぶものは無く、終われば閉じる。失敗しても管理画面へ進む (傍受だけが使えない)。
        /// </summary>
        public static void Prepare(string root)
        {
            SetupWindow s = new SetupWindow(root);
            s.F<TextBlock>("Head").Text = "通信傍受の準備";
            s.F<TextBlock>("Lead").Text = "Frida を取得して起動用の ramdisk に入れます。終わると管理画面が開きます。";
            s.F<UIElement>("Options").Visibility = Visibility.Collapsed;
            s.F<UIElement>("StartBtn").Visibility = Visibility.Collapsed;
            s.w.Loaded += delegate { s.Run(true); };
            s.w.ShowDialog();
        }

        /// <summary>画面を表示せずに PNG に描く (表示の確認用、VClovaDesk.exe --setup-shot)。</summary>
        public static void Shot(string root, string png)
        {
            SetupWindow s = new SetupWindow(root);
            FrameworkElement c = (FrameworkElement)s.w.Content;
            s.w.Content = null;
            Border b = new Border();
            b.Background = s.w.Background;
            b.Width = s.w.Width;
            b.Child = c;
            TextElement_SetFont(b, s.w);
            b.Measure(new Size(s.w.Width, double.PositiveInfinity));
            b.Arrange(new Rect(b.DesiredSize));
            b.UpdateLayout();
            RenderTargetBitmap bmp = new RenderTargetBitmap((int)Math.Ceiling(b.ActualWidth), (int)Math.Ceiling(b.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            bmp.Render(b);
            PngBitmapEncoder enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (FileStream f = File.Create(png)) enc.Save(f);
        }

        static void TextElement_SetFont(FrameworkElement e, Window w)
        {
            System.Windows.Documents.TextElement.SetFontFamily(e, w.FontFamily);
            System.Windows.Documents.TextElement.SetFontSize(e, w.FontSize);
            System.Windows.Documents.TextElement.SetForeground(e, w.Foreground);
            foreach (object k in w.Resources.Keys) e.Resources[k] = w.Resources[k];
        }

        void Browse()
        {
            using (System.Windows.Forms.FolderBrowserDialog d = new System.Windows.Forms.FolderBrowserDialog())
            {
                d.Description = "実機ダンプ (22.boot.img などがあるフォルダ)";
                d.SelectedPath = F<TextBox>("ImgBox").Text;
                if (d.ShowDialog() == System.Windows.Forms.DialogResult.OK) F<TextBox>("ImgBox").Text = d.SelectedPath;
            }
        }

        bool CheckImg()
        {
            string bad = Setup.CheckImgDir(F<TextBox>("ImgBox").Text.Trim());
            TextBlock t = F<TextBlock>("ImgState");
            t.Text = bad == null ? "22.boot.img と 25.system.img を確認しました" : bad + "。実機の <番号>.<名前>.img を置いたフォルダを選んでください";
            t.Foreground = new SolidColorBrush(bad == null ? Color.FromRgb(0x9A, 0xA3, 0xA8) : Color.FromRgb(0xFF, 0xA0, 0x8A));
            if (!busy && !ready) F<Button>("StartBtn").IsEnabled = bad == null;
            return bad == null;
        }

        void Status(string s, bool error)
        {
            TextBlock t = F<TextBlock>("StatusText");
            t.Text = s;
            t.Foreground = new SolidColorBrush(error ? Color.FromRgb(0xFF, 0xA0, 0x8A) : Color.FromRgb(0xF4, 0xF6, 0xF5));
        }

        void Ui(Action a) { w.Dispatcher.BeginInvoke(a); }

        void Start()
        {
            if (!CheckImg()) return;
            Run(false);
        }

        /// <param name="fridaOnly">Prepare: Frida の取得と ramdisk の作り直しだけ行い、成功したら閉じる。</param>
        void Run(bool fridaOnly)
        {
            busy = true;
            foreach (string n in new string[] { "ImgBox", "BrowseBtn", "PhoneBox", "CaptureBox", "StartBtn", "CloseBtn" }) ((UIElement)w.FindName(n)).IsEnabled = false;
            F<TextBox>("LogBox").Clear();
            string img = F<TextBox>("ImgBox").Text.Trim();
            bool phone = F<CheckBox>("PhoneBox").IsChecked == true, capture = F<CheckBox>("CaptureBox").IsChecked == true;
            Report r = new Report();
            r.Log = delegate(string s) { Ui(delegate { TextBox l = F<TextBox>("LogBox"); l.AppendText(s + "\n"); l.ScrollToEnd(); }); };
            r.Status = delegate(string s) { Ui(delegate { Status(s, false); }); };
            r.Progress = delegate(double v) { Ui(delegate { ProgressBar b = F<ProgressBar>("Bar"); b.IsIndeterminate = v < 0; if (v >= 0) b.Value = v * 100; }); };
            Emu.Bg(delegate
            {
                string err = null;
                try
                {
                    Fetch f = new Fetch(root, r);
                    if (fridaOnly)
                    {
                        if (!f.Present(Fetch.Frida)) f.Run(new string[] { Fetch.Frida });
                        new Setup(root).BuildRamdisk(r);
                    }
                    else Full(f, r, img, phone, capture);
                }
                catch (Exception e) { err = e.Message; r.L("error: " + e); }
                if (err == null && !fridaOnly)
                {
                    List<string> missing = new Setup(root).Missing();
                    if (missing.Count > 0) err = "まだ足りないものがあります: " + string.Join(", ", missing);
                }
                Ui(delegate { Done(err, fridaOnly); });
            });
        }

        void Full(Fetch f, Report r, string img, bool phone, bool capture)
        {
            List<string> c = new List<string>();
            c.Add(Fetch.Qemu);
            c.Add(Fetch.Netsimd);
            if (!f.Present(Fetch.Prebuilt)) c.Add(Fetch.Prebuilt);
            if (phone) c.Add(Fetch.Phone);
            if (capture) c.Add(Fetch.Frida);
            f.Run(c);
            Setup s = new Setup(root);
            s.ImgDir = img;
            s.Run(r);
        }

        void Done(string err, bool fridaOnly)
        {
            busy = false;
            ProgressBar b = F<ProgressBar>("Bar");
            b.IsIndeterminate = false;
            foreach (string n in new string[] { "ImgBox", "BrowseBtn", "PhoneBox", "CaptureBox", "StartBtn", "CloseBtn" }) ((UIElement)w.FindName(n)).IsEnabled = true;
            if (err != null) { b.Value = 0; Status(err, true); if (!fridaOnly) CheckImg(); return; }
            b.Value = 100;
            if (fridaOnly) { w.Close(); return; }
            ready = true;
            Status("準備ができました", false);
            F<Button>("StartBtn").Content = "起動";
            F<Button>("StartBtn").Focus();
        }
    }
}
