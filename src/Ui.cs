using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using Path = System.IO.Path;

namespace VramSaver
{
    static class Program
    {
        [STAThread]
        static void Main()
        {
            App.FindDataDir();
            var settings = Settings.Load();
            bool first;
            using (new Mutex(true, "Expand.VramSaver", out first))
            {
                if (!first) { MessageBox.Show(L.T("VRAM Saver is already open.", "VRAM Saver уже открыт."), App.Name); return; }
                var app = new Application();
                app.DispatcherUnhandledException += (s, e) =>
                {
                    App.Log("error: " + e.Exception); e.Handled = true;
                    MessageBox.Show(L.T("Something went wrong:\n\n", "Что-то пошло не так:\n\n") + e.Exception.Message + "\n\n" + App.LogPath, App.Name);
                };
                App.Log(App.Name + " " + App.Version + " started");
                Texconv.Clean(App.DataDir);   // previews of a run that crashed
                var ui = new Ui(settings);
                ui.Win.Loaded += (s, e) => ui.Start();
                app.Run(ui.Win);
            }
        }
    }

    class Row : INotifyPropertyChanged
    {
        public Mod Mod; public int N; public long Before, Aft, Disk; public Action<Row> Changed; bool on;
        public bool On { get { return on; } set { if (on == value) return; on = value; ByHand = true; Tell("On"); Tell("Fade"); Tell("Tip"); if (Changed != null) Changed(this); } }
        public void Set(bool v) { on = v; }
        public string Name { get { return Mod.Name; } }
        public string Kind { get { return Rules.KindName(Mod.Kind); } }
        public string Count { get { return N.ToString(CultureInfo.InvariantCulture); } }
        public string Now { get { return Fmt.Size(Mod.VramAll); } }
        public string After { get { return Fmt.Size(Mod.VramAll - Before + Aft); } }
        public string Saves { get { return Fmt.Size(Before - Aft); } }
        public string Less { get { return Ui.Percent(Before - Aft, Mod.VramAll); } }
        public double Fade { get { return on ? 1 : 0.6; } }
        public string Made { get; set; }
        public bool ByHand;   // the player's own choice, not the default
        public string Why { get { if (on) return null; string w = Rules.WhyNot(Mod, Before - Aft); return w ?? (ByHand ? L.T("You unticked this.", "Вы сняли эту галочку.") : null); } }
        public ToolTip Tip { get { string w = Why; return w == null ? null : new ToolTip { Content = new TextBlock { Text = w } }; } }
        public Visibility MadeVisible { get { return Made == null ? Visibility.Collapsed : Visibility.Visible; } }
        public event PropertyChangedEventHandler PropertyChanged;
        void Tell(string p) { var h = PropertyChanged; if (h != null) h(this, new PropertyChangedEventArgs(p)); }
    }

    class Ui
    {
        public readonly Window Win = new Window { Title = App.Name + " " + App.Version, Width = 1280, Height = 860, MinWidth = 1070, MinHeight = 640, WindowStartupLocation = WindowStartupLocation.CenterScreen };
        readonly Settings S;
        FrameworkElement root;
        Mo2 mo2; Scanner scanner;
        List<Mod> mods = new List<Mod>();
        List<PackState> packs = new List<PackState>();
        List<Row> rows = new List<Row>();
        readonly HashSet<string> picked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // packs ticked under My packs
        string sort = "", find = ""; bool down; int wheel;
        string selected;
        Action escape;
        bool filling;
        public bool busy;
        const long MinGain = 1 << 20;

        [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr w, int a, ref int v, int size);

        public Ui(Settings s)
        {
            S = s;
            if (Application.Current.Resources.Count == 0) Application.Current.Resources = (ResourceDictionary)XamlReader.Parse(Res("Theme.xaml"));
            Win.Background = Brush("Bg");
            Win.MaxHeight = double.PositiveInfinity;
            Win.Height = Math.Min(Win.Height, SystemParameters.WorkArea.Height); Win.MinWidth = Math.Min(Win.MinWidth, SystemParameters.WorkArea.Width); Win.Width = Math.Min(Win.Width, SystemParameters.WorkArea.Width);
            try { using (var i = System.Drawing.Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location)) Win.Icon = Imaging.CreateBitmapSourceFromHIcon(i.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions()); } catch { }
            Win.SourceInitialized += (o, e) => { try { int on = 1; DwmSetWindowAttribute(new WindowInteropHelper(Win).Handle, 20, ref on, 4); } catch { } };
            Win.PreviewKeyDown += (o, e) => { if (e.Key == Key.Escape && escape != null) { e.Handled = true; escape(); } };
            Win.Closing += (o, e) => { S.Save(); };
            Build();
        }

