using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;

namespace BlameFinderMod
{
    /// <summary>BepInEx/BlameFinder-report.txt: plain text a player can paste into a bug report. Rewritten at most
    /// every few seconds while something new comes in, at most once a minute while known errors only repeat, and when
    /// the game closes.</summary>
    internal static class Report
    {
        internal static string FilePath => Path.Combine(Paths.BepInExRootPath, "BlameFinder-report.txt");
        static DateTime started = DateTime.Now;

        internal static void Write()
        {
            if (!Plugin.ReportOn) return;
            try
            {
                Errors.Dirty = false; Errors.Repeated = false;
                File.WriteAllText(FilePath, Build(), new UTF8Encoding(false));
            }
            catch (Exception e) { Plugin.Internal("report file", e); }
        }

        static string Build()
        {
            var s = new StringBuilder();
            var records = Errors.Snapshot().Where(r => r.Analysed).ToList();
            var counts = records.ToDictionary(r => r, Errors.CountOf);
            s.AppendLine($"Blame Finder {Plugin.Version} report");
            s.AppendLine($"Written {DateTime.Now:yyyy-MM-dd HH:mm:ss}, {Ago(DateTime.Now - started)} after the game started. Now: {Plugin.Phase}.");
            s.AppendLine($"Game version: {GameVersion ?? "not known yet"}. BepInEx plugins loaded: {ModIndex.PluginCount}.");
            s.AppendLine("Every distinct error since the game started, and the mod it most likely comes from. \"Most likely\" is a");
            s.AppendLine("best guess from the stack trace (the first mod code in it), so read the reason next to it. Repeats are counted, not listed.");
            s.AppendLine();

            // summary: per mod, most errors first
            var groups = records.GroupBy(r => r.Primary).Select(g => new { Mod = g.Key, Records = g.OrderByDescending(r => counts[r]).ToList(), Total = g.Sum(r => counts[r]) })
                .OrderBy(g => g.Mod == null ? 1 : 0).ThenByDescending(g => g.Total).ToList();
            s.AppendLine("SUMMARY");
            if (groups.Count == 0) s.AppendLine("  No errors so far.");
            foreach (var g in groups)
                s.AppendLine($"  {(g.Mod == null ? "No mod named" : g.Mod.ToString())}: {Plural(g.Records.Count, "distinct error")}, {Plural(g.Total, "time")}");
            s.AppendLine($"  In total: {Plural(Errors.Total, "error")} ({records.Count} distinct){(Errors.Overflow > 0 ? $"; {Errors.Overflow} more after the first {Errors.MaxDistinct} distinct ones weren't analysed" : "")}.");
            s.AppendLine();

            s.AppendLine("MISSING METHODS, FIELDS AND TYPES (startup scan)");
            if (!Plugin.ScanOn) s.AppendLine("  The scan is turned off in the settings.");
            else if (!MissingScan.Done) s.AppendLine("  Still running.");
            else
            {
                s.AppendLine($"  Checked {MissingScan.Files} DLLs in {MissingScan.Seconds:0.0} s{(MissingScan.Skipped > 0 ? $" ({MissingScan.Skipped} skipped: not .NET or unreadable)" : "")}{(MissingScan.Failure != null ? "; " + MissingScan.Failure : "")}.");
                List<MissingRef> found;
                lock (MissingScan.Found)
                {
                    found = MissingScan.Found.ToList();
                    if (MissingScan.LoadedFromElsewhere.Count > 0) s.AppendLine("  Checked as loaded, not as on disk (a preloader loads another copy): " + string.Join(", ", MissingScan.LoadedFromElsewhere) + ".");
                    if (MissingScan.LoadedFromMemory.Count > 0) s.AppendLine("  Not checked (loaded from memory as a different build than the file): " + string.Join(", ", MissingScan.LoadedFromMemory) + ".");
                }
                if (found.Count == 0) s.AppendLine("  Nothing missing: every installed mod only uses methods, fields and types this game and its installed mods have.");
                foreach (var g in found.GroupBy(f => f.Mod?.ToString() ?? f.File))
                {
                    s.AppendLine($"  {g.Key}:");
                    foreach (var f in g) s.AppendLine("    " + Plugin.MissingText(f, false));
                }
                if (found.Count > 0) s.AppendLine("  If that code runs, it fails with MissingMethodException, MissingFieldException or TypeLoadException. The mod needs an update for this game version.");
            }
            s.AppendLine();

            s.AppendLine("BAD DATA (left by one mod, often tripped over by another)");
            var problems = DataChecks.Problems();
            if (!Plugin.DataOn) s.AppendLine("  The checks are turned off in the settings.");
            else if (problems.Count == 0) s.AppendLine(DataChecks.Runs == 0 ? "  Not checked yet (checked when the ship loads)." : "  None found in the terminal, item list or moons' spawn lists.");
            foreach (var p in problems) s.AppendLine($"  {p.Line()} (found {p.FirstPhase})");
            s.AppendLine();

            s.AppendLine("LAUNCH TIME AND MEMORY");
            s.Append(LaunchLink.Section());
            s.AppendLine();

            s.AppendLine("LANDINGS (how long each landing took, step by step)");
            s.Append(Landing.Section());
            s.AppendLine();

            s.AppendLine("ERRORS BY MOD");
            int n = 0, lines = Plugin.StackLines;
            foreach (var g in groups)
            {
                s.AppendLine();
                s.AppendLine($"=== {(g.Mod == null ? "No mod named" : g.Mod.ToString())}: {Plural(g.Records.Count, "distinct error")}, {Plural(g.Total, "time")}");
                foreach (var r in g.Records)
                {
                    n++;
                    s.AppendLine($"[{n}] {r.Title}{(r.Where != null ? " in " + r.Where : "")}: {Plural(counts[r], "time")}, first seen {r.FirstPhase} at {r.FirstTime:HH:mm:ss}");
                    s.AppendLine($"    {r.Level} from {(r.Source == "Unity" ? "Unity's log" : "log source \"" + r.Source + "\"")}: {MessageHead(r.Message)}");
                    s.AppendLine($"    Why: {(r.Primary != null ? "most likely " + r.Primary.Short + ": " : "")}{r.Reason}");
                    if (r.LoggedBy != null && r.LoggedBy != r.Primary) s.AppendLine($"    Logged by: {r.LoggedBy}");
                    if (r.Also.Count > 0) s.AppendLine($"    Also in the stack: {string.Join(", ", r.Also.Select(m => m.ToString()))}");
                    foreach (var h in r.Hooks) s.AppendLine($"    Hooking {h}");
                    foreach (var p in r.Patchers) s.AppendLine($"    Mods patching {p}");
                    foreach (var h in r.Hints) s.AppendLine($"    Note: {h}");
                    var stack = StackLinesOf(r, lines);
                    if (stack.Count > 0)
                    {
                        s.AppendLine(r.StackCaptured ? "    Stack when it was logged (Unity gave none; Blame Finder took it):" : "    Stack:");
                        foreach (var l in stack) s.AppendLine("      " + l);
                        // 0.2.3: the frame the blame came from, when it's below the printed lines
                        if (r.Blamed != null && !stack.Contains(r.Blamed.Text))
                            s.AppendLine($"      ... ({r.Frames.IndexOf(r.Blamed) - stack.Count + 1} more) ...").AppendLine("      " + r.Blamed.Text + "   <- blamed");
                    }
                    else s.AppendLine("    Stack: none");
                }
            }
            s.AppendLine();

            s.AppendLine($"PLUGINS ({ModIndex.PluginCount})");
            foreach (var info in Chainloader.PluginInfos.Values.ToList().OrderBy(i => i.Metadata.Name, StringComparer.OrdinalIgnoreCase))
            {
                var id = ModIndex.ForSource(info.Metadata.GUID);
                s.AppendLine($"  {info.Metadata.Name} {info.Metadata.Version} ({info.Metadata.GUID}){(id?.Package != null ? " from " + id.Package + (id.PackageVersion != null ? " " + id.PackageVersion : "") : "")}");
            }
            return s.ToString();
        }

        static List<string> StackLinesOf(ErrorRecord r, int max)
        {
            if (!r.StackCaptured)
            {
                var raw = new List<string>();
                foreach (var l in r.Message.Split('\n')) { var t = l.Trim(); if (t.StartsWith("at ", StringComparison.Ordinal)) raw.Add(t); }
                foreach (var l in r.Stack.Split('\n')) { var t = l.Trim(); if (t.Length > 0) raw.Add(t); }
                return raw.Take(max).ToList();
            }
            return r.Frames.Take(max).Select(f => f.Text).ToList();
        }

        static string MessageHead(string m)
        {
            var lines = m.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith("at ", StringComparison.Ordinal)).Take(3).ToList();
            string head = string.Join(" / ", lines);
            return head.Length > 400 ? head.Substring(0, 399) + "…" : head;
        }

        /// <summary>Read in Update while the game runs (GameNetworkManager is gone by the time the game quits).</summary>
        internal static string GameVersion;

        static string Plural(int n, string what) => n == 1 ? "1 " + what : $"{n:#,0} {what}s";
        static string Ago(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{(int)t.TotalSeconds} s";
    }
}
