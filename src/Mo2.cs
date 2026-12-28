using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace VramSaver
{
    class ModEntry { public string Name; public bool Enabled, Separator; }

    /// <summary>Mod Organizer 2: folders, profiles, load order. Reading only; writing is in ModList.</summary>
    class Mo2
    {
        public string Dir, ModsDir, ProfilesDir, GameDir, OverwriteDir = "", ActiveProfile, Error;
        public bool Ok { get { return Error == null; } }

        public static string Detect()
        {
            var tries = new List<string>();
            string d = AppDomain.CurrentDomain.BaseDirectory;
            for (int i = 0; i < 6 && !string.IsNullOrEmpty(d); i++) { tries.Add(d); d = Path.GetDirectoryName(d.TrimEnd('\\')); }
            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                    if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                        foreach (string sub in new[] { "GAMMA", "Games\\GAMMA", "G.A.M.M.A", "G.A.M.M.A.", "Games\\G.A.M.M.A", "Anomaly GAMMA", "STALKER GAMMA", "Games\\STALKER GAMMA", "STALKER\\GAMMA", "Games\\STALKER\\GAMMA" })
                            tries.Add(Path.Combine(drive.Name, sub));
            }
            catch { }
            try
            {
                string inst = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModOrganizer");
                if (Directory.Exists(inst)) tries.AddRange(Directory.GetDirectories(inst));
            }
            catch { }
            foreach (string t in tries) try { if (File.Exists(Path.Combine(t, "ModOrganizer.ini"))) return t.TrimEnd('\\'); } catch { }
            return null;
        }

        static string IniValue(string v, string baseDir)
        {
            v = v.Trim();
            if (v.StartsWith("@ByteArray(") && v.EndsWith(")"))
            {
                // Qt writes non-Latin names as UTF-8 bytes: \xd0\x9f...
                v = v.Substring(11, v.Length - 12);
                var bytes = new List<byte>();
                for (int i = 0; i < v.Length; i++)
                {
                    var m = v[i] == '\\' ? Regex.Match(v.Substring(i), @"^\\x([0-9a-fA-F]{1,2})") : Match.Empty;
                    if (m.Success) { bytes.Add(Convert.ToByte(m.Groups[1].Value, 16)); i += m.Length - 1; }
                    else if (v[i] == '\\' && i + 1 < v.Length) { bytes.AddRange(Encoding.UTF8.GetBytes(v[++i].ToString())); }
                    else bytes.AddRange(Encoding.UTF8.GetBytes(v[i].ToString()));
                }
                return Encoding.UTF8.GetString(bytes.ToArray());
            }
            // outside @ByteArray it writes them as characters: \x41f...
            v = Regex.Replace(v.Trim('"'), @"\\\\|\\x([0-9a-fA-F]{1,4})", x => x.Groups[1].Success ? ((char)Convert.ToInt32(x.Groups[1].Value, 16)).ToString() : "\\").Replace('/', '\\');
            return Regex.Replace(v, "%BASE_DIR%", baseDir.Replace("$", "$$"), RegexOptions.IgnoreCase);
        }

        public static Mo2 Open(string dir)
        {
            var m = new Mo2 { Dir = dir };
            try
            {
                string ini = string.IsNullOrWhiteSpace(dir) ? null : Path.Combine(dir, "ModOrganizer.ini");
                if (ini == null || !File.Exists(ini)) { m.Error = L.T("ModOrganizer.ini is not in this folder. Pick the folder with ModOrganizer.exe.", "В этой папке нет ModOrganizer.ini. Выберите папку, где лежит ModOrganizer.exe."); return m; }
                m.Dir = dir = Path.GetFullPath(dir).TrimEnd('\\');
                string b = dir, mods = null, profiles = null, over = null;
                var lines = File.ReadAllLines(ini);
                foreach (string l in lines) if (l.StartsWith("base_directory=")) b = IniValue(l.Substring(15), dir).TrimEnd('\\');
                foreach (string l in lines)
                {
                    if (l.StartsWith("selected_profile=")) m.ActiveProfile = IniValue(l.Substring(17), b);
                    else if (l.StartsWith("mod_directory=")) mods = IniValue(l.Substring(14), b);
                    else if (l.StartsWith("profiles_directory=")) profiles = IniValue(l.Substring(19), b);
                    else if (l.StartsWith("overwrite_directory=")) over = IniValue(l.Substring(20), b);
                    else if (l.StartsWith("gamePath=")) m.GameDir = IniValue(l.Substring(9), b);
                }
                m.ModsDir = string.IsNullOrEmpty(mods) ? Path.Combine(b, "mods") : mods;
                m.ProfilesDir = string.IsNullOrEmpty(profiles) ? Path.Combine(b, "profiles") : profiles;
                m.OverwriteDir = string.IsNullOrEmpty(over) ? Path.Combine(b, "overwrite") : over;
                m.ModsDir = Path.GetFullPath(m.ModsDir).TrimEnd('\\'); m.ProfilesDir = Path.GetFullPath(m.ProfilesDir);
                if (!Directory.Exists(m.ModsDir)) m.Error = L.T("The mods folder was not found: ", "Папка mods не найдена: ") + m.ModsDir;
                else if (m.Profiles().Count == 0) m.Error = L.T("No MO2 profile was found in ", "Профили MO2 не найдены в ") + m.ProfilesDir;
            }
            catch (Exception e) { m.Error = e.Message; }
            return m;
        }

        public List<string> Profiles()
        {
            try { return Directory.GetDirectories(ProfilesDir).Where(d => File.Exists(Path.Combine(d, "modlist.txt"))).Select(Path.GetFileName).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch { return new List<string>(); }
        }

        public string ListPath(string profile) { return Path.Combine(ProfilesDir, profile, "modlist.txt"); }

        static bool Running(Func<string, bool> match)
        {
            foreach (var p in Process.GetProcesses()) using (p) try { if (match(p.ProcessName)) return true; } catch { }
            return false;
        }
        public static Func<bool> GameRunning = () => Running(n => n.StartsWith("AnomalyDX", StringComparison.OrdinalIgnoreCase) || n.StartsWith("VerifiedDX", StringComparison.OrdinalIgnoreCase) || n.Equals("xrEngine", StringComparison.OrdinalIgnoreCase));
        public static Func<bool> Mo2Running = () => Running(n => n.Equals("ModOrganizer", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// One profile's modlist.txt. The first line has the HIGHEST priority, so "directly below in MO2" is the line above.
    /// Only lines of our own packs are added, moved, switched or removed; everything else stays byte for byte.
    /// </summary>
    class ModList
    {
        readonly string path;
        readonly byte[] raw;
        readonly List<string> lines;   // without the line break
        readonly string eol;
        readonly bool bom;
        static readonly UTF8Encoding Strict = new UTF8Encoding(false, true);

        public ModList(string path)
        {
            this.path = path;
            raw = File.ReadAllBytes(path);
            bom = raw.Length > 2 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF;
            string text;
            try { text = Strict.GetString(raw, bom ? 3 : 0, raw.Length - (bom ? 3 : 0)); }
            catch (Exception) { throw Odd(); }
            eol = text.Contains("\r\n") ? "\r\n" : "\n";
            lines = text.Split(new[] { eol }, StringSplitOptions.None).ToList();
            if (!Bytes().SequenceEqual(raw)) throw Odd();
            foreach (string l in lines) if (l.Length > 0 && "#+-*".IndexOf(l[0]) < 0 || l.IndexOf('\r') >= 0 || l.IndexOf('\n') >= 0) throw Odd();
            if (!Entries().Any()) throw Odd();
        }

        static Exception Odd() { return new Exception(L.T("modlist.txt does not look as expected, so nothing was written to it.", "modlist.txt выглядит не так, как ожидалось, поэтому в него ничего не записано.")); }
        byte[] Bytes() { var b = Strict.GetBytes(string.Join(eol, lines)); return bom ? new byte[] { 0xEF, 0xBB, 0xBF }.Concat(b).ToArray() : b; }

        /// <summary>Mods in file order: highest priority first.</summary>
        public IEnumerable<ModEntry> Entries()
        {
            foreach (string l in lines)
                if (l.Length > 1 && (l[0] == '+' || l[0] == '-')) yield return new ModEntry { Name = l.Substring(1), Enabled = l[0] == '+', Separator = l.EndsWith("_separator") };
        }

        int Find(string mod) { return lines.FindIndex(l => l.Length > 1 && (l[0] == '+' || l[0] == '-') && string.Equals(l.Substring(1), mod, StringComparison.OrdinalIgnoreCase)); }
        public bool Has(string mod) { return Find(mod) >= 0; }
        public bool Enabled(string mod) { int i = Find(mod); return i >= 0 && lines[i][0] == '+'; }

        /// <summary>In effect: the pack comes right after its source, or only other packs of ours sit between them.</summary>
        public bool Placed(string source, string pack)
        {
            int s = Find(source), p = Find(pack);
            return s > 0 && p >= 0 && p < s && lines.Skip(p).Take(s - p).All(l => l.EndsWith(App.Suffix, StringComparison.OrdinalIgnoreCase));
        }

        static void Own(string pack) { if (!pack.EndsWith(App.Suffix, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("not our mod: " + pack); }

        public bool Place(string source, string pack, bool enabled)
        {
            Own(pack);
            Remove(pack);
            int s = Find(source);
            if (s < 0) return false;
            lines.Insert(s, (enabled && lines[s][0] == '+' ? "+" : "-") + pack);
            return true;
        }

        public bool Remove(string pack) { Own(pack); int i = Find(pack); if (i < 0) return false; lines.RemoveAt(i); return true; }
        public void Disable(string pack) { Own(pack); int i = Find(pack); if (i >= 0) lines[i] = "-" + lines[i].Substring(1); }

        /// <summary>Backs the old file up under the name MO2 itself uses for backups (so MO2's restore button lists it), then swaps the new one in.</summary>
        public string Save()
        {
            var now = Bytes();
            if (now.SequenceEqual(raw)) return null;
            if (Mo2.Mo2Running()) throw new Exception(L.T("MO2 is open. Close it first: it would overwrite the change.", "MO2 открыт. Сначала закройте его: иначе он перезапишет изменение."));
            if (!File.ReadAllBytes(path).SequenceEqual(raw)) throw new Exception(L.T("The mod list changed in the meantime, so nothing was written. Try again.", "Список модов за это время изменился, поэтому ничего не записано. Повторите попытку."));
            var t = DateTime.Now;
            string backup;
            while (File.Exists(backup = path + t.ToString(".yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture))) t = t.AddSeconds(1);
            File.WriteAllBytes(backup, raw);
            if (!File.ReadAllBytes(backup).SequenceEqual(raw)) throw new Exception(L.T("The backup of the mod list could not be written.", "Не удалось записать резервную копию списка модов."));
            string tmp = path + ".vramsaver-new";
            PathEx.Put(tmp, now);
            PathEx.Swap(tmp, path);
            App.Log("modlist.txt changed: " + path + "; backup " + Path.GetFileName(backup));
            return backup;
        }
    }

    // ------------------------------------------------------------------ installed textures
    class Mod
    {
        public string Name;
        public Kind Kind = Kind.Other;
        public List<Tex> Tex = new List<Tex>();
        public List<Tex> Big = new List<Tex>();   // the ones a setting could change at all
        public long VramAll;       // of the textures the game would use
        public int Replaced;       // textures another mod replaces
    }

    /// <summary>Reads the DDS headers of the enabled mods. Headers are remembered by path, size and date.</summary>
    class Scanner
    {
        readonly Mo2 mo2;
        readonly ConcurrentDictionary<string, string> cache = new ConcurrentDictionary<string, string>();
        bool dirty;
        int read;   // headers that were not in the cache
        static string CachePath { get { return Path.Combine(App.DataDir, "texture-cache.txt"); } }

        public Scanner(Mo2 mo2)
        {
            this.mo2 = mo2;
            try { if (File.Exists(CachePath)) foreach (string l in File.ReadLines(CachePath)) { int i = l.IndexOf('\t'); if (i > 0) cache[l.Substring(0, i)] = l.Substring(i + 1); } }
            catch (Exception e) { App.Log("cache: " + e.Message); }
        }

        public void SaveCache()
        {
            if (!dirty) return;
            string t = CachePath + ".new";
            try { File.WriteAllLines(t, cache.Select(k => k.Key + "\t" + k.Value)); PathEx.Swap(t, CachePath); dirty = false; } catch (Exception e) { App.Log("cache: " + e.Message); }
        }

        DdsInfo Info(string path, long size, long time)
        {
            string stamp = size + "|" + time + "|", v;
            if (cache.TryGetValue(path, out v) && v.StartsWith(stamp, StringComparison.Ordinal))
            {
                // a damaged line counts as missing
                var p = v.Substring(stamp.Length).Split('|'); var n = new int[6]; bool ok = p.Length == 9 && Regex.IsMatch(p[8], "^[01][01]$");
                for (int i = 0; ok && i < 6; i++) ok = int.TryParse(p[i], out n[i]) && n[i] >= 0;
                if (ok) return new DdsInfo { W = n[0], H = n[1], Mips = n[2], Start = n[3], Block = n[4], Bits = n[5], Format = p[6], Reason = p[7] == "" ? null : p[7], Raw8 = p[8][0] == '1', NoGpuDecode = p[8][1] == '1' };
            }
            var d = DdsInfo.Read(path);
            Interlocked.Increment(ref read);
            cache[path] = stamp + string.Join("|", new object[] { d.W, d.H, d.Mips, d.Start, d.Block, d.Bits, d.Format.Replace("|", ""), d.Reason ?? "", (d.Raw8 ? "1" : "0") + (d.NoGpuDecode ? "1" : "0") });
            dirty = true;
            return d;
        }

        public Mod ScanMod(string name)
        {
            var m = new Mod { Name = name };
            string root = PathEx.Long(Path.Combine(mo2.ModsDir, name, "gamedata", "textures"));
            if (!Directory.Exists(root)) return m;
            foreach (var f in new DirectoryInfo(root).EnumerateFiles("*.dds", SearchOption.AllDirectories))
            {
                if (!f.Name.EndsWith(".dds", StringComparison.OrdinalIgnoreCase) || f.FullName.IndexOf(".mohidden", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                string full = f.FullName;
                if (!full.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("unexpected path: " + full);
                string rel = full.Substring(root.Length + 1).ToLowerInvariant();
                DdsInfo d;
                try { d = Info(full, f.Length, f.LastWriteTimeUtc.Ticks); } catch (Exception e) { App.Log("not readable: " + full + ": " + e.Message); continue; }
                m.Tex.Add(new Tex { Rel = rel, Path = full, Size = f.Length, Time = f.LastWriteTimeUtc.Ticks, D = d, Cat = Rules.CatOf(rel), Own = Rules.KindOf(rel) });
            }
            var top = m.Tex.Where(t => t.D.Side >= 1024 && t.Cat == Cat.None && t.Own != null).GroupBy(t => t.Own.Value).OrderByDescending(g => g.Sum(t => t.VramNow)).FirstOrDefault();
            m.Kind = top == null ? Kind.Other : top.Key;
            // folders with telling names decide only when they hold a fair part of the mod
            long all = m.Tex.Where(t => t.D.Side >= 1024 && t.Cat == Cat.None).Sum(t => t.VramNow);
            if (top != null && top.Sum(t => t.VramNow) * 4 < all) m.Kind = Kind.Other;
            if (m.Kind == Kind.Other)
            {
                // the texture folders say nothing: the mod's name may
                if (Regex.IsMatch(name, @"weapon|\bguns?\b|rifle|pistol|shotgun|munition|sharpstick|reanimation", RegexOptions.IgnoreCase)) m.Kind = Kind.Weapons;
                else if (Regex.IsMatch(name, @"vehicle|\bcars?\b", RegexOptions.IgnoreCase)) m.Kind = Kind.Vehicles;
                else if (Regex.IsMatch(name, @"tree|foliage", RegexOptions.IgnoreCase)) m.Kind = Kind.Trees;
            }
            foreach (var t in m.Tex) t.Kind = t.Own ?? m.Kind;
            m.Big = m.Tex.Where(t => t.D.Side > 1024 || t.D.Raw8 && t.D.Side >= 256).ToList();
            return m;
        }

        /// <summary>Textures in MO2's Overwrite folder: they replace the same ones of every mod.</summary>
        HashSet<string> Overwrite()
        {
            var r = new HashSet<string>();
            try
            {
                string root = PathEx.Long(Path.Combine(mo2.OverwriteDir, "gamedata", "textures"));
                if (mo2.OverwriteDir != "" && Directory.Exists(root)) foreach (string f in Directory.EnumerateFiles(root, "*.dds", SearchOption.AllDirectories)) r.Add(f.Substring(root.Length + 1).ToLowerInvariant());
            }
            catch (Exception e) { App.Log("overwrite: " + e.Message); }
            return r;
        }

        /// <summary>Every enabled mod with textures, highest priority first, without our own packs.</summary>
        public List<Mod> Scan(string profile, Progress p)
        {
            var clock = Stopwatch.StartNew(); read = 0;
            var names = new ModList(mo2.ListPath(profile)).Entries().Where(e => e.Enabled && !e.Separator).Select(e => e.Name).ToList();
            var r = new Mod[names.Count];
            p.Total = names.Count;
            Parallel.For(0, names.Count, new ParallelOptions { MaxDegreeOfParallelism = 8 }, (i, st) =>
            {
                if (p.Cancel) { st.Stop(); return; }
                if (Pack.State(Path.Combine(mo2.ModsDir, names[i])) == Own.No)
                    try { var m = ScanMod(names[i]); if (m.Tex.Count > 0) r[i] = m; } catch (Exception e) { App.Log("scan of " + names[i] + ": " + e.Message); }
                p.Add(1); p.Status = names[i];
            });
            if (p.Cancel) return new List<Mod>();
            SaveCache();
            var seen = Overwrite();
            var mods = r.Where(m => m != null).ToList();
            foreach (var m in mods)
            {
                foreach (var t in m.Tex) { t.Wins = seen.Add(t.Rel); if (t.Wins) m.VramAll += t.VramNow; else m.Replaced++; }
            }
            App.Log(string.Format(CultureInfo.InvariantCulture, "read {0} mods with {1} textures in {2:0.0} s, {3} of them new", mods.Count, mods.Sum(m => m.Tex.Count), clock.Elapsed.TotalSeconds, read));
            return mods;
        }
    }
}
