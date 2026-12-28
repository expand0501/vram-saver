using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VramSaver
{
    // Drives the real window off screen and saves pictures of it: UiTest.exe <fake MO2 folder> <picture folder> [ru] [plain = without the slow options] [online = asks GitHub for updates]
    static class UiTest
    {
        static Ui ui; static string pics; static int no;
        static void Pump(int ms) { System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); var end = DateTime.Now.AddMilliseconds(ms); while (DateTime.Now < end) { ui.Win.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); System.Threading.Thread.Sleep(10); } }
        static DockPanel Dlg() { return ui.Get<DockPanel>("Dlg"); }
        static readonly Dictionary<string, string> ru = new Dictionary<string, string> { { "Make packs", "Создать" }, { "Try again", "Повторить" }, { "Fix all", "Исправить всё" }, { "Undo", "Отменить изменения" }, { "Remove", "Удалить" }, { "Load", "Загрузить" } };
        static Button Find(string t) { return Dlg().Children.OfType<StackPanel>().SelectMany(s => s.Children.OfType<Button>()).FirstOrDefault(b => (b.Content as string) == (L.Ru ? ru[t] : t)); }
        static string Names(int n) { return string.Join(" | ", ui.Get<ListBox>("Rows").Items.OfType<Row>().Take(n).Select(r => r.Name + " " + r.Kind + " " + r.Count + " " + r.Now + " " + r.After + " " + r.Less)); }
        static string Cards() { return string.Join(" ", new[] { "Light", "Balanced", "Strong", "Custom" }.Select(p => p + " " + System.Windows.Automation.AutomationProperties.GetHelpText(ui.Get<RadioButton>("P" + p)))); }
        static void Wait() { Pump(300); for (int i = 0; i < 2600 && ui.busy; i++) Pump(50); Pump(250); }
        static void Click(Button b) { if (b == null) throw new Exception("no button"); b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump(150); }
        static void Shot(string name)
        {
            Pump(150); var f = (FrameworkElement)ui.Win.Content;
            var r = new RenderTargetBitmap((int)f.ActualWidth, (int)f.ActualHeight, 96, 96, PixelFormats.Pbgra32); r.Render(f);
            var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(r)); using (var s = File.Create(Path.Combine(pics, (++no).ToString("00") + "-" + name + ".png"))) e.Save(s);
        }
        static IEnumerable<Button> Buttons(DependencyObject d) { foreach (var c in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) { var b = c as Button; if (b != null) yield return b; else foreach (var x in Buttons(c)) yield return x; } }
        static IEnumerable<Grid> Grids(DependencyObject d) { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var c = VisualTreeHelper.GetChild(d, i); var g = c as Grid; if (g != null && g.ToolTip != null) yield return g; foreach (var x in Grids(c)) yield return x; } }
        static ScrollViewer Viewer(DependencyObject d) { for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) { var c = VisualTreeHelper.GetChild(d, i); var v = c as ScrollViewer ?? Viewer(c); if (v != null) return v; } return null; }
        static string Dump() { return string.Join(" | ", Dlg().Children.OfType<TextBlock>().Select(t => t.Text)) + " :: " + string.Join(" / ", Texts(Dlg().Children.OfType<ScrollViewer>().Select(s => s.Content as DependencyObject))); }
        static IEnumerable<string> Texts(IEnumerable<DependencyObject> l) { foreach (var d in l) { if (d == null) continue; var t = d as TextBlock; if (t != null) yield return t.Text; else foreach (string s in Texts(LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>())) yield return s; } }
        static string Notes() { return ui.Get<TextBlock>("Total").Text + "; " + ui.Get<TextBlock>("CompressNote").Text + "; " + ui.Get<TextBlock>("NoMipsNote").Text + "; rows " + ui.Get<ListBox>("Rows").Items.Count; }

        [STAThread]
        static int Main(string[] a)
        {
            try
            {
                pics = a[1]; Directory.CreateDirectory(pics); App.DataDir = Path.Combine(pics, "data"); Directory.CreateDirectory(App.DataDir);
                Mo2.GameRunning = () => false; bool mo2open = true; Mo2.Mo2Running = () => mo2open;
                var s = new Settings { Mo2Dir = a[0], Language = a.Contains("ru") ? "ru" : "en" }; L.Ru = a.Contains("ru");
                Console.OutputEncoding = System.Text.Encoding.UTF8;
                System.Threading.SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ui = new Ui(s); ui.Win.WindowStartupLocation = WindowStartupLocation.Manual; ui.Win.Left = -9000; ui.Win.Top = 0; ui.Win.ShowInTaskbar = false; ui.Win.ShowActivated = false; ui.Win.Show(); ui.Start();
                Shot("welcome"); Click(Dlg().Children.OfType<StackPanel>().Last().Children.OfType<Button>().Last()); Wait(); Shot("main"); Console.WriteLine(Notes());
                ui.SettingsDialog(false); Shot("settings"); if (a.Contains("online")) { var ub = Buttons(Dlg()).First(x => (x.Content as string) == "Check for updates"); Click(ub); for (int k = 0; k < 240 && !ub.IsEnabled; k++) Pump(50); Shot("update"); Console.WriteLine("update: " + Dump()); }
                { var off = ui.Get<ListBox>("Rows").Items.OfType<Row>().First(x => !x.On); var gr = Grids(ui.Get<ListBox>("Rows")).First(g => g.DataContext == off); Console.WriteLine("tooltip on the row: " + ((TextBlock)((ToolTip)gr.ToolTip).Content).Text); } ui.ProtectDialog(); Shot("protect"); ui.CloseDialog();
                Console.WriteLine(Cards());
                foreach (string h in new[] { "Mod", "Type", "Count", "Now", "After", "Saves", "Less" }) for (int k = 0; k < 2; k++) { Click(ui.Btn("H" + h)); Console.WriteLine("sort " + ui.Btn("H" + h).Content + ": " + Names(3)); if (h == "Count" && k == 0) Shot("sorted"); }
                Click(ui.Btn("HLess")); Console.WriteLine("usual: " + Names(3));
                foreach (var q in ui.Get<ListBox>("Rows").Items.OfType<Row>().Take(3)) Console.WriteLine("row " + q.Name + ": " + q.Now + " " + q.After + " " + q.Saves + " " + q.Less);
                Func<string> wide = () => { Pump(100); return Math.Round(ui.Get<ColumnDefinition>("ListCol").ActualWidth) + "+" + Math.Round(ui.Get<ColumnDefinition>("SideCol").ActualWidth) + " of " + Math.Round(ui.Get<Grid>("Panes").ActualWidth) + ", kept " + s.SideWidth; };
                Console.WriteLine("panes: " + wide()); var sp = ui.Get<GridSplitter>("Split");
                Action<double> drag = x => { sp.RaiseEvent(new DragStartedEventArgs(0, 0)); sp.RaiseEvent(new DragDeltaEventArgs(x, 0)); sp.RaiseEvent(new DragCompletedEventArgs(x, 0, false)); };
                drag(-100); Console.WriteLine("dragged 100 left: " + wide()); Shot("side-wide"); drag(-3000); Console.WriteLine("dragged far left: " + wide()); drag(3000); Console.WriteLine("dragged far right: " + wide()); Shot("side-narrow");
                s.SideWidth = 420; ui.FitSide(); Console.WriteLine("420 asked: " + wide()); double ww = ui.Win.Width; ui.Win.Width = ui.Win.MinWidth; Console.WriteLine("smallest window: " + wide()); Shot("smallest"); ui.Win.Width = ww; Console.WriteLine("window back: " + wide()); s.SideWidth = Settings.SideUsual; ui.FitSide(); Console.WriteLine("usual: " + wide());
                var rowsBox = ui.Get<ListBox>("Rows"); var sv = Viewer(rowsBox); ui.Wheel(-120); Pump(50); double o1 = sv.VerticalOffset; ui.Wheel(-60); Pump(50); double o2 = sv.VerticalOffset; ui.Wheel(-60); Pump(50); double o3 = sv.VerticalOffset; ui.Wheel(360); Pump(50); Console.WriteLine("wheel {0} {1} {2} {3}", o1, o2, o3, sv.VerticalOffset);
                ui.Get<TextBox>("FindBox").Text = "boom"; Pump(50); Console.WriteLine("find: " + ui.Get<TextBlock>("FindNote").Text + ": " + Names(3)); Shot("find"); ui.Get<TextBox>("FindBox").Text = "zzz"; Pump(50); Console.WriteLine(ui.Get<TextBlock>("Empty").Text); ui.Get<TextBox>("FindBox").Text = "";
                foreach (var q in rowsBox.Items.OfType<Row>().Where(x => !x.On).GroupBy(x => x.Why).Select(g => g.First())) Console.WriteLine("why " + q.Name + ": " + q.Why);
                var first = rowsBox.Items.OfType<Row>().First(x => x.On); string t0 = ui.Get<TextBlock>("Total").Text; first.On = false; Pump(50); Console.WriteLine("unticked " + first.Name + ": " + first.Why + " " + ui.Get<TextBlock>("Total").Text + "; " + Cards()); Click(ui.Btn("TicksBtn")); Console.WriteLine("ticks back: " + (ui.Get<TextBlock>("Total").Text == t0) + " " + ui.Btn("TicksBtn").IsEnabled);
                string sf = Path.Combine(pics, "share.json"); s.Export(sf); ui.ImportDialog(sf); Shot("import"); Click(Find("Load")); Pump(200); Console.WriteLine("after import: " + Notes());
                foreach (long mb in new[] { 5000L, 7000, 7723, 8100 }) { s.Before = mb << 20; ui.ShowMeasure(); Console.WriteLine(mb + ": " + ui.Get<TextBlock>("Suggest").Text); } s.Before = 7723L << 20; ui.ShowMeasure(); Shot("suggest"); 
                s.After = 6207L << 20; s.BeforeShared = 900L << 20; s.AfterShared = 80L << 20; ui.ShowMeasure(); Shot("saved"); s.Before = s.After = 0; ui.ShowMeasure();
                var cw = System.Diagnostics.Stopwatch.StartNew(); for (int k = 0; k < 10; k++) ui.Recompute(); Console.WriteLine("recompute {0} ms", cw.ElapsedMilliseconds / 10);
                if (a.Contains("plain")) goto packs;
                foreach (string n in new[] { "CompressBox", "NoMipsBox" }) { var c = ui.Get<CheckBox>(n); c.IsChecked = true; c.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump(50); Console.WriteLine(n + ": " + Notes()); }
                foreach (string n in new[] { "PLight", "PStrong", "PCustom" }) { ui.Get<RadioButton>(n).IsChecked = true; Pump(100); Console.WriteLine(n + ": " + Notes()); }
                Shot("custom");
                ui.Get<RadioButton>("PBalanced").IsChecked = true; Pump(100);
                packs:
                var row = ui.Get<ListBox>("Rows").Items.OfType<Row>().First(r => r.Mod.Kind == Kind.Weapons);
                var m = row.Mod; var tex = m.Tex.Where(t => t.PlanFor(s.Opt, m.Kind, s.Keep).Drop > 0 && !t.Rel.Contains("bump")).OrderByDescending(t => t.VramNow).First();
                ui.PreviewDialog(m, tex); Wait(); Shot("preview"); foreach (int z in new[] { 1, 2 }) { var zs = Buttons(Dlg().Children.OfType<ScrollViewer>().Single().Content as DependencyObject).ToList(); if (z < zs.Count) { Click(zs[z]); Shot("preview-far" + z); } } ui.CloseDialog();
                s.Keep.Add(tex.Rel); ui.KeepDialog(); Shot("keep"); ui.CloseDialog(); s.Keep.Clear();
                ui.LoadedDialog(); Wait(); Shot("loaded"); ui.CloseDialog();
                Click(ui.Btn("MeasureBtn")); Shot("measure-no-game"); ui.CloseDialog(); Mo2.GameRunning = () => true; Click(ui.Btn("MeasureBtn")); Pump(3500); Click(ui.Btn("MeasureBtn")); Pump(3500); Shot("measured"); Mo2.GameRunning = () => false;
                ui.MakeDialog(null); Shot("make"); Click(Find("Make packs")); Shot("mo2-open"); mo2open = false;
                var w = System.Diagnostics.Stopwatch.StartNew(); Click(Find("Try again")); Pump(1500); Shot("progress"); Wait(); Shot("result"); Console.WriteLine("make: {0:0.0} s; {1}", w.Elapsed.TotalSeconds, Dump()); ui.CloseDialog();
                ui.Get<RadioButton>("TabMy").IsChecked = true; Shot("my-packs"); 
                string list = Path.Combine(a[0], "profiles", s.Profile, "modlist.txt"); var l = File.ReadAllLines(list).ToList(); Console.WriteLine(string.Join("\n", l.Where(x => x.EndsWith("VRAM Saver")).Take(4)));
                int i1 = l.FindIndex(x => x.EndsWith(App.Suffix)); l[i1 + 1] = "-" + l[i1 + 1].Substring(1); int i2 = l.FindLastIndex(x => x.EndsWith(App.Suffix)); string mv = l[i2]; l.RemoveAt(i2); l.Insert(1, mv);
                File.WriteAllLines(list, l); ui.CheckPacks(); Wait(); Shot("my-packs-problems"); Click(ui.Btn("FixAllBtn")); Shot("fix-all"); Click(Find("Fix all")); Wait(); Console.WriteLine("fix: " + Dump()); ui.CloseDialog(); Shot("my-packs-fixed");
                ui.UndoDialog(); Shot("undo"); Click(Find("Undo")); Wait(); var ab = ui.Get<CheckBox>("AllBox"); Console.WriteLine("left in list: " + File.ReadAllLines(list).Count(x => x.EndsWith("VRAM Saver")));
                ab.IsChecked = true; ab.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Shot("picked"); Click(ui.Btn("RemoveBtn")); Shot("remove"); Click(Find("Remove")); Wait(); Shot("removed"); Console.WriteLine("remove: " + Dump() + "; packs left " + Directory.GetDirectories(Path.Combine(a[0], "mods"), "*" + App.Suffix).Length); ui.CloseDialog(); Shot("empty");
                return 0;
            }
            catch (Exception e) { Console.WriteLine(e); try { Shot("error"); } catch { } return 1; }
            finally { Environment.ExitCode = 0; }
        }
    }
}
