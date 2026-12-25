using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace BlameFinderMod
{
    /// <summary>Blame Finder: names the mod most likely behind each error in the log. It listens to Unity's log and to
    /// BepInEx's, works out the blame from each error's stack trace (and Harmony's list of patches), scans every mod DLL
    /// at startup for methods this game version doesn't have, and checks the terminal, item list and moons for bad data
    /// one mod left for another to trip over. It adds one Warning line per distinct error and writes
    /// BepInEx/BlameFinder-report.txt. It never hides, filters or changes another mod's log lines; its only patch (GameVersion.cs) just reads the game's version.</summary>
    [BepInPlugin(Guid, Name, Version)]
    [BepInDependency(LethalConfigSupport.Guid, BepInDependency.DependencyFlags.SoftDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "nine78.blamefinder", Name = "Blame Finder", Version = "0.2.6";
        internal static ManualLogSource Log;
        internal static volatile string Phase = "starting up";
        internal static bool BlameOn, ScanOn, RememberScan, DataOn, CaptureStacks = true;
        internal const int MaxStackLines = 40;
        static ConfigEntry<bool> report, logLines;
        static ConfigEntry<int> stackLines;
        internal static bool ReportOn => report == null || report.Value;
        internal static bool LogLines => logLines == null || logLines.Value;
        internal static int StackLines => stackLines?.Value ?? 8;

        void Awake()
        {
            Log = Logger;
            BlameOn = Config.Bind("Parts", "Blame errors", true, "Watch the log for errors and exceptions, and name the mod each one most likely comes from (from its stack trace, Harmony's patch list and the startup scan). Restart the game after changing it.").Value;
            ScanOn = Config.Bind("Parts", "Missing method scan", true, "At startup, on a background thread, check every mod DLL for methods, fields and types this game version (or the installed version of another mod) doesn't have. These cause \"MissingMethodException: Method not found\" errors that often have no stack trace. Restart the game after changing it.").Value;
            RememberScan = Config.Bind("Parts", "Remember scan results", true, "Keep the missing method scan's results in BepInEx/cache/BlameFinder and, at the next launch, only read the mod DLLs that are new or changed, or that use one that is (less memory and work during the launch). Off: read every DLL at every launch, as before 0.2.5. Restart the game after changing it.").Value;
            DataOn = Config.Bind("Parts", "Bad data checks", true, "When a scene loads, check the terminal's keywords and pages, the item list and the moons' enemy and scrap lists for empty entries that crash other mods, and name the mod that added them where possible (LethalLib's records). Restart the game after changing it.").Value;
            Config.Bind("Parts", "Launch time and memory", true, "Time the launch (each stage, and each plugin's start-up) and measure how much memory each mod's asset bundles add, for the report's LAUNCH TIME AND MEMORY section. Uses read-only patches on Unity's asset bundle loading. Restart the game after changing it.");
            var landingOn = Config.Bind("Parts", "Landing times", true, "Time each landing step by step (lever, moon scene, dungeon, navmesh, level ready, doors, landed) and note the longest freezes on the way, for the report's LANDINGS section and one Info line per landing. Read-only patches on the game's landing methods. Restart the game after changing it.").Value;
            logLines = Config.Bind("Report", "Log lines", true, "Add one Warning line to the log for each distinct error (repeats are counted, not logged again), each missing method and each piece of bad data. Takes effect straight away.");
            report = Config.Bind("Report", "Report file", true, "Write BepInEx/BlameFinder-report.txt: every distinct error with its count, the likely mod, the reason, and the first lines of its stack. Plain text to paste into a bug report. Takes effect straight away.");
            stackLines = Config.Bind("Report", "Stack lines", 8, new ConfigDescription("How many stack trace lines the report shows for each error. Takes effect straight away.", new AcceptableValueRange<int>(1, MaxStackLines)));
            LethalConfigSupport.TryRegister(Config, "Names the mod most likely behind each error, and writes a report to paste into bug reports.", Logger, "Report/Log lines", "Report/Report file", "Report/Stack lines");

            if (BlameOn)
            {
                Application.logMessageReceivedThreaded += Errors.OnUnityLog;
                BepInEx.Logging.Logger.Listeners.Add(new Errors.Listener());
                LaunchLink.TakeEarly();
            }
            GameVersion.Watch(new HarmonyLib.Harmony(Guid));
            if (landingOn) try { Landing.Start(new HarmonyLib.Harmony(Guid + ".landing")); } catch (Exception e) { Internal("landing timer", e); }
            var go = new GameObject("BlameFinder");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            go.AddComponent<Runner>();
            Log.LogInfo($"{Name} {Version} loaded. Report: BepInEx/BlameFinder-report.txt");
        }

        static readonly HashSet<string> internalShown = new HashSet<string>();

        /// <summary>Something in Blame Finder itself went wrong: one Warning per part, never an Error.</summary>
        internal static void Internal(string part, Exception e)
        {
            lock (internalShown) if (!internalShown.Add(part)) return;
            try { Log?.LogWarning($"Blame Finder couldn't do its {part}: {e.GetType().Name}: {e.Message}"); } catch { /* the log itself failed: nothing more to do */ }
        }

        internal static string MissingText(MissingRef f, bool withMod)
        {
            bool game = ModIndex.ForAssemblyName(f.Target) == null;
            string where = f.UsedIn.Count > 0 ? $" (used in {string.Join(", ", f.UsedIn)})" : "";
            string kind = f.Kind == "type" ? "uses type" : f.Kind == "field" ? "uses" : "calls";
            return $"{(withMod ? (f.Mod?.ToString() ?? f.File) + " " : "")}{kind} {f.Member}, which {(game ? "this game version" : "the installed " + (ModIndex.ForAssemblyName(f.Target)?.ToString() ?? f.Target))} doesn't have{where}";
        }
    }

    /// <summary>Runs on the main thread: tracks the game phase, works through new errors, runs the data checks after
    /// each scene loads and rewrites the report.</summary>
    internal class Runner : MonoBehaviour
    {
        const float WriteGap = 5f;          // seconds between report writes while something new keeps coming
        const float RepeatWriteGap = 60f;   // and when all that changed is how often known errors happened
        const int ErrorsPerFrame = 50;      // new errors blamed per frame, so a burst can't stall the game
        const float LateCheckSeconds = 3f;  // the data checks run once more this long after a scene loads
        static bool quitting, scanLogged;
        float lastWrite = -100f;
        string scene = "";
        int lastState = -1;
        string lastMoon;

        void Start()
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try { ModIndex.Build(); } catch (Exception e) { Plugin.Internal("plugin list", e); }
            Plugin.Log.LogInfo($"Indexed {ModIndex.PluginCount} plugins in {sw.Elapsed.TotalMilliseconds:0} ms on the main thread.");
            if (Plugin.ScanOn) MissingScan.Start();
            SceneManager.activeSceneChanged += (a, b) => { scene = b.name ?? ""; LaunchLink.Scene(scene); lastState = -1; try { UpdatePhase(); } catch { /* the phase is only a label in the report: the last one stays */ } };
            // the phase is set as soon as a scene has loaded, before its objects' Start (where many mods' errors happen)
            SceneManager.sceneLoaded += (s, m) => { lastState = -1; try { UpdatePhase(); } catch { /* the phase is only a label in the report: the last one stays */ } };
            if (Plugin.DataOn) SceneManager.sceneLoaded += OnScene;
#if DEBUG
            if (Environment.GetCommandLineArgs().Contains("--blame-finder-test")) StartCoroutine(SelfTest.Run());
#endif
            Application.quitting += () => { quitting = true; Plugin.Phase = "quitting"; };
        }

        void OnScene(Scene s, LoadSceneMode mode)
        {
            try { DataChecks.Run(); } catch (Exception e) { Plugin.Internal("data checks", e); }
            StartCoroutine(Later());
        }

        /// <summary>Again once other mods' Start methods have run, and a few seconds later.</summary>
        IEnumerator Later()
        {
            yield return null; yield return null;
            try { DataChecks.Run(); } catch (Exception e) { Plugin.Internal("data checks", e); }
            yield return new WaitForSecondsRealtime(LateCheckSeconds);
            try { DataChecks.Run(); } catch (Exception e) { Plugin.Internal("data checks", e); }
        }

        void Update()
        {
            try { UpdatePhase(); } catch { /* the phase is only a label in the report: the last one stays */ }
            try { Landing.Frame(); } catch { /* timing only: never stop the error handling below */ }
            if (Report.GameVersion == null) try { Report.GameVersion = GameVersion.Text(); } catch { /* asked again next frame */ }
            try { Errors.Process(ErrorsPerFrame); } catch (Exception e) { Plugin.Internal("error handling", e); }
            if (Plugin.ScanOn && MissingScan.Done && !scanLogged) { scanLogged = true; LogScan(); }
            float sinceWrite = Time.realtimeSinceStartup - lastWrite;
            if ((Errors.Dirty && sinceWrite > WriteGap) || (Errors.Repeated && sinceWrite > RepeatWriteGap))
            {
                lastWrite = Time.realtimeSinceStartup;
                Report.Write();
            }
        }

        void UpdatePhase()
        {
            if (quitting) { Plugin.Phase = "quitting"; return; }
            var r = StartOfRound.Instance;
            int state; string moon = null;
            if (r == null) state = scene == "MainMenu" ? 1 : 0;
            else
            {
                moon = r.currentLevel != null ? r.currentLevel.PlanetName : null;
                state = r.shipIsLeaving ? 5 : r.inShipPhase ? 2 : r.shipHasLanded ? 4 : 3;
            }
            if (state == lastState && moon == lastMoon) return;
            lastState = state; lastMoon = moon;
            switch (state)
            {
                case 0: Plugin.Phase = "starting up"; break;
                case 1: Plugin.Phase = "in the main menu"; break;
                case 2: Plugin.Phase = "in orbit"; break;
                case 3: Plugin.Phase = "landing" + (moon != null ? " on " + moon : ""); break;
                case 4: Plugin.Phase = "on the moon" + (moon != null ? " (" + moon + ")" : ""); break;
                case 5: Plugin.Phase = "while the ship was leaving" + (moon != null ? " " + moon : ""); break;
            }
        }

        static void LogScan()
        {
            List<MissingRef> found;
            lock (MissingScan.Found) found = MissingScan.Found.ToList();
            if (Plugin.LogLines)
                foreach (var f in found) Plugin.Log.LogWarning(Plugin.MissingText(f, true) + ". If that code runs, it fails; the mod needs an update.");
            lock (MissingScan.Found)
            {
                if (MissingScan.LoadedFromElsewhere.Count > 0) Plugin.Log.LogInfo("Missing method scan checked these as the game loaded them, not as they are on disk: " + string.Join(", ", MissingScan.LoadedFromElsewhere) + ".");
                if (MissingScan.UnusedTypes.Count > 0) Plugin.Log.LogInfo("Missing method scan: these types aren't installed but nothing uses them (only listed in the DLL), so they can't fail: " + string.Join(", ", MissingScan.UnusedTypes.Distinct()) + ".");
                if (MissingScan.LoadedFromMemory.Count > 0) Plugin.Log.LogInfo("Missing method scan skipped these (loaded from memory as a different build than the file): " + string.Join(", ", MissingScan.LoadedFromMemory) + ".");
            }
            Plugin.Log.LogInfo($"Missing method scan: {MissingScan.Files} DLLs checked in {MissingScan.Seconds:0.00} s on a background thread ({MissingScan.FilesRead} read, the rest remembered from an earlier launch), {found.Count} problem(s){(MissingScan.Failure != null ? "; " + MissingScan.Failure : "")}.");
            Errors.Reblame();
        }

        void OnApplicationQuit() { quitting = true; Plugin.Phase = "quitting"; Flush(); }
        void OnDestroy() { Flush(); }

        /// <summary>Last chance when the game closes: blame what's left and write the report one more time.
        /// (Errors after this, while Unity tears everything down, are still counted if they come in time.)</summary>
        void Flush()
        {
            MissingScan.Cancel();
            try { Errors.Process(int.MaxValue); Errors.FlushWaiting(); } catch { /* closing: write whatever the report has */ }
            Report.Write();
        }
    }
}
