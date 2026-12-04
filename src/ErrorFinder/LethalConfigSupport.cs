using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace ErrorFinderMod
{
    /// <summary>LethalConfig support (soft dependency): every setting shows in LethalConfig's in-game menu with the right
    /// control. Ranged numbers become sliders, enums and value lists dropdowns, true/false a checkbox, everything else an
    /// input field. Descriptions come from the settings themselves. Only <see cref="Register"/> touches LethalConfig's
    /// types, and only when LethalConfig is installed, so the mod works the same without it. Safe to call again after
    /// more settings are bound: settings already shown are skipped.</summary>
    internal static class LethalConfigSupport
    {
        internal const string Guid = "ainavt.lc.lethalconfig";
        static readonly HashSet<ConfigDefinition> shown = new HashSet<ConfigDefinition>();
        static bool described;

        internal static bool Present => Chainloader.PluginInfos.ContainsKey(Guid);

        /// <param name="live">"Section/Key" of settings that take effect without restarting the game.</param>
        internal static void TryRegister(ConfigFile file, string description, ManualLogSource log, params string[] live)
        {
            if (!Present) return;
            try { Register(file, description, new HashSet<string>(live)); }
            catch (Exception e) { log?.LogWarning("Couldn't add the settings to LethalConfig: " + e.Message); }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static void Register(ConfigFile file, string description, HashSet<string> live)
        {
            if (!described && !string.IsNullOrEmpty(description)) { LethalConfig.LethalConfigManager.SetModDescription(description); described = true; }
            foreach (var entry in file.Select(kv => kv.Value).ToList())
            {
                if (!shown.Add(entry.Definition)) continue;
                bool restart = !live.Contains(entry.Definition.Section + "/" + entry.Definition.Key);
                var item = Make(entry, restart);
                if (item == null) continue;   // a kind LethalConfig has no control for: left to its own automatic list
                LethalConfig.LethalConfigManager.AddConfigItem(item);
                LethalConfig.LethalConfigManager.SkipAutoGenFor(entry);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        static LethalConfig.ConfigItems.BaseConfigItem Make(ConfigEntryBase entry, bool restart)
        {
            var range = entry.Description?.AcceptableValues;
            switch (entry)
            {
                case ConfigEntry<bool> b:
                    return new LethalConfig.ConfigItems.BoolCheckBoxConfigItem(b, new LethalConfig.ConfigItems.Options.BoolCheckBoxOptions { RequiresRestart = restart });
                case ConfigEntry<int> i when range is AcceptableValueRange<int> ri:
                    return new LethalConfig.ConfigItems.IntSliderConfigItem(i, new LethalConfig.ConfigItems.Options.IntSliderOptions { RequiresRestart = restart, Min = ri.MinValue, Max = ri.MaxValue });
                case ConfigEntry<int> i:
                    return new LethalConfig.ConfigItems.IntInputFieldConfigItem(i, new LethalConfig.ConfigItems.Options.IntInputFieldOptions { RequiresRestart = restart });
                case ConfigEntry<float> f when range is AcceptableValueRange<float> rf:
                    return new LethalConfig.ConfigItems.FloatSliderConfigItem(f, new LethalConfig.ConfigItems.Options.FloatSliderOptions { RequiresRestart = restart, Min = rf.MinValue, Max = rf.MaxValue });
                case ConfigEntry<float> f:
                    return new LethalConfig.ConfigItems.FloatInputFieldConfigItem(f, new LethalConfig.ConfigItems.Options.FloatInputFieldOptions { RequiresRestart = restart });
                case ConfigEntry<string> s when range is AcceptableValueList<string> rl:
                    return new LethalConfig.ConfigItems.TextDropDownConfigItem(s, new LethalConfig.ConfigItems.Options.TextDropDownOptions(rl.AcceptableValues) { RequiresRestart = restart });
                case ConfigEntry<string> s:
                    return new LethalConfig.ConfigItems.TextInputFieldConfigItem(s, new LethalConfig.ConfigItems.Options.TextInputFieldOptions { RequiresRestart = restart });
            }
            var t = entry.SettingType;
            if (t.IsEnum)
            {
                var type = typeof(LethalConfig.ConfigItems.EnumDropDownConfigItem<>).MakeGenericType(t);
                var opts = new LethalConfig.ConfigItems.Options.EnumDropDownOptions { RequiresRestart = restart };
                return (LethalConfig.ConfigItems.BaseConfigItem)Activator.CreateInstance(type, entry, opts);
            }
            return null;
        }
    }
}
