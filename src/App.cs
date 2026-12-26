using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Datino
{
    // ------------------------------------------------------------------ Anzeigeobjekte
    public class DiskVm { public string Icon { get; set; } public string Title { get; set; } public string Sub { get; set; } public List<TargetVm> Rows { get; set; } }

    public class TargetVm
    {
        public string Title { get; set; } public string Sub { get; set; } public double Used { get; set; }
        public Visibility BarVisibility { get { return Used >= 0 ? Visibility.Visible : Visibility.Collapsed; } }
        public SourceRef Ref; public long Length; public string Bus; public bool IsSystem, Trim;
        public Action Changed; bool chosen;
        public bool Chosen { get { return chosen; } set { chosen = value; if (value && Changed != null) Changed(); } }
    }

    public class SessionVm { public SessionInfo Info; public string Title { get; set; } public string Sub { get; set; } }

    public class FolderNode : INotifyPropertyChanged
    {
        public string Name { get; set; } public string Path; public int Count;
        public List<FolderNode> Children { get; set; }
        public Dictionary<string, FolderNode> Map = new Dictionary<string, FolderNode>(StringComparer.OrdinalIgnoreCase);
        public string CountText { get { return Fmt.Count(Count); } }
        public bool Expanded { get; set; }
        public Action<FolderNode> OnChosen; bool chosen;
        public bool Chosen { get { return chosen; } set { if (chosen == value) return; chosen = value; if (PropertyChanged != null) PropertyChanged(this, new PropertyChangedEventArgs("Chosen")); if (value && OnChosen != null) OnChosen(this); } }
        public event PropertyChangedEventHandler PropertyChanged;
    }

    /// <summary>Zeigt das Laufwerk als Raster: offen, gelesen, Dateien gefunden.</summary>
    public class DiskMap : FrameworkElement
    {
        public const int Cols = 100, Rows = 8;
        public Scanner Scan;
        static readonly Brush Open = Freeze("#DCE5E6"), Read = Freeze("#A9C9CA"), Low = Freeze("#5FA0A3"), Mid = Freeze("#2F8388"), High = Freeze("#0B6B70");
        static Brush Freeze(string c) { Brush b = (Brush)new BrushConverter().ConvertFromString(c); b.Freeze(); return b; }
        protected override void OnRender(DrawingContext g)
        {
            if (Scan == null) return;
            double w = ActualWidth / Cols, h = ActualHeight / Rows; int n = Cols * Rows; long cc = Scan.Cache.ChunkCount;
            for (int i = 0; i < n; i++)
            {
                long a = i * cc / n, e = Math.Max(a + 1, (i + 1) * cc / n); int done = 0, all = 0;
                long step = Math.Max(1, (e - a) / 24);
                for (long k = a; k < e && k < cc; k += step) { all++; if (Scan.Done[(int)k]) done++; }
                int d = Scan.Density[i];
                Brush b = d > 40 ? High : d > 5 ? Mid : d > 0 ? Low : done > 0 && done * 2 >= all ? Read : Open;
                g.DrawRoundedRectangle(b, null, new Rect(i % Cols * w + 0.75, i / Cols * h + 0.75, Math.Max(1, w - 1.5), Math.Max(1, h - 1.5)), 1.5, 1.5);
            }
        }
    }

    public partial class App
    {
        static readonly string[] CatNames = { "Pictures", "Videos", "Music", "Documents", "Archives", "Other" };
        static readonly string[] CatIcons = { "\uEB9F", "\uE714", "\uE8D6", "\uE8A5", "\uE7B8", "\uE7C3" };

        public Window Win;
        Scanner scan; TargetVm target; List<FoundFile> all = new List<FoundFile>(), shown = new List<FoundFile>();
        FolderNode folder, root; Category? cat; string sortKey = "Folder"; bool sortDesc;
        long selBytes; int selCount; bool bulk; int filterRun, previewRun;
        readonly DispatcherTimer timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        readonly DispatcherTimer searchDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        readonly DiskMap map = new DiskMap(); readonly TextBlock[] counters = new TextBlock[6]; RadioButton[] tabs;
        Recovery rec; string lastError = "";

        T F<T>(string n) where T : class { return (T)(object)Win.FindName(n); }
        TextBlock Tb(string n) { return F<TextBlock>(n); }
        void On(string n, Action a) { F<Button>(n).Click += delegate { Guard(a); }; }
        static void Vis(UIElement e, bool v) { e.Visibility = v ? Visibility.Visible : Visibility.Collapsed; }
        static Brush Col(string c) { return (Brush)new BrushConverter().ConvertFromString(c); }

        /// <summary>Fehler verstaendlich melden, statt das Programm zu beenden.</summary>
        void Guard(Action a)
        {
            try { a(); }
            catch (Exception ex) { Program.Log(ex); Say(ex.Message, "That didn't work"); }
        }
        void Say(string text, string title)
        {
            lastError = title + ": " + text;
            if (!Quiet) MessageBox.Show(Win, text, title, MessageBoxButton.OK, MessageBoxImage.Information);
        }
        public bool Quiet;
        bool Ask(string text, string title) { return Quiet || MessageBox.Show(Win, text, title, MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes; }

        public Window Create()
        {
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("MainWindow.xaml")) Win = (Window)XamlReader.Load(s);
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("app.ico")) if (s != null) Win.Icon = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            using (Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("logo.png"))
            {
                BitmapFrame logo = BitmapFrame.Create(s, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                foreach (string n in new[] { "Logo", "LogoBig", "LogoAbout" }) F<Image>(n).Source = logo;
            }
            Tb("AboutVersion").Text = "Datino File Recovery " + Version;
            Win.MaxHeight = Math.Max(640, SystemParameters.WorkArea.Height + 16);
            if (Win.Height > SystemParameters.WorkArea.Height) Win.Height = SystemParameters.WorkArea.Height;
            if (Win.Width > SystemParameters.WorkArea.Width) Win.Width = SystemParameters.WorkArea.Width;
            F<Border>("MapHost").Child = map;
            BuildCounters(); BuildTabs();

            F<RadioButton>("TabRecover").Checked += delegate { Help(false); }; F<RadioButton>("TabHelp").Checked += delegate { Help(true); };
            On("BtnSupport", delegate { Process.Start("explorer.exe", "\"https://www.paypal.biz/datinofilerecover\""); });      // ueber den Explorer, damit der Browser ohne Adminrechte startet
            On("BtnBeta", delegate { F<RadioButton>("TabHelp").IsChecked = true; Win.UpdateLayout(); Tb("HelpBeta").BringIntoView(new Rect(0, 0, 10, 400)); });
            On("BtnAccept", Accept); On("BtnDecline", Win.Close);
            On("BtnAdmin", delegate { if (Program.Elevate()) Win.Close(); });
            On("BtnRefresh", LoadDrives);
            On("BtnImage", OpenImage);
            On("BtnStart", StartScan);
            On("BtnPause", TogglePause); On("BtnPeek", ShowResults); On("BtnAbort", Abort); On("BtnReconnect", Reconnect);
            On("BtnContinue", ContinueScan); On("BtnNew", NewSearch);
            On("BtnRestore", GoSave); On("BtnSaveBack", delegate { Page("PageResults", 2); }); On("BtnBrowse", Browse); On("BtnSave", Save);
            On("BtnRunCancel", delegate { if (rec != null) rec.Cancel(); }); On("BtnOpenTarget", delegate { Process.Start("explorer.exe", "\"" + rec.Target + "\""); }); On("BtnRunBack", delegate { Page("PageResults", 2); });
            F<ItemsControl>("SessionList").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(SessionClick));
            foreach (string n in new[] { "ShowGood", "ShowUnsure", "ShowBad", "ShowExisting" }) F<CheckBox>(n).Click += delegate { ApplyFilter(true); };
            TextBox search = F<TextBox>("Search");
            search.TextChanged += delegate { Vis(Tb("SearchHint"), search.Text == ""); searchDelay.Stop(); searchDelay.Start(); };
            searchDelay.Tick += delegate { searchDelay.Stop(); ApplyFilter(true); };
            F<TextBox>("TargetBox").TextChanged += delegate { CheckTarget(); };
            ListView lv = F<ListView>("Files");
            lv.SelectionChanged += delegate { Preview(lv.SelectedItem as FoundFile); };
            lv.PreviewKeyDown += ListKey;
            lv.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(HeaderClick));
            F<CheckBox>("SelectAll").Click += delegate(object o, RoutedEventArgs e) { SelectShown(F<CheckBox>("SelectAll").IsChecked == true); e.Handled = true; };
            FoundFile.SelectionChanged = SelectionChanged;
            timer.Tick += delegate { Tick(); };
            Win.Closing += Closing;
            Win.Loaded += delegate { Guard(LoadDrives); };
            Page(Accepted ? "PageStart" : "PageNotice", 0);
            return Win;
        }

        void BuildCounters()
        {
            UniformGrid g = F<UniformGrid>("Counters");
            for (int i = 0; i < 6; i++)
            {
                StackPanel p = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
                counters[i] = new TextBlock { FontSize = 22, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, Text = "0" };
                StackPanel l = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) };
                l.Children.Add(IconText(CatIcons[i], 14, 6)); l.Children.Add(new TextBlock { Text = CatNames[i], Foreground = Col("#546870") });
                p.Children.Add(counters[i]); p.Children.Add(l); g.Children.Add(p);
            }
        }
        TextBlock IconText(string t, double size, double right) { return new TextBlock { Text = t, FontFamily = (FontFamily)Win.Resources["Icons"], FontSize = size, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, right, 0) }; }

        void BuildTabs()
        {
            WrapPanel w = F<WrapPanel>("Tabs"); tabs = new RadioButton[7];
            for (int i = 0; i < 7; i++)
            {
                int k = i; StackPanel p = new StackPanel { Orientation = Orientation.Horizontal };
                if (i > 0) p.Children.Add(IconText(CatIcons[i - 1], 14, 7));
                p.Children.Add(new TextBlock { Text = i == 0 ? "All" : CatNames[i - 1] }); p.Children.Add(new TextBlock { Margin = new Thickness(7, 0, 0, 0), Opacity = 0.75 });
                tabs[i] = new RadioButton { Content = p, GroupName = "Kategorie", Style = (Style)Win.Resources["Tab"], IsChecked = i == 0 };
                tabs[i].Click += delegate { cat = k == 0 ? (Category?)null : (Category)(k - 1); BuildTree(); ApplyFilter(false); };
                w.Children.Add(tabs[i]);
            }
        }

        // ---------------------------------------------------------------- Seiten
        string page = "PageStart"; int pageStep; bool help;

        /// <summary>Der Reiter "How it works" legt sich ueber die aktuelle Seite; Suche und Speichern laufen darunter weiter.</summary>
        void Help(bool on) { help = on; if (on) F<ScrollViewer>("PageHelp").ScrollToTop(); Page(page, pageStep); }

        void Page(string name, int step)
        {
            page = name; pageStep = step; bool notice = name == "PageNotice";
            foreach (string p in new[] { "PageNotice", "PageStart", "PageScan", "PageBusy", "PageResults", "PageSave" }) Vis(F<UIElement>(p), p == name && !help);
            Vis(F<UIElement>("PageHelp"), help); Vis(F<UIElement>("Footer"), name == "PageStart" && !help);
            Vis(F<UIElement>("HeadTabs"), !notice); Vis(F<UIElement>("Steps"), !notice);
            StackPanel s = F<StackPanel>("Steps"); s.Children.Clear();
            string[] t = { "Drive", "Scan", "Select", "Save" };
            for (int i = 0; i < 4; i++)
            {
                bool now = i == step, past = i < step; string col = now ? "#FFFFFF" : past ? "#A9CFD1" : "#86A7AB";
                Border n = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12), Background = now ? Col("#FFFFFF") : Brushes.Transparent, BorderBrush = Col(col), BorderThickness = new Thickness(1.5), Margin = new Thickness(i == 0 ? 0 : 26, 0, 8, 0) };
                n.Child = new TextBlock { Text = past ? "\uE73E" : (i + 1).ToString(), FontFamily = past ? (FontFamily)Win.Resources["Icons"] : Win.FontFamily, FontSize = past ? 11 : 12.5, FontWeight = FontWeights.SemiBold, Foreground = Col(now ? "#12343A" : col), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                s.Children.Add(n); s.Children.Add(new TextBlock { Text = t[i], Foreground = Col(col), FontWeight = now ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center });
            }
        }

        // ---------------------------------------------------------------- Beta-Hinweis
        public static string Version { get { return ((AssemblyInformationalVersionAttribute)Attribute.GetCustomAttribute(Assembly.GetExecutingAssembly(), typeof(AssemblyInformationalVersionAttribute))).InformationalVersion; } }
        /// <summary>Merkt sich die Zustimmung je Version, damit der Hinweis nur beim ersten Start erscheint.</summary>
        static string NoticeFile { get { return Path.Combine(Session.Folder, "notice accepted " + Version + ".txt"); } }
        static bool Accepted { get { return File.Exists(NoticeFile); } }
        void Accept()
        {
            try { Directory.CreateDirectory(Session.Folder); File.WriteAllText(NoticeFile, DateTime.Now.ToString("s")); }
            catch (IOException ex) { Program.Log(ex); }                    // dann erscheint der Hinweis beim naechsten Mal wieder
            catch (UnauthorizedAccessException ex) { Program.Log(ex); }
            Page("PageStart", 0);
        }

        // ---------------------------------------------------------------- 1. Laufwerk
        void LoadDrives()
        {
            Vis(F<Border>("AdminBar"), !Native.IsAdmin());
            SourceRef old = target == null ? null : target.Ref; target = null; List<DiskVm> l = new List<DiskVm>();
            foreach (DiskInfo d in DiskInfo.List())
            {
                DiskVm v = new DiskVm { Title = d.Model, Sub = string.Join(" · ", new List<string> { Fmt.Size(d.Size), d.Bus, d.IsSystem ? "Windows is running on this disk" : "" }.FindAll(delegate(string x) { return x != ""; })), Icon = d.Removable || d.Bus == "USB" ? "\uE88E" : "\uEDA2", Rows = new List<TargetVm>() };
                foreach (PartitionInfo p in d.Partitions)
                {
                    if (p.Hidden || p.Letter == "" && d.IsSystem) continue;
                    string name = p.Letter != "" ? (p.Label != "" ? p.Label : "Local Disk") + " (" + p.Letter + ")" : "Partition " + p.Number + " without a drive letter";
                    v.Rows.Add(new TargetVm
                    {
                        Title = name, Length = p.Length, Bus = d.Bus, Trim = d.Trim, IsSystem = p.Letter == Path.GetPathRoot(Environment.SystemDirectory).Substring(0, 2),
                        Sub = p.Free >= 0 ? Fmt.Size(p.Length - p.Free) + " of " + Fmt.Size(p.Length) + " used · " + p.FileSystem : Fmt.Size(p.Length) + (p.Letter != "" ? " · unreadable or not formatted" : ""),
                        Used = p.Free >= 0 ? Math.Max(0.004, (double)(p.Length - p.Free) / p.Length) : -1,
                        Ref = new SourceRef { Title = name, Model = d.Model, DiskSize = d.Size, Offset = p.Offset, Length = p.Length, Letter = p.Letter }
                    });
                }
                v.Rows.Add(new TargetVm { Title = "Whole disk", Sub = "If a drive is missing or the disk has been repartitioned", Used = -1, Length = d.Size, Bus = d.Bus, Trim = d.Trim, IsSystem = d.IsSystem, Ref = new SourceRef { Title = d.Model, Model = d.Model, DiskSize = d.Size } });
                l.Add(v);
            }
            // Externe Laufwerke zuerst: dort liegt der Rettungsfall meistens
            List<DiskVm> sorted = l.FindAll(delegate(DiskVm x) { return !x.Rows[x.Rows.Count - 1].IsSystem; }); sorted.AddRange(l.FindAll(delegate(DiskVm x) { return x.Rows[x.Rows.Count - 1].IsSystem; }));
            foreach (DiskVm d in sorted) foreach (TargetVm t in d.Rows)
                {
                    TargetVm x = t; x.Changed = delegate { target = x; TargetChosen(); };
                    if (old != null && old.Model == t.Ref.Model && old.Offset == t.Ref.Offset && old.Length == t.Ref.Length) t.Chosen = true;
                }
            F<ItemsControl>("DiskList").ItemsSource = sorted; TargetChosen();
            LoadSessions();
        }

        void TargetChosen()
        {
            bool ok = target != null && Native.IsAdmin();
            F<Button>("BtnStart").IsEnabled = ok; Vis(F<Border>("SystemBar"), target != null && target.IsSystem);
            string t = "Deep scan: reads the whole drive.";
            if (target != null)
            {
                double mbs = target.Bus == "NVMe" ? 500 : target.Bus == "SATA" ? 140 : 110;
                t += " Takes " + Fmt.Rough(target.Length / mbs / 1e6) + " here, depending on the speed of the drive.";
                if (target.Trim) t += " Note: this drive usually erases deleted and formatted areas by itself (TRIM). Often there is little left to recover.";
            }
            Tb("DeepText").Text = t;
        }

        void LoadSessions()
        {
            List<SessionVm> l = new List<SessionVm>();
            foreach (SessionInfo i in Session.List())
                l.Add(new SessionVm { Info = i, Title = i.Ref.Title, Sub = i.Started.ToString("yyyy-MM-dd HH:mm") + " · " + (i.Percent >= 1 ? "completed" : (int)(i.Percent * 100) + "% scanned") });
            F<ItemsControl>("SessionList").ItemsSource = l; Vis(F<UIElement>("SessionBox"), l.Count > 0);
        }

        void SessionClick(object o, RoutedEventArgs e)
        {
            Button b = e.OriginalSource as Button; if (b == null) return; SessionVm v = (SessionVm)b.DataContext;
            Guard(delegate
            {
                if ((string)b.Tag == "remove") { if (Ask("Remove the saved scan “" + v.Title + "”? Your files stay unchanged.", "Remove scan")) { File.Delete(v.Info.File); LoadSessions(); } return; }
                OpenSession(v.Info);
            });
        }

        void OpenSession(SessionInfo i)
        {
            BlockSource src = i.Ref.Open(DiskInfo.List());
            if (src == null) { Say("Please connect the drive “" + i.Ref.Title + "” and try again.", "Drive not found"); return; }
            Busy("Loading saved scan", "");
            Work(delegate { return Session.Load(i.File, src); }, delegate(Scanner s) { Use(s); ShowResults(); }, delegate { src.Dispose(); Page("PageStart", 0); });
        }

        void OpenImage()
        {
            Microsoft.Win32.OpenFileDialog d = new Microsoft.Win32.OpenFileDialog { Title = "Open disk image", Filter = "Disk images|*.img;*.dd;*.raw;*.bin;*.001;*.iso|All files|*.*" };
            if (d.ShowDialog(Win) == true) StartImage(d.FileName);
        }
        public void StartImage(string path) { Begin(new ImageSource(path), new SourceRef { Title = Path.GetFileName(path), Image = path }); }

        void StartScan() { BlockSource s = target.Ref.Open(DiskInfo.List()); if (s == null) { Say("The drive is no longer connected.", "Drive not found"); LoadDrives(); return; } Begin(s, target.Ref); }

        // ---------------------------------------------------------------- 2. Suche
        void Begin(BlockSource src, SourceRef r)
        {
            Scanner s = new Scanner(src, F<RadioButton>("ModeQuick").IsChecked == true ? ScanMode.Quick : ScanMode.Deep) { Ref = r };
            // Nie auf dem Laufwerk zwischenspeichern, das gerettet werden soll
            bool same = false; foreach (int d in Native.DisksOfPath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))) if (src.DiskNumbers.Contains(d)) same = true;
            if (!same) s.SessionFile = Path.Combine(Session.Folder, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 6) + ".suche");
            Use(s); ScanPage(); s.Start(); timer.Start();
        }

        void Use(Scanner s) { if (scan != null && scan != s) scan.Dispose(); scan = s; map.Scan = s; }

        void ScanPage()
        {
            Page("PageScan", 1); Tb("ScanTitle").Text = "Scanning “" + scan.Ref.Title + "”"; Vis(F<Border>("ScanError"), false);
            Tb("ScanNote").Text = "You can keep using the PC in the meantime. Just don't save anything to the drive being scanned." + (scan.SessionFile != null ? " Progress is saved every 10 minutes, so you can continue the scan later." : "");
            Tick();
        }

        void Tick()
        {
            if (scan == null) return;
            double p = scan.TotalChunks == 0 ? 0 : Math.Min(1, (double)scan.DoneChunks / scan.TotalChunks);
            if (scan.State != ScanState.Done && p > 0.999) p = 0.999;
            ScanState st = scan.State;
            Tb("ScanPhase").Text = st == ScanState.Paused ? "Paused" : scan.Phase; Tb("ScanPercent").Text = (int)(p * 100) + "%"; F<ProgressBar>("ScanBar").Value = p;
            double left = scan.Speed > 0 ? (scan.TotalChunks - scan.DoneChunks) * (double)ChunkCache.ChunkSize / scan.Speed : -1;
            Tb("ScanLeft").Text = st == ScanState.Paused ? "" : left < 0 ? "Calculating time left" : Fmt.Left(left);
            long read = Math.Min(scan.DoneChunks * ChunkCache.ChunkSize, scan.Source.Length);
            Tb("ScanFacts").Text = Fmt.Size(read) + " of " + Fmt.Size(scan.Mode == ScanMode.Quick ? Math.Min(scan.TotalChunks * ChunkCache.ChunkSize, scan.Source.Length) : scan.Source.Length) + " read" + (scan.Speed > 0 && st == ScanState.Running ? " · " + Fmt.Size((long)scan.Speed) + " per second" : "") + (scan.Source.BadBytes > 0 ? " · " + Fmt.Size(scan.Source.BadBytes) + " unreadable" : "");
            for (int i = 0; i < 6; i++) counters[i].Text = Fmt.Count(scan.Found[i]);
            F<Button>("BtnPause").Content = st == ScanState.Paused ? "Resume" : "Pause"; map.InvalidateVisual();
            if (page != "PageScan") return;
            if (st == ScanState.Done) { timer.Stop(); ShowResults(); }
            else if (st == ScanState.Lost || st == ScanState.Failed)
            {
                timer.Stop(); Vis(F<Border>("ScanError"), true);
                Tb("ScanErrorText").Text = st == ScanState.Lost ? "The connection to the drive was lost. Check the cable and port, then try again. Everything found so far is still there." : "The scan was interrupted: " + scan.Message;
            }
        }

        void TogglePause() { if (scan.State == ScanState.Paused) scan.Resume(); else scan.Pause(); Tick(); }

        void Reconnect()
        {
            BlockSource s = scan.Ref.Open(DiskInfo.List());
            if (s == null) { Say("The drive isn't detected yet. Wait a moment or try another USB port.", "Drive not found"); return; }
            scan.Replace(s); ScanPage(); scan.Start(); timer.Start();
        }

        void ContinueScan()
        {
            ScanPage();
            if (scan.State == ScanState.Paused) scan.Resume(); else if (scan.State == ScanState.Ready) { scan.Mode = ScanMode.Deep; scan.Start(); }
            else if (scan.State == ScanState.Done && !scan.Complete) { scan.Mode = ScanMode.Deep; scan.Start(); }       // nach der schnellen Suche gruendlich weiter
            else if (scan.State == ScanState.Lost || scan.State == ScanState.Failed) { Reconnect(); return; }
            timer.Start();
        }

        void Abort()
        {
            if (!Ask("End the scan and go back to the start?" + (scan.SessionFile != null ? " Progress is saved and will appear under “Previous scans”." : ""), "End scan")) return;
            Leave();
        }
        void NewSearch()
        {
            if (selCount > 0 && rec == null && !Ask("Go back to the start? Your file selection will be lost.", "New scan")) return;
            Leave();
        }
        void Leave()
        {
            timer.Stop(); Busy("Saving progress", ""); Scanner s = scan; scan = null; map.Scan = null; all = new List<FoundFile>(); shown = all; F<ListView>("Files").ItemsSource = null; F<TreeView>("Tree").ItemsSource = null; rec = null;
            Work(delegate { s.Dispose(); return 0; }, delegate(int x) { Page("PageStart", 0); LoadDrives(); }, delegate { Page("PageStart", 0); });
        }

        // ---------------------------------------------------------------- 3. Ergebnisse
        void Busy(string title, string text) { Page("PageBusy", scan == null ? 0 : 2); Tb("BusyTitle").Text = title; Tb("BusyText").Text = text; }

        void Work<T>(Func<T> job, Action<T> done, Action failed)
        {
            Task.Factory.StartNew(job, TaskCreationOptions.LongRunning).ContinueWith(delegate(Task<T> t)
            {
                Win.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (t.IsFaulted) { Exception ex = t.Exception.GetBaseException(); Program.Log(ex); if (failed != null) failed(); Say(ex.Message, "That didn't work"); }
                    else Guard(delegate { done(t.Result); });
                }));
            });
        }

        void ShowResults()
        {
            if (scan.State == ScanState.Running) scan.Pause();
            timer.Stop(); Busy("Preparing results", "One moment …"); Scanner s = scan;
            // bereits getroffene Auswahl beim Weitersuchen behalten
            HashSet<string> keep = new HashSet<string>(); foreach (FoundFile f in all) if (f.Selected) keep.Add(f.StartPos + "|" + f.Size + "|" + f.Name);
            Work(delegate
            {
                s.WaitParked();
                List<FoundFile> l = new ResultBuilder(s, delegate(string t) { Win.Dispatcher.BeginInvoke(new Action(delegate { Tb("BusyText").Text = t; })); }).Build();
                if (keep.Count > 0) foreach (FoundFile f in l) if (keep.Contains(f.StartPos + "|" + f.Size + "|" + f.Name)) f.SetSelectedQuiet(true);
                return l;
            }, delegate(List<FoundFile> l)
            {
                all = l; folder = null; Page("PageResults", 2);
                bool part = !s.Complete; Vis(F<Border>("PartialBar"), part);
                if (part) Tb("PartialText").Text = s.Mode == ScanMode.Quick && s.State == ScanState.Done ? "That was the quick scan. Is something missing? The deep scan reads the whole drive and usually finds more."
                    : "Interim results: only " + (int)(100.0 * s.DoneChunks / Math.Max(1, s.Cache.ChunkCount)) + "% of the drive has been scanned.";
                F<Button>("BtnContinue").Content = s.Mode == ScanMode.Quick && s.State == ScanState.Done ? "Run deep scan" : "Continue scan";
                int[] q = new int[4]; foreach (FoundFile f in all) q[f.Exists ? 3 : (int)f.Quality]++;
                F<CheckBox>("ShowGood").Content = "Good (" + Fmt.Count(q[0]) + ")"; F<CheckBox>("ShowUnsure").Content = "Uncertain (" + Fmt.Count(q[1]) + ")"; F<CheckBox>("ShowBad").Content = "Damaged (" + Fmt.Count(q[2]) + ")"; F<CheckBox>("ShowExisting").Content = "Files still present (" + Fmt.Count(q[3]) + ")";
                Vis(F<CheckBox>("ShowExisting"), q[3] > 0); Recount(); ApplyFilter(true); Preview(null);
            }, delegate { Page("PageStart", 0); });
        }

        Predicate<FoundFile> StateFilter()
        {
            bool g = F<CheckBox>("ShowGood").IsChecked == true, u = F<CheckBox>("ShowUnsure").IsChecked == true, b = F<CheckBox>("ShowBad").IsChecked == true, x = F<CheckBox>("ShowExisting").IsChecked == true;
            string[] words = F<TextBox>("Search").Text.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return delegate(FoundFile f)
            {
                if (f.Exists ? !x : f.Quality == Quality.Gut ? !g : f.Quality == Quality.Unsicher ? !u : !b) return false;
                foreach (string w in words) if (f.Name.IndexOf(w, StringComparison.CurrentCultureIgnoreCase) < 0) return false;
                return true;
            };
        }

        List<FoundFile> baseList = new List<FoundFile>();
        /// <summary>Liste neu zusammenstellen; tree = auch Ordnerbaum und Zaehler erneuern.</summary>
        void ApplyFilter(bool tree)
        {
            if (tree)
            {
                baseList = all.FindAll(StateFilter()); int[] c = new int[7]; foreach (FoundFile f in baseList) { c[0]++; c[1 + (int)f.Category]++; }
                for (int i = 0; i < 7; i++) ((TextBlock)((StackPanel)tabs[i].Content).Children[i == 0 ? 1 : 2]).Text = Fmt.Count(c[i]);
                BuildTree();
            }
            string dir = folder == null ? "" : folder.Path, pre = dir + "\\"; Category? k = cat;
            List<FoundFile> src = baseList; Comparison<FoundFile> cmp = Comparer(); int run = ++filterRun;
            Func<List<FoundFile>> job = delegate
            {
                List<FoundFile> l = src.FindAll(delegate(FoundFile f) { return (k == null || f.Category == k) && (dir == "" || f.Dir.Equals(dir, StringComparison.OrdinalIgnoreCase) || f.Dir.StartsWith(pre, StringComparison.OrdinalIgnoreCase)); });
                if (cmp != null) l.Sort(cmp); return l;
            };
            Action<List<FoundFile>> show = delegate(List<FoundFile> l)
            {
                if (run != filterRun) return;
                shown = l; F<ListView>("Files").ItemsSource = l; Vis(Tb("EmptyText"), l.Count == 0);
                Tb("EmptyText").Text = l.Count > 0 ? "" : all.Exists(delegate(FoundFile f) { return !f.Exists; }) ? "No files match these filters." : NothingFound();
                UpdateSelection();
            };
            if (src.Count < 20000) show(job()); else Work(job, show, null);
        }

        string NothingFound()
        {
            if (scan != null && scan.DoneChunks > 0 && scan.ZeroChunks > scan.DoneChunks * 0.9)
                return "No lost files were found. Almost the whole drive contains only zeros. This happens after a full format (without “Quick Format”) and often with SSDs. The old files have then been overwritten and can't be recovered.";
            return "No lost files were found." + (scan != null && !scan.Complete ? " The deep scan often finds more." : "");
        }

        Comparison<FoundFile> Comparer()
        {
            int d = sortDesc ? -1 : 1; StringComparison ci = StringComparison.CurrentCultureIgnoreCase;
            switch (sortKey)
            {
                case "Name": return delegate(FoundFile a, FoundFile b) { return d * string.Compare(a.Name, b.Name, ci); };
                case "Size": return delegate(FoundFile a, FoundFile b) { return d * a.Size.CompareTo(b.Size); };
                case "Modified": return delegate(FoundFile a, FoundFile b) { return d * a.Modified.CompareTo(b.Modified); };
                case "Condition": return delegate(FoundFile a, FoundFile b) { int c = a.Quality.CompareTo(b.Quality); return d * (c != 0 ? c : string.Compare(a.Name, b.Name, ci)); };
                default: return sortDesc ? delegate(FoundFile a, FoundFile b) { int c = string.Compare(b.Dir, a.Dir, ci); return c != 0 ? c : string.Compare(a.Name, b.Name, ci); } : (Comparison<FoundFile>)null;
            }
        }

        void HeaderClick(object o, RoutedEventArgs e)
        {
            GridViewColumnHeader h = e.OriginalSource as GridViewColumnHeader; if (h == null || h.Column == null || !(h.Column.Header is string)) return;
            string k = ((string)h.Column.Header).TrimEnd(' ', '▲', '▼'); if (k == sortKey) sortDesc = !sortDesc; else { sortKey = k; sortDesc = k == "Size" || k == "Modified"; }
            foreach (GridViewColumn c in ((GridView)F<ListView>("Files").View).Columns) { string t = c.Header as string; if (t != null) { t = t.TrimEnd(' ', '▲', '▼'); c.Header = t == sortKey ? t + (sortDesc ? " ▼" : " ▲") : t; } }
            ApplyFilter(false);
        }

        void BuildTree()
        {
            string old = folder == null ? null : folder.Path;
            FolderNode r = new FolderNode { Name = "All folders", Path = "", Expanded = true }; FolderNode found = null; string lastDir = null; FolderNode last = null;
            foreach (FoundFile f in baseList)
            {
                if (cat != null && f.Category != cat) continue;
                r.Count++;
                if (f.Dir != lastDir)
                {
                    FolderNode n = r; last = r; lastDir = f.Dir;
                    if (f.Dir != "") foreach (string part in f.Dir.Split('\\'))
                        {
                            FolderNode c; if (!n.Map.TryGetValue(part, out c)) { c = new FolderNode { Name = part, Path = n.Path == "" ? part : n.Path + "\\" + part }; n.Map[part] = c; if (old != null && c.Path == old) found = c; }
                            n = c;
                        }
                    last = n;
                }
                if (last != r) last.Count++;
            }
            Finish(r, true); root = r; r.Expanded = true;
            if (old != null && found != null) for (string p = old; p.Length > 0; ) { FolderNode n = r; foreach (string part in p.Split('\\')) n = n.Map[part]; if (p != old) n.Expanded = true; int i = p.LastIndexOf('\\'); p = i < 0 ? "" : p.Substring(0, i); }
            folder = found; (found ?? r).Chosen = true;
            SetChosen(r, delegate(FolderNode n) { folder = n == root ? null : n; ApplyFilter(false); });
            F<TreeView>("Tree").ItemsSource = new List<FolderNode> { r };
        }
        static int Finish(FolderNode n, bool top)
        {
            int s = top ? 0 : n.Count; n.Children = new List<FolderNode>(n.Map.Values); n.Children.Sort(delegate(FolderNode a, FolderNode b) { bool x = a.Name.StartsWith("No original name") || a.Name.StartsWith("Unnamed folders"), y = b.Name.StartsWith("No original name") || b.Name.StartsWith("Unnamed folders"); return x != y ? x.CompareTo(y) : string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase); });
            foreach (FolderNode c in n.Children) s += Finish(c, false);
            if (!top) n.Count = s; if (top) foreach (FolderNode c in n.Children) if (n.Children.Count <= 6) c.Expanded = c.Children.Count <= 12; return s;
        }
        static void SetChosen(FolderNode n, Action<FolderNode> a) { n.OnChosen = a; foreach (FolderNode c in n.Children) SetChosen(c, a); }

        // Auswahl
        void SelectionChanged(FoundFile f) { if (bulk) return; if (f.Selected) { selCount++; selBytes += f.Size; } else { selCount--; selBytes -= f.Size; } UpdateSelection(); }
        void Recount() { selCount = 0; selBytes = 0; foreach (FoundFile f in all) if (f.Selected) { selCount++; selBytes += f.Size; } UpdateSelection(); }
        void SelectShown(bool v) { bulk = true; foreach (FoundFile f in shown) f.SetSelectedQuiet(v); bulk = false; Recount(); }
        void UpdateSelection()
        {
            Tb("SelText").Text = selCount == 0 ? "Nothing selected yet" : Fmt.Count(selCount) + (selCount == 1 ? " file" : " files") + " selected, " + Fmt.Size(selBytes);
            Tb("ShownText").Text = Fmt.Count(shown.Count) + (shown.Count == 1 ? " file" : " files") + " shown"; F<Button>("BtnRestore").IsEnabled = selCount > 0;
            CheckBox c = F<CheckBox>("SelectAll"); if (selCount == 0) { c.IsChecked = false; return; }
            int n = 0; foreach (FoundFile f in shown) if (f.Selected) n++;
            c.IsChecked = n == 0 ? false : n == shown.Count ? true : (bool?)null;
        }
        void ListKey(object o, KeyEventArgs e)
        {
            if (e.Key != Key.Space) return; ListView lv = F<ListView>("Files"); if (lv.SelectedItems.Count == 0) return;
            bool v = false; foreach (FoundFile f in lv.SelectedItems) if (!f.Selected) { v = true; break; }
            bulk = true; foreach (FoundFile f in lv.SelectedItems) f.SetSelectedQuiet(v); bulk = false; Recount(); e.Handled = true;
        }

        // Vorschau
        static readonly HashSet<string> TextExt = new HashSet<string> { "txt", "md", "csv", "log", "xml", "html", "htm", "json", "ini", "srt", "vcf", "ics", "tex", "eml", "py", "js", "css" };
        void Preview(FoundFile f)
        {
            int run = ++previewRun; Image im = F<Image>("PreviewImage"); im.Source = null; Tb("PreviewText").Text = ""; Vis(F<StackPanel>("DetState"), f != null);
            Tb("PreviewIcon").Text = f == null ? "\uE8B3" : CatIcons[(int)f.Category]; Vis(Tb("PreviewIcon"), true);
            if (f == null) { Tb("DetName").Text = "Preview"; Tb("DetFacts").Text = "Click a file to see it here."; Tb("DetText").Text = ""; return; }
            Tb("DetName").Text = f.Name; Tb("DetFacts").Text = string.Join("\n", new List<string> { f.SizeText + (f.Info != "" ? " · " + f.Info : ""), f.DateText, f.DirText }.FindAll(delegate(string x) { return x != ""; }));
            Tb("DetQuality").Text = f.QualityName; F<System.Windows.Shapes.Ellipse>("DetDot").Fill = Col(f.QualityColor); Tb("DetText").Text = f.QualityText;
            bool text = TextExt.Contains(f.Ext); if (f.Category != Category.Pictures && !text || f.Encrypted || scan == null) return;
            BlockSource src = scan.Source;
            Task.Factory.StartNew(delegate
            {
                if (run != previewRun) return; object r = null;
                try
                {
                    byte[] b = Recovery.Load(src, f, text ? 3000 : 120 << 20);
                    if (text) r = Decode(b).Replace("\r\n", "\n"); else r = Picture(b);
                }
                catch (Exception ex) { if (ex is OutOfMemoryException) GC.Collect(); }                    // nicht darstellbar: Symbol bleibt stehen
                Win.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (run != previewRun || r == null) return; Vis(Tb("PreviewIcon"), false);
                    if (r is string) Tb("PreviewText").Text = (string)r; else im.Source = (System.Windows.Media.ImageSource)r;
                }));
            });
        }
        static string Decode(byte[] b)
        {
            if (b.Length > 1 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b);
            string s = Encoding.UTF8.GetString(b); return s.TrimEnd('\uFFFD').IndexOf('\uFFFD') >= 0 ? Encoding.GetEncoding(1252).GetString(b) : s;
        }
        static BitmapSource Picture(byte[] b)
        {
            int angle = 0;
            try
            {
                BitmapFrame fr = BitmapFrame.Create(new MemoryStream(b), BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
                BitmapMetadata m = fr.Metadata as BitmapMetadata; object o = m == null ? null : m.GetQuery("System.Photo.Orientation"); if (o is ushort) angle = (ushort)o == 6 ? 90 : (ushort)o == 3 ? 180 : (ushort)o == 8 ? 270 : 0;
            }
            catch (Exception) { }
            BitmapImage i = new BitmapImage(); i.BeginInit(); i.CacheOption = BitmapCacheOption.OnLoad; i.CreateOptions = BitmapCreateOptions.IgnoreColorProfile; i.DecodePixelWidth = 640; i.StreamSource = new MemoryStream(b); i.EndInit(); i.Freeze();
            if (angle == 0) return i; TransformedBitmap t = new TransformedBitmap(i, new RotateTransform(angle)); t.Freeze(); return t;
        }

        // ---------------------------------------------------------------- 4. Speichern
        void GoSave()
        {
            Page("PageSave", 3); Vis(F<UIElement>("SaveSetup"), true); Vis(F<UIElement>("SaveRun"), false);
            Tb("SaveTitle").Text = "Where should the " + (selCount == 1 ? "file go?" : Fmt.Count(selCount) + " files go?");
            TextBox t = F<TextBox>("TargetBox"); if (t.Text == "") t.Text = Suggest(); CheckTarget();
        }

        /// <summary>Schlaegt das Laufwerk mit dem meisten freien Platz vor, das nicht die Quelle ist.</summary>
        string Suggest()
        {
            string best = ""; long free = 0;
            foreach (DriveInfo d in DriveInfo.GetDrives())
                try
                {
                    if (!d.IsReady || d.DriveType != DriveType.Fixed && d.DriveType != DriveType.Removable || d.AvailableFreeSpace <= free) continue;
                    if (scan.Source.DiskNumbers.Exists(delegate(int n) { return Native.DisksOfPath(d.Name).Contains(n); })) continue;
                    free = d.AvailableFreeSpace; best = d.Name;
                }
                catch (IOException) { }
            return best == "" ? "" : best + "Recovered files";
        }

        bool CheckTarget()
        {
            if (scan == null) return false;
            string p = F<TextBox>("TargetBox").Text.Trim(), err; long max = 0; foreach (FoundFile f in all) if (f.Selected && f.Size > max) max = f.Size;
            TextBlock i = Tb("TargetInfo");
            if (p == "") err = "Please choose a folder on another drive."; else if (p.Length < 3 || !Path.IsPathRooted(p)) err = "Please enter a full path, for example D:\\Recovered files.";
            else err = Recovery.CheckTarget(scan.Source, p, selBytes, max);
            i.Foreground = Col(err == null ? "#1E7A4E" : "#B03A2E"); i.Text = err ?? "Enough space: " + Fmt.Size(selBytes) + " needed, " + Free(p) + " free."; F<Button>("BtnSave").IsEnabled = err == null; return err == null;
        }
        static string Free(string p) { try { return Fmt.Size(new DriveInfo(Path.GetPathRoot(p)).AvailableFreeSpace); } catch (Exception) { return "enough"; } }

        void Browse() { string p = FolderPicker.Show(Win, F<TextBox>("TargetBox").Text); if (p != null) F<TextBox>("TargetBox").Text = p.Length <= 3 ? p + "Recovered files" : p; }

        void Save()
        {
            if (!CheckTarget()) return;
            List<FoundFile> l = all.FindAll(delegate(FoundFile f) { return f.Selected; }); string dir = F<TextBox>("TargetBox").Text.Trim(); bool keep = F<RadioButton>("KeepFolders").IsChecked == true;
            Vis(F<UIElement>("SaveSetup"), false); Vis(F<UIElement>("SaveRun"), true); Vis(F<UIElement>("RunProblems"), false); Vis(F<UIElement>("BtnRunCancel"), true); Vis(F<UIElement>("BtnOpenTarget"), false); Vis(F<UIElement>("BtnRunBack"), false); Vis(F<UIElement>("RunBar"), true);
            Tb("RunTitle").Text = "Saving files"; rec = new Recovery(); Recovery r = rec; BlockSource src = scan.Source;
            DispatcherTimer t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            Action show = delegate
            {
                double p = r.TotalBytes == 0 ? 0 : Math.Min(1, (double)r.DoneBytes / r.TotalBytes); F<ProgressBar>("RunBar").Value = p; Tb("RunText").Text = r.CurrentName;
                double left = p > 0.01 ? r.Seconds * (1 - p) / p : -1; Tb("RunFacts").Text = Fmt.Count(r.DoneFiles) + " of " + Fmt.Count(r.TotalFiles) + " files · " + Fmt.Size(r.DoneBytes) + " of " + Fmt.Size(r.TotalBytes) + (left >= 0 ? " · " + Fmt.Left(left).ToLowerInvariant() : "");
            };
            t.Tick += delegate { show(); }; t.Start();
            Work(delegate { r.Run(src, l, dir, keep); return r; }, delegate(Recovery x) { t.Stop(); show(); SaveDone(r); }, delegate { t.Stop(); Page("PageResults", 2); });
        }

        void SaveDone(Recovery r)
        {
            Tb("RunTitle").Text = r.Fatal != null ? "Saving was interrupted" : r.Cancelled ? "Saving was cancelled" : r.Ok == r.TotalFiles ? (r.Ok == 1 ? "The file has been recovered" : "All " + Fmt.Count(r.Ok) + " files have been recovered") : Fmt.Count(r.Ok) + " of " + Fmt.Count(r.TotalFiles) + " files have been recovered";
            Tb("RunText").Text = r.Fatal != null ? r.Fatal + " " + Fmt.Count(r.Ok) + (r.Ok == 1 ? " file was" : " files were") + " saved before that." : "Saved in " + r.Target;
            Tb("RunFacts").Text = Fmt.Size(r.DoneBytes) + " in " + Fmt.Time(r.Seconds); Vis(F<UIElement>("RunBar"), false);
            int bad = r.Problems.Count; Vis(F<UIElement>("RunProblems"), bad > 0);
            Tb("RunProblemText").Text = (r.Empty > 0 ? Fmt.Count(r.Empty) + (r.Empty == 1 ? " file contains only zeros; its content is gone. " : " files contain only zeros; their content is gone. ") : "") + (bad > r.Empty ? Fmt.Count(bad - r.Empty) + (bad - r.Empty == 1 ? " file" : " files") + " could not be saved. " : "") + "See “Datino - Notes.txt” in the destination folder for details.";
            Vis(F<UIElement>("BtnRunCancel"), false); Vis(F<UIElement>("BtnOpenTarget"), true); Vis(F<UIElement>("BtnRunBack"), true);
        }

        void Closing(object o, CancelEventArgs e)
        {
            if (rec != null && rec.Running) { if (!Ask("Files are still being saved. Exit anyway?", "Exit Datino")) { e.Cancel = true; return; } rec.Cancel(); }
            if (scan == null) return;
            if (scan.State == ScanState.Running && !Ask("The scan is still running. Exit?" + (scan.SessionFile != null ? " Progress is saved." : ""), "Exit Datino")) { e.Cancel = true; return; }
            timer.Stop(); Win.Cursor = Cursors.Wait; try { scan.Dispose(); } catch (Exception ex) { Program.Log(ex); }
        }
    }
}
