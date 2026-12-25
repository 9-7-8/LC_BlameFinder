using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace BlameFinderLaunch
{
    /// <summary>BepInEx preloader entry. Changes no assembly: it only starts the launch timer and the early error
    /// listener (Early.cs) before any plugin loads.</summary>
    public static class Patcher
    {
        public static IEnumerable<string> TargetDLLs { get; } = Array.Empty<string>();
        public static void Patch(AssemblyDefinition _) { }
        public static void Initialize() { EarlyErrors.Start(); Launch.Start(); }
        public static void Finish() => Launch.Mark("preloader done");
    }

    /// <summary>How long the game takes to launch, where the time goes, and how much memory each mod's asset bundles
    /// add. Times come from BepInEx's own log lines ("Loading [Plugin]", "Chainloader ready"...), so nothing in the
    /// game or in other mods is changed; asset bundles are timed by read-only Harmony prefixes/finalizers (Bundles.cs).
    /// Memory is Windows' "commit" (private bytes) for the whole game: one mod's share is the change while its bundle
    /// loaded, which is approximate (other threads allocate at the same time).</summary>
    public static class Launch
    {
        public static bool On { get; private set; }
        static readonly Stopwatch clock = new Stopwatch();
        static double offset;          // seconds from process start to Start()
        static bool offsetKnown;
        static readonly object gate = new object();

        internal class MarkRec { public string What; public double At, Commit; }
        internal static readonly List<MarkRec> Marks = new List<MarkRec>();
        internal static readonly List<KeyValuePair<string, double>> Plugins = new List<KeyValuePair<string, double>>();
        static string openPlugin; static double openAt;
        internal static double PeakAtMenu = -1;
        static volatile bool menuSeen;

        // the longest pauses between two log lines before the main menu: the slow work happened after "Before"
        internal class Gap { public double Seconds, At; public string Before, After; }
        internal static readonly List<Gap> Gaps = new List<Gap>();
        static double lastLineAt = -1; static string lastLine;

        public static double Now => offset + clock.Elapsed.TotalSeconds;

        internal static void Start()
        {
            if (AppDomain.CurrentDomain.GetData("nine78.blamefinder.launch") != null) return;   // a second copy installed
            AppDomain.CurrentDomain.SetData("nine78.blamefinder.launch", "on");
            if (!SettingOn()) return;
            clock.Start();
            try { offset = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds; offsetKnown = offset > 0 && offset < 600; if (!offsetKnown) offset = 0; } catch { offset = 0; }
            On = true;
            Mark("Blame Finder's preloader started");
            try { Logger.Listeners.Add(new Listener()); } catch { /* no listener: the stages read from log lines are missing, the rest still works */ }
        }

        /// <summary>The plugin's setting "Launch time and memory" (Parts section), read from its config file because
        /// the preloader runs before the plugin can bind it. On unless the file says false.</summary>
        static bool SettingOn()
        {
            try
            {
                string cfg = Path.Combine(Paths.ConfigPath, "nine78.blamefinder.cfg");
                if (!File.Exists(cfg)) return true;
                foreach (var l in File.ReadAllLines(cfg))
                {
                    var t = l.Trim();
                    if (t.StartsWith("Launch time and memory", StringComparison.OrdinalIgnoreCase) && t.Contains("="))
                        return !t.Substring(t.IndexOf('=') + 1).Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { /* no readable cfg (a first launch): the default applies */ }
            return true;
        }

        /// <summary>Called by the plugin: "main menu", "in the ship (first time)"...</summary>
        public static void Mark(string what)
        {
            if (!On) return;
            var m = new MarkRec { What = what, At = Now, Commit = Memory.CommitMB() };
            lock (gate)
            {
                if (Marks.Any(x => x.What == what)) return;
                Marks.Add(m);
                if (what == "main menu") { menuSeen = true; PeakAtMenu = Memory.PeakCommitMB(); }
            }
        }

        class Listener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs e)
            {
                if (menuSeen) return;   // the launch is over: nothing below is needed any more
                try
                {
                    double now = Now;
                    string src = e.Source?.SourceName ?? "?";
                    string msg = e.Data?.ToString() ?? "";
                    string head = Head(msg);
                    lock (gate)
                    {
                        if (!menuSeen)
                        {
                            if (lastLineAt >= 0 && now - lastLineAt >= 0.25)
                            {
                                Gaps.Add(new Gap { Seconds = now - lastLineAt, At = lastLineAt, Before = lastLine, After = $"[{src}] {head}" });
                                if (Gaps.Count > 40) { Gaps.Sort((a, b) => b.Seconds.CompareTo(a.Seconds)); Gaps.RemoveRange(20, Gaps.Count - 20); }
                            }
                            lastLineAt = now; lastLine = $"[{src}] {head}";
                        }
                        if (src != "BepInEx") return;
                        if (msg.StartsWith("Loading [", StringComparison.Ordinal))
                        {
                            ClosePlugin(now);
                            int end = msg.LastIndexOf(']');
                            openPlugin = end > 9 ? msg.Substring(9, end - 9) : msg; openAt = now;
                        }
                        else if (msg.StartsWith("Chainloader startup complete", StringComparison.Ordinal)) ClosePlugin(now);
                    }
                    if (src != "BepInEx") return;
                    if (msg.StartsWith("Chainloader ready", StringComparison.Ordinal))
                    {
                        Mark("chainloader ready");
                        Bundles.Watch();   // Unity is up now, so its AssetBundle type can be patched safely
                    }
                    else if (msg.StartsWith("Chainloader startup complete", StringComparison.Ordinal)) Mark("plugins loaded");
                }
                catch { /* inside the log path: an error thrown here would be logged and come straight back */ }
            }

            public void Dispose() { }
        }

        static void ClosePlugin(double now)
        {
            if (openPlugin == null) return;
            Plugins.Add(new KeyValuePair<string, double>(openPlugin, now - openAt));
            openPlugin = null;
        }

        static string Head(string m)
        {
            int nl = m.IndexOf('\n');
            if (nl >= 0) m = m.Substring(0, nl);
            m = m.Trim();
            return m.Length > 90 ? m.Substring(0, 89) + "…" : m;
        }

        // ---------------- the report section (BlameFinder-report.txt) ----------------

        /// <summary>Plugin name + version as BepInEx logs it ("Terminal Api 1.5.6") -> its package folder, once plugins are loaded.</summary>
        static Dictionary<string, string> PackageOfPlugins()
        {
            var d = new Dictionary<string, string>();
            try
            {
                foreach (var info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
                {
                    var key = $"{info.Metadata.Name} {info.Metadata.Version}";
                    if (!d.ContainsKey(key)) d[key] = Bundles.FromPluginsPath(info.Location);
                }
            }
            catch { /* plugins that can't be listed are left out of the table */ }
            return d;
        }

        public static string Section()
        {
            var s = new StringBuilder();
            if (!On)
            {
                s.AppendLine("  Not measured: turned off in the settings (Parts > Launch time and memory), or a second copy of Blame Finder is installed.");
                return s.ToString();
            }
            List<MarkRec> marks; List<KeyValuePair<string, double>> plugins; List<Gap> gaps;
            lock (gate) { marks = Marks.OrderBy(m => m.At).ToList(); plugins = Plugins.ToList(); gaps = Gaps.OrderByDescending(g => g.Seconds).Take(10).ToList(); }
            s.AppendLine($"  Seconds {(offsetKnown ? "after the game process started" : "after Blame Finder's preloader started (process start time unknown)")}, with the game's memory then");
            s.AppendLine("  (commit: memory Windows has promised the game; running out of it crashes the game):");
            foreach (var m in marks) s.AppendLine($"    {m.At,7:0.0} s  {m.What,-36} {Mb(m.Commit)}");
            double peakNow = Memory.PeakCommitMB(), commitNow = Memory.CommitMB();
            if (PeakAtMenu > 0) s.AppendLine($"  Highest commit up to the main menu: {Mb(PeakAtMenu)}.");
            s.AppendLine($"  Highest commit so far: {Mb(peakNow)}; now {Mb(commitNow)}.");
            s.AppendLine();

            var pkg = PackageOfPlugins();
            double total = plugins.Sum(p => p.Value);
            s.AppendLine($"  Slowest plugins to load ({plugins.Count} plugins took {total:0.0} s in all). Each is the time from BepInEx's \"Loading [plugin]\"");
            s.AppendLine("  line to the next one: the plugin's Awake, including its Harmony patches. Work it does later (Start, coroutines) isn't in it.");
            foreach (var p in plugins.OrderByDescending(p => p.Value).Take(15))
                s.AppendLine($"    {p.Value,6:0.00} s  {p.Key}{(pkg.TryGetValue(p.Key, out var f) && f != null ? "  (" + f + ")" : "")}");
            s.AppendLine();

            Bundles.AppendSection(s);
            s.AppendLine();

            s.AppendLine("  Longest pauses in the log before the main menu (the slow work happened after the first line):");
            if (gaps.Count == 0) s.AppendLine("    none over 0.25 s");
            foreach (var g in gaps)
            {
                s.AppendLine($"    {g.Seconds,6:0.00} s at {g.At:0.0} s, after: {g.Before}");
                s.AppendLine($"              next line: {g.After}");
            }
            s.AppendLine($"  Blame Finder's own measuring took {Bundles.OverheadMs:0} ms.");
            return s.ToString();
        }

        /// <summary>One line for the log at the main menu.</summary>
        public static string Summary()
        {
            if (!On) return null;
            MarkRec menu; KeyValuePair<string, double> slowest;
            lock (gate) { menu = Marks.FirstOrDefault(m => m.What == "main menu"); slowest = Plugins.OrderByDescending(p => p.Value).FirstOrDefault(); }
            if (menu == null) return null;
            var heavy = Bundles.Heaviest();
            return $"Launch: main menu at {menu.At:0.0} s, commit {Mb(menu.Commit)} (highest {Mb(PeakAtMenu)}). " +
                   (slowest.Key != null ? $"Slowest plugin: {slowest.Key} ({slowest.Value:0.00} s). " : "") +
                   (heavy != null ? $"Most asset memory: {heavy}. " : "") + "Details in BepInEx/BlameFinder-report.txt.";
        }

        internal static string Mb(double mb) => mb < 0 ? "(not known)" : $"{mb:#,0} MB";
    }

    /// <summary>Windows' own memory numbers for this process (also works under Wine/Proton).</summary>
    internal static class Memory
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Counters
        {
            public uint cb, faults;
            public UIntPtr peakWs, ws, a, b, c, d, pagefile, peakPagefile, priv;
        }
        [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr h, out Counters c, uint size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        const double MB = 1048576.0;
        static bool broken;

        static bool Read(out Counters c)
        {
            c = default;
            if (broken) return false;
            try
            {
                c.cb = (uint)Marshal.SizeOf(typeof(Counters));
                if (GetProcessMemoryInfo(GetCurrentProcess(), out c, c.cb)) return true;
            }
            catch { /* not Windows: memory shows as not measured */ }
            broken = true;
            return false;
        }

        internal static double CommitMB() => Read(out var c) ? c.priv.ToUInt64() / MB : -1;
        internal static double PeakCommitMB() => Read(out var c) ? c.peakPagefile.ToUInt64() / MB : -1;
    }
}