        // ---------------------------------------------------------------- building the window
        static string Res(string name)
        {
            using (var r = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name), Encoding.UTF8)) return r.ReadToEnd();
        }

        /// <summary>[[English||Русский]] in the layout file.</summary>
        public static string Translate(string x) { return Regex.Replace(x, @"\[\[(.*?)\|\|(.*?)\]\]", m => m.Groups[L.Ru ? 2 : 1].Value); }

        public T Get<T>(string n) where T : class { return root.FindName(n) as T; }
        TextBlock Txt(string n) { return Get<TextBlock>(n); }
        public Button Btn(string n) { return Get<Button>(n); }
        static Brush Brush(string k) { return (Brush)Application.Current.Resources[k]; }

        void Build()
        {
            root = (FrameworkElement)XamlReader.Parse(Translate(Res("Ui.xaml")));
            Win.Content = root;
            filling = true;
            foreach (int n in new[] { 1, 2, 4, 6, 8, 12 }.Where(n => n <= Math.Max(4, Environment.ProcessorCount) || n == S.Threads))
                Get<ComboBox>("ThreadsBox").Items.Add(new ComboBoxItem { Tag = n, Content = n == 4 ? L.T("4 (recommended)", "4 (рекомендуется)") : n.ToString(), IsSelected = n == S.Threads });
            Get<CheckBox>("PlaceBox").IsChecked = S.Place; Get<CheckBox>("CompressBox").IsChecked = S.Opt.Compress; Get<CheckBox>("NoMipsBox").IsChecked = S.Opt.NoMips;
            Get<RadioButton>("P" + S.Opt.Preset).IsChecked = true;
            filling = false;

            Get<RadioButton>("TabMake").Checked += (o, e) => Tab(true);
            Get<RadioButton>("TabMy").Checked += (o, e) => Tab(false);
            foreach (string p in new[] { "Light", "Balanced", "Strong", "Custom" }) { string q = p; Get<RadioButton>("P" + p).Checked += (o, e) => { if (!filling) Preset(q); }; }
            Get<ComboBox>("ThreadsBox").SelectionChanged += (o, e) => { S.Threads = (int)((ComboBoxItem)((ComboBox)o).SelectedItem).Tag; };
            RoutedEventHandler boxes = (o, e) => { S.Place = Get<CheckBox>("PlaceBox").IsChecked == true; S.Opt.Compress = Get<CheckBox>("CompressBox").IsChecked == true; S.Opt.NoMips = Get<CheckBox>("NoMipsBox").IsChecked == true; Recompute(); };
            foreach (string b in new[] { "PlaceBox", "CompressBox", "NoMipsBox" }) Get<CheckBox>(b).Click += boxes;
            Get<ListBox>("Rows").SelectionChanged += (o, e) => { var r = ((ListBox)o).SelectedItem as Row; if (r != null) { selected = r.Name; Side(); } };
            Get<ComboBox>("Profiles").SelectionChanged += (o, e) => { var p = ((ComboBox)o).SelectedItem as string; if (!filling && p != null && p != S.Profile) { S.Profile = p; Scan(); } };
            foreach (string h in Heads) { string k = h; Btn("H" + h).Click += (o, e) => SortBy(k); }
            var fb = Get<TextBox>("FindBox"); fb.Text = find;
            fb.TextChanged += (o, e) => { find = fb.Text.Trim(); ShowRows(false); };
            fb.PreviewKeyDown += (o, e) => { if (e.Key == Key.Escape && fb.Text != "") { e.Handled = true; fb.Text = ""; } };
            Btn("TicksBtn").Click += (o, e) => { S.Ticks.Clear(); Recompute(); };
            // the titles stand above their numbers with and without the scroll bar
            Get<ListBox>("Rows").AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((o, e) => { var v = e.OriginalSource as ScrollViewer; if (v != null) Get<Grid>("HeadRow").Margin = new Thickness(0, 0, v.ComputedVerticalScrollBarVisibility == Visibility.Visible ? 13 : 0, 0); }));
            Get<ListBox>("Rows").PreviewMouseWheel += (o, e) => { e.Handled = true; Wheel(e.Delta); };
            Get<CheckBox>("AllBox").Click += (o, e) => { bool on = ((CheckBox)o).IsChecked == true; picked.Clear(); if (on) foreach (var p in packs.Where(CanRemove)) picked.Add(p.Pack.Name); ShowPacks(); };
            Btn("RemoveBtn").Click += (o, e) => RemoveDialog(null);
            Btn("SettingsBtn").Click += (o, e) => SettingsDialog(false);
            Btn("RescanBtn").Click += (o, e) => Scan();
            Btn("KeepBtn").Click += (o, e) => KeepDialog();
            Btn("GoBtn").Click += (o, e) => MakeDialog(null);
            Btn("MeasureBtn").Click += (o, e) => Measure();
            Btn("LoadedBtn").Click += (o, e) => LoadedDialog();
            Btn("CheckBtn").Click += (o, e) => CheckPacks();
            Btn("UndoBtn").Click += (o, e) => UndoDialog();
            Btn("FixAllBtn").Click += (o, e) => Repair(packs.Where(p => p.Fix != Fix.None).ToList(), true);
            // a click shows the help text at once, for touch pads and the keyboard
            root.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((o, e) =>
            {
                var b = e.OriginalSource as Button;
                if (b == null || b.Style != Application.Current.Resources["Help"]) return;
                var t = b.ToolTip as ToolTip ?? new ToolTip { Content = new TextBlock { Text = b.ToolTip as string ?? "" } };
                b.ToolTip = t; t.PlacementTarget = b; t.Placement = PlacementMode.Top; t.StaysOpen = false; t.IsOpen = true;
            }));
            Panes();
            WrapTips(root);
            ShowHeads(); ShowMeasure();
        }

        // ---------------------------------------------------------------- the line between the list and the right pane
        const double SideMin = 260, ListMin = 745;   // ListMin: the number columns plus a readable name

        void Panes()
        {
            Get<ColumnDefinition>("ListCol").MinWidth = ListMin; Get<ColumnDefinition>("SideCol").MinWidth = SideMin;
            var split = Get<GridSplitter>("Split");
            Action keep = () => { S.SideWidth = (int)Math.Round(Get<ColumnDefinition>("SideCol").Width.Value); };
            split.DragCompleted += (o, e) => keep();
            split.KeyUp += (o, e) => { if (e.Key == Key.Left || e.Key == Key.Right) keep(); };
            split.MouseDoubleClick += (o, e) => { S.SideWidth = Settings.SideUsual; FitSide(); e.Handled = true; };
            Get<DockPanel>("Main").SizeChanged += (o, e) => { if (e.WidthChanged) FitSide(); };
            FitSide();
        }

        /// <summary>The player's width, or less while the window is too narrow for it.</summary>
        public void FitSide()
        {
            // Main, not Panes: a grid that is too wide for its place reports its own width, not the room it has
            double all = Get<DockPanel>("Main").ActualWidth, most = all > 0 ? Math.Max(SideMin, all - 46 - ListMin) : 5000;   // 46: both margins and the line
            var c = Get<ColumnDefinition>("SideCol"); c.MaxWidth = most;   // the line itself does not stop at ListMin
            c.Width = new GridLength(Math.Max(SideMin, Math.Min(S.SideWidth, most)));
        }

        static void WrapTips(DependencyObject d)
        {
            foreach (object c in LogicalTreeHelper.GetChildren(d))
            {
                var f = c as FrameworkElement;
                if (f == null) continue;
                if (f.ToolTip is string) f.ToolTip = new ToolTip { Content = new TextBlock { Text = (string)f.ToolTip } };
                if (f is Button && f.Style == Application.Current.Resources["Help"]) System.Windows.Automation.AutomationProperties.SetName(f, L.T("Help", "Справка"));
                WrapTips(f);
            }
        }

        // ---------------------------------------------------------------- sorting, searching, scrolling the list
        static readonly string[] Heads = { "Mod", "Type", "Count", "Now", "After", "Saves", "Less" };

        /// <summary>Numbers start with the largest, names with A. The third click goes back to the usual order: biggest saving first.</summary>
        public void SortBy(string k)
        {
            bool text = k == "Mod" || k == "Type";
            if (sort != k) { sort = k; down = !text; }
            else if (down != text) down = !down;
            else sort = "";
            ShowHeads(); ShowRows(true);
        }

        void ShowHeads()
        {
            foreach (string h in Heads) { var b = Btn("H" + h); b.Content = (string)b.Tag + (sort == h ? down ? " ▼" : " ▲" : ""); }
        }

        IEnumerable<Row> Sorted()
        {
            var r = rows.OrderByDescending(x => x.Before - x.Aft);
            if (sort == "") return r;
            Func<Row, double> n = x => sort == "Count" ? x.N : sort == "Now" ? x.Mod.VramAll : sort == "After" ? x.Mod.VramAll - x.Before + x.Aft : sort == "Saves" ? x.Before - x.Aft : (x.Before - x.Aft) / (double)Math.Max(1, x.Mod.VramAll);
            if (sort != "Mod" && sort != "Type") return down ? r.OrderByDescending(n) : r.OrderBy(n);
            Func<Row, string> t = x => sort == "Mod" ? x.Name : x.Kind;
            return down ? r.OrderByDescending(t, StringComparer.CurrentCultureIgnoreCase) : r.OrderBy(t, StringComparer.CurrentCultureIgnoreCase);
        }

        void ShowRows(bool top)
        {
            var box = Get<ListBox>("Rows");
            var v = Sorted().Where(r => find == "" || r.Name.IndexOf(find, StringComparison.CurrentCultureIgnoreCase) >= 0).ToList();
            var sv = Viewer(box); double at = sv == null || top ? 0 : sv.VerticalOffset;
            box.ItemsSource = v;
            box.SelectedItem = v.FirstOrDefault(r => r.Name == selected);
            if (sv != null) sv.ScrollToVerticalOffset(at);
            Txt("FindHint").Visibility = Get<TextBox>("FindBox").Text == "" ? Visibility.Visible : Visibility.Collapsed;
            Txt("FindNote").Text = find == "" ? "" : L.F("{0} of {1} shown", "Показано: {0} из {1}", v.Count, rows.Count);
            Txt("Empty").Text = v.Count > 0 ? "" : mods.Count == 0 ? L.T("No mods read yet.", "Моды ещё не прочитаны.") : rows.Count > 0 ? L.T("No mod in this list has that in its name.", "В списке нет мода с таким названием.") : L.T("Nothing to shrink with these settings. Choose a stronger preset.", "С этими настройками уменьшать нечего. Выберите набор посильнее.");
        }

        static ScrollViewer Viewer(DependencyObject d)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var c = VisualTreeHelper.GetChild(d, i); var r = c as ScrollViewer ?? Viewer(c); if (r != null) return r; }
            return null;
        }

        /// <summary>One wheel step = one row. Touch pads send small parts of a step, which add up.</summary>
        public void Wheel(int delta)
        {
            var sv = Viewer(Get<ListBox>("Rows")); if (sv == null) return;
            if (Math.Sign(delta) != Math.Sign(wheel)) wheel = 0;
            wheel += delta;
            for (; wheel >= 120; wheel -= 120) sv.LineUp();
            for (; wheel <= -120; wheel += 120) sv.LineDown();
        }

        void Tab(bool make)
        {
            Get<DockPanel>("PageMake").Visibility = make ? Visibility.Visible : Visibility.Collapsed;
            Get<DockPanel>("PageMy").Visibility = make ? Visibility.Collapsed : Visibility.Visible;
        }

        public static string Percent(double part, double all)
        {
            if (all <= 0 || part <= 0) return "0%";
            double p = part / all * 100;
            return p < 1 ? "<1%" : "−" + Math.Round(p).ToString(CultureInfo.InvariantCulture) + "%";
        }

        // ---------------------------------------------------------------- dialogs
        static TextBlock P(string t, string brush = null, double bottom = 10)
        {
            var b = new TextBlock { Text = t, Margin = new Thickness(0, 0, 0, bottom) };
            if (brush != null) b.Foreground = Brush(brush);
            return b;
        }

        static Button B(string t, Action a, bool primary = false)
        {
            var b = new Button { Content = t, Margin = new Thickness(8, 0, 0, 0) };
            if (primary) b.Style = (Style)Application.Current.Resources["Primary"];
            b.Click += (o, e) => a();
            return b;
        }

        static StackPanel Stack(params UIElement[] e) { var s = new StackPanel(); foreach (var x in e) if (x != null) s.Children.Add(x); return s; }

        /// <summary>The last button gets the focus. esc: what Escape does (null = nothing).</summary>
        void Dialog(string title, UIElement body, Action esc, params Button[] buttons)
        {
            var d = Get<DockPanel>("Dlg");
            d.Children.Clear();
            var h = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10) };
            DockPanel.SetDock(h, Dock.Top); d.Children.Add(h);
            var foot = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            foreach (var b in buttons) foot.Children.Add(b);
            DockPanel.SetDock(foot, Dock.Bottom); d.Children.Add(foot);
            d.Children.Add(new ScrollViewer { Content = body, Focusable = false });
            escape = esc;
            Get<Grid>("Over").Visibility = Visibility.Visible;
            Get<DockPanel>("Main").IsEnabled = false;   // the keyboard can't reach what is behind
            if (buttons.Length > 0) { var f = buttons[buttons.Length - 1]; Win.Dispatcher.BeginInvoke(new Action(() => f.Focus()), DispatcherPriority.Input); }
        }

        public void CloseDialog() { escape = null; Get<Grid>("Over").Visibility = Visibility.Collapsed; Get<DockPanel>("Main").IsEnabled = true; Get<DockPanel>("Dlg").Children.Clear(); }

        void Message(string title, string text) { Dialog(title, P(text, null, 0), CloseDialog, B(L.T("Close", "Закрыть"), CloseDialog, true)); }

        /// <summary>Runs work in the background behind a progress dialog. done is called on the window's thread.</summary>
        async Task Work<T>(string title, bool timed, Func<Progress, T> work, Action<T> done)
        {
            if (busy) return;
            busy = true;
            var p = new Progress();
            var bar = new Border { Background = Brush("Accent"), HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
            var line = P("", "Dim", 0); line.TextTrimming = TextTrimming.CharacterEllipsis; line.TextWrapping = TextWrapping.NoWrap;
            var left = P("", null, 8);
            Button stop = null;
            stop = B(L.T("Cancel", "Отмена"), () => { p.Cancel = true; stop.IsEnabled = false; stop.Content = L.T("Stopping…", "Остановка…"); });
            Dialog(title, Stack(left, new Border { Width = 560, Height = 12, Background = Brush("Bg"), Child = bar, Margin = new Thickness(0, 0, 0, 8), HorizontalAlignment = HorizontalAlignment.Left }, line), null, stop);
            var tick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            tick.Tick += (o, e) =>
            {
                double part = p.Total > 0 ? Math.Min(1, p.Done / (double)p.Total) : 0;
                bar.Width = 560 * part; line.Text = p.Status;
                left.Text = Math.Floor(part * 100) + "%" + (timed && part > 0.03 && p.Clock.Elapsed.TotalSeconds > 4 ? L.T(", about ", ", осталось примерно ") + Fmt.Time(TimeSpan.FromSeconds(p.Clock.Elapsed.TotalSeconds * (1 - part) / part)) + L.T(" left", "") : "");
            };
            tick.Start();
            T r = default(T); Exception err = null; bool close = false;
            CancelEventHandler hold = (o, e) => { p.Cancel = close = e.Cancel = true; stop.IsEnabled = false; stop.Content = L.T("Closing…", "Закрытие…"); };   // finish the current files first, then close
            Win.Closing += hold;
            try { r = await Task.Run(() => work(p)); } catch (Exception e) { err = e; }
            Win.Closing -= hold;
            tick.Stop(); busy = false;
            if (err != null) App.Log(title + ": " + err);
            if (close) { Win.Close(); return; }
            if (err is CancelledException) { CloseDialog(); return; }
            if (err == null) try { done(r); } catch (Exception e) { err = e; App.Log(title + ", showing the result: " + e); }
            if (err != null) Message(L.T("That did not work", "Не получилось"), err.Message);
        }

        // ---------------------------------------------------------------- start, settings, reading the mods
        public void Start()
        {
            if (S.Mo2Dir == "" || S.FirstRun) { if (S.Mo2Dir == "") S.Mo2Dir = Mo2.Detect() ?? ""; SettingsDialog(true); }
            else Scan();
        }

        UIElement Line(string label, string note, UIElement value, string tip = null)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(215) }); g.ColumnDefinitions.Add(new ColumnDefinition());
            var head = new DockPanel { LastChildFill = false }; head.Children.Add(new TextBlock { Text = label });
            if (tip != null) head.Children.Add(new Button { Style = (Style)Application.Current.Resources["Help"], ToolTip = new ToolTip { Content = new TextBlock { Text = tip } } });
            var l = Stack(head, note == null ? null : new TextBlock { Text = note, FontSize = 12.5, Foreground = Brush("Dim") });
            l.VerticalAlignment = VerticalAlignment.Center; l.Margin = new Thickness(0, 0, 12, 0);
            g.Children.Add(l); Grid.SetColumn(value, 1); g.Children.Add(value);
            return g;
        }

        public void SettingsDialog(bool first)
        {
            var test = Mo2.Open(S.Mo2Dir);
            var state = new TextBlock { Text = test.Ok ? L.T("found", "найдена") : S.Mo2Dir == "" ? L.T("Not found, please pick it", "Не найдена, выберите её") : test.Error, Foreground = Brush(test.Ok ? "Good" : "Warn"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            var pick = new Button { Content = new TextBlock { Text = S.Mo2Dir == "" ? L.T("Pick folder…", "Выбрать папку…") : S.Mo2Dir, TextWrapping = TextWrapping.Wrap, MaxWidth = 230 } };
            pick.Click += (o, e) => { string d = PickFolder(S.Mo2Dir); if (d != null) { S.Mo2Dir = d; S.Profile = ""; SettingsDialog(first); } };
            var folder = new DockPanel(); folder.Children.Add(pick); folder.Children.Add(state);
            var lang = new ComboBox { HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 120 };
            lang.Items.Add(new ComboBoxItem { Content = "English", IsSelected = !L.Ru }); lang.Items.Add(new ComboBoxItem { Content = "Русский", IsSelected = L.Ru });
            lang.SelectionChanged += (o, e) => { L.Ru = lang.SelectedIndex == 1; S.Language = L.Code; Build(); Refill(); SettingsDialog(first); };
            var body = Stack(first && S.Damaged != null ? P(L.F("Your settings file was damaged, so VRAM Saver starts with the usual settings. Your Never change list is empty now, too. The old file is kept here: {0}", "Файл настроек повреждён, поэтому VRAM Saver запускается с обычными настройками. Список «Не менять» теперь тоже пуст. Старый файл сохранён здесь: {0}", S.Damaged), "Warn") : null, first ? P(L.T("Two things to check, then you can start.", "Проверьте две вещи, и можно начинать.")) : null,
                Line(L.T("GAMMA folder", "Папка GAMMA"), L.T("The one with ModOrganizer.exe, not the Anomaly folder", "Та, где лежит ModOrganizer.exe, а не папка Anomaly"), folder),
                Line(L.T("Language", "Язык"), null, lang));
            if (!first)
            {
                var prot = Rules.Cats.Where(c => !S.Opt.Unprotected.Contains(c)).Select(Rules.CatName).ToList();
                var pp = new DockPanel(); var ch = new Button { Content = L.T("Change…", "Изменить…") }; ch.Click += (o, e) => ProtectDialog(); DockPanel.SetDock(ch, Dock.Right); pp.Children.Add(ch);
                pp.Children.Add(new TextBlock { Text = prot.Count == 0 ? L.T("Nothing", "Ничего") : string.Join(", ", prot), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0), Foreground = Brush(prot.Count == 0 ? "Warn" : "Text") });
                body.Children.Add(Line(L.T("Always protected", "Всегда защищены"), null, pp, L.T("These textures are never shrunk or compressed, because it makes text, maps and aiming marks blurry or can break them. You can change the list at your own risk.", "Эти текстуры не уменьшаются и не сжимаются: иначе текст, карты и прицельные метки станут размытыми или испортятся. Список можно изменить на свой страх и риск.")));
                var ex = new Button { Content = L.T("Save to a file…", "Сохранить в файл…") }; ex.Click += (o, e) => ExportFile();
                var im = new Button { Content = L.T("Load from a file…", "Загрузить из файла…"), Margin = new Thickness(8, 0, 0, 0) }; im.Click += (o, e) => ImportFile();
                var sh = new WrapPanel(); sh.Children.Add(ex); sh.Children.Add(im);
                body.Children.Add(Line(L.T("Share settings", "Поделиться"), null, sh, L.T("The file holds your preset, limits, options, ticks, protected types and the Never change list. It holds no folders and nothing about your PC.", "В файле: набор, ограничения, опции, галочки, защищённые типы и список «Не менять». Папок и сведений о компьютере в нём нет.")));
                body.Children.Add(Line(L.T("Version", "Версия"), null, UpdateLine()));
                var cr = Stack(new TextBlock { Text = L.T("Compression is based on ATAK by mrchocolate, used with permission. Encoder: Texconv by matyalatte and Microsoft DirectXTex.", "Сжатие основано на ATAK от mrchocolate, используется с разрешения автора. Кодировщик: Texconv от matyalatte и Microsoft DirectXTex."), Foreground = Brush("Dim") });
                foreach (var l in new[] { new[] { "github.com/noisethanks/atak", "https://github.com/noisethanks/atak" }, new[] { L.T("Licenses", "Лицензии"), null } })
                { string u = l[1]; var b = new Button { Content = l[0], Style = (Style)Application.Current.Resources["Link"], Margin = new Thickness(0, 4, 0, 0) }; b.Click += (o, e) => { if (u != null) Open(u); else Licenses(); }; cr.Children.Add(b); }
                body.Children.Add(Line(L.T("Credits", "Благодарности"), null, cr));
            }
            Action done = () => { if (!Mo2.Open(S.Mo2Dir).Ok) return; bool again = first || Moved(); S.Language = L.Code; S.FirstRun = false; S.Save(); CloseDialog(); if (again) Scan(); };
            var ok = B(first ? L.T("Start", "Начать") : L.T("Close", "Закрыть"), done, true); ok.IsEnabled = test.Ok;
            Dialog(first ? L.T("Welcome to VRAM Saver", "Добро пожаловать в VRAM Saver") : L.T("Settings", "Настройки"), body, first || !test.Ok ? (Action)null : done, ok);
        }

        /// <summary>Another folder was picked than the one the list belongs to.</summary>
        bool Moved() { return mo2 == null || !string.Equals(mo2.Dir, S.Mo2Dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }

        UIElement UpdateLine()
        {
            var w = new WrapPanel(); var note = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MaxWidth = 250 };
            var b = new Button { Content = L.T("Check for updates", "Проверить обновления"), Margin = new Thickness(10, 0, 0, 0), ToolTip = new ToolTip { Content = new TextBlock { Text = L.T("Asks github.com for the newest version. VRAM Saver goes online only when you press this.", "Запрашивает у github.com новейшую версию. VRAM Saver выходит в сеть только по этой кнопке.") } } };
            var page = new Button { Content = L.T("Open the download page", "Открыть страницу загрузки"), Style = (Style)Application.Current.Resources["Link"], Visibility = Visibility.Collapsed, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            page.Click += (o, e) => Open(Updates.Page);
            b.Click += async (o, e) =>
            {
                b.IsEnabled = false; note.Text = L.T("Checking…", "Проверка…"); page.Visibility = Visibility.Collapsed;
                try
                {
                    var v = await Task.Run(() => Updates.Newest());
                    bool newer = v != null && v > new Version(App.Version);
                    note.Text = v == null ? L.T("Nothing is published yet.", "Пока ничего не опубликовано.") : newer ? L.F("Version {0} is out.", "Вышла версия {0}.", v) : L.T("You have the newest version.", "У вас новейшая версия.");
                    if (newer) page.Visibility = Visibility.Visible;
                }
                catch (Exception x) { App.Log("update check: " + x.Message); note.Text = L.T("GitHub did not answer. Try again later.", "GitHub не ответил. Попробуйте позже."); }
                b.IsEnabled = true;
            };
            w.Children.Add(new TextBlock { Text = App.Version, VerticalAlignment = VerticalAlignment.Center }); w.Children.Add(b); w.Children.Add(note); w.Children.Add(page);
            return w;
        }

        void ExportFile()
        {
            var d = new Microsoft.Win32.SaveFileDialog { FileName = "VRAM Saver settings.json", Filter = "JSON|*.json", DefaultExt = ".json" };
            if (d.ShowDialog(Win) != true) return;
            try { S.Export(d.FileName); SettingsNote(L.T("Saved", "Сохранено"), d.FileName); } catch (Exception e) { SettingsNote(L.T("That did not work", "Не получилось"), e.Message); }
        }

        void SettingsNote(string title, string text) { Action back = () => SettingsDialog(false); Dialog(title, P(text, null, 0), back, B(L.T("Back", "Назад"), back, true)); }

        void ImportFile()
        {
            var d = new Microsoft.Win32.OpenFileDialog { Filter = "JSON|*.json" };
            if (d.ShowDialog(Win) == true) ImportDialog(d.FileName);
        }

        public void ImportDialog(string file)
        {
            Settings n;
            try { n = Settings.Import(file); } catch (Exception e) { SettingsNote(L.T("That did not work", "Не получилось"), e.Message); return; }
            Func<bool, string> yes = v => v ? L.T("on", "вкл.") : L.T("off", "выкл.");
            var s = Stack(P(L.T("This replaces your preset, limits, options, ticks and Never change list.", "Это заменит ваш набор, ограничения, опции, галочки и список «Не менять».")),
                P(L.F("Preset: {0}\nCompress uncompressed textures: {1}\nShrink textures without smaller versions: {2}\nOwn ticks: {3}\nNever change: {4}", "Набор: {0}\nСжимать несжатые текстуры: {1}\nУменьшать текстуры без уменьшенных версий: {2}\nСвоих галочек: {3}\nНе менять: {4}", Pack.PresetName(n.Opt.Preset), yes(n.Opt.Compress), yes(n.Opt.NoMips), n.Ticks.Count, n.Keep.Count), "Dim", 0));
            if (n.Opt.Unprotected.Count > 0) { var u = P(L.F("Protection is off for: {0}.", "Защита снята: {0}.", string.Join(", ", n.Opt.Unprotected.Select(Rules.CatName))), "Warn", 0); u.Margin = new Thickness(0, 10, 0, 0); s.Children.Add(u); }
            Action back = () => SettingsDialog(false);
            Dialog(L.T("Load these settings?", "Загрузить эти настройки?"), s, back, B(L.T("Cancel", "Отмена"), back), B(L.T("Load", "Загрузить"), () => { S.Take(n); S.Save(); CloseDialog(); Build(); if (Moved()) Scan(); else Refill(); }, true));
        }

        void Licenses()
        {
            Dialog(L.T("Licenses", "Лицензии"), new TextBlock { Text = Res("licenses.txt"), FontFamily = new FontFamily("Consolas"), FontSize = 12 }, () => SettingsDialog(false), B(L.T("Back", "Назад"), () => SettingsDialog(false), true));
        }

        string PickFolder(string start)
        {
            using (var d = new System.Windows.Forms.FolderBrowserDialog { Description = L.T("Pick the GAMMA folder: the one with ModOrganizer.exe", "Выберите папку GAMMA: ту, где лежит ModOrganizer.exe"), SelectedPath = start, ShowNewFolderButton = false })
                return d.ShowDialog(new Owner(Win)) == System.Windows.Forms.DialogResult.OK ? d.SelectedPath.TrimEnd('\\') : null;
        }
        class Owner : System.Windows.Forms.IWin32Window { readonly IntPtr h; public Owner(Window w) { h = new WindowInteropHelper(w).Handle; } public IntPtr Handle { get { return h; } } }

        public void ProtectDialog()
        {
            var s = Stack(P(L.T("Ticked types are never changed. Untick one only if you accept the risk.", "Отмеченные типы никогда не меняются. Снимайте галочку, только если готовы рискнуть."), "Dim"));
            foreach (var c in Rules.Cats)
            {
                Cat cat = c; var b = new CheckBox { Content = Rules.CatName(c), IsChecked = !S.Opt.Unprotected.Contains(c), Margin = new Thickness(0, 5, 0, 5) };
                b.Click += (o, e) =>
                {
                    if (b.IsChecked == true) { S.Opt.Unprotected.Remove(cat); Recompute(); return; }
                    Dialog(L.F("Stop protecting: {0}?", "Снять защиту: {0}?", Rules.CatName(cat)), Stack(P(Rules.CatRisk(cat)), P(L.T("Your original mods stay unchanged. If something looks wrong, protect this type again and make the packs again.", "Исходные моды не меняются. Если что-то выглядит плохо, снова включите защиту и создайте наборы заново."), null, 0)), ProtectDialog,
                        B(L.T("Stop protecting", "Снять защиту"), () => { S.Opt.Unprotected.Add(cat); Recompute(); ProtectDialog(); }), B(L.T("Keep protected", "Оставить защиту"), ProtectDialog, true));
                };
                s.Children.Add(b);
            }
            Dialog(L.T("Always protected", "Всегда защищены"), s, () => SettingsDialog(false), B(L.T("Protect all again", "Защитить всё снова"), () => { S.Opt.Unprotected.Clear(); Recompute(); ProtectDialog(); }), B(L.T("Done", "Готово"), () => SettingsDialog(false), true));
        }

        public void KeepDialog()
        {
            var s = Stack(P(L.T("These always stay exactly as they are.", "Они всегда остаются как есть."), "Dim"));
            foreach (string k in S.Keep.OrderBy(k => k))
            {
                string key = k; var d = new DockPanel { Margin = new Thickness(0, 3, 0, 3) }; var b = new Button { Content = L.T("Remove", "Убрать"), Padding = new Thickness(8, 2, 8, 2) };
                b.Click += (o, e) => { S.Keep.Remove(key); Recompute(); KeepDialog(); }; DockPanel.SetDock(b, Dock.Right); d.Children.Add(b); d.Children.Add(new TextBlock { Text = k, VerticalAlignment = VerticalAlignment.Center }); s.Children.Add(d);
            }
            if (S.Keep.Count == 0) s.Children.Add(P(L.T("The list is empty.", "Список пуст.")));
            var box = new TextBox();
            Action add = () =>
            {
                string v = Regex.Replace(box.Text.Trim().Trim('"').Replace('/', '\\').ToLowerInvariant(), @"^.*?textures\\", "").TrimStart('\\');
                if (v == "") return;
                if (!v.EndsWith(".dds") && !v.EndsWith("\\")) v += mods.Any(m => m.Tex.Any(t => t.Rel == v + ".dds")) ? ".dds" : "\\";
                S.Keep.Add(v); Recompute(); KeepDialog();
            };
            var ab = new Button { Content = L.T("Add", "Добавить"), Margin = new Thickness(8, 0, 0, 0) }; ab.Click += (o, e) => add(); DockPanel.SetDock(ab, Dock.Right);
            box.KeyDown += (o, e) => { if (e.Key == Key.Enter) { e.Handled = true; add(); } };
            var line = new DockPanel(); line.Children.Add(ab); line.Children.Add(box);
            s.Children.Add(P(L.T("Add a texture or a whole folder, for example wpn\\wpn_ak74\\", "Добавьте текстуру или целую папку, например wpn\\wpn_ak74\\"), "Dim", 4)); ((TextBlock)s.Children[s.Children.Count - 1]).Margin = new Thickness(0, 10, 0, 4); s.Children.Add(line);
            Dialog(L.T("Never change", "Не менять"), s, CloseDialog, B(L.T("Close", "Закрыть"), CloseDialog, true));
        }

        void Refill()
        {
            filling = true;
            var c = Get<ComboBox>("Profiles"); c.Items.Clear();
            if (mo2 != null && mo2.Ok) { foreach (string p in mo2.Profiles()) c.Items.Add(p); c.SelectedItem = S.Profile; }
            filling = false;
            Recompute(); ShowPacks();
        }

        public void Scan()
        {
            mo2 = Mo2.Open(S.Mo2Dir);
            if (!mo2.Ok) { SettingsDialog(false); return; }
            var pr = mo2.Profiles();
            if (!pr.Contains(S.Profile)) S.Profile = pr.Contains(mo2.ActiveProfile) ? mo2.ActiveProfile : pr[0];
            scanner = new Scanner(mo2);
            var t = Work(L.T("Reading your mods", "Чтение модов"), false, p =>
            {
                var r = scanner.Scan(S.Profile, p);
                p.Status = L.T("checking your packs", "проверка наборов");
                return Tuple.Create(r, p.Cancel ? new List<PackState>() : Check());
            }, r => { mods = r.Item1; SetPacks(r.Item2); CloseDialog(); Refill(); S.Save(); });
        }

        List<PackState> Check() { return Checker.Check(mo2, S.Profile, scanner, S.Keep, S.OffIn(S.Profile)); }

        void SetPacks(List<PackState> p)
        {
            packs = p;
            S.LeaveOff(S.Profile, p.Where(k => k.On).Select(k => k.Pack.Name), false);   // switched on again in MO2
        }

        /// <summary>Packs that are on although their mod is not ticked or has nothing to shrink any more.</summary>
        List<PackState> Unwanted() { var on = new HashSet<string>(rows.Where(r => r.On).Select(r => r.Name), StringComparer.OrdinalIgnoreCase); return packs.Where(p => p.On && p.SourceOn && p.Main && !on.Contains(p.Pack.Source)).ToList(); }

        // ---------------------------------------------------------------- the list
        void Preset(string p)
        {
            S.Opt.Preset = p;
            S.Opt.Limits = p == "Custom" ? new Dictionary<Kind, Limit>(S.Custom) : Rules.Preset(p);
            Recompute();
        }

        void Count(Mod m, Options o, out int n, out long before, out long after, out long disk)
        {
            n = 0; before = after = disk = 0;
            foreach (var t in m.Big)
            {
                var p = t.PlanFor(o, m.Kind, S.Keep);
                if (!p.Any) continue;
                long a = t.VramAfter(p);
                n++; disk += a;
                if (t.Wins) { before += t.VramNow; after += a; }
            }
        }

        public void Recompute()
        {
            var made = packs.Where(p => p.Main).GroupBy(p => p.Pack.Source, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            rows = new List<Row>();
            foreach (var m in mods)
            {
                var r = new Row { Mod = m };
                Count(m, S.Opt, out r.N, out r.Before, out r.Aft, out r.Disk);
                if (r.Before - r.Aft < MinGain) continue;
                r.Set(Ticked(m, r.Before - r.Aft)); r.ByHand = S.Ticks.ContainsKey(m.Name);
                if (made.ContainsKey(m.Name)) r.Made = L.F("Pack made: {0}", "Набор создан: {0}", Pack.PresetName(made[m.Name].Pack.Opt.Preset));
                r.Changed = x => { S.Ticks[x.Name] = x.On; Totals(); };
                rows.Add(r);
            }
            var sel = rows.FirstOrDefault(r => r.Name == selected) ?? Sorted().FirstOrDefault();
            selected = sel == null ? null : sel.Name;
            ShowRows(false);
            Side(); Totals();
        }

        void Totals()
        {
            var on = rows.Where(r => r.On).ToList();
            long all = mods.Sum(m => m.VramAll), gain = on.Sum(r => r.Before - r.Aft), disk = on.Sum(r => r.Disk);
            Txt("Total").Text = on.Count == 0 ? L.T("Nothing ticked", "Ничего не отмечено") : Percent(gain, all) + L.T(" VRAM", " видеопамяти");
            Txt("TotalNote").Text = on.Count == 0 ? L.T("Tick a mod in the list.", "Отметьте мод в списке.") + (packs.Any(p => p.On) ? L.T("\nPacks you made earlier are still on:\nremove them under My packs.", "\nСозданные раньше наборы ещё включены:\nудалить их можно в «Мои наборы».") : "") : L.N(on.Count, "pack", "packs", "набор", "набора", "наборов") + ", " + L.Textures(on.Sum(r => r.N)) + L.T(".\nEstimate for the textures of all your mods.\nNeeds ", ".\nОценка для текстур всех ваших модов.\nНужно ") + Fmt.Size(disk) + L.T(" of free disk space.", " на диске.");
            Btn("GoBtn").IsEnabled = on.Count > 0;
            // measured against all enabled mods, so ticking more or switching an option on never lowers the number
            Extra("CompressNote", all, true); Extra("NoMipsNote", all, false);
            gains.Clear();
            foreach (string p in Presets) { gains[p] = all > 0 ? Gain(With(p)) / (double)all : 0; System.Windows.Automation.AutomationProperties.SetHelpText(Get<RadioButton>("P" + p), mods.Count == 0 ? "" : Percent(gains[p], 1)); }
            Btn("TicksBtn").IsEnabled = S.Ticks.Count > 0;
            ShowSuggest();
            Btn("KeepBtn").Content = S.Keep.Count == 0 ? L.T("Nothing yet…", "Пока пусто…") : L.N(S.Keep.Count, "entry", "entries", "запись", "записи", "записей") + "…";
        }

        static readonly string[] Presets = { "Light", "Balanced", "Strong", "Custom" };
        readonly Dictionary<string, double> gains = new Dictionary<string, double>();   // preset -> part of the VRAM it saves

        bool Ticked(Mod m, long gain) { bool t; return S.Ticks.TryGetValue(m.Name, out t) ? t : Rules.WhyNot(m, gain) == null; }

        Options With(string preset)
        {
            var o = S.Opt.Clone(); o.Preset = preset;
            o.Limits = preset == "Custom" ? new Dictionary<Kind, Limit>(S.Custom) : Rules.Preset(preset);
            return o;
        }

        /// <summary>What the ticked mods would save with these options.</summary>
        long Gain(Options o)
        {
            long g = 0; int n; long b, a, d;
            foreach (var m in mods) { Count(m, o, out n, out b, out a, out d); if (b - a >= MinGain && Ticked(m, b - a)) g += b - a; }
            return g;
        }

        void Extra(string note, long all, bool compress)
        {
            Options with = S.Opt.Clone(), without = S.Opt.Clone();
            if (compress) { with.Compress = true; without.Compress = false; } else { with.NoMips = true; without.NoMips = false; }
            long g = Gain(with) - Gain(without);
            bool now = compress ? S.Opt.Compress : S.Opt.NoMips;
            double p = all > 0 ? g * 100.0 / all : 0;
            string ps = p < 1 ? L.T("under 1", "менее 1") : Math.Round(p).ToString(CultureInfo.InvariantCulture);
            Txt(note).Text = g < MinGain ? L.T("nothing to gain in the ticked mods", "в отмеченных модах ничего не даст") : now ? L.F("saves {0}% more", "экономит ещё {0}%", ps) : L.F("would save {0}% more", "сэкономит ещё {0}%", ps);
        }

        void Side()
        {
            var s = Get<StackPanel>("Side"); s.Children.Clear();
            Func<string, TextBlock> head = t => new TextBlock { Text = t, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) };
            if (S.Opt.Preset == "Custom")
            {
                s.Children.Add(head(L.T("Size limit per type", "Ограничение по типам")));
                foreach (var k in Rules.Kinds)
                {
                    Kind kind = k; var d = new DockPanel { Margin = new Thickness(0, 0, 0, 5) }; var c = new ComboBox { Width = 146 };
                    foreach (Limit l in Enum.GetValues(typeof(Limit))) c.Items.Add(new ComboBoxItem { Content = Rules.LimitName(l), Tag = l, IsSelected = S.Opt.Limits[k] == l });
                    c.SelectionChanged += (o, e) => { S.Custom[kind] = S.Opt.Limits[kind] = (Limit)((ComboBoxItem)c.SelectedItem).Tag; Recompute(); };
                    DockPanel.SetDock(c, Dock.Right); d.Children.Add(c); d.Children.Add(new TextBlock { Text = Rules.KindName(k), VerticalAlignment = VerticalAlignment.Center }); s.Children.Add(d);
                }
                s.Children.Add(new Border { Height = 10 });
            }
            var m = mods.FirstOrDefault(x => x.Name == selected);
            if (m == null) return;
            s.Children.Add(head(m.Name)); s.Children.Add(P(Rules.KindNote(m.Kind), "Dim"));
            if (m.Replaced > 0) s.Children.Add(P(L.F("{0} of its textures are replaced by other mods, so shrinking those saves nothing.", "Текстур, которые заменяют другие моды: {0}. Их уменьшение ничего не экономит.", m.Replaced), "Dim"));
            var list = m.Tex.Where(t => t.Wins).Select(t => new { T = t, P = t.PlanFor(S.Opt, m.Kind, S.Keep) }).Where(x => x.P.Any || x.P.Skip == "keep").OrderByDescending(x => x.T.VramNow).Take(25).ToList();
            if (list.Count > 0) s.Children.Add(head(L.T("Largest textures", "Самые большие текстуры")));
            foreach (var x in list)
            {
                var t = x.T; bool kept = x.P.Skip == "keep";
                var d = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
                var kb = new Button { Content = kept ? L.T("Kept", "Не меняется") : L.T("Keep", "Не менять"), Padding = new Thickness(7, 2, 7, 2), FontSize = 12, Margin = new Thickness(5, 0, 0, 0), BorderBrush = kept ? Brush("Accent") : Brush("Line") };
                kb.Click += (o, e) => { if (!S.Keep.Remove(t.Rel)) { if (kept) { KeepDialog(); return; } S.Keep.Add(t.Rel); } Recompute(); };
                var pb = new Button { Content = L.T("Preview", "Показать"), Padding = new Thickness(7, 2, 7, 2), FontSize = 12, Margin = new Thickness(5, 0, 0, 0), IsEnabled = !kept };
                pb.Click += (o, e) => PreviewDialog(m, t);
                var bs = new StackPanel { Orientation = L.Ru ? Orientation.Vertical : Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center }; bs.Children.Add(pb); bs.Children.Add(kb);
                DockPanel.SetDock(bs, Dock.Right); d.Children.Add(bs);
                d.Children.Add(Stack(new TextBlock { Text = t.Rel.Replace("\\", "\\\u200b").Replace("_", "_\u200b"), FontSize = 12.5 }, new TextBlock { Text = kept ? t.D.W + "×" + t.D.H : t.D.W + "×" + t.D.H + " → " + (t.D.W >> x.P.Drop) + "×" + (t.D.H >> x.P.Drop), FontSize = 12, Foreground = Brush("Dim") }));
                s.Children.Add(d);
            }
        }

        // ---------------------------------------------------------------- before and after
        class Shot { public BitmapSource A, B; }
        class Pre { public Dictionary<int, List<Shot>> Shots = new Dictionary<int, List<Shot>>(); public string Label; public int Shrunk; }

        public void PreviewDialog(Mod m, Tex t)
        {
            var plan = t.PlanFor(S.Opt, m.Kind, S.Keep);
            var w = Work(L.T("Preparing the preview", "Подготовка просмотра"), false, p =>
            {
                string stage = Texconv.Stage(App.DataDir);
                try
                {
                    Texconv.Copy(t.Path, Path.Combine(stage, "a.dds"));
                    var made = Maker.Make(t, plan, Path.Combine(stage, "made", "b.dds"), stage, p);
                    File.Move(Path.Combine(stage, "made", "b.dds"), Path.Combine(stage, "b.dds"));
                    string a = Texconv.Run(stage, "a.dds", "da", "R8G8B8A8_UNORM", 1, p), b = Texconv.Run(stage, "b.dds", "db", "R8G8B8A8_UNORM", 1, p);
                    return Shots(a, b, made);
                }
                finally { Texconv.Drop(stage); }
            }, r => ShowPreview(t, r, 0, 1));
        }

        /// <summary>The three most detailed places of the texture, 600x300 of its pixels each, and what is left of them from 2 and 4 times farther away.</summary>
        static Pre Shots(string a, string b, Made made)
        {
            DdsInfo ia = DdsInfo.Read(a), ib = DdsInfo.Read(b);
            int w = Math.Min(600, ia.W), h = Math.Min(300, ia.H), k = ia.W / ib.W;
            w -= w % k; h -= h % k;
            var r = new Pre { Label = Name(ib) + (made.Plan.Compress ? " BC7" : ""), Shrunk = k };
            using (var fa = File.OpenRead(a)) using (var fb = File.OpenRead(b))
            {
                var spots = new List<Tuple<double, int, int>>();
                for (int y = 0; y + h <= ia.H; y += h) for (int x = 0; x + w <= ia.W; x += w)
                    {
                        double d = 0; var row = new byte[w * 4];
                        for (int j = 0; j < h; j += Math.Max(1, h / 12)) { fa.Position = ia.Start + ((long)(y + j) * ia.W + x) * 4; fa.Read(row, 0, row.Length); for (int i = 8; i < row.Length; i += 4) d += Math.Abs(row[i + 1] - row[i - 7]); }
                        spots.Add(Tuple.Create(d, x, y));
                    }
                foreach (int z in new[] { 1, 2, 4 })
                {
                    int zw = w * z, zh = h * z, step = Math.Max(z, k);
                    if (zw > ia.W || zh > ia.H) break;
                    r.Shots[z] = new List<Shot>();
                    foreach (var s in spots.OrderByDescending(s => s.Item1).Take(3))
                    {
                        // the same centre, inside the texture
                        int x = Math.Max(0, Math.Min(ia.W - zw, s.Item2 + w / 2 - zw / 2)) / step * step, y = Math.Max(0, Math.Min(ia.H - zh, s.Item3 + h / 2 - zh / 2)) / step * step;
                        r.Shots[z].Add(new Shot { A = Crop(fa, ia, x, y, zw, zh, z), B = Crop(fb, ib, x / k, y / k, zw / k, zh / k, Math.Max(1, z / k)) });
                    }
                }
            }
            return r;
        }

        static string Name(DdsInfo d) { return d.Side >= 1024 ? Math.Round(d.Side / 1024.0, 1).ToString(CultureInfo.InvariantCulture) + "K" : d.Side + " px"; }

        /// <summary>shrink: that many pixels become one, by averaging, as the graphics card does from farther away.</summary>
        static BitmapSource Crop(FileStream f, DdsInfo d, int x, int y, int w, int h, int shrink)
        {
            var px = new byte[w * h * 4];
            for (int j = 0; j < h; j++) { f.Position = d.Start + ((long)(y + j) * d.W + x) * 4; f.Read(px, j * w * 4, w * 4); }
            for (int i = 0; i < px.Length; i += 4) { byte c = px[i]; px[i] = px[i + 2]; px[i + 2] = c; px[i + 3] = 255; }
            if (shrink > 1)
            {
                int sw = w / shrink, sh = h / shrink; var o = new byte[sw * sh * 4];
                for (int j = 0; j < sh; j++) for (int i = 0; i < sw; i++) for (int c = 0; c < 4; c++)
                        {
                            int sum = 0;
                            for (int v = 0; v < shrink; v++) for (int u = 0; u < shrink; u++) sum += px[((j * shrink + v) * w + i * shrink + u) * 4 + c];
                            o[(j * sw + i) * 4 + c] = (byte)(sum / (shrink * shrink));
                        }
                px = o; w = sw; h = sh;
            }
            var b = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgr32, null, px, w * 4); b.Freeze();
            return b;
        }

        void ShowPreview(Tex t, Pre r, int no, int zoom)
        {
            const double W = 600, H = 300;
            var shot = r.Shots[zoom][no];
            Func<BitmapSource, Image> img = b => { var i = new Image { Source = b, Width = W, Height = H, Stretch = Stretch.Fill }; RenderOptions.SetBitmapScalingMode(i, BitmapScalingMode.Linear); return i; };
            Func<string, HorizontalAlignment, Border> tag = (s, a) => new Border { Background = new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(8), HorizontalAlignment = a, VerticalAlignment = VerticalAlignment.Top, Child = new TextBlock { Text = s } };
            var left = new Grid { Width = W, Height = H }; left.Children.Add(img(shot.A)); left.Children.Add(tag(L.T("Original ", "Оригинал ") + Name(t.D), HorizontalAlignment.Left));
            var bar = new Rectangle { Width = 3, Height = H, Fill = Brush("Accent") };
            var knob = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(15), Background = Brush("Accent"), Child = new TextBlock { Text = "↔", Foreground = Brushes.Black, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            var area = new Grid { Width = W, Height = H, Cursor = Cursors.SizeWE, Background = Brushes.Black, ClipToBounds = true, HorizontalAlignment = HorizontalAlignment.Left, Focusable = true };
            var over = new Canvas(); over.Children.Add(bar); over.Children.Add(knob); Canvas.SetTop(knob, H / 2 - 15);
            area.Children.Add(img(shot.B)); area.Children.Add(tag(r.Label, HorizontalAlignment.Right)); area.Children.Add(left); area.Children.Add(over);
            double at = W / 2;
            Action<double> move = x => { at = Math.Max(0, Math.Min(W, x)); left.Clip = new RectangleGeometry(new Rect(0, 0, at, H)); Canvas.SetLeft(bar, at - 1.5); Canvas.SetLeft(knob, at - 15); };
            move(at);
            area.MouseLeftButtonDown += (o, e) => { area.CaptureMouse(); move(e.GetPosition(area).X); };
            area.MouseMove += (o, e) => { if (area.IsMouseCaptured) move(e.GetPosition(area).X); };
            area.MouseLeftButtonUp += (o, e) => area.ReleaseMouseCapture();
            area.KeyDown += (o, e) => { if (e.Key == Key.Left || e.Key == Key.Right) { move(at + (e.Key == Key.Left ? -20 : 20)); e.Handled = true; } };
            var next = B(L.T("Show another place", "Показать другое место"), () => ShowPreview(t, r, (no + 1) % r.Shots[zoom].Count, zoom)); next.IsEnabled = r.Shots[zoom].Count > 1;
            var far = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            foreach (int z in r.Shots.Keys)
            {
                int to = z; var zb = new Button { Content = z == 1 ? L.T("Right up close", "Вплотную") : L.F("{0}× farther away", "В {0} раза дальше", z), Padding = new Thickness(10, 3, 10, 3), FontSize = 13, Margin = new Thickness(0, 0, 6, 0), BorderBrush = Brush(z == zoom ? "Accent" : "Line") };
                zb.Click += (o, e) => ShowPreview(t, r, no, to); far.Children.Add(zb);
            }
            string note = zoom == 1 ? L.T("One pixel of the original is one pixel here, closer than you usually see it in the game.", "Один пиксель оригинала здесь равен одному пикселю: в игре так близко её обычно не видно.") : zoom >= r.Shrunk ? L.F("This is how it looks from {0} times farther away. The game uses a smaller version of both there, so they look the same.", "Так это выглядит с расстояния в {0} раза больше. Там игра берёт уменьшенную версию обеих, поэтому разницы нет.", zoom) : L.F("This is how it looks from {0} times farther away.", "Так это выглядит с расстояния в {0} раза больше.", zoom);
            Dialog(L.T("Before and after", "До и после"), Stack(P(t.Rel, "Dim", 8), far, area, P(L.T("Drag the line. Left of it is the original, right of it is the shrunk version. ", "Двигайте линию. Слева оригинал, справа уменьшенная версия. ") + note, "Dim", 0)), CloseDialog, next, B(L.T("Close", "Закрыть"), CloseDialog, true));
            ((TextBlock)((StackPanel)area.Parent).Children[3]).Margin = new Thickness(0, 8, 0, 0);
        }

        // ---------------------------------------------------------------- measuring
        public void ShowMeasure()
        {
            long total = Vram.Total();
            long u = S.After > 0 ? S.After : S.Before;
            string of = total > 0 ? L.T(" of ", " из ") + Fmt.Mb(total) : "";
            Get<Border>("Gauge").Visibility = u > 0 && total > 0 ? Visibility.Visible : Visibility.Collapsed;
            Get<Border>("GaugeBar").Width = total > 0 ? 130 * Math.Min(1.0, u / (double)total) : 0;
            var t = Txt("MeasureText"); t.Inlines.Clear();
            Action<string, bool, string> add = (s, bold, brush) => { var r = new System.Windows.Documents.Run(s); if (bold) r.FontWeight = FontWeights.SemiBold; if (brush != null) r.Foreground = Brush(brush); t.Inlines.Add(r); };
            var b = Btn("MeasureBtn"); b.Content = L.T("Measure", "Измерить"); b.Style = (Style)Application.Current.Resources["Primary"];
            if (S.Before <= 0) { add(L.T("See how much VRAM you save", "Узнайте, сколько видеопамяти вы сэкономите"), true, null); add(L.T(" (optional)", " (необязательно)"), false, null); Txt("MeasureHint").Text = L.T("Press while the game is running with a save loaded", "Нажмите, когда игра запущена и сохранение загружено"); ShowSuggest(); return; }
            if (S.After <= 0) { add(L.T("Before: ", "До: ") + Fmt.Mb(S.Before) + of, true, null); Txt("MeasureHint").Text = L.T("Make the packs, then load the same save", "Создайте наборы, затем загрузите то же сохранение"); b.Content = L.T("Measure again", "Измерить снова"); }
            else
            {
                add(L.T("Before ", "До ") + Fmt.Mb(S.Before) + L.T(" → now ", " → сейчас ") + Fmt.Mb(S.After) + of + ". ", false, null);
                long g = S.Before - S.After, ram = S.BeforeShared >= 0 && S.AfterShared >= 0 ? S.BeforeShared - S.AfterShared : 0;
                if (Math.Abs(ram) < 100 << 20) ram = 0;
                if (g + ram <= 50 << 20) add(L.T("No clear saving. Was it the same save?", "Заметной экономии нет. Это было то же сохранение?"), true, "Warn");
                else
                {
                    if (g > 0) add(L.F("You saved {0}.", "Сэкономлено {0}.", Fmt.Mb(g)), true, "Good");
                    if (ram > 0) add((g > 0 ? " " : "") + L.F("Another {0} no longer spill into normal RAM.", "Ещё {0} больше не попадает в обычную память.", Fmt.Mb(ram)), true, "Good");
                    if (ram < 0) add(" " + L.F("But {0} more is in normal RAM now.", "Но в обычной памяти стало больше на {0}.", Fmt.Mb(-ram)), false, "Warn");
                }
                Txt("MeasureHint").Text = ""; b.Content = L.T("Start over", "Начать заново"); b.ClearValue(FrameworkElement.StyleProperty);
            }
            t.Inlines.Add(new System.Windows.Documents.InlineUIContainer(new Button { Style = (Style)Application.Current.Resources["Help"], ToolTip = new ToolTip { Content = new TextBlock { Text = L.T("The number comes from Windows and covers the whole graphics card. Overlays such as MSI Afterburner can show about 200 MB more, most likely because they also count memory the graphics driver keeps for itself. The saving is the same.\n\nWhen the card is full, Windows moves graphics data into normal RAM, which is slower. VRAM Saver checks that too.", "Число сообщает Windows, оно относится ко всей видеокарте. Оверлеи вроде MSI Afterburner могут показывать примерно на 200 МБ больше: скорее всего, они учитывают и память, которую драйвер оставляет себе. Экономия от этого не меняется.\n\nКогда видеокарта заполнена, Windows переносит данные графики в обычную память, а она медленнее. VRAM Saver проверяет и это.") } } }) { BaselineAlignment = BaselineAlignment.Center });
            ShowSuggest();
        }

        /// <summary>After the first measurement, while no pack is on: the weakest preset that should leave a fifth of the card free.</summary>
        void ShowSuggest()
        {
            var t = Txt("Suggest"); long total = Vram.Total(); t.Visibility = Visibility.Collapsed;
            if (S.Before <= 0 || S.After > 0 || total <= 0 || gains.Count == 0 || mods.Count == 0 || packs.Any(p => p.On)) return;
            double full = S.Before / (double)total; string pc = Math.Round(full * 100).ToString(CultureInfo.InvariantCulture);
            if (full < 0.8) { t.Text = L.F("Your card still has room ({0}% used), so packs are optional.", "На видеокарте ещё есть место (занято {0}%), поэтому наборы не обязательны.", pc); t.Foreground = Brush("Good"); t.Visibility = Visibility.Visible; return; }
            // on a full card a part of the game's textures is in normal RAM and comes back as soon as there is room. About 300 MB there are normal.
            double need = S.Before + (full >= 0.9 ? Math.Max(0, S.BeforeShared - (300 << 20)) : 0);
            string best = new[] { "Light", "Balanced" }.FirstOrDefault(p => need * (1 - gains[p]) <= total * 0.8) ?? "Strong";
            if (gains[best] < 0.01) return;
            string to = (Math.Round(Math.Min(total, need * (1 - gains[best])) / 1048576 / 100) * 100).ToString("0", CultureInfo.InvariantCulture) + L.T(" MB", " МБ");
            t.Text = L.F("Your card is {0}% full. {1} should bring it to about {2}.", "Видеокарта занята на {0}%. «{1}» снизит это примерно до {2}.", pc, Pack.PresetName(best), to);
            t.Foreground = Brush("Warn"); t.Visibility = Visibility.Visible;
        }

        async void Measure()
        {
            if (S.Before > 0 && S.After > 0) { S.Before = S.After = 0; S.BeforeShared = S.AfterShared = -1; S.Save(); ShowMeasure(); return; }
            if (!Mo2.GameRunning()) { Message(L.T("The game is not running", "Игра не запущена"), L.T("Start the game, load a save and stand still for a few seconds. Then switch to this window with Alt+Tab and press Measure.\n\nVRAM Saver reads the use of the whole graphics card from Windows, so close other heavy programs, or leave the same ones open both times.", "Запустите игру, загрузите сохранение и постойте на месте несколько секунд. Затем переключитесь сюда через Alt+Tab и нажмите «Измерить».\n\nVRAM Saver узнаёт у Windows, сколько занято на всей видеокарте. Поэтому закройте другие тяжёлые программы или оба раза оставляйте открытыми одни и те же.")); return; }
            var b = Btn("MeasureBtn"); b.IsEnabled = false;
            long ram = -1, u = await Task.Run(() => Vram.Used(out ram));
            b.IsEnabled = true;
            if (u <= 0) { Message(L.T("Could not measure", "Не удалось измерить"), L.T("Windows gave no number for the graphics card. The packs work without this.", "Windows не сообщила данные видеокарты. Наборы работают и без этого.")); return; }
            if (S.Before <= 0) { S.Before = u; S.BeforeShared = ram; } else { S.After = u; S.AfterShared = ram; }
            App.Log("measured " + (u >> 20) + " MB, " + (ram >> 20) + " MB in normal RAM"); S.Save(); ShowMeasure();
        }

        public void LoadedDialog()
        {
            var w = Work(L.T("Reading the game's log", "Чтение журнала игры"), false, p => { DateTime d; var l = GameLog.Loaded(mo2.GameDir, mods, out d); return Tuple.Create(l, d); }, r =>
            {
                if (r.Item1 == null || r.Item1.Count == 0) { Message(L.T("No list found", "Список не найден"), L.T("The game writes the list when it closes normally. Play once, quit through the menu, then look here again.", "Игра записывает список при обычном выходе. Поиграйте, выйдите через меню и загляните сюда снова.")); return; }
                var s = Stack(P(L.F("From the game log of {0}. Trees, walls and other map textures are missing: the game unloads them before it writes this list.", "Из журнала игры от {0}. Деревьев, стен и других текстур карты здесь нет: игра выгружает их до записи списка.", r.Item2.ToString("yyyy-MM-dd HH:mm")), "Dim"));
                double max = r.Item1[0].Value;
                foreach (var x in r.Item1.Take(25))
                {
                    var g = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                    foreach (double cw in new[] { -1.0, 80, 150, 120 }) g.ColumnDefinitions.Add(new ColumnDefinition { Width = cw < 0 ? new GridLength(1, GridUnitType.Star) : new GridLength(cw) });
                    var cells = new UIElement[] { new TextBlock { Text = x.Key }, new TextBlock { Text = Fmt.Size(x.Value), TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 10, 0) }, new Border { Height = 11, Background = Brush("Accent"), Width = Math.Max(2, 140 * x.Value / max), HorizontalAlignment = HorizontalAlignment.Left }, new TextBlock { Text = rows.Any(q => q.Name == x.Key) ? L.T("can be shrunk", "можно уменьшить") : "", Foreground = Brush("Dim") } };
                    for (int i = 0; i < 4; i++) { Grid.SetColumn(cells[i], i); g.Children.Add(cells[i]); }
                    s.Children.Add(g);
                }
                Dialog(L.T("What the game loaded", "Что загрузила игра"), s, CloseDialog, B(L.T("Close", "Закрыть"), CloseDialog, true));
            });
        }

        // ---------------------------------------------------------------- making packs
        bool offToo = true;   // the box in this dialog, kept while MO2 has to be closed first

        public void MakeDialog(string problem)
        {
            var on = rows.Where(r => r.On).ToList(); var extra = Unwanted();
            if (on.Count == 0) return;
            if (problem == null) offToo = true;
            string ex = on[0].Name;
            var s = Stack(P(L.F("New mods are created in {0}. Your original mods are not changed.", "Новые моды будут созданы в {0}. Исходные моды не меняются.", mo2.ModsDir)), P(L.F("They will be named like the original mod plus \"{0}\".", "Они будут называться как исходный мод плюс «{0}».", App.Suffix.Trim())));
            if (S.Place)
            {
                s.Children.Add(P(L.F("MO2 profile {0}: each pack is enabled directly below its original. A backup of the mod order is saved first.", "Профиль MO2 {0}: каждый набор включается сразу под своим оригиналом. Сначала сохраняется копия порядка модов.", S.Profile)));
                var x = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 12.5 };
                x.Inlines.Add(new System.Windows.Documents.Run("  " + ex + "\n")); x.Inlines.Add(new System.Windows.Documents.Run("+ " + ex + App.Suffix) { Foreground = Brush("Good") });
                if (on.Count > 1) x.Inlines.Add(new System.Windows.Documents.Run("\n  " + L.F("…and {0} more", "…и ещё {0}", on.Count - 1)));
                s.Children.Add(new Border { Background = Brush("Bg"), Padding = new Thickness(10), Margin = new Thickness(0, 0, 0, 10), Child = x });
            }
            else s.Children.Add(P(L.T("You enable and place the packs in MO2 yourself: each one directly below its original.", "Включать и расставлять наборы в MO2 вы будете сами: каждый сразу под своим оригиналом.")));
            if (extra.Count > 0)
            {
                string names = string.Join("\n", extra.Take(5).Select(p => p.Pack.Source)) + (extra.Count > 5 ? "\n" + L.F("…and {0} more", "…и ещё {0}", extra.Count - 5) : "");
                if (S.Place)
                {
                    var box = new CheckBox { IsChecked = offToo, Margin = new Thickness(0, 0, 0, 4), Content = new TextBlock { Text = L.F("Switch off {0} from earlier: the mod is not ticked now, or these settings change nothing in it.", "Отключить прежние наборы ({0}): мод сейчас не отмечен, или эти настройки в нём ничего не меняют.", L.N(extra.Count, "pack", "packs", "набор", "набора", "наборов")), TextWrapping = TextWrapping.Wrap, MaxWidth = 600 } };
                    box.Click += (o, e) => offToo = box.IsChecked == true; s.Children.Add(box);
                }
                else s.Children.Add(P(L.T("These mods are not ticked, or these settings change nothing in them, but their packs from earlier are still on. Switch them off in MO2 if you don't want them:", "Эти моды не отмечены, или эти настройки в них ничего не меняют, но прежние наборы ещё включены. Если они не нужны, отключите их в MO2:"), "Warn", 4));
                var n = P(names, "Dim"); n.Margin = new Thickness(S.Place ? 26 : 0, 0, 0, 10); s.Children.Add(n);
            }
            int detail = GameLog.Detail(mo2.GameDir);
            if (detail > 1) s.Children.Add(P(L.T("\"Texture detail\" in the game's video options is lowered, so the game already leaves out the largest ", "В настройках видео игры снижено «Качество текстур»: игра и так не загружает ") + (detail > 3 ? L.T("two versions", "две самые большие версии") : L.T("version", "самую большую версию")) + L.T(" of each texture. Packs make them smaller still. Set it to the highest value before you use packs.", " каждой текстуры, а наборы уменьшат их ещё сильнее. Перед использованием наборов поставьте наибольшее значение."), "Warn"));
            var slow = new List<string>(); if (S.Opt.Compress) slow.Add(L.T("compression", "сжатие")); if (S.Opt.NoMips) slow.Add(L.T("textures without smaller versions", "текстуры без уменьшенных версий"));
            if (slow.Count > 0) s.Children.Add(P(L.F("Slower options are on: {0}. Tiny visual differences are possible.", "Включены более медленные опции: {0}. Возможны крошечные отличия.", string.Join(", ", slow)), "Warn"));
            if (S.Opt.Unprotected.Count > 0) s.Children.Add(P(L.F("Protection is off for: {0}.", "Защита снята: {0}.", string.Join(", ", S.Opt.Unprotected.Select(Rules.CatName))), "Warn"));
            s.Children.Add(problem != null ? P(problem, "Err", 0) : P(S.Place ? L.T("Close MO2 and the game first.", "Сначала закройте MO2 и игру.") : L.T("Close the game first.", "Сначала закройте игру."), "Dim", 0));
            Dialog(L.F("Make {0}?", "Создать {0}?", L.N(on.Count, "pack", "packs", "набор", "набора", "наборов")), s, CloseDialog, B(L.T("Cancel", "Отмена"), CloseDialog), B(problem == null ? L.T("Make packs", "Создать") : L.T("Try again", "Повторить"), () =>
            {
                string b = Builder.Blocked(S.Place);
                if (b != null) { MakeDialog(b); return; }
                Run(on.Select(r => new BuildJob { Mod = r.Mod, Opt = S.Opt }).ToList(), S.Place, S.Place && offToo ? extra.Select(k => k.With(Fix.Disable)).ToList() : new List<PackState>());
            }, true));
        }

        class Outcome { public BuildResult R; public int Off; public List<PackState> Packs; public string PlaceError, Backup; }

        /// <summary>Makes packs, then places them; orders: packs whose place or state in MO2 is put right as well.</summary>
        void Run(List<BuildJob> jobs, bool place, List<PackState> orders)
        {
            S.Save();
            string profile = S.Profile; var leaveOff = S.OffIn(profile);
            var w = Work(L.T("Making packs", "Создание наборов"), true, p =>
            {
                var o = new Outcome(); var trouble = new List<string>(); var fresh = new List<BuildJob>();
                // a mod may have been updated since the list was read
                p.Status = L.T("checking the originals", "проверка исходных модов");
                foreach (var j in jobs)
                    try
                    {
                        if (!Directory.Exists(Path.Combine(mo2.ModsDir, j.Mod.Name))) throw new DirectoryNotFoundException(L.T("the original mod is gone", "исходного мода больше нет"));
                        fresh.Add(new BuildJob { Mod = scanner.ScanMod(j.Mod.Name), Opt = j.Opt, Dir = j.Dir });
                    }
                    catch (Exception e) { App.Log(j.Mod.Name + ": " + e.Message); trouble.Add(j.Mod.Name + ": " + e.Message); }
                o.R = Builder.Run(mo2, fresh, S.Keep, S.Threads, p);
                o.R.Errors.InsertRange(0, trouble);
                if (!o.R.Cancelled && o.R.Fatal == null && (place || orders.Count > 0))
                    try
                    {
                        var off = orders.Where(x => x.Fix == Fix.Disable).ToList();
                        var on = orders.Where(x => x.Fix == Fix.Order || x.Fix == Fix.Place || x.Fix == Fix.Enable).ToList();
                        var made = place ? o.R.Done : new List<Pack>();
                        leaveOff.ExceptWith(made.Select(k => k.Name)); leaveOff.ExceptWith(on.Where(x => x.Fix == Fix.Enable).Select(x => x.Pack.Name));
                        o.Backup = Builder.Place(mo2, profile, made.Concat(on.Select(x => x.Pack)), leaveOff, off.Select(x => x.Pack), o.R.Emptied);
                        o.Off = off.Count;
                        S.LeaveOff(profile, off.Where(x => x.SourceOn && x.Main).Select(x => x.Pack.Name), true);
                    }
                    catch (Exception e) { App.Log("placing: " + e); o.PlaceError = e.Message; }
                p.Status = L.T("checking", "проверка");
                o.Packs = Check();
                return o;
            }, o => { SetPacks(o.Packs); Recompute(); ShowPacks(); S.Save(); Result(o, place, jobs.Count > 0); });
        }

        void Result(Outcome o, bool place, bool making)
        {
            var r = o.R; var s = new StackPanel();
            bool nothing = making && r.Made == 0 && r.Done.Count == 0, stopped = r.Cancelled || r.Fatal != null;
            if (stopped)
            {
                if (r.Fatal != null) s.Children.Add(P(r.Fatal, "Err"));
                if (r.GameStarted) s.Children.Add(P(L.T("The game was started. VRAM Saver stopped, because changing textures while the game runs can crash it.", "Игра была запущена. VRAM Saver остановился: изменение текстур во время игры может её обрушить."), "Warn"));
                s.Children.Add(P(L.F("Stopped after {0}. What is finished stays. Make the packs again to continue, MO2 was not changed.", "Остановлено, готово: {0}. Готовое сохранится. Чтобы продолжить, создайте наборы снова. MO2 не изменён.", L.Textures(r.Made)), "Warn"));
            }
            else
            {
                if (making)
                {
                    string t = r.Made > 0 ? L.F("{0} made and checked.", "Готово и проверено: {0}.", L.Textures(r.Made)) + (r.Unchanged > 0 ? " " + L.F("{0} were already up to date.", "Уже были готовы: {0}.", r.Unchanged) : "")
                        : r.Failed > 0 ? L.T("No texture could be made.", "Ни одну текстуру не удалось создать.")
                        : r.Errors.Count > 0 || r.Removed > 0 ? "" : L.T("All textures were already up to date.", "Все текстуры уже были готовы.");
                    if (r.Removed > 0) t += (t == "" ? "" : " ") + L.F("No longer needed and deleted from the packs: {0}.", "Больше не нужны и удалены из наборов: {0}.", L.Textures(r.Removed));
                    if (t != "") s.Children.Add(P(t));
                }
                if (r.Raw > 0) s.Children.Add(P(L.F("{0} got smaller but could not be compressed, so they save less. Press Try again under My packs.", "Уменьшены, но не сжаты из-за ошибки кодировщика: {0}. Экономия меньше. Нажмите «Повторить» на вкладке «Мои наборы».", L.Textures(r.Raw)), "Warn"));
                if (o.PlaceError != null) s.Children.Add(P((making ? L.T("MO2 was not changed: ", "MO2 не изменён: ") : "") + o.PlaceError + L.T(" You can finish this under My packs.", " Это можно сделать на вкладке «Мои наборы»."), "Err"));
                else if (o.Off > 0) s.Children.Add(P(L.F("Switched off: {0}.", "Отключено: {0}.", L.N(o.Off, "pack", "packs", "набор", "набора", "наборов"))));
                if (o.PlaceError == null && o.Backup != null) s.Children.Add(P(L.F("MO2 profile {0} was updated. Backup: {1}", "Профиль MO2 {0} обновлён. Копия: {1}", S.Profile, Path.GetFileName(o.Backup))));
                if (o.PlaceError == null && o.Backup == null && !place && r.Made > 0 && r.Done.Any(d => !packs.Any(k => k.Pack.Dir == d.Dir && k.Fix == Fix.None))) s.Children.Add(P(L.T("Now enable the packs in MO2, each directly below its original.", "Теперь включите наборы в MO2, каждый сразу под своим оригиналом.")));
                if (making && r.Done.Count > 0)
                {
                    bool set = place && o.PlaceError == null; string n = L.N(r.Done.Count, "pack", "packs", "набор", "набора", "наборов");
                    s.Children.Add(P(L.F("{0} in MO2, named like the original mod plus \"{1}\".", "В MO2: {0}. Названия как у исходных модов плюс «{1}».", n, App.Suffix.Trim()) + (set ? L.T(" Each one sits directly below its original.", " Каждый стоит сразу под своим оригиналом.") : "") + L.F(" To see them all, type {0} in the filter box under MO2's mod list.", " Чтобы увидеть все, введите {0} в поле фильтра под списком модов MO2.", App.Name)));
                }
                if (making && !nothing) s.Children.Add(P(L.T("Start the game and check how it looks.", "Запустите игру и проверьте, как всё выглядит.") + (S.Before > 0 && S.After <= 0 ? L.T(" To see what you saved, load the same save and press Measure again.", " Чтобы узнать экономию, загрузите то же сохранение и нажмите «Измерить снова».") : "")));
            }
            if (r.Errors.Count > 0)
            {
                s.Children.Add(P(L.F("Did not work: {0}", "Не удалось: {0}", r.Errors.Count), "Warn", 4));
                foreach (string e in r.Errors.Take(8)) s.Children.Add(new TextBlock { Text = e, FontSize = 12.5, Foreground = Brush("Dim"), Margin = new Thickness(0, 0, 0, 3) });
            }
            Button copy = null; copy = B(L.T("Copy report", "Скопировать отчёт"), () => { try { Clipboard.SetText(BugReport(r)); copy.Content = L.T("Copied", "Скопировано"); } catch { copy.Content = L.T("Clipboard is busy", "Буфер обмена занят"); } });
            copy.ToolTip = new ToolTip { Content = new TextBlock { Text = L.T("Only needed if something went wrong. Copies the details so you can paste them into a bug report.", "Нужно, только если что-то пошло не так. Копирует подробности, чтобы вставить их в сообщение об ошибке.") } };
            Dialog(stopped ? L.T("Stopped", "Остановлено") : nothing ? r.Emptied.Count > 0 ? L.T("Packs updated", "Наборы обновлены") : L.T("No pack was made", "Наборы не созданы") : making ? L.T("Packs are ready", "Наборы готовы") : o.PlaceError == null ? L.T("MO2 order fixed", "Порядок в MO2 исправлен") : L.T("Nothing was changed", "Ничего не изменено"), s, CloseDialog, copy, B(L.T("Done", "Готово"), CloseDialog, true));
        }

        string BugReport(BuildResult r)
        {
            // folders that contain the user's name are shortened
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var s = new StringBuilder();
            s.AppendLine(App.Name + " " + App.Version + ", " + Environment.OSVersion + ", " + Vram.CardName() + ", " + Fmt.Size(Vram.Total()));
            s.AppendLine("options: " + new System.Web.Script.Serialization.JavaScriptSerializer().Serialize(S.Opt.ToJson()) + ", threads " + S.Threads + ", place " + S.Place);
            if (r != null) s.AppendLine(string.Format("packs {0}, made {1}, failed {2}, unchanged {3}, removed {4}, cancelled {5}", r.Packs, r.Made, r.Failed, r.Unchanged, r.Removed, r.Cancelled));
            s.AppendLine("--- log").Append(App.LogTail(80));
            return home.Length > 3 ? Regex.Replace(s.ToString(), Regex.Escape(home), "%USERPROFILE%", RegexOptions.IgnoreCase) : s.ToString();
        }

        // ---------------------------------------------------------------- my packs
        public void CheckPacks()
        {
            if (mo2 == null || !mo2.Ok) return;
            var w = Work(L.T("Checking your packs", "Проверка наборов"), false, p => Check(), r => { SetPacks(r); CloseDialog(); Recompute(); ShowPacks(); });
        }

        static string FixName(Fix f)
        {
            switch (f)
            {
                case Fix.Update: return L.T("Update", "Обновить");
                case Fix.Order: return L.T("Fix order", "Исправить порядок");
                case Fix.Disable: return L.T("Disable", "Отключить");
                case Fix.Place: return L.T("Add to MO2", "Добавить в MO2");
                case Fix.Enable: return L.T("Enable", "Включить");
            }
            return "";
        }

        static bool CanRemove(PackState p) { return p.Pack.Made != ""; }   // empty: the manifest could not be read, so its files are unknown

        void ShowPacks()
        {
            picked.RemoveWhere(n => !packs.Any(p => p.Pack.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
            int bad = packs.Count(p => p.Fix != Fix.None || p.Bad);
            Get<Border>("Badge").Visibility = bad > 0 ? Visibility.Visible : Visibility.Collapsed; Txt("BadgeText").Text = bad.ToString();
            Txt("MyTitle").Text = packs.Count == 0 ? L.T("No packs yet", "Наборов пока нет") : bad == 0 ? L.F("All {0} packs are fine", "Все наборы в порядке: {0}", packs.Count) : L.F("{0} of {1} packs need attention", "Требуют внимания: {0} из {1}", bad, packs.Count);
            Txt("MyTitle").Foreground = Brush(bad > 0 ? "Warn" : "Text");
            Btn("FixAllBtn").IsEnabled = packs.Any(p => p.Fix != Fix.None); Btn("UndoBtn").IsEnabled = packs.Count > 0;
            var s = Get<StackPanel>("MyList"); s.Children.Clear();
            if (packs.Count == 0) s.Children.Add(new TextBlock { Text = L.T("Packs you make appear here. VRAM Saver then tells you when a mod update makes one outdated.", "Здесь появятся созданные наборы. VRAM Saver подскажет, когда набор устареет из-за обновления мода."), Foreground = Brush("Dim"), Margin = new Thickness(14) });
            foreach (var p in packs)
            {
                var st = p; var d = new DockPanel { Margin = new Thickness(12, 8, 12, 8) };
                var bs = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                Action<string, Fix> act = (t, f) => bs.Children.Add(B(t, () => Repair(new List<PackState> { st.With(f) }, false)));
                if (p.Fix != Fix.None) act(FixName(p.Fix), p.Fix);
                else if (p.Failed > 0) act(L.T("Try again", "Повторить"), Fix.Update);
                if (p.Fix == Fix.Enable) bs.Children.Add(B(L.T("Leave off", "Оставить так"), () => { S.LeaveOff(S.Profile, new[] { st.Pack.Name }, true); S.Save(); CheckPacks(); }));
                if (p.Fix == Fix.None && p.Left && p.SourceOn && p.Main) act(FixName(Fix.Enable), Fix.Enable);
                bs.Children.Add(B(L.T("Report", "Отчёт"), () => Open(Path.Combine(st.Pack.Dir, Pack.ReportName))));
                DockPanel.SetDock(bs, Dock.Right); d.Children.Add(bs);
                var tick = new CheckBox { IsChecked = picked.Contains(p.Pack.Name), IsEnabled = CanRemove(p), Margin = new Thickness(0, 0, 4, 0) }; System.Windows.Automation.AutomationProperties.SetName(tick, p.Pack.Name);
                tick.Click += (o, e) => { if (tick.IsChecked == true) picked.Add(st.Pack.Name); else picked.Remove(st.Pack.Name); ShowPicked(); };
                d.Children.Add(tick);
                d.Children.Add(Stack(new TextBlock { Text = p.Pack.Name }, new TextBlock { Text = !CanRemove(p) ? p.Text : p.Text + "  ·  " + Pack.PresetName(p.Pack.Opt.Preset) + (p.Pack.Files.Count > 0 ? "  ·  " + L.Textures(p.Pack.Files.Count(f => f.Value.Error == null)) : ""), FontSize = 12.5, Foreground = Brush(p.Bad ? "Err" : p.Fix != Fix.None ? "Warn" : "Good") }));
                s.Children.Add(new Border { BorderBrush = Brush("Line"), BorderThickness = new Thickness(0, 0, 0, 1), Child = d });
            }
            ShowPicked();
        }

        void ShowPicked()
        {
            var a = Get<CheckBox>("AllBox"); a.Visibility = packs.Count > 0 ? Visibility.Visible : Visibility.Collapsed; a.IsChecked = picked.Count > 0 && picked.Count == packs.Count(CanRemove);
            Btn("RemoveBtn").Content = picked.Count == 0 ? L.T("Remove…", "Удалить…") : L.F("Remove {0}…", "Удалить {0}…", picked.Count); Btn("RemoveBtn").IsEnabled = picked.Count > 0;
        }

        public void RemoveDialog(string problem)
        {
            var list = packs.Where(p => picked.Contains(p.Pack.Name)).Select(p => p.Pack).ToList();
            if (list.Count == 0) return;
            var s = Stack(P(string.Join("\n", list.Take(8).Select(p => p.Name)) + (list.Count > 8 ? "\n" + L.F("…and {0} more", "…и ещё {0}", list.Count - 8) : ""), "Dim"),
                P(L.F("Deletes the packs for good and frees {0}. Your original mods are not touched, and you can make the packs again at any time.", "Удаляет наборы навсегда и освобождает {0}. Исходные моды не затрагиваются, наборы можно в любой момент создать снова.", Fmt.Size(list.Sum(p => p.Bytes)))),
                P(L.F("Their entries are removed from the MO2 profile {0}. A backup of the mod order is saved first.", "Их записи убираются из профиля MO2 {0}. Сначала сохраняется копия порядка модов.", S.Profile)));
            var others = Remover.UsedBy(mo2, S.Profile, list);
            if (others.Count > 0) s.Children.Add(P(L.F("These profiles use them too and lose them: {0}", "Эти профили тоже их используют и потеряют их: {0}", string.Join(", ", others.Take(6)) + (others.Count > 6 ? "…" : "")), "Warn"));
            s.Children.Add(problem != null ? P(problem, "Err", 0) : P(L.T("Close MO2 and the game first.", "Сначала закройте MO2 и игру."), "Dim", 0));
            Dialog(L.F("Remove {0}?", "Удалить {0}?", L.N(list.Count, "pack", "packs", "набор", "набора", "наборов")), s, CloseDialog, B(problem == null ? L.T("Remove", "Удалить") : L.T("Try again", "Повторить"), () =>
            {
                string b = Builder.Blocked(true); if (b != null) { RemoveDialog(b); return; }
                var w = Work(L.T("Removing packs", "Удаление наборов"), false, p => { var r = Remover.Run(mo2, S.Profile, list, p); return Tuple.Create(r, Check()); }, r =>
                {
                    SetPacks(r.Item2); Recompute(); ShowPacks();
                    var x = r.Item1; var t = Stack(P(L.F("Removed: {0}.", "Удалено: {0}.", L.N(x.Gone, "pack", "packs", "набор", "набора", "наборов")) + (x.Backup != null ? " " + L.F("Backup of the mod order: {0}", "Копия порядка модов: {0}", Path.GetFileName(x.Backup)) : ""), null, 0));
                    foreach (string n in x.Left) t.Children.Add(P(L.F("{0}: files VRAM Saver did not make are still in this folder.", "{0}: в папке остались файлы, созданные не VRAM Saver.", n), "Warn", 0));
                    foreach (string n in x.Errors) t.Children.Add(P(n, "Err", 0));
                    Dialog(L.T("Packs removed", "Наборы удалены"), t, CloseDialog, B(L.T("Done", "Готово"), CloseDialog, true));
                });
            }), B(L.T("Cancel", "Отмена"), CloseDialog, true));
        }

        public void Repair(List<PackState> list, bool ask)
        {
            if (list.Count == 0) return;
            var up = list.Where(p => p.Fix == Fix.Update).ToList(); var order = list.Where(p => p.Fix == Fix.Order || p.Fix == Fix.Place).ToList(); var off = list.Where(p => p.Fix == Fix.Disable).ToList(); var enable = list.Where(p => p.Fix == Fix.Enable).ToList();
            bool list_ = order.Count + off.Count + enable.Count > 0;
            Action go = null;
            go = () =>
            {
                string b = Builder.Blocked(list_);
                if (b != null) { Dialog(L.T("Close it first", "Сначала закройте"), P(b, null, 0), CloseDialog, B(L.T("Cancel", "Отмена"), CloseDialog), B(L.T("Try again", "Повторить"), go, true)); return; }
                Run(up.Select(p => new BuildJob { Mod = p.Source, Opt = p.Pack.Opt, Dir = p.Pack.Dir }).ToList(), false, order.Concat(off).Concat(enable).ToList());
            };
            if (!ask) { go(); return; }
            var s = new StackPanel();
            if (up.Count > 0) s.Children.Add(P(L.F("Update: {0}", "Обновить: {0}", up.Count), null, 5));
            if (order.Count > 0) s.Children.Add(P(L.F("Put directly below the original in MO2: {0}", "Поставить сразу под оригиналом в MO2: {0}", order.Count), null, 5));
            if (enable.Count > 0) s.Children.Add(P(L.F("Switch on, because the original is on: {0}", "Включить, потому что оригинал включён: {0}", enable.Count), null, 5));
            if (off.Count > 0) s.Children.Add(P(L.F("Disable, because the original is off or gone, or because it is a second pack of the same mod: {0}", "Отключить, потому что оригинал отключён или удалён либо это второй набор того же мода: {0}", off.Count), null, 5));
            if (list_) s.Children.Add(P(L.F("Changes the MO2 profile {0}. A backup is saved first.", "Изменяет профиль MO2 {0}. Сначала сохраняется копия.", S.Profile), "Dim", 0));
            Dialog(L.T("Fix all?", "Исправить всё?"), s, CloseDialog, B(L.T("Cancel", "Отмена"), CloseDialog), B(L.T("Fix all", "Исправить всё"), go, true));
        }

        public void UndoDialog()
        {
            Dialog(L.T("Undo the MO2 change?", "Отменить изменения в MO2?"), P(L.F("Removes the entries of your packs from the mod order of the profile {0}. All other mods stay where they are, and a backup is saved first.\n\nThe packs themselves stay in the mods folder: MO2 will list them as disabled. To delete them, tick them here and press Remove.", "Убирает записи наборов из порядка модов профиля {0}. Остальные моды остаются на местах, сначала сохраняется копия.\n\nСами наборы остаются в папке mods: MO2 покажет их отключёнными. Чтобы удалить их, отметьте их здесь и нажмите «Удалить».", S.Profile), null, 0), CloseDialog,
                B(L.T("Cancel", "Отмена"), CloseDialog), B(L.T("Undo", "Отменить изменения"), () =>
                {
                    try
                    {
                        string b = Builder.Blocked(true); if (b != null) throw new Exception(b);
                        var l = new ModList(mo2.ListPath(S.Profile)); foreach (var p in packs) l.Remove(p.Pack.Name); l.Save();
                        CloseDialog(); CheckPacks();
                    }
                    catch (Exception e) { Message(L.T("Nothing was changed", "Ничего не изменено"), e.Message); }
                }, true));
        }

        static void Open(string what) { try { Process.Start(new ProcessStartInfo(what) { UseShellExecute = true }); } catch (Exception e) { App.Log("open " + what + ": " + e.Message); } }
    }
}
