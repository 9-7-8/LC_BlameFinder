using System;
using System.Linq;
using System.Runtime.CompilerServices;

namespace BlameFinderMod
{
    /// <summary>Talks to the launch timer in BlameFinder.Preloader.dll (BepInEx/patchers). Every call is kept in its own
    /// non-inlined method, so a missing preloader DLL only means "not measured", never an error.</summary>
    internal static class LaunchLink
    {
        static bool? present;
        static bool menu, ship;
        static bool Present => present ?? (bool)(present = AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == "BlameFinder.Preloader"));

        internal static void Scene(string name)
        {
            if (!Present) return;
            try
            {
                if (name == "MainMenu" && !menu)
                {
                    menu = true; Mark("main menu");
                    var line = Summary();
                    if (line != null) Plugin.Log.LogInfo(line);
                    Errors.Dirty = true;   // write the report with the launch numbers
                }
                else if (name == "SampleSceneRelay" && !ship) { ship = true; Mark("in the ship (first time)"); Errors.Dirty = true; }
            }
            catch (Exception e) { Plugin.Internal("launch timing", e); }
        }

        internal static string Section()
        {
            if (!Present) return "  Not measured: BlameFinder.Preloader.dll isn't in BepInEx/patchers (it comes in the same package).\n";
            try { return Text(); } catch (Exception e) { Plugin.Internal("launch report", e); return "  Couldn't be written: " + e.GetType().Name + "\n"; }
        }

        /// <summary>Hands the errors the preloader kept from before our Awake to Errors (they'd be missed otherwise:
        /// BepInEx loads plugins in GUID order, and most mods' GUIDs come before ours).</summary>
        internal static void TakeEarly()
        {
            if (!Present) { Plugin.Log.LogInfo("BlameFinder.Preloader.dll isn't in BepInEx/patchers: errors logged before Blame Finder loaded aren't counted."); return; }
            try { Early(); }
            catch (Exception e) { Plugin.Internal("early error hand-over", e); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Early()
        {
            var list = BlameFinderLaunch.EarlyErrors.TakeOver(out int lost);
            foreach (var e in list) Errors.AddEarly(e.Level, e.Source, e.Message, e.Stack, e.Time);
            if (list.Count > 0 || lost > 0)
                Plugin.Log.LogInfo($"{list.Count} error(s) were logged before Blame Finder loaded{(lost > 0 ? $" ({lost} more not kept)" : "")}; they are in the report.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)] static void Mark(string what) => BlameFinderLaunch.Launch.Mark(what);
        [MethodImpl(MethodImplOptions.NoInlining)] static string Summary() => BlameFinderLaunch.Launch.Summary();
        [MethodImpl(MethodImplOptions.NoInlining)] static string Text() => BlameFinderLaunch.Launch.Section();
    }
}
