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

        [MethodImpl(MethodImplOptions.NoInlining)] static void Mark(string what) => BlameFinderLaunch.Launch.Mark(what);
        [MethodImpl(MethodImplOptions.NoInlining)] static string Summary() => BlameFinderLaunch.Launch.Summary();
        [MethodImpl(MethodImplOptions.NoInlining)] static string Text() => BlameFinderLaunch.Launch.Section();
    }
}
