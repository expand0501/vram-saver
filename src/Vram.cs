using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace VramSaver
{
    /// <summary>Use of the whole graphics card, from Windows' own counters (any vendor, any Windows language).</summary>
    static class Vram
    {
        /// <summary>Bytes in use now, or 0 when Windows gives no number. shared: what the same card keeps in normal RAM.</summary>
        public static long Used(out long shared)
        {
            var v = new List<Tuple<long, long>>();
            for (int i = 0; i < 3; i++) { if (i > 0) Thread.Sleep(400); var u = Once(); if (u.Item1 > 0) v.Add(u); }
            v = v.OrderBy(x => x.Item1).ToList();
            shared = v.Count == 0 ? -1 : v[v.Count / 2].Item2;
            return v.Count == 0 ? 0 : v[v.Count / 2].Item1;
        }

        static Tuple<long, long> Once()
        {
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT DedicatedUsage, SharedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory"))
                using (var c = s.Get()) return c.Cast<ManagementObject>().Select(o => Tuple.Create(Convert.ToInt64(o["DedicatedUsage"]), Convert.ToInt64(o["SharedUsage"]))).DefaultIfEmpty(Tuple.Create(0L, 0L)).OrderByDescending(x => x.Item1).First();
            }
            catch (Exception e) { App.Log("VRAM counter: " + e.Message); return Tuple.Create(0L, 0L); }
        }

        const string Classes = @"SYSTEM\CurrentControlSet\Control\Class\", Display = "{4d36e968-e325-11ce-bfc1-08002be10318}";

        /// <summary>Registry keys of the cards that are in the PC now. The registry also keeps cards that were taken out.</summary>
        static List<string> Installed()
        {
            var r = new List<string>();
            try
            {
                using (var s = new ManagementObjectSearcher("SELECT PNPDeviceID FROM Win32_VideoController"))
                using (var c = s.Get())
                    foreach (ManagementObject o in c)
                        using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + o["PNPDeviceID"]))
                        { string d = k == null ? null : k.GetValue("Driver") as string; if (d != null && d.StartsWith(Display, StringComparison.OrdinalIgnoreCase)) r.Add(d); }
            }
            catch (Exception e) { App.Log("graphics cards: " + e.Message); }
            return r;
        }

        /// <summary>Size and name of the largest card. Looked up once: it can't change while the program runs.</summary>
        static readonly Lazy<Tuple<long, string>> card = new Lazy<Tuple<long, string>>(() =>
        {
            var names = Installed();
            if (names.Count == 0)
                try { using (var k = Registry.LocalMachine.OpenSubKey(Classes + Display)) names = k.GetSubKeyNames().Where(n => n.All(char.IsDigit)).Select(n => Display + "\\" + n).ToList(); } catch { }
            var best = Tuple.Create(0L, "?");
            foreach (string n in names)
                try
                {
                    using (var c = Registry.LocalMachine.OpenSubKey(Classes + n))
                    { object m = c.GetValue("HardwareInformation.qwMemorySize"); if (m is long && (long)m > best.Item1) best = Tuple.Create((long)m, c.GetValue("DriverDesc") + ", " + c.GetValue("DriverVersion")); }
                }
                catch { }
            return best;
        });
        public static long Total() { return card.Value.Item1; }
        public static string CardName() { return card.Value.Item2; }
    }

    /// <summary>Looks for a newer version on GitHub, only when the player presses the button. Nothing about the PC is sent.</summary>
    static class Updates
    {
        const string Repo = "expand0501/vram-saver";
        public const string Page = "https://github.com/" + Repo + "/releases/latest";

        /// <summary>The newest published version, or null when nothing is published.</summary>
        public static Func<Version> Newest = () =>
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            var q = (HttpWebRequest)WebRequest.Create("https://api.github.com/repos/" + Repo + "/releases/latest");
            q.UserAgent = "VRAM-Saver"; q.Timeout = q.ReadWriteTimeout = 10000; q.Accept = "application/vnd.github+json";
            try
            {
                using (var a = q.GetResponse()) using (var s = new StreamReader(a.GetResponseStream(), Encoding.UTF8)) return Parse(s.ReadToEnd());
            }
            catch (WebException e) { var r = e.Response as HttpWebResponse; if (r != null && r.StatusCode == HttpStatusCode.NotFound) return null; throw; }
        };

        public static Version Parse(string json)
        {
            var m = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"v?(\\d+\\.\\d+\\.\\d+)\"");
            return m.Success ? new Version(m.Groups[1].Value) : null;
        }
    }

    /// <summary>The list of textures the game writes to its log when it closes.</summary>
    static class GameLog
    {
        /// <summary>The game's own "Texture detail": 0 = best; from 2 on the game leaves out the largest version of every texture, at 4 the two largest. -1 = unknown.</summary>
        public static int Detail(string gameDir)
        {
            try
            {
                string f = Path.Combine(gameDir ?? "", "appdata", "user.ltx");
                if (!File.Exists(f)) return -1;
                using (var s = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)))
                { var m = Regex.Match(s.ReadToEnd(), @"^\s*texture_lod\s+(\d)", RegexOptions.Multiline | RegexOptions.IgnoreCase); return m.Success ? int.Parse(m.Groups[1].Value) : -1; }
            }
            catch (Exception e) { App.Log("user.ltx: " + e.Message); return -1; }
        }

        static readonly Regex line = new Regex(@"^\*\s+([\d.]+) : \[\s*(\d+)\] (\S.*)$", RegexOptions.Compiled);

        public static List<KeyValuePair<string, double>> Loaded(string gameDir, List<Mod> mods, out DateTime when)
        {
            when = DateTime.MinValue;
            var owner = new Dictionary<string, Mod>();
            foreach (var m in mods) foreach (var t in m.Tex) if (t.Wins) owner[t.Rel.Substring(0, t.Rel.Length - 4)] = m;
            string dir = Path.Combine(gameDir ?? "", "appdata", "logs");
            if (!Directory.Exists(dir)) return null;
            foreach (var f in new DirectoryInfo(dir).GetFiles("xray_*.log").OrderByDescending(f => f.LastWriteTime).Take(8))
            {
                var names = new Dictionary<string, double>();
                try
                {
                    using (var s = new StreamReader(new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.GetEncoding(1251)))
                        for (string l; (l = s.ReadLine()) != null; )
                        {
                            if (l.Length == 0 || l[0] != '*') continue;
                            var m = line.Match(l);
                            if (m.Success) names[m.Groups[3].Value.Trim().ToLowerInvariant()] = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 1024;
                        }
                }
                catch (Exception e) { App.Log("game log: " + e.Message); continue; }
                if (names.Count < 100) continue;
                when = f.LastWriteTime;
                Mod o;
                return names.Where(n => owner.ContainsKey(n.Key)).GroupBy(n => owner.TryGetValue(n.Key, out o) ? o.Name : "").Select(g => new KeyValuePair<string, double>(g.Key, g.Sum(x => x.Value))).OrderByDescending(x => x.Value).ToList();
            }
            return null;
        }
    }
}
