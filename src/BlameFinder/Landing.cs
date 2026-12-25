using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BlameFinderMod
{
    /// <summary>Times each landing, step by step, so "why does landing take so long?" has an answer: lever pulled, moon
    /// scene loaded, every player loaded (host), dungeon generation, navmesh bake, level ready (scrap, hazards), the ship's
    /// door sequence and "landed". Also keeps the longest frames during the landing (the game froze that long) with the
    /// last log line before each, whose source is often the mod doing the slow work, and lists the mods patching each step.
    /// Read-only: prefixes and postfixes that only note the time (Harmony ID nine78.blamefinder.landing). Each player's
    /// game measures its own landing; nothing is sent.</summary>
    internal static class Landing
    {
        const int Kept = 5;            // landings in the report
        const float HitchSeconds = 0.25f;
        const int KeptHitches = 12;    // longest freezes kept per landing

        internal class Step { public string What; public double At; public long Memory; }
        internal class Hitch { public double Seconds, At; public string After, Line, Source; }
        internal class Run
        {
            public string Moon, Interior; public int Seed; public DateTime Started; public bool Host, Done;
            public readonly List<Step> Steps = new List<Step>();
            public readonly List<Hitch> Hitches = new List<Hitch>();
            public double Total => Steps.Count < 2 ? 0 : Steps[Steps.Count - 1].At - Steps[0].At;
        }

        static readonly Stopwatch clock = Stopwatch.StartNew();
        static readonly List<Run> runs = new List<Run>();
        static Run current;
        static volatile string lastLine, lastSource;
        static readonly Dictionary<string, List<string>> patchers = new Dictionary<string, List<string>>();
        internal static bool On;

        // (type, method, step name, prefix?) in landing order
        static readonly (Type type, string method, string step, bool before)[] Points =
        {
            (typeof(StartOfRound), "StartGame", "lever pulled", true),
            (typeof(RoundManager), "LoadNewLevel", "every player loaded the moon (host)", true),
            (typeof(RoundManager), "GenerateNewFloor", "dungeon generation started", true),
            (typeof(RoundManager), "FinishGeneratingLevel", "dungeon generated", true),
            (typeof(RoundManager), "BakeDunGenNavMesh", "navmesh bake started", true),
            (typeof(RoundManager), "BakeDunGenNavMesh", "navmesh baked", false),
            (typeof(RoundManager), "FinishGeneratingLevel", "dungeon set up (lights, weather, outside hazards)", false),
            (typeof(RoundManager), "FinishGeneratingNewLevelClientRpc", "level ready (scrap, enemies' vents, props)", true),
            (typeof(StartOfRound), "OnShipLandedMiscEvents", "landed (lever usable)", true),
        };

        // The door sequence (StartOfRound.openingDoorsSequence) can't be patched: the game starts it from
        // FinishGeneratingNewLevelClientRpc, and the iterator method is so small that Mono inlines it there (a postfix on it
        // never ran, 2026-12-07). Its own event StartedLandingShip fires 1 s into it; from there the game waits 20 s on purpose
        // (0.2 + 0.05 + 0.8 + 5 + 10 + 4 s of WaitForSeconds: doors, planet card, clock).
        const string Doors = "doors opening (the game waits 20 s from here on purpose)";
        static StartOfRound subscribed;

        internal static void Start(Harmony harmony)
        {
            On = true;
            int patched = 0;
            foreach (var p in Points)
            {
                try
                {
                    var m = AccessTools.DeclaredMethod(p.type, p.method);
                    if (m == null) { Plugin.Log.LogInfo($"Landing times: {p.type.Name}.{p.method} wasn't found; that step isn't timed."); continue; }
                    var hm = new HarmonyMethod(typeof(Landing), p.before ? nameof(Before) : nameof(After)) { priority = p.before ? Priority.First : Priority.Last };
                    if (p.before) harmony.Patch(m, prefix: hm); else harmony.Patch(m, postfix: hm);
                    patched++;
                }
                catch (Exception e) { Plugin.Internal("landing timer (" + p.method + ")", e); }
            }
            SceneManager.sceneLoaded += (s, mode) =>
            {
                try
                {
                    var r = StartOfRound.Instance;
                    if (r != null && r.currentLevel != null && s.name == r.currentLevel.sceneName) Mark("moon scene loaded");
                }
                catch { /* the round went away while the scene loaded: this step is left out of the timing */ }
            };
            try { BepInEx.Logging.Logger.Listeners.Add(new LastLine()); } catch { /* no listener: freezes are listed without their last log line */ }
            Plugin.Log.LogInfo($"Landing times: {patched} game steps timed (read only).");
        }

        // Harmony passes __originalMethod; the step comes from the table (two steps can share a method: before/after)
        static void Before(System.Reflection.MethodBase __originalMethod) => FromPatch(__originalMethod, true);
        static void After(System.Reflection.MethodBase __originalMethod) => FromPatch(__originalMethod, false);

        static void FromPatch(System.Reflection.MethodBase m, bool before)
        {
            try
            {
                foreach (var p in Points)
                    if (p.before == before && p.method == m.Name && p.type == m.DeclaringType)
                    {
                        if (p.method == "StartGame")
                        {
                            var r = StartOfRound.Instance;
                            if (r == null || !r.IsServer || !r.inShipPhase) return;   // the game ignores this call too
                            Finish("lever pulled again before landing finished");
                            Begin(true);
                        }
                        Mark(p.step);
                        if (p.method == "OnShipLandedMiscEvents") Finish(null);
                        return;
                    }
            }
            catch (Exception e) { Plugin.Internal("landing timer", e); }
        }

        static void Begin(bool host)
        {
            var r = StartOfRound.Instance;
            current = new Run { Started = DateTime.Now, Host = host, Moon = r?.currentLevel?.PlanetName ?? "?" };
            lock (runs) { runs.Add(current); if (runs.Count > Kept) runs.RemoveAt(0); }
        }

        static void Mark(string what)
        {
            if (current == null || current.Done)
            {
                if (what == "landed (lever usable)") return;   // not seen from the start (Blame Finder turned on mid-landing)
                Begin(StartOfRound.Instance != null && StartOfRound.Instance.IsServer);
            }
            if (current.Steps.Any(s => s.What == what)) return;   // ClientRpcs run twice on the host (send, then execute)
            long mem = Commit();
            current.Steps.Add(new Step { What = what, At = clock.Elapsed.TotalSeconds, Memory = mem });
            if (!patchers.ContainsKey(what))
                foreach (var p in Points)
                    if (p.step == what) { try { patchers[what] = Patches.Of(p.type.FullName, p.method); } catch { /* the patchers of this step stay unlisted */ } break; }
        }

        static void Finish(string why)
        {
            var run = current;
            if (run == null || run.Done) return;
            run.Done = true;
            try
            {
                var r = StartOfRound.Instance;
                run.Seed = r != null ? r.randomMapSeed : 0;
                run.Interior = InteriorName();
                if (why != null) run.Steps.Add(new Step { What = why, At = clock.Elapsed.TotalSeconds });
                Plugin.Log.LogInfo(Summary(run));
            }
            catch (Exception e) { Plugin.Internal("landing summary", e); }
            Errors.Dirty = true;
        }

        static string InteriorName()
        {
            try
            {
                // by reflection: DunGen's types are in DunGen.dll, which this mod doesn't reference
                var rm = RoundManager.Instance;
                if (rm == null) return null;
                var flow = Member(Member(Member(rm, "dungeonGenerator"), "Generator"), "DungeonFlow") as UnityEngine.Object;
                return flow != null ? flow.name : null;
            }
            catch { return null; }
        }

        /// <summary>Windows' commit (private bytes) for the game, as the launch timer reads it; 0 if not known.
        /// (Process.PrivateMemorySize64 is always 0 under Unity's Mono.)</summary>
        static long Commit()
        {
            try
            {
                var c = new Counters { cb = (uint)Marshal.SizeOf(typeof(Counters)) };
                return GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb) ? (long)c.priv.ToUInt64() : 0;
            }
            catch { return 0; }
        }
        [StructLayout(LayoutKind.Sequential)]
        struct Counters { public uint cb, faults; public UIntPtr peakWs, ws, a, b, c, d, pagefile, peakPagefile, priv; }
        [DllImport("psapi.dll")] static extern bool GetProcessMemoryInfo(IntPtr h, ref Counters c, uint size);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

        /// <summary>A field or property by name (DunGen has both kinds), or null.</summary>
        internal static object Member(object o, string name)
        {
            if (o == null) return null;
            var t = o.GetType();
            var f = AccessTools.Field(t, name);
            if (f != null) return f.GetValue(o);
            var p = AccessTools.Property(t, name);
            return p != null ? p.GetValue(o, null) : null;
        }

        /// <summary>Called every frame by the Runner: a frame much longer than usual during a landing is a freeze.</summary>
        internal static void Frame()
        {
            var sor = StartOfRound.Instance;
            if (sor != null && sor != subscribed)
            {
                subscribed = sor;
                try { sor.StartedLandingShip += () => { try { Mark(Doors); } catch { /* timing only: never throw into the game's own event */ } }; } catch (Exception e) { Plugin.Internal("landing timer (doors)", e); }
            }
            var run = current;
            if (run == null || run.Done) return;
            float dt = Time.unscaledDeltaTime;
            if (dt < HitchSeconds) return;
            var h = new Hitch { Seconds = dt, At = clock.Elapsed.TotalSeconds, After = run.Steps.Count > 0 ? run.Steps[run.Steps.Count - 1].What : "?", Line = lastLine, Source = lastSource };
            run.Hitches.Add(h);
            if (run.Hitches.Count > KeptHitches) run.Hitches.Remove(run.Hitches.OrderBy(x => x.Seconds).First());
        }

        static string Summary(Run run)
        {
            var s = new StringBuilder($"Landing on {run.Moon}{(run.Interior != null ? " (" + run.Interior + ")" : "")} took {run.Total:0.0} s:");
            for (int i = 1; i < run.Steps.Count; i++) s.Append($" {run.Steps[i].What} +{run.Steps[i].At - run.Steps[i - 1].At:0.0} s;");
            var top = run.Hitches.OrderByDescending(h => h.Seconds).FirstOrDefault();
            if (top != null) s.Append($" longest freeze {top.Seconds:0.0} s after \"{top.After}\"{(top.Source != null ? ", last log line from " + top.Source : "")}.");
            s.Append(" Details: BlameFinder-report.txt, LANDINGS.");
            return s.ToString();
        }

        internal static string Section()
        {
            if (!On) return "  Turned off in the settings (Parts > Landing times).\n";
            List<Run> list;
            lock (runs) list = runs.ToList();
            if (list.Count == 0) return "  No landing yet.\n";
            var s = new StringBuilder();
            s.AppendLine($"  The last {list.Count} landing(s), oldest first. Each step: time since the step before (and since the lever), game memory.");
            s.AppendLine("  From \"doors opening\" to \"landed\" the game waits 20 s on purpose (door animation, planet card); the rest is loading.");
            foreach (var run in list)
            {
                s.AppendLine();
                s.AppendLine($"  {run.Started:HH:mm:ss} {run.Moon}{(run.Interior != null ? ", interior " + run.Interior : "")}{(run.Seed != 0 ? ", seed " + run.Seed : "")}{(run.Host ? ", as host" : ", as guest")}: {(run.Done ? run.Total.ToString("0.0") + " s" : "still landing")}");
                double t0 = run.Steps.Count > 0 ? run.Steps[0].At : 0;
                for (int i = 0; i < run.Steps.Count; i++)
                {
                    var st = run.Steps[i];
                    string gap = i == 0 ? "" : $"+{st.At - run.Steps[i - 1].At,6:0.0} s";
                    s.AppendLine($"    {gap,9}  ({st.At - t0,5:0.0} s)  {st.What}{(st.Memory > 0 ? $"  [{st.Memory / 1048576.0 / 1024:0.00} GB]" : "")}");
                }
                if (run.Hitches.Count > 0)
                {
                    s.AppendLine($"    Longest freezes (frames over {HitchSeconds:0.00} s):");
                    foreach (var h in run.Hitches.OrderByDescending(x => x.Seconds).Take(6))
                        s.AppendLine($"      {h.Seconds,5:0.0} s at {h.At - t0:0.0} s, after \"{h.After}\"; last log line before it: {(h.Source != null ? "[" + h.Source + "] " : "")}{Cut(h.Line)}");
                }
            }
            var named = patchers.Where(kv => kv.Value.Count > 0).ToList();
            if (named.Count > 0)
            {
                s.AppendLine();
                s.AppendLine("  Mods patching these steps (their code runs inside that step's time):");
                foreach (var kv in named) s.AppendLine($"    {kv.Key}: {string.Join(", ", kv.Value)}");
            }
            return s.ToString();
        }

        static string Cut(string line)
        {
            if (string.IsNullOrEmpty(line)) return "(none)";
            line = line.Replace("\r", "").Replace("\n", " ");
            return line.Length > 160 ? line.Substring(0, 160) + "..." : line;
        }

        /// <summary>Remembers the last log line (any level) during a landing, for the freeze list.</summary>
        sealed class LastLine : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs e)
            {
                var run = current;
                if (run == null || run.Done) return;
                if (e.Source == null || e.Source == Plugin.Log) return;   // our own lines (an error's blame line) say nothing about the freeze
                try { lastSource = e.Source.SourceName; lastLine = e.Data?.ToString(); } catch { /* inside the log path: an error thrown here would be logged and come straight back */ }
            }
            public void Dispose() { }
        }
    }
}
