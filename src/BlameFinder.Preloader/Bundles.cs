using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace BlameFinderLaunch
{
    /// <summary>Charges each asset bundle's load time and memory to the mod it belongs to. Read-only Harmony
    /// prefixes/finalizers on AssetBundle's public load methods: they never change arguments, results or exceptions.
    /// A bundle belongs to the mod folder its file is in (BepInEx/plugins/Author-Mod/...); bundles from memory or a
    /// stream, or from files elsewhere (e.g. a cache), belong to the first mod in the calling code.</summary>
    internal static class Bundles
    {
        internal class Owner
        {
            public string Name;
            public int Sync, Async, Assets;
            public double SyncSeconds, SyncMB, AssetSeconds, AssetMB, AsyncDiskMB, AsyncFirst = -1, AsyncLast = -1;
            public double MB => SyncMB + AssetMB;
        }

        static readonly Dictionary<string, Owner> owners = new Dictionary<string, Owner>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<int, string> ownerOfBundle = new Dictionary<int, string>();
        // background loads by file name: a mod can load assets from a bundle before the request's "completed" event
        // has run (it fires on a later frame), so an asset load from an unknown bundle matches the bundle's name against
        // these. Plain strings only: no Unity calls on requests from inside Unity's own load methods (an earlier build
        // that read the requests there hung a big pack's launch).
        static readonly Dictionary<string, string> ownerOfFileName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        static readonly object gate = new object();
        static bool watching;
        static int patched, failed;
        static long overheadTicks;
        [ThreadStatic] static int depth;

        internal static double OverheadMs => overheadTicks * 1000.0 / Stopwatch.Frequency;

        internal struct State { public bool Outer; public long Start; public double Commit; public string Owner; }

        internal static void Watch()
        {
            if (watching) return;
            watching = true;
            try
            {
                var h = new Harmony("nine78.blamefinder.launch");
                var t = typeof(AssetBundle);
                var pre = new HarmonyMethod(typeof(Bundles), nameof(Before)) { priority = Priority.First };
                var fin = new HarmonyMethod(typeof(Bundles), nameof(AfterLoad)) { priority = Priority.Last };
                var finAsync = new HarmonyMethod(typeof(Bundles), nameof(AfterAsync)) { priority = Priority.Last };
                var preAsset = new HarmonyMethod(typeof(Bundles), nameof(BeforeAsset)) { priority = Priority.First };
                var finAsset = new HarmonyMethod(typeof(Bundles), nameof(AfterAsset)) { priority = Priority.Last };
                foreach (var m in t.GetMethods(BindingFlags.Public | BindingFlags.Static))
                {
                    if (m.IsGenericMethodDefinition) continue;
                    bool sync = m.Name == "LoadFromFile" || m.Name == "LoadFromMemory" || m.Name == "LoadFromStream";
                    bool async = m.Name == "LoadFromFileAsync" || m.Name == "LoadFromMemoryAsync" || m.Name == "LoadFromStreamAsync";
                    if (!sync && !async) continue;
                    Try(h, m, pre, sync ? fin : finAsync);
                }
                foreach (var (name, args) in new[] { ("LoadAsset", new[] { typeof(string), typeof(Type) }), ("LoadAllAssets", new[] { typeof(Type) }), ("LoadAssetWithSubAssets", new[] { typeof(string), typeof(Type) }) })
                {
                    var m = t.GetMethod(name, BindingFlags.Public | BindingFlags.Instance, null, args, null);
                    if (m != null) Try(h, m, preAsset, finAsset); else failed++;
                }
            }
            catch { failed++; }
        }

        static void Try(Harmony h, MethodInfo m, HarmonyMethod pre, HarmonyMethod fin)
        {
            try { h.Patch(m, prefix: pre, finalizer: fin); patched++; } catch { failed++; }
        }

        // ---------------- loading bundles ----------------

        static void Before(object[] __args, out State __state)
        {
            __state = default;
            if (depth++ > 0) return;     // another load method inside this one (a mod's own prefix, say): count the outer one only
            long t0 = Stopwatch.GetTimestamp();
            try
            {
                __state.Outer = true;
                __state.Owner = OwnerOf(__args != null && __args.Length > 0 ? __args[0] as string : null);
                __state.Commit = Memory.CommitMB();
            }
            catch { /* measuring only: never throw into another mod's bundle load */ }
            __state.Start = Stopwatch.GetTimestamp();
            overheadTicks += __state.Start - t0;
        }

        static Exception AfterLoad(Exception __exception, AssetBundle __result, State __state)
        {
            depth--;
            if (!__state.Outer) return __exception;
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                double secs = (t1 - __state.Start) / (double)Stopwatch.Frequency, mem = Memory.CommitMB();
                lock (gate)
                {
                    var o = Get(__state.Owner);
                    o.Sync++; o.SyncSeconds += secs;
                    if (mem >= 0 && __state.Commit >= 0) o.SyncMB += mem - __state.Commit;
                    if (__result != null) ownerOfBundle[__result.GetInstanceID()] = __state.Owner;
                }
            }
            catch { /* measuring only: never throw into another mod's bundle load */ }
            overheadTicks += Stopwatch.GetTimestamp() - t1;
            return __exception;
        }

        static Exception AfterAsync(Exception __exception, AssetBundleCreateRequest __result, State __state, object[] __args)
        {
            depth--;
            if (!__state.Outer || __result == null) return __exception;
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                string owner = __state.Owner;
                double disk = 0;
                if (__args != null && __args.Length > 0 && __args[0] is string path) try { disk = new FileInfo(path).Length / 1048576.0; } catch { /* size not known: counted as 0 */ }
                double start = Launch.Now;
                lock (gate)
                {
                    var o = Get(owner);
                    o.Async++; o.AsyncDiskMB += disk;
                    if (o.AsyncFirst < 0) o.AsyncFirst = start;
                    if (__args != null && __args.Length > 0 && __args[0] is string file) ownerOfFileName[Path.GetFileName(file)] = owner;
                }
                __result.completed += op =>
                {
                    try
                    {
                        var b = (op as AssetBundleCreateRequest)?.assetBundle;
                        lock (gate)
                        {
                            var o = Get(owner);
                            o.AsyncLast = Math.Max(o.AsyncLast, Launch.Now);
                            if (b != null) ownerOfBundle[b.GetInstanceID()] = owner;
                        }
                    }
                    catch { /* measuring only: never throw into another mod's bundle load */ }
                };
            }
            catch { /* measuring only: never throw into another mod's bundle load */ }
            overheadTicks += Stopwatch.GetTimestamp() - t1;
            return __exception;
        }

        // ---------------- loading assets out of a bundle ----------------

        static void BeforeAsset(out State __state)
        {
            __state = default;
            if (depth++ > 0) return;
            __state.Outer = true;
            try { __state.Commit = Memory.CommitMB(); } catch { /* measuring only: never throw into another mod's bundle load */ }
            __state.Start = Stopwatch.GetTimestamp();
        }

        static Exception AfterAsset(Exception __exception, AssetBundle __instance, State __state)
        {
            depth--;
            if (!__state.Outer) return __exception;
            long t1 = Stopwatch.GetTimestamp();
            try
            {
                double secs = (t1 - __state.Start) / (double)Stopwatch.Frequency, mem = Memory.CommitMB();
                lock (gate)
                {
                    string owner = OwnerOfBundle(__instance);
                    var o = Get(owner);
                    o.Assets++; o.AssetSeconds += secs;
                    if (mem >= 0 && __state.Commit >= 0) o.AssetMB += mem - __state.Commit;
                }
            }
            catch { /* measuring only: never throw into another mod's bundle load */ }
            overheadTicks += Stopwatch.GetTimestamp() - t1;
            return __exception;
        }

        /// <summary>Called inside the lock.</summary>
        static string OwnerOfBundle(AssetBundle b)
        {
            if (b == null) return "(no bundle)";
            int id = b.GetInstanceID();
            if (ownerOfBundle.TryGetValue(id, out var n)) return n;
            string name = null;
            try { name = b.name; } catch { /* a bundle already unloaded has no name */ }
            if (!string.IsNullOrEmpty(name) && ownerOfFileName.TryGetValue(name, out n)) { ownerOfBundle[id] = n; return n; }
            return "(bundle not seen loading" + (string.IsNullOrEmpty(name) ? ")" : ": " + name + ")");
        }

        static Owner Get(string name)
        {
            if (!owners.TryGetValue(name, out var o)) owners[name] = o = new Owner { Name = name };
            return o;
        }

        // ---------------- who owns a bundle ----------------

        internal static string FromPluginsPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            p = p.Replace('/', '\\');
            foreach (var root in new[] { "\\BepInEx\\plugins\\", "\\BepInEx\\patchers\\" })
            {
                int i = p.IndexOf(root, StringComparison.OrdinalIgnoreCase);
                if (i < 0) continue;
                var rest = p.Substring(i + root.Length);
                int j = rest.IndexOf('\\');
                return j > 0 ? rest.Substring(0, j) : Path.GetFileNameWithoutExtension(rest);
            }
            return null;
        }

        static readonly string[] notMods = { "UnityEngine", "Unity.", "mscorlib", "System", "netstandard", "0Harmony", "HarmonyX", "MonoMod", "Mono.", "BlameFinder", "BepInEx" };

        static string OwnerOf(string path)
        {
            var f = FromPluginsPath(path);
            if (f != null) return f;
            string caller = null;
            try
            {
                foreach (var frame in new StackTrace(3, false).GetFrames() ?? Array.Empty<StackFrame>())
                {
                    var a = frame.GetMethod()?.DeclaringType?.Assembly;
                    if (a == null) continue;
                    string n = a.GetName().Name;
                    if (notMods.Any(x => n.StartsWith(x, StringComparison.OrdinalIgnoreCase))) continue;
                    string loc = null;
                    try { loc = a.Location; } catch { /* an assembly made in memory has no location */ }
                    caller = FromPluginsPath(loc) ?? n;
                    break;
                }
            }
            catch { /* the caller can't be worked out: named by the file below */ }
            if (caller != null) return caller;
            return path != null ? "file outside the mod folders: " + Path.GetFileName(path) : "(no mod in the calling code)";
        }

        // ---------------- report ----------------

        internal static string Heaviest()
        {
            lock (gate)
            {
                var o = owners.Values.OrderByDescending(x => x.MB).FirstOrDefault();
                return o == null || o.MB <= 0 ? null : $"{o.Name} (about {o.MB:#,0} MB)";
            }
        }

        internal static void AppendSection(StringBuilder s)
        {
            List<Owner> list;
            lock (gate) list = owners.Values.Select(o => (Owner)o).ToList();
            int sync = list.Sum(o => o.Sync), async = list.Sum(o => o.Async), assets = list.Sum(o => o.Assets);
            s.AppendLine($"  Asset bundles by mod, most memory first ({list.Count} mods; {sync} bundles loaded at once, {async} in the background, {assets:#,0} asset loads):");
            if (!watching || patched == 0) { s.AppendLine("    Not watched: " + (watching ? "Unity's AssetBundle methods couldn't be patched." : "Blame Finder never saw BepInEx's \"Chainloader ready\".")); return; }
            s.AppendLine("     memory    time  bundles  assets  mod");
            foreach (var o in list.OrderByDescending(o => o.MB).ThenByDescending(o => o.SyncSeconds + o.AssetSeconds).Take(25))
            {
                string bg = o.Async > 0 ? $"  + {o.Async} in the background ({o.AsyncDiskMB:#,0} MB of files{(o.AsyncLast > 0 ? $", done by {o.AsyncLast:0.0} s" : "")})" : "";
                s.AppendLine($"    {o.MB,6:#,0} MB {o.SyncSeconds + o.AssetSeconds,6:0.00} s {o.Sync,6} {o.Assets,7}  {o.Name}{bg}");
            }
            if (list.Count > 25) s.AppendLine($"    ... and {list.Count - 25} more mods.");
            s.AppendLine("    Memory is the change in the game's commit while that mod's bundles and assets loaded: approximate, because other");
            s.AppendLine("    threads allocate at the same time (it can even be negative). Bundles loaded in the background (LethalLevelLoader's moons)");
            s.AppendLine("    overlap, so only their file size is shown. Memory used by a mod's code isn't measured.");
            if (failed > 0) s.AppendLine($"    {failed} of Unity's load methods couldn't be watched; their loads are missing from this list.");
        }
    }
}
