using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace VramSaver
{
    // Every bug the reviews of 2026-12-27 found, once: Findings.exe <empty folder>. Needs no GAMMA. "1.2" = review 1, finding 2.
    static class Findings
    {
        static int bad, good, no;
        static string root, mods, list;
        static Mo2 mo2; static Scanner sc;
        static readonly HashSet<string> none = new HashSet<string>();
        static readonly Random rnd = new Random(5);

        static void Ok(bool c, string what) { if (c) good++; else { bad++; Console.WriteLine("FAIL " + what); } }

        /// <summary>A new MO2 folder with these mods enabled.</summary>
        static void Fresh(params string[] names)
        {
            root = Path.Combine(Environment.GetCommandLineArgs()[1], "t" + ++no); mods = Path.Combine(root, "mods"); list = Path.Combine(root, "profiles", "P", "modlist.txt");
            App.DataDir = Path.Combine(root, "data"); Directory.CreateDirectory(App.DataDir); Directory.CreateDirectory(Path.GetDirectoryName(list));
            foreach (string n in names) Directory.CreateDirectory(Path.Combine(mods, n));
            File.WriteAllText(list, "# x\r\n" + string.Join("", names.Select(n => "+" + n + "\r\n")));
            File.WriteAllText(Path.Combine(root, "ModOrganizer.ini"), "[General]\r\nselected_profile=@ByteArray(P)\r\n");
            mo2 = Mo2.Open(root); sc = new Scanner(mo2);
        }

        static string Tex(string mod, string rel, string fmt = "DXT5", int w = 4096, int h = 64, int mips = 5)
        {
            string f = Path.Combine(mods, mod, "gamedata", "textures", rel); Directory.CreateDirectory(Path.GetDirectoryName(f));
            File.WriteAllBytes(f, Gen.Dds(fmt, w, h, mips, rnd)); return f;
        }

        static string PackDir(string mod) { return Path.Combine(mods, mod + App.Suffix); }
        static string InPack(string mod, string rel) { return Path.Combine(PackDir(mod), "gamedata", "textures", rel); }
        static BuildResult Make(Options o, ICollection<string> keep, params string[] names) { return Builder.Run(mo2, names.Select(n => new BuildJob { Mod = sc.ScanMod(n), Opt = o ?? new Options() }).ToList(), keep ?? none, 2, new Progress()); }
        static PackState State(string pack, ICollection<string> keep = null, ICollection<string> off = null) { return Checker.Check(mo2, "P", sc, keep ?? none, off).Single(s => s.Pack.Name == pack + App.Suffix); }
        static Options Preset(string p) { return new Options { Preset = p, Limits = Rules.Preset(p) }; }
        static int Side(string preset, int w, int h, int mips = 14) { var t = new Tex { Rel = "wpn\\x.dds", D = new DdsInfo { W = w, H = h, Mips = mips, Block = 16 }, Kind = Kind.Weapons }; return w >> t.PlanFor(Preset(preset), Kind.Weapons, none).Drop; }
        static string Lines() { return File.ReadAllText(list).Replace("\r\n", "|"); }

        [STAThread]
        static int Main(string[] a)
        {
            L.Ru = false; Mo2.GameRunning = () => false; Mo2.Mo2Running = () => false; Builder.GameCheck = 50;
            foreach (var t in new Action[] { Engine1, Engine2, Engine3, Window }) try { t(); } catch (Exception e) { Ok(false, t.Method.Name + " ended with " + e); }
            Console.WriteLine("{0} ok, {1} failed", good, bad);
            Environment.Exit(bad); return bad;
        }

        static void Engine1()
        {
            Fresh("A"); string f = Tex("A", "wpn\\a.dds"); var old = sc.ScanMod("A"); Tex("A", "wpn\\a.dds", "DXT5", 8192, 64, 5);
            var r = Builder.Run(mo2, new List<BuildJob> { new BuildJob { Mod = old, Opt = new Options() } }, none, 1, new Progress());
            Ok(r.Made == 0 && r.Failed == 1 && !File.Exists(InPack("A", "wpn\\a.dds")), "1.1 changed original is refused");
            Ok(Make(null, null, "A").Made == 1 && DdsInfo.Read(InPack("A", "wpn\\a.dds")).W == 4096, "1.1 and made right afterwards");

            Fresh("A", "B"); Tex("A", "wpn\\a.dds"); Tex("B", "wpn\\b.dds"); Make(null, null, "A", "B");
            Directory.Move(PackDir("A"), PackDir("A 2")); r = Make(null, null, "A");
            Ok(r.Made == 0 && !Directory.Exists(PackDir("A")), "1.2 a renamed pack is used again");
            Builder.Place(mo2, "P", new[] { Pack.Load(PackDir("A 2")) }); Ok(Lines().Contains("+A 2 - VRAM Saver|+A|"), "1.2 placed under its own name: " + Lines());
            CopyDir(PackDir("A 2"), PackDir("A")); Builder.Place(mo2, "P", new[] { Pack.Load(PackDir("A")), Pack.Load(PackDir("A 2")) });
            var m = State("A"); var second = State("A 2"); Ok(m.Main && m.Fix == Fix.None && !second.Main && second.Fix == Fix.Disable, "1.2 second pack: " + m.Text + " / " + second.Text);

            Fresh("A"); for (int i = 0; i < 40; i++) Tex("A", "wpn\\a" + i + ".dds", "BGRA", 4096, 512, 1); int asked = 0; Mo2.GameRunning = () => ++asked > 3;
            r = Builder.Run(mo2, new List<BuildJob> { new BuildJob { Mod = sc.ScanMod("A"), Opt = new Options { NoMips = true, Compress = true } } }, none, 1, new Progress()); Mo2.GameRunning = () => false;
            Ok(r.GameStarted && r.Cancelled && r.Made < 40, "1.3 the game was started: made " + r.Made);

            Fresh("A"); Tex("A", "wpn\\a.dds"); Make(null, null, "A"); var p = Pack.Load(PackDir("A"));
            typeof(Pack).GetField("saved", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(p); Thread.Sleep(3100); string err = null;
            using (new FileStream(Path.Combine(PackDir("A"), Pack.ManifestName), FileMode.Open, FileAccess.Read, FileShare.Read)) try { p.Set("wpn\\z.dds", new Entry { Error = "x" }); } catch (Exception e) { err = e.Message; }
            Ok(err == null, "1.4 locked manifest during a run: " + err);
            var hold = new FileStream(Path.Combine(PackDir("A"), Pack.ManifestName), FileMode.Open, FileAccess.Read, FileShare.Read); new Timer(_ => hold.Dispose(), null, 700, -1);
            try { p.SaveSurely(); } catch (Exception e) { err = e.Message; } Ok(err == null && Pack.Load(PackDir("A")).Files.ContainsKey("wpn\\z.dds"), "1.4 waits for a manifest in use: " + err);
            GC.KeepAlive(hold);

            string ini = Path.Combine(root, "ModOrganizer.ini"), ru = Path.Combine(root, "Моды 1"); Directory.CreateDirectory(ru);
            File.WriteAllText(ini, "[General]\r\nselected_profile=@ByteArray(P)\r\nmod_directory=" + root.Replace('\\', '/') + "/\\x41c\\x43e\\x434\\x44b 1\r\n");
            Ok(Mo2.Open(root).Error == null && Mo2.Open(root).ModsDir == ru, "1.7 " + Mo2.Open(root).ModsDir);
            File.WriteAllText(ini, "[General]\r\nselected_profile=@ByteArray(P)\r\nmod_directory=" + ru.Replace("\\", "\\\\") + "\r\n", new System.Text.UTF8Encoding(false)); Ok(Mo2.Open(root).ModsDir == ru, "1.7 doubled backslashes");

            Fresh("A"); Tex("A", "wpn\\a.dds"); sc.ScanMod("A"); sc.SaveCache(); string cache = Path.Combine(App.DataDir, "texture-cache.txt"); string line = File.ReadAllText(cache).TrimEnd();
            foreach (string cut in new[] { line.Substring(0, line.Length - 1), line.Replace("|4096|", "|40x96|"), line.Substring(0, line.Length - 9), "\0\0\0" }) { File.WriteAllText(cache, cut); var g = new Scanner(mo2).ScanMod("A"); Ok(g.Tex.Count == 1 && g.Tex[0].D.W == 4096, "1.8 damaged cache line " + cut.Substring(cut.Length - Math.Min(20, cut.Length))); }

            File.WriteAllText(ini, ""); Directory.CreateDirectory(Path.Combine(root, "appdata")); File.WriteAllText(Path.Combine(root, "appdata", "user.ltx"), "texture_lod_x 1\r\ntexture_lod 3\r\n");
            Ok(GameLog.Detail(root) == 3 && GameLog.Detail(mods) == -1, "1.6 texture detail of the game");
            Ok(Vram.Total() > 0 && Vram.CardName() != "?", "1.12 card: " + Vram.CardName() + " " + Fmt.Size(Vram.Total()));
        }

        static void CopyDir(string a, string b) { foreach (string f in Directory.GetFiles(a, "*", SearchOption.AllDirectories)) { string t = b + f.Substring(a.Length); Directory.CreateDirectory(Path.GetDirectoryName(t)); File.Copy(f, t); } }

        static void Engine2()
        {
            Fresh("A"); Tex("A", "wpn\\a.dds"); Make(null, null, "A"); File.WriteAllText(list, "# x\r\n-A - VRAM Saver\r\n+A\r\n");
            var s = State("A"); Ok(s.Fix == Fix.Enable, "2.1 off although its original is on: " + s.Text);
            Ok(State("A", null, new HashSet<string> { "A - VRAM Saver" }).Fix == Fix.None, "2.1 left off on purpose");
            File.WriteAllText(list, "# x\r\n+A\r\n-A - VRAM Saver\r\n"); Builder.Place(mo2, "P", new[] { s.Pack }, none); Ok(Lines().Contains("+A - VRAM Saver|+A|"), "2.1 fixing the order switches on");
            Builder.Place(mo2, "P", new[] { s.Pack }, new HashSet<string> { s.Pack.Name }); Ok(Lines().Contains("-A - VRAM Saver|+A|"), "2.1 but not when left off");

            // 2.3: a broken encoder; the decoder works, because it is the same program: any file that is not one
            Fresh("A"); Tex("A", "wpn\\a.dds", "BGRA", 4096, 64, 5); var exe = typeof(Texconv).GetField("exe", BindingFlags.NonPublic | BindingFlags.Static);
            string broken = Path.Combine(root, "broken.exe"); File.Copy(Path.Combine(Environment.SystemDirectory, "where.exe"), broken); object was = exe.GetValue(null); exe.SetValue(null, broken);
            var o = new Options { Compress = true }; var r = Make(o, null, "A"); exe.SetValue(null, was);
            s = State("A"); Ok(r.Made == 1 && r.Raw == 1 && s.Failed == 1 && s.Fix != Fix.Update, "2.3 encoder failed: raw " + r.Raw + ", " + s.Text);
            r = Make(o, null, "A"); Ok(r.Made == 1 && r.Raw == 0 && DdsInfo.Read(InPack("A", "wpn\\a.dds")).Format == "BC7", "2.3 the next run tries again"); Ok(Make(o, null, "A").Made == 0, "2.3 and then it is done");

            Fresh("A"); Tex("A", "shaders\\lut_atlas.dds", "BGRA", 4096, 64, 1); Tex("A", "wpn\\lut_x.dds", "BGRA", 4096, 64, 1); Tex("A", "wpn\\a.dds", "BGRA", 4096, 64, 1);
            r = Make(new Options { NoMips = true, Compress = true, Unprotected = new HashSet<Cat>(Rules.Cats) }, null, "A"); Ok(r.Made == 1 && File.Exists(InPack("A", "wpn\\a.dds")), "2.4 only the picture: made " + r.Made);

            App.BackupDir = Path.Combine(root, "roaming"); var set = Settings.Load(); set.Keep.Add("wpn\\a.dds"); set.Mo2Dir = "C:\\x"; set.Save(); App.DataDir = Path.Combine(root, "new version"); Directory.CreateDirectory(App.DataDir);
            set = Settings.Load(); Ok(set.Keep.Contains("wpn\\a.dds") && !set.FirstRun && set.Damaged == null, "2.5 a new folder starts with the old settings");
            set.Save(); File.WriteAllBytes(Path.Combine(App.DataDir, "settings.json"), new byte[300]); File.SetLastWriteTimeUtc(Path.Combine(App.DataDir, "settings.json"), DateTime.UtcNow.AddMinutes(1));
            set = Settings.Load(); Ok(set.Keep.Count == 1 && set.Damaged == null, "2.small a damaged file: the copy is used");
            App.BackupDir = ""; set = Settings.Load(); Ok(set.Damaged != null && File.Exists(set.Damaged), "2.small both gone: it is said"); App.DataDir = Path.Combine(root, "data");

            Fresh("A"); string f = Tex("A", "wpn\\a.dds", "DXT5", 4096, 64, 1); File.SetAttributes(f, FileAttributes.ReadOnly); r = Make(new Options { NoMips = true }, null, "A"); File.SetAttributes(f, FileAttributes.Normal);
            Ok(Directory.GetDirectories(PackDir("A"), Texconv.StagePrefix + "*").Length == 0, "2.6 read-only original leaves no work files");
            Fresh("A"); Tex("A", "wpn\\a.dds"); Make(null, null, "A"); foreach (string x in Directory.GetFiles(PackDir("A"), "*", SearchOption.AllDirectories)) File.SetAttributes(x, FileAttributes.ReadOnly);
            Ok(Pack.Load(PackDir("A")).Remove() && !Directory.Exists(PackDir("A")), "2.6 a read-only pack can be removed");

            Fresh("A"); Tex("A", "wpn\\a.dds"); Make(null, null, "A"); Builder.Place(mo2, "P", new[] { Pack.Load(PackDir("A")) }); File.WriteAllBytes(Path.Combine(PackDir("A"), Pack.ManifestName), new byte[400]);
            s = State("A"); Ok(s.Bad && s.Text.Contains("damaged") && sc.Scan("P", new Progress()).Count == 1, "2.8 damaged manifest: " + s.Text); r = Make(null, null, "A"); Ok(r.Errors.Count == 1 && r.Errors[0].Contains("damaged"), "2.8 making it: " + r.Errors.FirstOrDefault());

            Fresh("A"); Tex("A", "wpn\\a.dds"); Make(null, null, "A"); string mf = Path.Combine(PackDir("A"), Pack.ManifestName), victim = Path.Combine(Path.GetPathRoot(root), "x.dds").Substring(2).Replace('\\', '/');
            File.WriteAllText(mf, File.ReadAllText(mf).Replace("\"unfinished\":[]", "\"unfinished\":[\"" + victim + "\",\"..\\\\x.dds\",\"\\\\x.dds\",\"c:x.dds\"]")); Ok(File.ReadAllText(mf).Contains(victim) && Pack.Load(PackDir("A")).Planned.Count == 0, "2.small names outside the pack are ignored");
            f = InPack("A", "wpn\\a.dds"); var by = File.ReadAllBytes(f); by[500] ^= 1; File.WriteAllBytes(f, by); File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(9));
            Ok(!Pack.Load(PackDir("A")).Remove() && File.ReadAllBytes(f).SequenceEqual(by), "2.small the player's file of the same size stays");

            Fresh("A"); Tex("A", "wpn\\a.dds"); Tex("A", "wpn\\b.dds"); f = Path.Combine(root, "overwrite", "gamedata", "textures", "wpn", "A.dds"); Directory.CreateDirectory(Path.GetDirectoryName(f)); File.WriteAllText(f, "x");
            Ok(sc.Scan("P", new Progress()).Single().Replaced == 1, "2.small Overwrite counts");
        }

        static void Engine3()
        {
            Fresh("A"); Tex("A", "wpn\\a.dds"); var keep = new HashSet<string> { "wpn\\a.dds" };
            Builder.Run(mo2, new List<BuildJob> { new BuildJob { Mod = sc.ScanMod("A"), Opt = new Options() } }, none, 1, new Progress { Cancel = true }); Ok(State("A", keep).Fix == Fix.Update, "3.1 set up");
            var r = Make(null, keep, "A"); Ok(!Directory.Exists(PackDir("A")) && r.Emptied.Count == 1, "3.1 an empty pack goes away");

            Fresh("A", "B"); Tex("A", "wpn\\a1.dds"); Tex("A", "wpn\\a2.dds"); Tex("B", "wpn\\b.dds"); Make(null, null, "A"); keep = new HashSet<string> { "wpn\\a1.dds" };
            using (new FileStream(InPack("A", "wpn\\a1.dds"), FileMode.Open, FileAccess.Read, FileShare.Read)) r = Make(null, keep, "A", "B");
            Ok(r.Errors.Count == 1 && r.Done.Count == 2 && Pack.Load(PackDir("B")).Files.Count == 1 && State("A", keep).Fix == Fix.Update, "3.2 a file in use spoils only itself: " + string.Join("; ", r.Errors));
            r = Make(null, keep, "A"); Ok(r.Removed == 1 && State("A", keep).Fix != Fix.Update, "3.2 deleted next time");
            Tex("A", "wpn\\a2.dds", "DXT1"); using (new FileStream(InPack("A", "wpn\\a2.dds"), FileMode.Open, FileAccess.Read, FileShare.Read)) r = Make(null, keep, "A", "B");
            Ok(r.Failed == 1 && r.Fatal == null && r.Done.Count == 2 && State("A", keep).Fix == Fix.Update, "3.2 the same for a file to replace"); Ok(Make(null, keep, "A").Made == 1, "3.2 replaced next time");

            Ok(Side("Light", 16384, 16384) == 4096 && Side("Balanced", 16384, 16384) == 4096 && Side("Balanced", 4096, 4096) == 2048 && Side("Balanced", 8192, 8192) == 4096 && Side("Light", 6144, 6144) == 3072 && Side("Balanced", 2048, 2048) == 2048, "3.3 16K");
            foreach (string n in new[] { "wd\\ui\\fonts\\noto_sans_cjk.dds", "gammamainmenulogo.dds", "wpn\\wpn_abakan_icon.dds", "ui\\x.dds", "x\\fonts\\a.dds" }) Ok(Rules.CatOf(n) == Cat.UI, "3.4 " + n);
            foreach (string n in new[] { "wpn\\wpn_silicon.dds", "act\\guild\\a.dds", "wpn\\iconic.dds" }) Ok(Rules.CatOf(n) == Cat.None, "3.4 not UI: " + n);
            Fresh("A"); Tex("A", "wpn\\narrow.dds", "DXT5", 8192, 8, 12); Make(Preset("Strong"), null, "A"); string rep = File.ReadAllText(Path.Combine(PackDir("A"), Pack.ReportName)); Ok(rep.Contains("still over the limit"), "3.5 the report says so");
        }

        // ---------------------------------------------------------------- the window
        static Ui ui;
        static void Pump(int ms = 30)
        {
            var end = DateTime.Now.AddMilliseconds(ms); int max = 0;
            do { SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext()); Application.Current.Dispatcher.Invoke(DispatcherPriority.Background, new Action(() => { })); Thread.Sleep(3); if (ui != null && ui.busy && max++ < 5000) end = DateTime.Now.AddMilliseconds(ms); } while (DateTime.Now < end);
        }
        static IEnumerable<T> All<T>(DependencyObject d) where T : class { foreach (var c in LogicalTreeHelper.GetChildren(d).OfType<DependencyObject>()) { var t = c as T; if (t != null) yield return t; foreach (var x in All<T>(c)) yield return x; } }
        static DockPanel Dlg { get { return ui.Get<DockPanel>("Dlg"); } }
        static string Said { get { return string.Join(" / ", All<TextBlock>(Dlg).Select(t => t.Text)); } }
        static string Shown { get { return string.Join(" / ", All<TextBlock>(ui.Get<StackPanel>("MyList")).Select(t => t.Text)); } }
        static void Press(DependencyObject where, string text) { var b = All<Button>(where).FirstOrDefault(x => x.Content as string == text); Ok(b != null, "button " + text + " in: " + string.Join(", ", All<Button>(where).Select(x => x.Content))); if (b != null) b.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Pump(); }
        static Settings Open(string preset = "Balanced", params string[] ticks)
        {
            var s = new Settings { Mo2Dir = root, FirstRun = false, Opt = Preset(preset) }; foreach (string t in ticks) s.Ticks[t] = true;
            ui = new Ui(s); ui.Win.WindowStartupLocation = WindowStartupLocation.Manual; ui.Win.Left = -9000; ui.Win.ShowInTaskbar = false; ui.Win.ShowActivated = false; ui.Win.Show(); ui.Start(); Pump(); return s;
        }
        static void MakePacks() { ui.MakeDialog(null); Press(Dlg, "Make packs"); }

        static void Window()
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            Fresh("Guns", "Cars"); Tex("Guns", "wpn\\a.dds", "DXT5", 4096, 2048, 5); Tex("Cars", "veh\\c.dds", "DXT5", 2048, 4096, 5);
            var s = Open("Balanced", "Guns", "Cars"); MakePacks(); Ok(Said.Contains("2 textures made"), "making: " + Said); ui.CloseDialog();
            CopyDir(PackDir("Guns"), PackDir("Guns 2")); ui.CheckPacks(); Pump(); Ok(ui.Get<ListBox>("Rows").Items.Count == 2 && Shown.Contains("second pack"), "1.2 the list survives two packs: " + Shown);
            MakePacks(); Ok(Said.Contains("already up to date"), "1.2 making with two packs: " + Said); ui.CloseDialog(); Directory.Delete(PackDir("Guns 2"), true);

            // the mod changes while the window is open
            Tex("Cars", "veh\\c.dds", "DXT5", 8192, 2048, 5); MakePacks(); Ok(DdsInfo.Read(InPack("Cars", "veh\\c.dds")).W == 4096, "1.1 updated mod is made right: " + Said); ui.CloseDialog();

            // off in MO2, although the original is on
            File.WriteAllText(list, File.ReadAllText(list).Replace("+Cars - ", "-Cars - ")); ui.CheckPacks(); Pump(); Ok(Shown.Contains("Switched off in MO2"), "2.1 " + Shown);
            Press(ui.Get<StackPanel>("MyList"), "Leave off"); Ok(Shown.Contains("Off, as you chose") && !ui.Btn("FixAllBtn").IsEnabled, "2.1 left off: " + Shown);
            Press(ui.Get<StackPanel>("MyList"), "Enable"); ui.CloseDialog(); Ok(Lines().Contains("+Cars - VRAM Saver") && s.LeftOff.Count == 0, "2.1 enabled again: " + Lines());

            // a mod that is not ticked any more
            ui.Get<ListBox>("Rows").Items.OfType<Row>().Single(r => r.Name == "Guns").On = false; ui.MakeDialog(null); Ok(Said.Contains("Switch off 1 pack"), "2.2 offered: " + Said);
            Press(Dlg, "Make packs"); ui.CloseDialog(); Ok(Lines().Contains("-Guns - VRAM Saver|+Guns") && Lines().Contains("+Cars - VRAM Saver"), "2.2 switched off: " + Lines()); Ok(Shown.Contains("Off, as you chose"), "2.2 and not reported as a problem: " + Shown);

            // everything fails
            File.SetLastWriteTimeUtc(Path.Combine(mods, "Cars", "gamedata", "textures", "veh", "c.dds"), DateTime.UtcNow); string src = Path.Combine(mods, "Cars", "gamedata", "textures", "veh", "c.dds");
            var cut = File.ReadAllBytes(src); File.WriteAllBytes(src, cut.Take(cut.Length / 2).ToArray()); MakePacks(); Ok(Said.Contains("No texture could be made") && !Said.Contains("up to date"), "1.9 " + Said); ui.CloseDialog();

            // the titles stand above the numbers
            Ok(ui.Get<Grid>("HeadRow").Margin.Right == 0, "1.small titles without a scroll bar");

            // the measured card
            if (Vram.Total() > 0) { s.Before = (long)(Vram.Total() * 0.97); s.BeforeShared = 300 << 20; File.WriteAllText(list, "# x\r\n+Guns\r\n+Cars\r\n"); ui.Scan(); Pump(); ui.ShowMeasure(); string t0 = ui.Get<TextBlock>("Suggest").Text; s.BeforeShared = 2300L << 20; ui.ShowMeasure(); Ok(t0 != "" && t0 != ui.Get<TextBlock>("Suggest").Text, "2.9 " + t0 + " / " + ui.Get<TextBlock>("Suggest").Text); s.Before = 0; }

            // another folder is picked, then a settings file is loaded
            string share = Path.Combine(root, "share.json"); s.Export(share); Fresh("Trees"); Tex("Trees", "lfo\\t.dds", "DXT5", 4096, 2048, 5); s.Mo2Dir = root; s.Profile = ""; ui.ImportDialog(share); Press(Dlg, "Load");
            Ok(ui.Get<ListBox>("Rows").Items.OfType<Row>().Any(r => r.Name == "Trees") && s.Profile == "P", "1.11 the new folder is read");

            // X while it works
            for (int i = 0; i < 30; i++) Tex("Trees", "lfo\\x" + i + ".dds", "BGRA", 4096, 512, 1); s.Opt.NoMips = s.Opt.Compress = true; ui.Scan(); Pump(); bool closed = false; ui.Win.Closed += (o, e) => closed = true;
            ui.MakeDialog(null); var go = All<Button>(Dlg).First(b => b.Content as string == "Make packs"); go.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)); Ok(ui.busy, "2.small busy"); ui.Win.Close(); Ok(!closed, "2.small waits"); Pump(100); Ok(closed, "2.small and then closes");
        }
    }
}
