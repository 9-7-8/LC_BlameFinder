using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace BlameFinderMod
{
    /// <summary>One distinct error (same kind, same first line, same first stack lines), however often it happened.</summary>
    internal sealed class ErrorRecord
    {
        internal string Key, Level, Source, Message, Stack;
        internal StackTrace Captured;
        internal int Count = 1;
        internal string FirstPhase;
        internal DateTime FirstTime;
        internal float FirstSeconds;

        // filled in on the main thread
        internal bool Analysed, Logged;
        internal List<Frame> Frames = new List<Frame>();
        /// <summary>The frame the blame came from (null if none): the report always shows it, even below the printed lines.</summary>
        internal Frame Blamed;
        internal bool StackCaptured, WaitsForScan;
        internal string Title, Where, Reason;
        internal ModId Primary, LoggedBy;
        internal List<ModId> Also = new List<ModId>();
        internal List<string> Patchers = new List<string>();   // "GameNetworkManager.SaveGameValues: ReservedItemSlotCore (postfix), ..."
        internal List<string> Hooks = new List<string>();      // "Terminal.Start: DawnLib"
        internal List<string> Hints = new List<string>();
    }

    /// <summary>Collects every error, exception and assert from Unity's log and every Error/Fatal from BepInEx's log
    /// sources. The handlers only count and queue (cheap, never throw, never log); the main thread works out the blame.
    /// Nothing is ever removed from or changed in the log: Blame Finder only adds its own Warning lines.</summary>
    internal static class Errors
    {
        internal const int MaxDistinct = 2000;
        /// <summary>How many stack frames of an error are looked at.</summary>
        const int MaxFrames = 60;
        /// <summary>A blamed frame this deep under an unnamed hook gets a note that it may only have started things.</summary>
        const int FarDownFrames = 6;
        static readonly Dictionary<string, ErrorRecord> byKey = new Dictionary<string, ErrorRecord>();
        static readonly List<ErrorRecord> all = new List<ErrorRecord>();
        static readonly ConcurrentQueue<ErrorRecord> fresh = new ConcurrentQueue<ErrorRecord>();
        static readonly List<ErrorRecord> waiting = new List<ErrorRecord>();
        [ThreadStatic] static bool busy;
        internal static int Total, Overflow;
        /// <summary>The report has something new to show (an error, a blame, a section) and should be written soon.</summary>
        internal static volatile bool Dirty;
        /// <summary>Only counts of known errors changed since the report was written: that can wait.</summary>
        internal static volatile bool Repeated;
        // Exact repeats, found by a hash of everything that was logged, so that a mod logging the same error every frame
        // doesn't cost a key each time. (Two different errors would need the same 64-bit hash and the same length to be
        // counted as one.) Emptied when full: errors whose text keeps changing would otherwise fill it.
        const int MaxExact = 4096;
        static readonly Dictionary<ulong, (ErrorRecord record, int length)> exact = new Dictionary<ulong, (ErrorRecord, int)>();
        static readonly Stopwatch clock = Stopwatch.StartNew();
        static readonly Regex Digits = new Regex(@"\d+", RegexOptions.Compiled);
        static readonly Regex ExceptionName = new Regex(@"\b([A-Z]\w*(Exception|Error))\b(?=[:\s]|$)", RegexOptions.Compiled);

        internal static void OnUnityLog(string message, string stack, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert) return;
            if (busy) return;
            busy = true;
            try { Add(type.ToString(), "Unity", message, stack); }
            catch { /* inside the log path: an error thrown here would be logged and come straight back */ }
            finally { busy = false; }
        }

        /// <summary>BepInEx log events: errors a plugin logs through its own ManualLogSource. Unity's own log comes to
        /// us directly (with its stack), so BepInEx's copy of it ("Unity Log") is skipped, and so is our own source.</summary>
        internal sealed class Listener : ILogListener
        {
            public void LogEvent(object sender, LogEventArgs e)
            {
                if ((e.Level & (LogLevel.Error | LogLevel.Fatal)) == 0) return;
                if (busy) return;
                busy = true;
                try
                {
                    var src = e.Source;
                    if (src == null || src is UnityLogSource || src == Plugin.Log || src.SourceName == "Unity Log") return;
                    Add(e.Level.ToString(), src.SourceName, e.Data?.ToString() ?? "", null);
                }
                catch { /* inside the log path: an error thrown here would be logged and come straight back */ }
                finally { busy = false; }
            }

            public void Dispose() { }
        }

        /// <summary>Errors logged before our Awake, kept by the preloader (BlameFinder.Preloader, Early.cs) with the stack
        /// it took when they were logged. BepInEx's copy of Unity's log ("Unity Log") loses the log type: exceptions are
        /// the ones with "Stack trace:" added.</summary>
        internal static void AddEarly(string level, string source, string message, StackTrace captured, DateTime time)
        {
            message = message ?? "";
            string stack = "";
            if (source == "Unity Log")
            {
                source = "Unity";
                const string mark = "\nStack trace:\n";
                int i = message.IndexOf(mark, StringComparison.Ordinal);
                if (i >= 0) { stack = message.Substring(i + mark.Length); message = message.Substring(0, i); level = "Exception"; }
            }
            Add(level, source, message, stack, "starting up, before Blame Finder loaded", captured ?? NoStack, time);
        }
        static readonly StackTrace NoStack = new StackTrace(0, false);

        static void Add(string level, string source, string message, string stack, string phase = null, StackTrace captured = null, DateTime? time = null)
        {
            message = message ?? ""; stack = stack ?? "";
            ulong hash = Hash(level, source, message, stack);
            int length = message.Length + stack.Length;
            lock (byKey)
                if (exact.TryGetValue(hash, out var same) && same.length == length) { Total++; same.record.Count++; Repeated = true; return; }
            string first = FirstLine(message);
            string key = level + "|" + source + "|" + Digits.Replace(Cap(first, 300), "#") + "|" + Cap(stack, 400) + "|" + Cap(AtLines(message), 400);
            ErrorRecord r;
            lock (byKey)
            {
                Total++;
                bool known = byKey.TryGetValue(key, out r);
                if (!known && byKey.Count >= MaxDistinct) { Overflow++; return; }
                if (!known)
                {
                    r = new ErrorRecord { Key = key, Level = level, Source = source, Message = Cap(message, 4000), Stack = Cap(stack, 8000), FirstPhase = phase ?? Plugin.Phase, FirstTime = time ?? DateTime.Now, FirstSeconds = (float)clock.Elapsed.TotalSeconds };
                    byKey[key] = r;
                    all.Add(r);
                }
                if (exact.Count >= MaxExact) exact.Clear();
                exact[hash] = (r, length);
                if (known) { r.Count++; Repeated = true; return; }
            }
            // No stack from Unity or the mod: take one now, while we're still inside the call that logged it.
            if (stack.Trim().Length == 0 && AtLines(message).Length == 0 && Plugin.CaptureStacks)
                try { r.Captured = captured == NoStack ? null : captured ?? new StackTrace(1, false); } catch { /* no stack can be taken: the error is still counted, and blamed by who logged it */ }
            fresh.Enqueue(r);
            Dirty = true;
        }

        static ulong Hash(string level, string source, string message, string stack)
        {
            ulong h = 14695981039346656037UL;   // FNV-1a
            foreach (char c in level) { h ^= c; h *= 1099511628211UL; }
            h *= 1099511628211UL;
            foreach (char c in source) { h ^= c; h *= 1099511628211UL; }
            h *= 1099511628211UL;
            foreach (char c in message) { h ^= c; h *= 1099511628211UL; }
            h *= 1099511628211UL;
            foreach (char c in stack) { h ^= c; h *= 1099511628211UL; }
            return h;
        }

        /// <summary>The text up to the end of its first <paramref name="max"/> lines that aren't blank.</summary>
        static string FirstLines(string s, int max)
        {
            int lines = 0; bool blank = true;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] != '\n') { if (!char.IsWhiteSpace(s[i])) blank = false; continue; }
                if (!blank && ++lines == max) return s.Substring(0, i);
                blank = true;
            }
            return s;
        }

        static string FirstLine(string s) { int i = s.IndexOf('\n'); return (i >= 0 ? s.Substring(0, i) : s).Trim(); }
        static string Cap(string s, int n) => s.Length <= n ? s : s.Substring(0, n);
        static string AtLines(string message)
        {
            int i = message.IndexOf("\n", StringComparison.Ordinal);
            if (i < 0) return "";
            int at = message.IndexOf(" at ", i, StringComparison.Ordinal);
            return at < 0 ? "" : message.Substring(at);
        }

        internal static List<ErrorRecord> Snapshot() { lock (byKey) return all.ToList(); }
        internal static int CountOf(ErrorRecord r) { lock (byKey) return r.Count; }

        /// <summary>Main thread: works out the blame for new errors and writes one Warning line for each.</summary>
        internal static void Process(int budget)
        {
            while (budget-- > 0 && fresh.TryDequeue(out var r))
            {
                try { Analyse(r); }
                catch (Exception e) { r.Reason = "Blame Finder couldn't read this one (" + e.GetType().Name + ")"; r.Analysed = true; }
                if (r.WaitsForScan && !MissingScan.Done) { waiting.Add(r); continue; }
                Log(r);
            }
            if (waiting.Count > 0 && MissingScan.Done)
            {
                foreach (var r in waiting) { try { Blame(r); } catch { /* one blame that fails must not stop the others; the error is still listed */ } Log(r); }
                waiting.Clear();
            }
        }

        /// <summary>The game is closing before the scan finished: log what's waiting for it anyway.</summary>
        internal static void FlushWaiting()
        {
            foreach (var r in waiting) { try { Blame(r); } catch { /* one blame that fails must not stop the others; the error is still listed */ } Log(r); }
            waiting.Clear();
        }

        static void Log(ErrorRecord r)
        {
            if (r.Logged) return;
            r.Logged = true;
            Dirty = true;
            if (Plugin.LogLines) Plugin.Log.LogWarning(Line(r));
        }

        internal static string Line(ErrorRecord r)
        {
            var s = new System.Text.StringBuilder();
            s.Append(r.Title);
            if (r.Where != null) s.Append(" in ").Append(r.Where);
            s.Append(" (first seen ").Append(r.FirstPhase).Append("): ");
            s.Append(r.Primary != null ? "most likely " + r.Primary + ", " + r.Reason : r.Reason);
            if (r.LoggedBy != null && r.LoggedBy != r.Primary) s.Append("; logged by ").Append(r.LoggedBy);
            if (r.Also.Count > 0) s.Append("; also in the stack: ").Append(string.Join(", ", r.Also.Select(m => m.ToString())));
            foreach (var h in r.Hooks) s.Append("; hooking ").Append(h);
            foreach (var p in r.Patchers) s.Append("; mods patching ").Append(p);
            foreach (var h in r.Hints) s.Append("; ").Append(h);
            s.Append(". Full list: BepInEx/BlameFinder-report.txt");
            return s.ToString();
        }

        static void Analyse(ErrorRecord r)
        {
            r.Analysed = true;
            var m = ExceptionName.Match(r.Message);
            r.Title = m.Success ? m.Groups[1].Value : Shorten(FirstLine(r.Message), 90);
            if (r.Title.Length == 0) r.Title = "(empty " + r.Level + ")";
            r.Frames = Frames.FromText(r.Message, r.Stack, MaxFrames);
            if (r.Frames.Count == 0 && r.Captured != null) { r.Frames = Frames.FromCaptured(r.Captured, MaxFrames); r.StackCaptured = r.Frames.Count > 0; }
            r.Captured = null;
            r.Stack = FirstLines(r.Stack, Plugin.MaxStackLines);   // the frames are read; the report never prints more lines than this
            if (r.Source != "Unity") r.LoggedBy = ModIndex.ForSource(r.Source);
            r.WaitsForScan = MissingScan.Key(r.Message) != null && Plugin.ScanOn;
            Blame(r);
        }

        static readonly System.Text.RegularExpressions.Regex ReadAccess = new System.Text.RegularExpressions.Regex(@"Source mesh (.+?) does not allow read access");

        /// <summary>A mod frame that only runs the game's coroutine: its method is a MoveNext (or a yield/coroutine wrapper),
        /// every frame above it is the game's, Unity's or BepInEx's, and one of those is a game coroutine's MoveNext.</summary>
        static bool IsCoroutineDriver(List<Frame> frames, Frame f)
        {
            int at = frames.IndexOf(f);
            if (at <= 0) return false;
            var name = (f.MethodName ?? "") + " " + (f.TypeName ?? "");
            bool wrapper = f.MethodName == "MoveNext" || System.Text.RegularExpressions.Regex.IsMatch(name, "yield|coroutine|enumerat", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (!wrapper) return false;
            bool gameCoroutine = false;
            for (int i = 0; i < at; i++)
            {
                var g = frames[i];
                if (g.Kind == CodeKind.Mod) return false;
                if ((g.Kind == CodeKind.Game || g.Target != null) && ((g.MethodName == "MoveNext" && (g.TypeName ?? "").Contains("+<")) || (g.TargetMethod ?? "").Contains("MoveNext") || (g.TargetType ?? "").Contains("+<")))
                    gameCoroutine = true;
            }
            // a wrapper named for what it is (a yield or coroutine wrapper) counts even if the game's coroutine frame was lost
            return gameCoroutine || System.Text.RegularExpressions.Regex.IsMatch(name, "yield|coroutine", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>"on interior X, moon Y" from the game's state now (main thread), or "" when there's no round.</summary>
        static string WhereNow()
        {
            string flow = null, moon = null;
            try { flow = (Landing.Member(Landing.Member(Landing.Member(RoundManager.Instance, "dungeonGenerator"), "Generator"), "DungeonFlow") as UnityEngine.Object)?.name; } catch { /* no round, or a mod replaced the generator: the interior is left out */ }
            try { moon = StartOfRound.Instance?.currentLevel?.PlanetName; } catch { /* no round: the moon is left out */ }
            if (flow == null && moon == null) return "outside a round";
            return "on " + (flow != null ? "interior " + flow : "an unknown interior") + (moon != null ? ", moon " + moon : "");
        }

        static void Blame(ErrorRecord r)
        {
            r.Also.Clear(); r.Patchers.Clear(); r.Hooks.Clear(); r.Hints.Clear(); r.Blamed = null;
            // A mod frame that only drives the game's own coroutine (a wrapper's MoveNext, with nothing but game code
            // above it) didn't cause what the game's code did; it's named, not blamed
            var drivers = r.Frames.Where(f => f.Kind == CodeKind.Mod && f.Mod != null && IsCoroutineDriver(r.Frames, f)).ToList();
            var mods = r.Frames.Where(f => f.Kind == CodeKind.Mod && f.Mod != null && !drivers.Contains(f)).Select(f => f.Mod).Distinct().ToList();
            var game = r.Frames.FirstOrDefault(f => f.Kind == CodeKind.Game || f.Target != null);
            r.Where = game == null ? null : game.Target ?? game.Where;

            // Missing members: Mono throws these while compiling the CALLING method, so the stack (often empty) isn't
            // where the bad call is. The startup scan knows which mods call that member.
            var missing = MissingScan.Match(r.Message);
            if (missing.Count > 0)
            {
                r.Primary = missing[0].Mod;
                r.Reason = $"it calls {missing[0].Member}, which this game version doesn't have (startup scan)";
                r.Also.AddRange(missing.Skip(1).Select(x => x.Mod).Concat(mods).Where(x => x != r.Primary).Distinct());
            }
            else if (mods.Count > 0)
            {
                r.Primary = mods[0];
                r.Blamed = r.Frames.First(f => f.Kind == CodeKind.Mod && f.Mod == mods[0]);
                int at = r.Frames.IndexOf(r.Blamed);
                r.Reason = (r.StackCaptured ? "first mod code in the stack when it was logged" : "first mod code in the stack") + $" (frame {at + 1}: {r.Blamed.Where})";
                r.Also.AddRange(mods.Skip(1));
                // A mod far down the stack, under a hook or patched copy nobody could be named for, is more likely
                // just the code that started this (a coroutine driving the game), not the cause
                if (at >= FarDownFrames)
                {
                    var unnamed = r.Frames.Take(at).FirstOrDefault(f => (f.IsMonoModHook || f.HookOf != null) && f.Mod == null);
                    if (unnamed != null)
                        r.Hints.Add($"{r.Blamed.Mod?.Short ?? "that mod"} is {at + 1} frames down; a MonoMod hook above it ({unnamed.Text.Trim()}) belongs to a mod Blame Finder couldn't name, which may be the real cause");
                }
            }
            else if (ReadAccess.IsMatch(r.Message ?? ""))
            {
                // Unity's navmesh bake can't read a mesh: the mesh's import settings (in the interior or moon that
                // ships it), not code. Name the interior and moon it happened on.
                r.Primary = null;
                var mesh = ReadAccess.Match(r.Message).Groups[1].Value;
                r.Reason = $"no single mod: Unity's navmesh build can't read the mesh \"{mesh}\" (it wasn't imported with Read/Write on), {WhereNow()}; whoever made that interior or moon ships the mesh";
            }
            else if (r.LoggedBy != null)
            {
                r.Primary = r.LoggedBy;
                r.Reason = "it logged this error (no mod code in the stack)";
            }
            else
            {
                r.Primary = null;
                r.Reason = r.Frames.Count == 0
                    ? (r.WaitsForScan && MissingScan.Done ? "no stack trace, and the startup scan found no mod calling it" : "no stack trace, so no code to blame")
                    : "no mod code in the stack (only the game, Unity or BepInEx)";
                if (r.Source != "Unity") r.Reason += $" (log source \"{r.Source}\", not matched to a plugin)";
            }

            foreach (var d in drivers.GroupBy(f => f.Mod).Select(g => g.First()))
                r.Hints.Add($"{d.Mod.Short} is in the stack only as the wrapper running the game's own coroutine (frame {r.Frames.IndexOf(d) + 1}: {d.Where}), so it isn't blamed");
            if (ReadAccess.IsMatch(r.Message ?? "") && r.Primary != null) r.Hints.Add("the mesh it names can't be read by the navmesh build, " + WhereNow());

            // Harmony: every mod patching the game methods in this stack
            foreach (var f in r.Frames.Where(f => f.IsHarmonyCopy).GroupBy(f => f.Target).Select(g => g.First()).Take(4))
            {
                var list = Patches.Of(f.TargetType, f.TargetMethod);
                if (list.Count > 0) r.Patchers.Add(f.Target + ": " + string.Join(", ", list));
            }
            // MonoMod/HookGen: hook methods are mod code (already in the stack); name them per hooked method
            foreach (var g in r.Frames.Where(f => f.HookOf != null && f.Mod != null).GroupBy(f => f.HookOf))
                r.Hooks.Add(g.Key + " in this stack: " + string.Join(", ", g.Select(f => f.Mod.Short).Distinct()));

            foreach (var p in DataChecks.Problems())
                if (p.Culprit != null && p.Culprit != r.Primary && r.Frames.Any(f => p.Related(f)))
                {
                    string hint = $"the {p.Area} check found bad data from {p.Culprit.Short}, which may be the real cause";
                    if (!r.Hints.Contains(hint)) r.Hints.Add(hint);
                }
        }

        internal static void Reblame()
        {
            foreach (var r in Snapshot()) if (r.Analysed) try { Blame(r); } catch { /* one blame that fails must not stop the others; the record keeps its earlier blame */ }
            Dirty = true;
        }

        static string Shorten(string s, int n) => s.Length <= n ? s : s.Substring(0, n - 1) + "…";
    }

    /// <summary>Harmony's own record of who patches a method (prefix, postfix, transpiler, finalizer).</summary>
    internal static class Patches
    {
        static Dictionary<string, Type> shortNames;

        internal static List<string> Of(string typeName, string method)
        {
            var result = new List<string>();
            var t = ModIndex.GetType(typeName) ?? ByShortName(typeName);
            if (t == null) return result;
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
            IEnumerable<MethodBase> methods = method == ".ctor" || method == ".cctor"
                ? t.GetConstructors(all).Cast<MethodBase>()
                : t.GetMethods(all).Where(m => m.Name == method).Cast<MethodBase>();
            foreach (var m in methods)
            {
                HarmonyLib.Patches info = null;
                try { info = Harmony.GetPatchInfo(m); } catch { /* Harmony can't say for this method: it is listed without patchers */ }
                if (info == null) continue;
                Add(result, info.Prefixes, "prefix");
                Add(result, info.Postfixes, "postfix");
                Add(result, info.Transpilers, "transpiler");
                Add(result, info.Finalizers, "finalizer");
                Add(result, info.ILManipulators, "IL manipulator");
            }
            return result.Distinct().ToList();
        }

        static void Add(List<string> into, IEnumerable<Patch> patches, string kind)
        {
            if (patches == null) return;
            foreach (var p in patches)
            {
                if (p.owner == Plugin.Guid || (p.owner ?? "").StartsWith(Plugin.Guid + ".", StringComparison.Ordinal)) continue;   // our own read-only patches (GameVersion.cs, the preloader's launch timer)
                ModId mod = null;
                try { mod = ModIndex.ForAssembly(p.PatchMethod?.DeclaringType?.Assembly); } catch { /* the patch can't be traced to a mod: handled below as unknown */ }
                into.Add((mod?.Short ?? "Harmony ID " + p.owner) + " (" + kind + ")");
            }
        }

        /// <summary>Harmony names its copies "DMD&lt;Type::Method&gt;" with or without the namespace.</summary>
        static Type ByShortName(string name)
        {
            if (shortNames == null)
            {
                shortNames = new Dictionary<string, Type>();
                var game = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp");
                Type[] types;
                try { types = game?.GetTypes() ?? new Type[0]; } catch (ReflectionTypeLoadException e) { types = e.Types.Where(x => x != null).ToArray(); }
                foreach (var t in types) if (!shortNames.ContainsKey(t.Name)) shortNames[t.Name] = t;
            }
            int dot = name.LastIndexOf('.');
            return shortNames.TryGetValue(dot >= 0 ? name.Substring(dot + 1) : name, out var found) ? found : null;
        }
    }
}
