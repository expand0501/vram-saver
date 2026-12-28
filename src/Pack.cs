using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace VramSaver
{
    /// <summary>Encoder processes join one Job Object, so Windows ends them too when the program closes or crashes.</summary>
    static class ChildJobs
    {
        [StructLayout(LayoutKind.Sequential)] struct Basic { public long A, B; public uint LimitFlags; public UIntPtr MinWs, MaxWs; public uint ActiveLimit; public UIntPtr Affinity; public uint Priority, Scheduling; }
        [StructLayout(LayoutKind.Sequential)] struct Io { public ulong A, B, C, D, E, F; }
        [StructLayout(LayoutKind.Sequential)] struct Ext { public Basic Basic; public Io Io; public UIntPtr ProcMem, JobMem, PeakProc, PeakJob; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateJobObject(IntPtr a, string name);
        [DllImport("kernel32.dll")] static extern bool SetInformationJobObject(IntPtr job, int cls, ref Ext info, uint len);
        [DllImport("kernel32.dll")] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr proc);
        static IntPtr job;
        static readonly object gate = new object();

        public static void Add(Process p)
        {
            try
            {
                lock (gate)
                    if (job == IntPtr.Zero)
                    {
                        job = CreateJobObject(IntPtr.Zero, null);
                        var e = new Ext(); e.Basic.LimitFlags = 0x2000;   // kill on close
                        SetInformationJobObject(job, 9, ref e, (uint)Marshal.SizeOf(typeof(Ext)));
                    }
                AssignProcessToJobObject(job, p.Handle);
            }
            catch { }
        }
    }

    class CancelledException : Exception { }

    /// <summary>The result was made but is not good enough: trying again would give the same.</summary>
    class RefusedException : IOException { public RefusedException(string m) : base(m) { } }

    /// <summary>
    /// texconv, the encoder ATAK ships (third_party\atak), used for BC7 and for decoding. It runs inside a private folder
    /// with plain relative names, so user names and mods with non-Latin letters work.
    /// </summary>
    static class Texconv
    {
        static readonly object gate = new object();
        static readonly SemaphoreSlim gpu = new SemaphoreSlim(2);   // more than two at once only wait for the graphics card
        static string exe;

        public const string StagePrefix = ".vramsaver-work-";
        static string Root { get { return Path.Combine(App.DataDir, "tools"); } }

        static string Exe()
        {
            lock (gate)
            {
                if (exe != null && File.Exists(exe)) return exe;
                Directory.CreateDirectory(Root);
                string t = Path.Combine(Root, "texconv.exe");
                using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("texconv.exe"))
                {
                    var b = new byte[s.Length];
                    for (int o = 0; o < b.Length; ) o += s.Read(b, o, b.Length - o);
                    if (!File.Exists(t) || !File.ReadAllBytes(t).SequenceEqual(b)) File.WriteAllBytes(t, b);
                }
                return exe = t;
            }
        }

        /// <summary>Folder for one texture, deleted by the caller. Never in %TEMP%: the system drive is often nearly full.</summary>
        public static string Stage(string parent)
        {
            string d = Path.Combine(parent, StagePrefix + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(d);
            return d;
        }

        public static void Drop(string stage)
        {
            try { foreach (string f in Directory.GetFiles(stage, "*", SearchOption.AllDirectories)) PathEx.Free(f); Directory.Delete(stage, true); } catch { }
        }

        /// <summary>A copy to work on. The read-only mark of the original must not come along: the copy could then not be deleted.</summary>
        public static void Copy(string from, string to) { File.Copy(from, to); PathEx.Free(to); }

        /// <summary>Folders a crashed run left behind.</summary>
        public static void Clean(string parent) { try { foreach (string d in Directory.GetDirectories(parent, StagePrefix + "*")) Drop(d); } catch { } }

        /// <summary>stage\from.dds -> stage\outDir\from.dds. mips: exactly the number of levels of the source keeps its own levels.</summary>
        public static string Run(string stage, string from, string outDir, string format, int mips, Progress p)
        {
            string e = Exe(), args = "-f " + format + " -m " + mips.ToString(CultureInfo.InvariantCulture) + " -gpu 0 -y -nologo -o " + outDir + " -- " + from;
            Directory.CreateDirectory(Path.Combine(stage, outDir));
            var log = new StringBuilder();
            bool heavy = format.StartsWith("BC7");
            if (heavy) gpu.Wait();
            try
            {
                using (var pr = new Process { StartInfo = new ProcessStartInfo(e, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = stage } })
                {
                    DataReceivedEventHandler h = (s, a) => { if (a.Data != null) lock (log) if (log.Length < 4000) log.AppendLine(a.Data); };
                    pr.OutputDataReceived += h; pr.ErrorDataReceived += h;
                    pr.Start(); ChildJobs.Add(pr);
                    try { pr.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                    pr.BeginOutputReadLine(); pr.BeginErrorReadLine();
                    while (!pr.WaitForExit(100)) if (p != null && p.Cancel) { try { pr.Kill(); } catch { } pr.WaitForExit(); throw new CancelledException(); }
                    pr.WaitForExit();
                    string made = Path.Combine(stage, outDir, Path.GetFileName(from));
                    if (pr.ExitCode != 0 || !File.Exists(made)) { App.Log("texconv " + args + " -> " + pr.ExitCode + "\r\n" + log); 
                        string msg = L.F("the encoder failed (code {0})", "ошибка кодировщика (код {0})", pr.ExitCode);
                        lock (log) throw log.ToString().Contains("80070070") ? new IOException(msg, unchecked((int)0x80070070)) : new IOException(msg);
                    }
                    return made;
                }
            }
            finally { if (heavy) gpu.Release(); }
        }
    }

    // ------------------------------------------------------------------ one texture
    class Made { public Plan Plan; public DdsInfo D; public long Bytes, Time; public double Mean; public string Note; public bool Retry; }   // Retry: the encoder itself failed

    static class Maker
    {
        // average difference per channel (0-255) above which a compressed copy is thrown away
        const double MaxMean = 3, MaxSpot = 14, MaxMeanBc1 = 6, MaxSpotBc1 = 28;

        /// <summary>
        /// Makes dest from t. Ready-made levels are copied unchanged; only compression and textures without levels go
        /// through the encoder, and those are decoded again and compared. A bad result is never kept.
        /// </summary>
        public static Made Make(Tex t, Plan p, string dest, string stageIn, Progress pr)
        {
            Directory.CreateDirectory(PathEx.Long(Path.GetDirectoryName(dest)));
            string tmp = PathEx.Long(dest) + ".vramsaver-tmp", stage = null;
            var r = new Made { Plan = p };
            try
            {
                Same(t);
                bool levels = t.D.Mips > 1 || p.Drop == 0;
                if (levels && !p.Compress) DdsEdit.Drop(t.Path, t.D, p.Drop, tmp);
                else
                {
                    stage = Texconv.Stage(stageIn);
                    string want = Path.Combine(stage, "want.dds");   // the picture the result has to match
                    if (levels) DdsEdit.Drop(t.Path, t.D, p.Drop, want);
                    else if (t.D.Block == 0) DdsEdit.Average(t.Path, t.D, p.Drop, want);
                    else
                    {
                        Texconv.Copy(t.Path, Path.Combine(stage, "src.dds"));
                        string dec = Texconv.Run(stage, "src.dds", "dec", "R8G8B8A8_UNORM", 1, pr);
                        DdsEdit.Average(dec, DdsInfo.Read(dec), p.Drop, want);
                        File.Delete(dec);
                    }
                    if (t.D.Block == 0 && !p.Compress) Move(want, tmp);
                    else
                    {
                        bool bc1 = !p.Compress && t.D.Block == 8;
                        string enc = null, bad = null; bool refused = false;
                        try
                        {
                            enc = Texconv.Run(stage, "want.dds", "enc", bc1 ? "BC1_UNORM" : "BC7_UNORM", levels ? t.D.Mips - p.Drop : 1, pr);
                            Directory.Move(Path.Combine(stage, "enc"), Path.Combine(stage, "res"));
                            enc = Path.Combine(stage, "res", "want.dds");
                            double mean, spot;
                            string a = Texconv.Run(stage, "want.dds", "a", "R8G8B8A8_UNORM", 1, pr), b = Texconv.Run(stage, "res\\want.dds", "b", "R8G8B8A8_UNORM", 1, pr);
                            DdsEdit.Compare(a, b, out mean, out spot);
                            r.Mean = mean;
                            refused = mean > (bc1 ? MaxMeanBc1 : MaxMean) || spot > (bc1 ? MaxSpotBc1 : MaxSpot);
                            if (refused)
                                bad = string.Format(CultureInfo.InvariantCulture, L.T("compression changed it too much ({0:0.0}, worst area {1:0.0})", "сжатие слишком сильно её изменило ({0:0.0}, худшее место {1:0.0})"), mean, spot);
                        }
                        catch (IOException e) { if (Full(e)) throw; bad = e.Message; }
                        if (bad == null) Move(enc, tmp);
                        else if (t.D.Block == 0 && p.Drop > 0) { Move(want, tmp); r.Note = L.T("left uncompressed: ", "оставлена без сжатия: ") + bad; r.Plan.Compress = false; r.Retry = !refused; }
                        else if (refused) throw new RefusedException(bad);
                        else throw new IOException(bad);
                    }
                }
                r.D = DdsInfo.Read(tmp);
                r.Bytes = new FileInfo(tmp).Length;
                if (r.D.Reason != null || r.D.W != t.D.W >> p.Drop || r.D.H != t.D.H >> p.Drop || r.D.Mips != (levels ? t.D.Mips - p.Drop : 1))
                    throw new IOException(L.T("the finished file has a wrong header", "у готового файла неверный заголовок"));
                Same(t);
                string d = PathEx.Long(dest);
                PathEx.Swap(tmp, d);
                r.Time = File.GetLastWriteTimeUtc(d).Ticks;
                return r;
            }
            finally
            {
                if (stage != null) Texconv.Drop(stage);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        /// <summary>The header was read earlier. With another file behind it, a wrong part of that file would be copied.</summary>
        static void Same(Tex t)
        {
            var f = new FileInfo(t.Path);
            if (!f.Exists || f.Length != t.Size || f.LastWriteTimeUtc.Ticks != t.Time) throw new IOException(L.T("the original has changed since your mods were read", "оригинал изменился после чтения модов"));
        }

        static void Move(string a, string b) { File.Move(a, b); }
        public static bool Full(Exception e) { int c = Marshal.GetHRForException(e) & 0xffff; return c == 112 || c == 39; }
    }

    // ------------------------------------------------------------------ packs
    class Entry
    {
        public long SrcSize, SrcTime, OutSize, OutTime, VramOld, VramNew;
        public bool Retry;                           // not final: the next run tries again
        public string Sig, Old, New, What, Error;   // Error: tried and left at full size

        public Dictionary<string, object> ToJson()
        {
            var d = new Dictionary<string, object> { { "originalBytes", SrcSize }, { "originalTimeUtcTicks", SrcTime }, { "plan", Sig }, { "original", Old } };
            if (Error != null || Retry) d["tryAgain"] = Retry;
            if (Error != null) d["leftAlone"] = Error;
            else { d["packBytes"] = OutSize; d["packTimeUtcTicks"] = OutTime; d["pack"] = New; d["done"] = What; d["vramBefore"] = VramOld; d["vramAfter"] = VramNew; }
            return d;
        }

        public static Entry FromJson(Dictionary<string, object> d)
        {
            return new Entry
            {
                SrcSize = Json.Num(d, "originalBytes", 0), SrcTime = Json.Num(d, "originalTimeUtcTicks", 0), Sig = Json.Str(d, "plan", ""), Old = Json.Str(d, "original", ""), Error = Json.Str(d, "leftAlone", null),
                Retry = Json.Bool(d, "tryAgain", Json.Str(d, "leftAlone", null) != null),   // packs from before 0.1.3 don't say
                OutSize = Json.Num(d, "packBytes", 0), OutTime = Json.Num(d, "packTimeUtcTicks", 0), New = Json.Str(d, "pack", ""), What = Json.Str(d, "done", ""), VramOld = Json.Num(d, "vramBefore", 0), VramNew = Json.Num(d, "vramAfter", 0)
            };
        }
    }

    /// <summary>Whose mod folder it is. Damaged: named like a pack, but its manifest can't be read.</summary>
    enum Own { No, Yes, Damaged }

    /// <summary>A mod folder made by this program. manifest.json lists every file in it that is ours; nothing else is ever deleted.</summary>
    class Pack
    {
        public const string ManifestName = "manifest.json", ReportName = "VRAM Saver report.txt";
        public string Dir, Source;
        public Options Opt = new Options();
        public string MadeWith = App.Version, Made = "";
        public Dictionary<string, Entry> Files = new Dictionary<string, Entry>();
        public HashSet<string> Planned = new HashSet<string>();   // named before they are written, so a crash leaves no unknown files
        public string Name { get { return Path.GetFileName(Dir); } }
        readonly object gate = new object();
        readonly Stopwatch saved = Stopwatch.StartNew();

        public static bool IsPack(string dir) { return State(dir) == Own.Yes; }

        public static Own State(string dir)
        {
            string m = Path.Combine(dir, ManifestName);
            for (int i = 0; ; i++)
            {
                if (!File.Exists(m)) return Own.No;
                try { return Json.Str(Json.Read(m), "madeBy", "") == App.Name ? Own.Yes : Own.No; }
                catch (Exception e)
                {
                    if (!dir.EndsWith(App.Suffix, StringComparison.OrdinalIgnoreCase)) return Own.No;
                    if (i == 3 || !(e is IOException) || e is InvalidDataException) { App.Log(m + ": " + e.Message); return Own.Damaged; }
                    Thread.Sleep(150);   // only in use for a moment
                }
            }
        }

        /// <summary>All folders named like packs, with their state.</summary>
        public static IEnumerable<KeyValuePair<string, Own>> Folders(Mo2 mo2) { return Directory.GetDirectories(mo2.ModsDir, "*" + App.Suffix).OrderBy(d => d, StringComparer.OrdinalIgnoreCase).Select(d => new KeyValuePair<string, Own>(d, State(d))).Where(d => d.Value != Own.No); }

        public static Pack Load(string dir)
        {
            var d = Json.Read(Path.Combine(dir, ManifestName));
            if (Json.Str(d, "madeBy", "") != App.Name) throw new Exception("not ours: " + dir);
            var p = new Pack { Dir = dir, Source = Json.Str(d, "originalMod", ""), Opt = Options.FromJson(Json.Obj(d, "options")), MadeWith = Json.Str(d, "version", ""), Made = Json.Str(d, "date", "") };
            foreach (var kv in Json.Obj(d, "textures")) { var e = kv.Value as Dictionary<string, object>; if (e != null && Safe(kv.Key)) p.Files[kv.Key] = Entry.FromJson(e); }
            foreach (string s in Json.List(d, "unfinished")) if (Safe(s)) p.Planned.Add(s);
            return p;
        }

        static bool Safe(string rel) { return rel.EndsWith(".dds") && rel.IndexOfAny(new[] { ':', '/' }) < 0 && !rel.StartsWith("\\") && !rel.Split('\\').Contains(".."); }

        public string FileOf(string rel) { return Path.Combine(Dir, "gamedata", "textures", rel); }

        public void Save()
        {
            lock (gate)
            {
                Directory.CreateDirectory(Dir);
                Json.Write(Path.Combine(Dir, ManifestName), new Dictionary<string, object>
                {
                    { "madeBy", App.Name }, { "version", App.Version }, { "date", Made }, { "originalMod", Source }, { "options", Opt.ToJson() },
                    { "unfinished", Planned.OrderBy(s => s, StringComparer.Ordinal).ToArray() },
                    { "textures", Files.OrderBy(f => f.Key, StringComparer.Ordinal).ToDictionary(f => f.Key, f => (object)f.Value.ToJson()) }
                });
                saved.Restart();
            }
        }

        /// <summary>Notes a finished texture. Saving in between is only a precaution, so an error there is not the texture's fault.</summary>
        public void Set(string rel, Entry e)
        {
            lock (gate)
            {
                Files[rel] = e; Planned.Remove(rel);
                if (saved.ElapsedMilliseconds > 3000) try { Save(); } catch (Exception x) { App.Log(Name + ": manifest not saved yet: " + x.Message); saved.Restart(); }
            }
        }

        /// <summary>Saves, and waits a little when a virus scanner or a backup program holds the file.</summary>
        public void SaveSurely() { for (int i = 0; ; i++) try { Save(); return; } catch (Exception e) { if (i == 9 || Maker.Full(e)) throw; Thread.Sleep(200); } }

        /// <summary>The file under this name is not the one VRAM Saver wrote, so it is the player's.</summary>
        bool Theirs(string rel)
        {
            Entry e; var f = new FileInfo(PathEx.Long(FileOf(rel)));
            if (!f.Exists || !Files.TryGetValue(rel, out e)) return false;
            if (e.Error != null) return !Planned.Contains(rel);
            return f.Length != e.OutSize || e.OutTime > 0 && Math.Abs(f.LastWriteTimeUtc.Ticks - e.OutTime) > 3 * TimeSpan.TicksPerSecond;   // some drives round the time
        }

        /// <summary>Deletes a texture that is no longer needed; a file the player put in its place stays.</summary>
        public void Clear(string rel) { if (!Theirs(rel)) Delete(rel); else lock (gate) { Files.Remove(rel); Planned.Remove(rel); } }

        public bool Empty { get { return Files.Count == 0 && Planned.Count == 0; } }
        /// <summary>Files in the folder that are not ours. Only for an empty pack.</summary>
        public bool HasOthers() { var ours = new[] { ManifestName, ManifestName + ".new", ReportName, "meta.ini" }; return Directory.EnumerateFiles(PathEx.Long(Dir), "*", SearchOption.AllDirectories).Any(f => !ours.Contains(Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)); }

        /// <summary>Deletes one file of ours and the folders that became empty.</summary>
        public void Delete(string rel)
        {
            string f = PathEx.Long(FileOf(rel)), root = PathEx.Long(Path.Combine(Dir, "gamedata", "textures"));
            if (File.Exists(f)) { PathEx.Free(f); File.Delete(f); }
            lock (gate) { Files.Remove(rel); Planned.Remove(rel); }
            for (string d = Path.GetDirectoryName(f); d.Length > root.Length && Directory.Exists(d) && !Directory.EnumerateFileSystemEntries(d).Any(); d = Path.GetDirectoryName(d)) Directory.Delete(d);
        }

        /// <summary>Deletes the pack: only files VRAM Saver made and did not change since. True = nothing is left of the folder.</summary>
        public bool Remove()
        {
            if (!Dir.EndsWith(App.Suffix, StringComparison.OrdinalIgnoreCase) || !IsPack(Dir)) throw new InvalidOperationException("not our pack: " + Dir);
            foreach (string rel in Files.Keys.Concat(Planned).Distinct().ToList()) if (!Theirs(rel)) Delete(rel);
            Texconv.Clean(Dir);
            string d = PathEx.Long(Dir);
            foreach (string s in new[] { Path.Combine(d, "gamedata", "textures"), Path.Combine(d, "gamedata") }) if (Directory.Exists(s) && !Directory.EnumerateFileSystemEntries(s).Any()) Directory.Delete(s);
            foreach (string s in new[] { ReportName, ManifestName + ".new", ManifestName }) { PathEx.Free(Path.Combine(d, s)); File.Delete(Path.Combine(d, s)); }
            var left = Directory.GetFileSystemEntries(d);
            if (left.Length == 1 && Path.GetFileName(left[0]).Equals("meta.ini", StringComparison.OrdinalIgnoreCase)) { File.Delete(left[0]); left = new string[0]; }   // MO2's own note about the pack
            if (left.Length == 0) Directory.Delete(d);
            return left.Length == 0;
        }

        public long Bytes { get { return Files.Values.Where(f => f.Error == null).Sum(f => f.OutSize); } }
        public long VramSaved { get { return Files.Values.Where(f => f.Error == null).Sum(f => f.VramOld - f.VramNew); } }

        /// <summary>Which textures have to be made again, and which files have to go, for the options of this pack. retry: also those that failed.</summary>
        public void Diff(Mod source, ICollection<string> keep, out List<KeyValuePair<Tex, Plan>> make, out List<string> stale, bool retry = false)
        {
            make = new List<KeyValuePair<Tex, Plan>>();
            var want = new HashSet<string>();
            foreach (var t in source.Tex)
            {
                var p = t.PlanFor(Opt, source.Kind, keep);
                if (!p.Any) continue;
                want.Add(t.Rel);
                Entry e;
                bool ok = Files.TryGetValue(t.Rel, out e) && e.SrcSize == t.Size && e.SrcTime == t.Time && e.Sig == p.Sig && !(retry && e.Retry);
                if (ok && e.Error == null) { var f = new FileInfo(PathEx.Long(FileOf(t.Rel))); ok = f.Exists && f.Length == e.OutSize; }
                if (!ok) make.Add(new KeyValuePair<Tex, Plan>(t, p));
            }
            stale = Files.Keys.Concat(Planned).Where(f => !want.Contains(f)).Distinct().ToList();
        }

        public void WriteReport(Mod source, ICollection<string> keep)
        {
            var ok = Files.Where(f => f.Value.Error == null).OrderBy(f => f.Key).ToList();
            var bad = Files.Where(f => f.Value.Error != null).OrderBy(f => f.Key).ToList();
            var r = new List<string>
            {
                App.Name + " " + App.Version + ", " + Made, "",
                L.T("Original mod:  ", "Исходный мод:  ") + Source,
                L.T("Preset:        ", "Набор:         ") + PresetName(Opt.Preset),
                L.T("Size limits:   ", "Ограничения:   ") + string.Join(", ", Opt.Limits.Select(l => Rules.KindName(l.Key) + " - " + Rules.LimitName(l.Value))),
                L.T("Compress uncompressed textures:            ", "Сжимать несжатые текстуры:               ") + YesNo(Opt.Compress),
                L.T("Shrink textures without smaller versions:  ", "Уменьшать текстуры без уменьшенных версий: ") + YesNo(Opt.NoMips),
                L.T("Protection switched off for:               ", "Защита снята:                            ") + (Opt.Unprotected.Count == 0 ? L.T("nothing", "нет") : string.Join(", ", Opt.Unprotected.Select(Rules.CatName))),
                "",
                L.F("Textures in this pack: {0}. VRAM if all were loaded: {1} -> {2}.", "Текстур в наборе: {0}. Видеопамять, если загрузить все: {1} -> {2}.", ok.Count, Fmt.Size(ok.Sum(f => f.Value.VramOld)), Fmt.Size(ok.Sum(f => f.Value.VramNew))),
                L.T("The original mod is not changed. To undo everything, disable this mod in MO2.", "Исходный мод не изменён. Чтобы всё отменить, отключите этот мод в MO2."),
                L.T("For personal use: the textures belong to the authors of the original mod. Please don't upload this pack.", "Для личного использования: текстуры принадлежат авторам исходного мода. Не выкладывайте этот набор."),
                "", "== " + L.T("Changed", "Изменено")
            };
            foreach (var f in ok) r.Add(f.Key + ": " + f.Value.Old + " -> " + f.Value.New + " (" + What(f.Value.What) + ")");
            if (bad.Count > 0) { r.Add(""); r.Add("== " + L.T("Failed, left as in the original", "Не удалось, осталось как в оригинале")); foreach (var f in bad) r.Add(f.Key + ": " + f.Value.Error); }
            if (source != null)
            {
                var over = source.Tex.Where(t => t.PlanFor(Opt, source.Kind, keep).Over).Select(t => t.Rel).OrderBy(x => x).ToList();
                if (over.Count > 0) { r.Add(""); r.Add("== " + L.T("Changed, but still over the limit: a smaller size is not inside the file or would not divide by 4", "Изменено, но всё ещё больше ограничения: меньшей версии в файле нет или её размер не делится на 4")); r.AddRange(over); }
                var left = source.Tex.Select(t => new { t.Rel, S = t.PlanFor(Opt, source.Kind, keep).Skip }).Where(x => x.S != null).GroupBy(x => x.S).ToList();
                if (left.Count > 0) { r.Add(""); r.Add("== " + L.T("Over the limit, but left at full size", "Больше ограничения, но оставлено в полном размере")); foreach (var g in left) { r.Add(Tex.SkipText(g.Key) + ":"); foreach (var x in g.OrderBy(x => x.Rel)) r.Add("  " + x.Rel); } }
            }
            File.WriteAllText(Path.Combine(Dir, ReportName), string.Join("\r\n", r) + "\r\n", new UTF8Encoding(true));
        }

        static string YesNo(bool b) { return b ? L.T("yes", "да") : L.T("no", "нет"); }
        static string What(string w)
        {
            switch (w)
            {
                case "level": return L.T("ready-made smaller version, no loss", "готовая уменьшенная версия, без потерь");
                case "level+bc7": return L.T("ready-made smaller version, compressed", "готовая уменьшенная версия, сжата");
                case "bc7": return L.T("compressed", "сжата");
                case "calc": return L.T("smaller version calculated", "уменьшенная версия вычислена");
            }
            return w;
        }
        public static string PresetName(string p) { return p == "Light" ? L.T("Light", "Слабый") : p == "Strong" ? L.T("Strong", "Сильный") : p == "Custom" ? L.T("Custom", "Свой") : L.T("Balanced", "Средний"); }
    }

    class BuildJob { public Mod Mod; public Options Opt; public string Dir; }   // Dir: this very pack; null = the pack of the mod, or a new one

    class BuildResult
    {
        public int Packs, Made, Failed, Unchanged, Removed, Raw;   // Raw: smaller, but the encoder failed to compress them
        public long VramOld, VramNew;
        public bool Cancelled, GameStarted;
        public string Fatal;   // ended early by this; what is finished is saved
        public List<string> Emptied = new List<string>();   // packs that had nothing left in them and are gone
        public List<string> Errors = new List<string>(), Names = new List<string>();
        public List<Pack> Done = new List<Pack>();
    }

    static class Builder
    {
        public static string DirFor(Mo2 mo2, string mod) { return Path.Combine(mo2.ModsDir, mod + App.Suffix); }

        public static string Blocked(bool mo2Too)
        {
            if (Mo2.GameRunning()) return L.T("The game is running. Close it first: changing textures while it runs can crash it.", "Игра запущена. Сначала закройте её: изменение текстур во время игры может её обрушить.");
            if (mo2Too && Mo2.Mo2Running()) return L.T("MO2 is open. Close it first: it would overwrite the new order.", "MO2 открыт. Сначала закройте его: иначе он перезапишет новый порядок.");
            return null;
        }

        /// <summary>Makes or updates one pack per job. Only changed textures are made; a cancelled run continues next time.</summary>
        public static BuildResult Run(Mo2 mo2, List<BuildJob> jobs, ICollection<string> keep, int threads, Progress p)
        {
            var res = new BuildResult();
            var clock = Stopwatch.StartNew();
            string b = Blocked(false);
            if (b != null) throw new Exception(b);
            var queue = new List<Tuple<Pack, Tex, Plan>>();
            var packs = new List<Tuple<Pack, Mod, List<string>>>();
            var mine = new Lazy<List<Pack>>(() => Pack.Folders(mo2).Where(d => d.Value == Own.Yes).Select(d => { try { return Pack.Load(d.Key); } catch { return null; } }).Where(x => x != null).ToList());
            foreach (var j in jobs)
            {
                string dir = j.Dir ?? DirFor(mo2, j.Mod.Name);
                if (j.Dir == null && Pack.State(dir) != Own.Yes)
                {
                    // the player may have renamed the pack
                    var other = mine.Value.FirstOrDefault(x => x.Source.Equals(j.Mod.Name, StringComparison.OrdinalIgnoreCase));
                    if (other != null) dir = other.Dir;
                }
                Pack pack; bool exists = Directory.Exists(dir); var state = Pack.State(dir);
                if (!exists) pack = new Pack { Dir = dir, Source = j.Mod.Name };
                else if (state == Own.Yes) pack = Pack.Load(dir);
                else if (state == Own.Damaged) { res.Errors.Add(Path.GetFileName(dir) + ": " + Damaged()); continue; }
                else { res.Errors.Add(L.F("{0}: a mod with this name exists and was not made by VRAM Saver, so it was left alone.", "{0}: мод с таким именем уже есть и создан не VRAM Saver, поэтому он не тронут.", Path.GetFileName(dir))); continue; }
                pack.Opt = j.Opt.Clone();
                pack.Made = DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                List<KeyValuePair<Tex, Plan>> make; List<string> stale;
                pack.Diff(j.Mod, keep, out make, out stale, true);
                if (make.Count == 0 && pack.Empty && (!exists || pack.HasOthers())) continue;
                res.Unchanged += j.Mod.Tex.Count(t => t.PlanFor(pack.Opt, j.Mod.Kind, keep).Any) - make.Count;
                foreach (var m in make) queue.Add(Tuple.Create(pack, m.Key, m.Value));
                packs.Add(Tuple.Create(pack, j.Mod, stale));
            }
            long need = queue.Sum(q => q.Item2.VramAfter(q.Item3));
            long spare = (queue.Any(q => q.Item3.Compress || q.Item2.D.Mips < 2) ? 2048L : 512L) << 20;   // work files
            DriveInfo drive = null; try { drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(mo2.ModsDir))); } catch (ArgumentException) { }   // a network folder has no drive to ask
            if (drive != null && drive.AvailableFreeSpace < need + spare)
                throw new Exception(L.F("Not enough free space on {0}: {1} needed, {2} free.", "Недостаточно места на {0}: нужно {1}, свободно {2}.", drive.Name, Fmt.Size(need + spare), Fmt.Size(drive.AvailableFreeSpace)));

            // one pack's trouble never stops the others
            foreach (var x in packs.ToList())
                try { foreach (var q in queue.Where(q => q.Item1 == x.Item1)) x.Item1.Planned.Add(q.Item2.Rel); x.Item1.SaveSurely(); Texconv.Clean(x.Item1.Dir); }
                catch (Exception e) { App.Log(x.Item1.Name + ": " + e); res.Errors.Add(x.Item1.Name + ": " + e.Message); packs.Remove(x); queue.RemoveAll(q => q.Item1 == x.Item1); }
            p.Total = queue.Sum(q => Cost(q.Item2, q.Item3));
            // large ones first: the end of the run then keeps all threads busy
            var todo = new ConcurrentQueue<Tuple<Pack, Tex, Plan>>(queue.OrderByDescending(q => Cost(q.Item2, q.Item3)));
            var gate = new object();
            ThreadStart work = () =>
            {
                Tuple<Pack, Tex, Plan> q;
                while (!p.Cancel && res.Fatal == null && todo.TryDequeue(out q))
                {
                    var t = q.Item2; var plan = q.Item3;
                    p.Status = t.Rel;
                    var e = new Entry { SrcSize = t.Size, SrcTime = t.Time, Sig = plan.Sig, Old = Label(t.D), VramOld = t.VramNow };
                    try
                    {
                        var m = Maker.Make(t, plan, q.Item1.FileOf(t.Rel), q.Item1.Dir, p);
                        e.New = Label(m.D); e.OutSize = m.Bytes; e.OutTime = m.Time; e.VramNew = m.D.Vram(0, 0); e.Retry = m.Retry;
                        e.What = t.D.Mips < 2 && plan.Drop > 0 ? "calc" : m.Plan.Compress ? (plan.Drop > 0 ? "level+bc7" : "bc7") : "level";
                        if (m.Note != null) App.Log(q.Item1.Source + ": " + t.Rel + ": " + m.Note);
                        lock (gate) { res.Made++; if (m.Retry) res.Raw++; res.VramOld += e.VramOld; res.VramNew += e.VramNew; }
                        q.Item1.Set(t.Rel, e);
                    }
                    catch (CancelledException) { break; }
                    catch (Exception x)
                    {
                        if (x is IOException && Maker.Full(x)) { res.Fatal = L.T("The disk is full.", "Диск заполнен."); break; }
                        App.Log(q.Item1.Source + ": " + t.Rel + ": " + x);
                        e.Error = x.Message; e.Retry = !(x is RefusedException || x is EndOfStreamException);
                        lock (gate) { res.Failed++; res.Errors.Add(q.Item1.Source + "\\" + t.Rel + ": " + x.Message); }
                        // a file in use can't go either: the pack keeps it and still counts it as outdated
                        try { q.Item1.Delete(t.Rel); q.Item1.Set(t.Rel, e); } catch (Exception y) { App.Log(t.Rel + ": " + y.Message); }
                    }
                    p.Add(Cost(t, plan));
                }
            };
            // the game must not find its textures replaced while it runs
            using (new Timer(_ => { if (!p.Cancel && Mo2.GameRunning()) { res.GameStarted = true; p.Cancel = true; } }, null, GameCheck, GameCheck))
            {
                var th = Enumerable.Range(0, Math.Max(1, threads)).Select(i => new Thread(work) { IsBackground = true, Priority = ThreadPriority.BelowNormal }).ToList();
                foreach (var t in th) t.Start();
                foreach (var t in th) t.Join();
            }
            if (!p.Cancel && Mo2.GameRunning()) { res.GameStarted = true; p.Cancel = true; }
            res.Cancelled = p.Cancel;
            foreach (var x in packs)
            {
                var pack = x.Item1;
                try
                {
                    if (!res.Cancelled && res.Fatal == null)
                    {
                        foreach (string s in x.Item3)
                            try { pack.Clear(s); res.Removed++; }
                            catch (Exception e) { App.Log(pack.Name + ": " + s + ": " + e.Message); res.Errors.Add(L.F("{0}\\{1}: no longer needed, but it can't be deleted while another program uses it. Try again later.", "{0}\\{1}: больше не нужна, но её нельзя удалить, пока она открыта в другой программе. Повторите позже.", pack.Name, s)); }
                        if (pack.Empty && !pack.HasOthers()) { pack.Remove(); res.Emptied.Add(pack.Name); continue; }
                    }
                    pack.SaveSurely();
                }
                catch (Exception e) { App.Log(pack.Name + ": " + e); res.Errors.Add(pack.Name + ": " + e.Message); }
                try { pack.WriteReport(x.Item2, keep); } catch (Exception e) { App.Log(pack.Name + ": report: " + e.Message); }
                if (pack.Files.Values.Any(f => f.Error == null)) { res.Packs++; res.Done.Add(pack); res.Names.Add(pack.Name); }
            }
            App.Log(string.Format("made {0}, failed {1}, unchanged {2}, removed {3}, packs {4}{5}; {6} s, {7} at once", res.Made, res.Failed, res.Unchanged, res.Removed, res.Packs, res.Fatal != null ? ", " + res.Fatal : res.GameStarted ? ", the game was started" : res.Cancelled ? ", cancelled" : "", clock.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture), threads));
            return res;
        }

        public static int GameCheck = 2000;   // ms
        public static string Damaged() { return L.T("its manifest.json is damaged, so VRAM Saver can't tell which files are its own. Delete this mod in MO2, then make the pack again.", "файл manifest.json повреждён, поэтому VRAM Saver не знает, какие файлы созданы им. Удалите этот мод в MO2 и создайте набор заново."); }

        static long Cost(Tex t, Plan p) { return (1 << 20) + t.VramAfter(p) * (p.Compress || t.D.Mips < 2 ? 12 : 1); }
        public static string Label(DdsInfo d) { return d.W + "x" + d.H + " " + d.Format; }

        /// <summary>Puts packs directly below their originals and switches them on, except those the player wants off. A pack is on only when its original is.
        /// off: only switched off; gone: their lines go. Returns the backup's path, null = nothing had to change.</summary>
        public static string Place(Mo2 mo2, string profile, IEnumerable<Pack> packs, ICollection<string> leaveOff = null, IEnumerable<Pack> off = null, IEnumerable<string> gone = null)
        {
            var l = new ModList(mo2.ListPath(profile));
            foreach (string g in gone ?? new string[0]) l.Remove(g);
            foreach (var p in packs) l.Place(p.Source, p.Name, leaveOff == null || !leaveOff.Contains(p.Name));
            foreach (var p in off ?? new Pack[0]) l.Disable(p.Name);
            return l.Save();
        }
    }

    class Removed { public int Gone; public List<string> Left = new List<string>(), Errors = new List<string>(); public string Backup; }

    static class Remover
    {
        /// <summary>The other profiles that have one of these packs switched on.</summary>
        public static List<string> UsedBy(Mo2 mo2, string profile, List<Pack> packs)
        {
            var r = new List<string>();
            foreach (string p in mo2.Profiles().Where(p => p != profile)) try { var l = new ModList(mo2.ListPath(p)); if (packs.Any(k => l.Enabled(k.Name))) r.Add(p); } catch { }
            return r;
        }

        /// <summary>First the entries in the mod order, then the files.</summary>
        public static Removed Run(Mo2 mo2, string profile, List<Pack> packs, Progress p)
        {
            string b = Builder.Blocked(true); if (b != null) throw new Exception(b);
            var r = new Removed();
            var l = new ModList(mo2.ListPath(profile)); foreach (var k in packs) l.Remove(k.Name); r.Backup = l.Save();
            p.Total = packs.Count;
            foreach (var k in packs)
            {
                if (p.Cancel) break;
                p.Status = k.Name;
                try { if (k.Remove()) r.Gone++; else r.Left.Add(k.Name); } catch (Exception e) { App.Log("remove " + k.Name + ": " + e); r.Errors.Add(k.Name + ": " + e.Message); }
                p.Add(1);
            }
            App.Log("removed " + r.Gone + " of " + packs.Count + " packs");
            return r;
        }
    }

    // ------------------------------------------------------------------ "My packs"
    enum Fix { None, Update, Order, Disable, Place, Enable }

    class PackState
    {
        public Pack Pack; public Mod Source; public Fix Fix; public bool Bad, On; public string Text;
        public bool Main = true;      // false: a second pack of the same mod
        public bool SourceOn, Left;   // Left: off on purpose
        public int Failed;            // textures the next try may still get right
        public PackState With(Fix f) { var s = (PackState)MemberwiseClone(); s.Fix = f; return s; }
    }

    static class Checker
    {
        /// <summary>leftOff: names of the packs the player wants off in this profile.</summary>
        public static List<PackState> Check(Mo2 mo2, string profile, Scanner sc, ICollection<string> keep, ICollection<string> leftOff = null)
        {
            var clock = Stopwatch.StartNew();
            var r = new List<PackState>();
            var l = new ModList(mo2.ListPath(profile));
            foreach (var d in Pack.Folders(mo2).ToList())
            {
                var s = new PackState();
                try
                {
                    if (d.Value == Own.Damaged) { string t = Builder.Damaged(); s.Text = char.ToUpper(t[0]) + t.Substring(1); s.Bad = true; }
                    else s.Pack = Pack.Load(d.Key);
                }
                catch (Exception e) { s.Text = e.Message; s.Bad = true; App.Log("check " + d.Key + ": " + e); }
                if (s.Pack == null) s.Pack = new Pack { Dir = d.Key, Source = Path.GetFileName(d.Key) };
                r.Add(s);
            }
            foreach (var g in r.Where(s => s.Text == null).GroupBy(s => s.Pack.Source, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            {
                var main = g.FirstOrDefault(s => s.Pack.Name.Equals(g.Key + App.Suffix, StringComparison.OrdinalIgnoreCase)) ?? g.First();
                foreach (var s in g) s.Main = s == main;
            }
            foreach (var s in r.Where(s => s.Text == null))
                try { One(mo2, sc, l, s, keep, leftOff); } catch (Exception e) { s.Text = e.Message; s.Bad = true; App.Log("check " + s.Pack.Dir + ": " + e); }
            sc.SaveCache();
            if (r.Count > 0) App.Log(string.Format(CultureInfo.InvariantCulture, "checked {0} packs in {1:0.0} s", r.Count, clock.Elapsed.TotalSeconds));
            return r;
        }

        static void One(Mo2 mo2, Scanner sc, ModList l, PackState s, ICollection<string> keep, ICollection<string> leftOff)
        {
            string name = s.Pack.Name, src = s.Pack.Source;
            bool on = s.On = l.Enabled(name), there = src != "" && Directory.Exists(Path.Combine(mo2.ModsDir, src));
            s.SourceOn = there && l.Enabled(src);
            s.Left = !on && leftOff != null && leftOff.Contains(name);
            s.Failed = s.Pack.Files.Values.Count(f => f.Retry);
            if (!s.SourceOn)
            {
                s.Text = !there ? L.T("The original mod is gone", "Исходного мода больше нет") : L.T("The original is disabled", "Исходный мод отключён");
                if (on) { s.Fix = Fix.Disable; s.Bad = true; s.Text += L.T(", the pack is still on", ", а набор ещё включён"); }
                else s.Text += L.T(", the pack is off too", ", набор тоже отключён");
                s.Failed = 0; return;
            }
            if (!s.Main)
            {
                s.Text = L.F("A second pack of {0}", "Второй набор для {0}", src) + (on ? L.T(", still on", ", ещё включён") : L.T(", off. You can remove it", ", отключён. Его можно удалить"));
                if (on) s.Fix = Fix.Disable;
                s.Failed = 0; return;
            }
            s.Source = sc.ScanMod(src);
            List<KeyValuePair<Tex, Plan>> make; List<string> stale; s.Pack.Diff(s.Source, keep, out make, out stale);
            if (make.Count + stale.Count > 0) { s.Fix = Fix.Update; s.Text = L.F("Original or your lists changed: {0} to update", "Изменился оригинал или ваши списки: обновить {0}", L.Textures(make.Count + stale.Count)); }
            else if (!s.Pack.Files.Values.Any(f => f.Error == null)) { s.Bad = s.Failed > 0; s.Text = s.Pack.Files.Count > 0 ? L.T("Empty: none of its textures could be made. The report says why", "Пуст: ни одну текстуру не удалось создать. Причины в отчёте") : L.T("Empty: nothing to shrink in this mod. You can remove the pack", "Пуст: в этом моде нечего уменьшать. Набор можно удалить"); return; }
            else if (!l.Has(name)) { s.Fix = Fix.Place; s.Text = L.T("Not in this MO2 profile yet", "Ещё не добавлен в этот профиль MO2"); }
            else if (!l.Placed(src, name)) { s.Fix = Fix.Order; s.Text = on || s.Left ? L.T("Not directly below its original in MO2", "Стоит не сразу под своим оригиналом в MO2") : L.T("Switched off and not directly below its original in MO2", "Отключён и стоит не сразу под своим оригиналом в MO2"); }
            else if (!on && !s.Left) { s.Fix = Fix.Enable; s.Text = L.T("Switched off in MO2, so it saves nothing", "Отключён в MO2, поэтому ничего не экономит"); }
            else s.Text = on ? L.T("Up to date", "Всё в порядке") : L.T("Off, as you chose", "Отключён по вашему выбору");
            if (s.Failed > 0) s.Text += "  ·  " + L.F("not everything worked: {0}", "удалось не всё: {0}", L.Textures(s.Failed));
        }
    }
}
