using System;
using HarmonyLib;

namespace BlameFinderMod
{
    /// <summary>The game's real version for the report header. GameNetworkManager.gameVersionNum is what lobbies compare,
    /// and some mods change it in a postfix on GameNetworkManager.Awake to keep modded lobbies apart (MoreCompany adds
    /// 9950, so v81 shows as 10031). So the value is read in a prefix that runs before every other patch, when it is
    /// still the one saved in the game's scene, and the value mods leave is only shown as the lobby version.
    /// This is Blame Finder's only patch, and it only reads.</summary>
    internal static class GameVersion
    {
        static int original = -1;

        internal static void Watch(Harmony harmony)
        {
            try
            {
                var awake = AccessTools.Method(typeof(GameNetworkManager), "Awake");
                if (awake == null) return;
                harmony.Patch(awake, prefix: new HarmonyMethod(typeof(GameVersion), nameof(BeforeAwake)) { priority = Priority.First });
            }
            catch (Exception e) { Plugin.Internal("game version check", e); }
        }

        static void BeforeAwake(GameNetworkManager __instance)
        {
            try { if (original < 0) original = __instance.gameVersionNum; } catch { /* read-only: never break the game's own Awake */ }
        }

        /// <summary>"v81", or "v81 (mods changed the lobby version to 10031)"; null until GameNetworkManager exists.</summary>
        internal static string Text()
        {
            var g = GameNetworkManager.Instance;
            if (g == null) return null;
            int now = g.gameVersionNum;
            if (original < 0) return $"v{now} (read after mods loaded: if a mod changes the lobby version, this is that number)";
            return now == original ? "v" + original : $"v{original} (mods changed the lobby version number to {now})";
        }
    }
}
