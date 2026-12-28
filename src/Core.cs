using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace VramSaver
{
    static class App
    {
        public const string Name = "VRAM Saver", Version = "1.0.0", Suffix = " - VRAM Saver";

        /// <summary>Settings, texture cache and log: next to the exe, or %APPDATA% when that folder can't be written.</summary>
        public static string DataDir = "";
        /// <summary>Second copy of the settings, so a new version in a new folder starts with them. Empty = none (tests).</summary>
        public static string BackupDir = "";
        static readonly object gate = new object();

        public static void FindDataDir()
        {
            string local = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "VRAM Saver data");
            string roaming = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "VRAM Saver");
            BackupDir = roaming;
            foreach (string d in new[] { local, roaming })
                try { Directory.CreateDirectory(d); string t = Path.Combine(d, "write-test.tmp"); File.WriteAllText(t, ""); File.Delete(t); DataDir = d; return; } catch { }
            DataDir = Path.GetTempPath();
        }

        public static string LogPath { get { return Path.Combine(DataDir, "log.txt"); } }

        public static void Log(string s)
        {
            lock (gate)
                try
                {
                    if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1 << 20) File.Delete(LogPath);
                    File.AppendAllText(LogPath, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + s + "\r\n", Encoding.UTF8);
                }
                catch { }
        }

        public static string LogTail(int lines)
        {
            try { var l = File.ReadAllLines(LogPath); return string.Join("\r\n", l.Skip(Math.Max(0, l.Length - lines))); } catch { return ""; }
        }
    }

    static class Fmt
    {
        public static string Size(double b)
        {
            var ic = CultureInfo.InvariantCulture;
            if (b >= 1000 * 1048576.0) return (b / 1073741824).ToString("0.0", ic) + L.T(" GB", " ГБ");
            if (b >= 10 * 1048576.0) return (b / 1048576).ToString("0", ic) + L.T(" MB", " МБ");
            return (b / 1048576).ToString("0.0", ic) + L.T(" MB", " МБ");
        }

        /// <summary>Whole MB, the unit of the usual overlays.</summary>
        public static string Mb(double b) { return Math.Round(b / 1048576).ToString("0", CultureInfo.InvariantCulture) + L.T(" MB", " МБ"); }

        public static string Time(TimeSpan t)
        {
            if (t.TotalSeconds < 60) return L.F("{0} s", "{0} с", Math.Max(1, (int)Math.Ceiling(t.TotalSeconds)));
            return L.F("{0} min", "{0} мин", (int)Math.Ceiling(t.TotalMinutes));
        }
    }

    static class Json
    {
        static JavaScriptSerializer Js { get { return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }; } }

        /// <summary>Throws for anything that is not a filled JSON object, an empty file too.</summary>
        public static Dictionary<string, object> Read(string path)
        {
            var d = Js.Deserialize<Dictionary<string, object>>(File.ReadAllText(PathEx.Long(path)));
            if (d == null || d.Count == 0) throw new InvalidDataException("nothing in " + path);
            return d;
        }

        /// <summary>Written next to the target and swapped in, so a crash never leaves half a file.</summary>
        public static void Write(string path, object o)
        {
            string t = PathEx.Long(path) + ".new", p = PathEx.Long(path);
            PathEx.Put(t, new UTF8Encoding(false).GetBytes(Js.Serialize(o)));
            PathEx.Swap(t, p);
        }

        public static object Get(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v : null; }
        public static string Str(Dictionary<string, object> d, string k, string def) { return Get(d, k) as string ?? def; }
        public static bool Bool(Dictionary<string, object> d, string k, bool def) { object v = Get(d, k); return v is bool ? (bool)v : def; }
        public static long Num(Dictionary<string, object> d, string k, long def) { object v = Get(d, k); try { return v == null || v is string ? def : Convert.ToInt64(v); } catch { return def; } }
        public static Dictionary<string, object> Obj(Dictionary<string, object> d, string k) { return Get(d, k) as Dictionary<string, object> ?? new Dictionary<string, object>(); }
        public static List<string> List(Dictionary<string, object> d, string k)
        {
            var v = Get(d, k) as IEnumerable;
            return v == null || v is string ? new List<string>() : v.Cast<object>().Where(o => o != null).Select(o => o.ToString()).ToList();
        }
    }

    // ------------------------------------------------------------------ what a texture is and what happens to it
    public enum Kind { Trees, Vehicles, Weapons, Walls, Hands, Held, Ground, Other }
    public enum Limit { Full, K4, Half, K2, K1 }
    public enum Cat { None, UI, Maps, Sky, Loading, Scopes, Reticles }

    static class Rules
    {
        public static readonly Kind[] Kinds = (Kind[])Enum.GetValues(typeof(Kind));
        public static readonly Cat[] Cats = { Cat.UI, Cat.Maps, Cat.Sky, Cat.Loading, Cat.Scopes, Cat.Reticles };

        /// <summary>Close to the eyes or repeated under the feet: never touched by a preset inside a mod of another type.</summary>
        public static bool Sensitive(Kind k) { return k == Kind.Hands || k == Kind.Held || k == Kind.Ground; }
        const long TickGain = 50 << 20;
        static readonly Regex sightMod = new Regex("scope|optic|sights|reticle", RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Why a mod is not ticked by default; null = it is.</summary>
        public static string WhyNot(Mod m, long gain)
        {
            switch (m.Kind)
            {
                case Kind.Hands: return L.T("Not ticked by default: hands are close to the camera, so lost detail is easy to see.", "Не отмечен по умолчанию: руки близко к камере, потерю деталей легко заметить.");
                case Kind.Held: return L.T("Not ticked by default: held items are close to the camera, so lost detail is easy to see.", "Не отмечен по умолчанию: предметы в руках близко к камере, потерю деталей легко заметить.");
                case Kind.Ground: return L.T("Not ticked by default: the ground repeats under your feet, so blur is easy to notice.", "Не отмечен по умолчанию: земля повторяется под ногами, размытие легко заметить.");
                case Kind.Other: return L.T("Not ticked by default: the type was not recognised. Check the preview first.", "Не отмечен по умолчанию: тип не распознан. Сначала посмотрите, что изменится.");
            }
            if (sightMod.IsMatch(m.Name)) return L.T("Not ticked by default: a scope mod. Its textures fill the view when you aim.", "Не отмечен по умолчанию: это мод на прицелы. При прицеливании его текстуры занимают весь обзор.");
            if (gain < TickGain) return L.F("Not ticked by default: it saves only {0}.", "Не отмечен по умолчанию: экономит всего {0}.", Fmt.Size(gain));
            return null;
        }

        const RegexOptions O = RegexOptions.Compiled | RegexOptions.CultureInvariant;
        static readonly KeyValuePair<Cat, Regex>[] cats =
        {
            new KeyValuePair<Cat, Regex>(Cat.Maps, new Regex(@"^map\\|^ui\\.*map", O)),
            new KeyValuePair<Cat, Regex>(Cat.Reticles, new Regex(@"retic|crosshair|chevron|eotech|[\\_]eot[_.]|^(wpn|weapons?|rwap).*dot[_.\\]", O)),
            new KeyValuePair<Cat, Regex>(Cat.UI, new Regex(@"(^|\\)(ui|fonts?)\\|^catsy\\|_icons?\.|mainmenu", O)),
            new KeyValuePair<Cat, Regex>(Cat.Sky, new Regex(@"^sky\\", O)),
            new KeyValuePair<Cat, Regex>(Cat.Loading, new Regex(@"^intro\\", O)),
            new KeyValuePair<Cat, Regex>(Cat.Scopes, new Regex("scope|lens|sight|optic|^(wpn|weapons?|rwap).*glass", O)),
        };
        static readonly KeyValuePair<Kind, Regex>[] kinds =
        {
            new KeyValuePair<Kind, Regex>(Kind.Weapons, new Regex(@"^(wpn|weapons?|rwap)", O)),
            new KeyValuePair<Kind, Regex>(Kind.Vehicles, new Regex(@"^(veh|vehicles?|zonecars|cars?)\\", O)),
            new KeyValuePair<Kind, Regex>(Kind.Trees, new Regex(@"^(lfo|trees?|bush|grass|flora|foliage)\\|\\(trees?|bush|grass)", O)),
            new KeyValuePair<Kind, Regex>(Kind.Ground, new Regex(@"^(detail|grnd|ground|terrain|asfalt|dirt)[_\\]|\\(detail|grnd|ground)[_\\]", O)),
            new KeyValuePair<Kind, Regex>(Kind.Walls, new Regex(@"^(ston|stone|crete|mtl|metal|wall|walls|tile|briks|brick|bricks|sign|door|doors|roof|floor|wood|prop|props|ceil|glas|glass|window|build)\\", O)),
            new KeyValuePair<Kind, Regex>(Kind.Hands, new Regex(@"^act\\.*(arm|hand|glove|sleeve|salad)", O)),
            new KeyValuePair<Kind, Regex>(Kind.Held, new Regex(@"^(items?|usable_items|wd|gwr|farcry4)\\", O)),
        };

        // Never compressed. From ATAK's default exclusions (mrchocolate, used with permission): effects, light maps, look-up tables.
        static readonly Regex noCompress = new Regex(@"(^|\\)(fx_|lut_)[^\\]*$|_(lm|cm|nm2|hm)\.|detail_map|#small|cube#|squaredov\\", O);

        // Data for shaders, not pictures: the shader has the size written into it (Atmospherics' lut_atlas.dds).
        static readonly Regex never = new Regex(@"^shaders\\|(^|\\)lut_[^\\]*$", O);
        public static bool Never(string rel) { return never.IsMatch(rel); }

        public static Cat CatOf(string rel) { foreach (var c in cats) if (c.Value.IsMatch(rel)) return c.Key; return Cat.None; }
        /// <summary>null = the folder doesn't tell; the texture then counts as whatever its mod mostly contains.</summary>
        public static Kind? KindOf(string rel) { foreach (var k in kinds) if (k.Value.IsMatch(rel)) return k.Key; return null; }
        public static bool MayCompress(string rel) { return !noCompress.IsMatch(rel); }

        public static Dictionary<Kind, Limit> Preset(string name)
        {
            var d = Kinds.ToDictionary(k => k, k => name == "Light" ? Limit.K4 : name == "Strong" ? Limit.K2 : Limit.Half);
            if (name == "Strong") d[Kind.Trees] = d[Kind.Vehicles] = Limit.K1;
            return d;
        }

        public static string KindName(Kind k)
        {
            switch (k)
            {
                case Kind.Trees: return L.T("Trees", "Деревья");
                case Kind.Vehicles: return L.T("Vehicles", "Машины");
                case Kind.Weapons: return L.T("Weapons", "Оружие");
                case Kind.Walls: return L.T("Walls", "Стены");
                case Kind.Hands: return L.T("Hands", "Руки");
                case Kind.Held: return L.T("Held items", "Предметы в руках");
                case Kind.Ground: return L.T("Ground", "Земля");
            }
            return L.T("Other", "Прочее");
        }

        public static string KindNote(Kind k)
        {
            switch (k)
            {
                case Kind.Trees: return L.T("Safest to shrink. You rarely see them up close.", "Можно уменьшать смело: вблизи их почти не видно.");
                case Kind.Vehicles: return L.T("Safest to shrink. Mostly wrecks and parked cars.", "Можно уменьшать смело: в основном это брошенные машины.");
                case Kind.Weapons: return L.T("Fine scratches get a little softer when you aim or inspect.", "Мелкие царапины станут чуть мягче при прицеливании и осмотре.");
                case Kind.Walls: return L.T("Slightly softer with your face against them.", "Чуть мягче, если подойти вплотную.");
                case Kind.Hands: return L.T("Always on screen, and only one outfit is loaded. Little to gain.", "Всегда на экране, а загружен только один костюм. Выигрыш мал.");
                case Kind.Held: return L.T("Shown close to the camera. Not recommended.", "Видны прямо перед камерой. Не рекомендуется.");
                case Kind.Ground: return L.T("Repeats under your feet, so blur is easy to notice.", "Повторяется под ногами, поэтому размытие легко заметить.");
            }
            return L.T("Characters, effects and anything the program can't sort. Check how it looks.", "Персонажи, эффекты и всё, что программа не распознала. Проверьте, как выглядит.");
        }

        public static string LimitName(Limit l)
        {
            switch (l)
            {
                case Limit.Full: return L.T("Full size", "Полный размер");
                case Limit.K4: return L.T("4K at most", "Не больше 4K");
                case Limit.Half: return L.T("Half of 4K+", "Половина от 4K+");
                case Limit.K2: return L.T("2K at most", "Не больше 2K");
            }
            return L.T("1K at most", "Не больше 1K");
        }

        public static string CatName(Cat c)
        {
            switch (c)
            {
                case Cat.UI: return L.T("UI", "Интерфейс");
                case Cat.Maps: return L.T("Maps", "Карты");
                case Cat.Sky: return L.T("Sky", "Небо");
                case Cat.Loading: return L.T("Loading screens", "Экраны загрузки");
                case Cat.Scopes: return L.T("Scopes", "Прицелы");
            }
            return L.T("Reticles", "Прицельные метки");
        }

        public static string CatRisk(Cat c)
        {
            switch (c)
            {
                case Cat.UI: return L.T("Menus and the inventory can show the wrong pieces: the game cuts icons out of large pictures by position, and in a smaller picture the positions are wrong. Text can become unreadable.", "В меню и инвентаре могут появиться не те куски картинок: игра вырезает значки из больших картинок по координатам, а в уменьшенной картинке они неверны. Текст может стать нечитаемым.");
                case Cat.Maps: return L.T("The PDA map can become blurry, and small labels hard to read. Pictures the game cuts out by position can show the wrong pieces.", "Карта в КПК может стать размытой, а мелкие подписи трудно читаемыми. Там, где игра вырезает картинки по координатам, могут появиться не те куски.");
                case Cat.Sky: return L.T("The sky fills the whole view, so blur and visible color steps are easy to notice.", "Небо занимает весь обзор, поэтому размытие и ступени цвета легко заметить.");
                case Cat.Loading: return L.T("The pictures fill the whole screen and get blurry. They use VRAM only while loading.", "Картинки на весь экран станут размытыми. Видеопамять они занимают только во время загрузки.");
                case Cat.Scopes: return L.T("The view through a scope can become blurry.", "Вид через прицел может стать размытым.");
            }
            return L.T("Aiming marks can become blurry or too thin to see.", "Прицельные метки могут стать размытыми или слишком тонкими.");
        }
    }

    /// <summary>The choices that decide what happens to a texture. A pack remembers the ones it was made with.</summary>
    class Options
    {
        public string Preset = "Balanced";
        public Dictionary<Kind, Limit> Limits = Rules.Preset("Balanced");
        public bool Compress, NoMips;
        public HashSet<Cat> Unprotected = new HashSet<Cat>();

        public Options Clone() { return FromJson(ToJson()); }

        public Dictionary<string, object> ToJson()
        {
            return new Dictionary<string, object>
            {
                { "preset", Preset }, { "limits", Limits.ToDictionary(k => k.Key.ToString(), k => (object)k.Value.ToString()) },
                { "compress", Compress }, { "shrinkWithoutSmallerVersions", NoMips }, { "unprotected", Unprotected.Select(c => c.ToString()).OrderBy(c => c).ToArray() }
            };
        }

        public static Options FromJson(Dictionary<string, object> d)
        {
            var o = new Options { Preset = Json.Str(d, "preset", "Balanced"), Compress = Json.Bool(d, "compress", false), NoMips = Json.Bool(d, "shrinkWithoutSmallerVersions", false) };
            if (!new[] { "Light", "Balanced", "Strong", "Custom" }.Contains(o.Preset)) o.Preset = "Balanced";
            o.Limits = Rules.Preset(o.Preset);
            if (o.Preset == "Custom")
                foreach (var kv in Json.Obj(d, "limits")) { Kind k; Limit l; if (Enum.TryParse(kv.Key, out k) && Enum.TryParse(kv.Value as string, out l)) o.Limits[k] = l; }
            foreach (string s in Json.List(d, "unprotected")) { Cat c; if (Enum.TryParse(s, out c)) o.Unprotected.Add(c); }
            return o;
        }
    }

    /// <summary>What to do with one texture. Drop: how many times both sides are halved.</summary>
    struct Plan
    {
        public int Drop;
        public bool Compress;
        public string Skip;   // why a texture that is over the limit stays as it is
        public bool Over;     // gets smaller, but not as small as the limit asks
        public bool Any { get { return Drop > 0 || Compress; } }
        public string Sig { get { return "d" + Drop + (Compress ? "c" : ""); } }
    }

    class Tex
    {
        public string Rel;          // lower case, under textures\, without the long-path prefix
        public string Path;
        public long Size, Time;
        public DdsInfo D;
        public Kind? Own;
        public Kind Kind;
        public Cat Cat;
        public bool Wins;           // no other enabled mod replaces it
        public long VramNow { get { return D.Vram(0, 0); } }
        public long VramAfter(Plan p) { return D.Vram(p.Drop, OutBlock(p)); }

        /// <summary>Block size after the change, 0 = the format stays.</summary>
        public int OutBlock(Plan p)
        {
            if (p.Compress) return 16;
            return p.Drop > 0 && D.Mips < 2 && D.Block > 0 ? D.Block : 0;
        }

        static int Want(int side, Limit l)
        {
            if (l == Limit.Full) return 0;
            int max = l == Limit.K4 || l == Limit.Half ? 4096 : l == Limit.K2 ? 2048 : 1024, n = l == Limit.Half && side >= 4096 ? 1 : 0;
            while (side >> n > max) n++;
            return n;
        }

        public Plan PlanFor(Options o, Kind modKind, ICollection<string> keep)
        {
            var p = new Plan();
            if (D.Side < 256 || (D.Side <= 1024 && !(o.Compress && D.Raw8))) return p;
            var limit = o.Limits[Kind];
            bool sens = o.Preset != "Custom" && Rules.Sensitive(Kind) && Kind != modKind;
            int want = Want(D.Side, limit);
            bool comp = o.Compress && D.Raw8 && limit != Limit.Full;
            if (want == 0 && !comp) return p;
            if (D.Reason != null) p.Skip = D.Reason;
            else if (Rules.Never(Rel)) p.Skip = "shader";
            else if (Cat != Cat.None && !o.Unprotected.Contains(Cat)) p.Skip = "protected";
            else if (Kept(keep)) p.Skip = "keep";
            else if (sens) p.Skip = "close";
            if (p.Skip != null) return p;
            if (want > 0)
            {
                if (D.Mips > 1) p.Drop = Math.Min(want, D.Mips - 1);
                else if (!o.NoMips) p.Skip = "no-mips";
                else if (D.NoGpuDecode) p.Skip = "format";
                else p.Drop = want;
                // a block-compressed texture must have sides that divide by 4
                while (p.Drop > 0 && (D.W % (4 << p.Drop) != 0 || D.H % (4 << p.Drop) != 0)) { p.Drop--; if (p.Drop == 0) p.Skip = "sides"; }
            }
            if (comp && Rules.MayCompress(Rel) && (D.W >> p.Drop) % 4 == 0 && (D.H >> p.Drop) % 4 == 0) p.Compress = true;
            if (p.Any) { p.Skip = null; p.Over = p.Drop < want; }
            return p;
        }

        bool Kept(ICollection<string> keep)
        {
            if (keep == null || keep.Count == 0) return false;
            if (keep.Contains(Rel)) return true;
            foreach (string k in keep) if (k.EndsWith("\\") && Rel.StartsWith(k, StringComparison.Ordinal)) return true;
            return false;
        }

        public static string SkipText(string s)
        {
            switch (s)
            {
                case "protected": return L.T("protected type", "защищённый тип");
                case "shader": return L.T("data for shaders, not a picture", "данные для шейдеров, а не картинка");
                case "keep": return L.T("on your Never change list", "в вашем списке «Не менять»");
                case "close": return L.T("ground, hands or held item inside a mod of another type", "земля, руки или предмет в моде другого типа");
                case "no-mips": return L.T("no smaller versions inside (the option is off)", "внутри нет уменьшенных версий (опция выключена)");
                case "cube": return L.T("cube map, volume or array", "кубическая карта, объём или массив");
                case "sides": return L.T("the smaller size would not divide by 4", "уменьшенный размер не делится на 4");
                case "not-dds": return L.T("not a valid DDS file", "не файл DDS или повреждён");
                case "format": return L.T("format not supported", "формат не поддерживается");
            }
            return s;
        }
    }

    // ------------------------------------------------------------------ settings
    class Settings
    {
        public string Mo2Dir = "", Profile = "", Language = "";
        public Options Opt = new Options();
        public Dictionary<Kind, Limit> Custom = Rules.Preset("Balanced");
        public bool Place = true, FirstRun = true;
        public int Threads = 4;
        public const int SideUsual = 324;
        public int SideWidth = SideUsual;   // right pane of the window
        public HashSet<string> Keep = new HashSet<string>();
        public HashSet<string> LeftOff = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // "profile|pack": off on purpose, never replaced in place
        public string Damaged;   // where an unreadable settings file was put aside
        public Dictionary<string, bool> Ticks = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        public long Before, After, BeforeShared = -1, AfterShared = -1;   // shared: graphics data in normal RAM, -1 = not measured

        static IEnumerable<string> Places() { return new[] { App.DataDir, App.BackupDir }.Where(d => d != "").Distinct(StringComparer.OrdinalIgnoreCase).Select(d => Path.Combine(d, "settings.json")); }

        /// <summary>The newest readable copy.</summary>
        public static Settings Load()
        {
            var s = new Settings();
            Dictionary<string, object> d = null; string bad = null;
            foreach (string f in Places().Where(File.Exists).OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList())
                if (d == null) try { d = Json.Read(f); } catch (Exception e) { App.Log(f + " could not be read: " + e.Message); bad = bad ?? f; }
            if (d == null && bad != null)
                try { string aside = Path.Combine(App.DataDir, "settings-damaged.json"); File.Copy(bad, aside, true); s.Damaged = aside; } catch (Exception e) { App.Log("settings: " + e.Message); s.Damaged = bad; }
            if (d != null)
            {
                s.FirstRun = false;
                s.Mo2Dir = Json.Str(d, "mo2Dir", ""); s.Profile = Json.Str(d, "profile", ""); s.Language = Json.Str(d, "language", "");
                s.Opt = Options.FromJson(Json.Obj(d, "options"));
                foreach (var kv in Json.Obj(d, "customLimits")) { Kind k; Limit l; if (Enum.TryParse(kv.Key, out k) && Enum.TryParse(kv.Value as string, out l)) s.Custom[k] = l; }
                s.Place = Json.Bool(d, "placeInMo2", true);
                s.Threads = Math.Max(1, Math.Min(16, (int)Json.Num(d, "threads", 4)));
                s.SideWidth = (int)Math.Max(100, Math.Min(5000, Json.Num(d, "sideWidth", SideUsual)));
                s.Keep = new HashSet<string>(Json.List(d, "keep"));
                s.LeftOff = new HashSet<string>(Json.List(d, "packsLeftOff"), StringComparer.OrdinalIgnoreCase);
                foreach (var kv in Json.Obj(d, "ticks")) if (kv.Value is bool) s.Ticks[kv.Key] = (bool)kv.Value;
                s.Before = Json.Num(d, "vramBefore", 0); s.After = Json.Num(d, "vramAfter", 0);
                s.BeforeShared = Json.Num(d, "sharedBefore", -1); s.AfterShared = Json.Num(d, "sharedAfter", -1);
            }
            L.Ru = s.Language == L.RuCode || (s.Language != L.En && L.SystemPrefersRu());
            return s;
        }

        public void Save()
        {
            try
            {
                var d = new Dictionary<string, object>
                {
                    { "mo2Dir", Mo2Dir }, { "profile", Profile }, { "language", Language }, { "options", Opt.ToJson() },
                    { "customLimits", Custom.ToDictionary(k => k.Key.ToString(), k => (object)k.Value.ToString()) },
                    { "placeInMo2", Place }, { "threads", Threads }, { "sideWidth", SideWidth }, { "keep", Keep.OrderBy(k => k).ToArray() },
                    { "ticks", Ticks.ToDictionary(k => k.Key, k => (object)k.Value) }, { "vramBefore", Before }, { "vramAfter", After }, { "sharedBefore", BeforeShared }, { "sharedAfter", AfterShared }, { "packsLeftOff", LeftOff.OrderBy(k => k).ToArray() }
                };
                foreach (string f in Places()) try { Directory.CreateDirectory(Path.GetDirectoryName(f)); Json.Write(f, d); } catch (Exception e) { App.Log(f + " could not be saved: " + e.Message); }
            }
            catch (Exception e) { App.Log("settings could not be saved: " + e.Message); }
        }

        // the choices worth sharing: no folders, no profile, nothing about this PC
        const string ShareType = "VRAM Saver settings";

        public void Export(string path)
        {
            Json.Write(path, new Dictionary<string, object>
            {
                { "type", ShareType }, { "version", App.Version }, { "options", Opt.ToJson() },
                { "customLimits", Custom.ToDictionary(k => k.Key.ToString(), k => (object)k.Value.ToString()) },
                { "keep", Keep.OrderBy(k => k).ToArray() }, { "ticks", Ticks.ToDictionary(k => k.Key, k => (object)k.Value) }
            });
        }

        /// <summary>Reads a shared file; only the shared choices are filled in.</summary>
        public static Settings Import(string path)
        {
            Dictionary<string, object> d = null;
            try { if (new FileInfo(path).Length < 5 << 20) d = Json.Read(path); } catch (Exception e) { App.Log("import: " + e.Message); }
            if (d == null || Json.Str(d, "type", "") != ShareType) throw new Exception(L.T("This is not a settings file of VRAM Saver.", "Это не файл настроек VRAM Saver."));
            var s = new Settings { Opt = Options.FromJson(Json.Obj(d, "options")) };
            foreach (var kv in Json.Obj(d, "customLimits")) { Kind k; Limit l; if (Enum.TryParse(kv.Key, out k) && Enum.TryParse(kv.Value as string, out l)) s.Custom[k] = l; }
            foreach (string k in Json.List(d, "keep")) { string v = k.Trim().Replace('/', '\\').ToLowerInvariant(); if (v.Length > 1 && v.Length < 300 && (v.EndsWith(".dds") || v.EndsWith("\\"))) s.Keep.Add(v); }
            foreach (var kv in Json.Obj(d, "ticks")) if (kv.Value is bool) s.Ticks[kv.Key] = (bool)kv.Value;
            return s;
        }

        /// <summary>The packs left off on purpose in one MO2 profile.</summary>
        public HashSet<string> OffIn(string profile) { return new HashSet<string>(LeftOff.Where(k => k.StartsWith(profile + "|", StringComparison.OrdinalIgnoreCase)).Select(k => k.Substring(profile.Length + 1)), StringComparer.OrdinalIgnoreCase); }

        /// <summary>A new set each time: the old one may be read by a background thread.</summary>
        public void LeaveOff(string profile, IEnumerable<string> packs, bool off)
        {
            var n = new HashSet<string>(LeftOff, StringComparer.OrdinalIgnoreCase);
            foreach (string p in packs) if (off) n.Add(profile + "|" + p); else n.Remove(profile + "|" + p);
            LeftOff = n;
        }

        public void Take(Settings s) { Opt = s.Opt; Custom = s.Custom; Keep = s.Keep; Ticks = s.Ticks; }
    }

    class Progress
    {
        public volatile bool Cancel;
        public volatile string Status = "";
        long done, total;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public long Done { get { return Interlocked.Read(ref done); } set { Interlocked.Exchange(ref done, value); } }
        public long Total { get { return Interlocked.Read(ref total); } set { Interlocked.Exchange(ref total, value); } }
        public void Add(long n) { Interlocked.Add(ref done, n); }
    }
}
