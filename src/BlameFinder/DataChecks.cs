using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace BlameFinderMod
{
    /// <summary>Bad data one mod left behind that another mod (or the game) trips over later. The stack of that later
    /// error names the mod that tripped, not the one that left the data; these checks name the one that left it.</summary>
    internal sealed class DataProblem
    {
        internal string Area, Text;
        internal ModId Culprit;
        internal string How;
        internal string[] Types;
        internal string FirstPhase;

        internal bool Related(Frame f)
        {
            foreach (var t in Types)
                if (Frame.Short(f.TypeName) == t || f.TargetType != null && Frame.Short(f.TargetType) == t || f.HookOf != null && f.HookOf.StartsWith(t + ".", StringComparison.Ordinal))
                    return true;
            return false;
        }

        internal string Line()
        {
            int bar = Text.IndexOf('|');
            string what = bar >= 0 ? Text.Substring(0, bar) : Text, effect = bar >= 0 ? " " + Text.Substring(bar + 1) : "";
            return $"Bad data ({Area}): {what}" + (Culprit != null ? $"; added by {Culprit}{(How != null ? " " + How : "")}." : "; Blame Finder couldn't tell which mod added it.") + effect;
        }
    }

    internal static class DataChecks
    {
        static readonly List<DataProblem> found = new List<DataProblem>();
        static readonly HashSet<string> seen = new HashSet<string>();
        internal static int Runs;
        static readonly string[] TerminalTypes = { "Terminal", "TerminalNode", "TerminalKeyword" };
        static readonly string[] ItemTypes = { "StartOfRound", "GrabbableObject" };
        static readonly string[] LevelTypes = { "RoundManager", "StartOfRound" };

        // who registered what, from LethalLib's public lists (each entry records the calling assembly's name)
        static Dictionary<UnityEngine.Object, string> owners;
        static Dictionary<string, string> names;

        internal static List<DataProblem> Problems() { lock (found) return found.ToList(); }

        internal static void Run()
        {
            Runs++;
            LoadRegistries();
            try { CheckTerminal(); } catch (Exception e) { Plugin.Internal("terminal check", e); }
            try { CheckItemsAndLevels(); } catch (Exception e) { Plugin.Internal("item and moon check", e); }
        }

        static void Report(string area, string[] types, string text, string modName, string how)
        {
            lock (found)
            {
                if (!seen.Add(area + "|" + text)) return;
                ModId culprit = null;
                if (modName != null) culprit = ModIndex.ForAssemblyName(modName) ?? new ModId { Dll = modName };
                var p = new DataProblem { Area = area, Text = text, Culprit = culprit, How = modName != null ? how : null, Types = types, FirstPhase = Plugin.Phase };
                found.Add(p);
                Plugin.Log.LogWarning(p.Line());
            }
            Errors.Reblame();
        }

        static void CheckTerminal()
        {
            var t = UnityEngine.Object.FindObjectOfType<Terminal>();
            if (t == null || t.terminalNodes == null) return;
            var all = t.terminalNodes.allKeywords ?? new TerminalKeyword[0];
            const string hint = "|Mods that read every terminal keyword can throw a NullReferenceException on it.";
            for (int i = 0; i < all.Length; i++)
            {
                var k = all[i];
                if (k == null) { Report("terminal", TerminalTypes, $"the terminal's keyword list has an empty entry (allKeywords[{i}])" + hint, null, null); continue; }
                if (string.IsNullOrEmpty(k.word)) Report("terminal", TerminalTypes, $"terminal keyword '{k.name}' has no word" + hint, Owner(k), "(through LethalLib)");
                if (k.compatibleNouns == null) continue;
                for (int j = 0; j < k.compatibleNouns.Length; j++)
                {
                    var c = k.compatibleNouns[j];
                    if (c == null) { Report("terminal", TerminalTypes, $"'{k.word}' has an empty entry in its nouns (compatibleNouns[{j}])" + hint, Owner(k), "(through LethalLib)"); continue; }
                    if (c.noun == null) { Report("terminal", TerminalTypes, $"'{k.word}' has a noun entry with no noun (result '{c.result?.name}')" + hint, Owner(c.result) ?? Owner(k), "(through LethalLib)"); continue; }
                    if (c.result == null) { Report("terminal", TerminalTypes, $"'{k.word} {c.noun.word}' has no result page" + hint, Owner(c.noun) ?? ByName(c.noun.word), "(through LethalLib)"); continue; }
                    if (c.result.displayText == null)
                        Report("terminal", TerminalTypes, $"'{k.word} {c.noun.word}' leads to a page with no text ({(string.IsNullOrEmpty(c.result.name) ? "an unnamed node" : "node '" + c.result.name + "'")}, displayText is null)" + hint,
                            Owner(c.result) ?? Owner(c.noun) ?? ByName(c.noun.word), "(through LethalLib)");
                }
            }
        }

        static void CheckItemsAndLevels()
        {
            var round = StartOfRound.Instance;
            if (round == null) return;
            var items = round.allItemsList?.itemsList;
            if (items != null)
                for (int i = 0; i < items.Count; i++)
                {
                    var it = items[i];
                    if (it == null) Report("items", ItemTypes, $"the game's item list has an empty entry (allItemsList[{i}])", null, null);
                    else if (it.spawnPrefab == null && (Owner(it) ?? ByName(it.itemName)) != null) Report("items", ItemTypes, $"item '{it.itemName}' has no prefab (spawnPrefab is null), so it can't be spawned or loaded from a save|Mods that spawn or list every item can throw on it.", Owner(it) ?? ByName(it.itemName), "(through LethalLib)");
                }
            var levels = round.levels;
            if (levels == null) return;
            for (int i = 0; i < levels.Length; i++)
            {
                var l = levels[i];
                if (l == null) { Report("moons", LevelTypes, $"the game's moon list has an empty entry (levels[{i}])", null, null); continue; }
                CheckEnemies(l, l.Enemies, "inside enemies");
                CheckEnemies(l, l.OutsideEnemies, "outside enemies");
                CheckEnemies(l, l.DaytimeEnemies, "daytime enemies");
                if (l.spawnableScrap != null)
                    foreach (var s in l.spawnableScrap)
                        if (s == null || s.spawnableItem == null)
                            Report("moons", LevelTypes, $"{l.PlanetName}'s scrap list has an entry with no item", null, null);
            }
        }

        static void CheckEnemies(SelectableLevel l, List<SpawnableEnemyWithRarity> list, string what)
        {
            if (list == null) return;
            foreach (var e in list)
            {
                if (e == null || e.enemyType == null) Report("moons", LevelTypes, $"{l.PlanetName}'s {what} list has an entry with no enemy", null, null);
                else if (e.enemyType.enemyPrefab == null && (Owner(e.enemyType) ?? ByName(e.enemyType.enemyName)) != null) Report("moons", LevelTypes, $"enemy '{e.enemyType.enemyName}' on {l.PlanetName} ({what}) has no prefab (enemyPrefab is null)", Owner(e.enemyType) ?? ByName(e.enemyType.enemyName), "(through LethalLib)");
            }
        }

        static string Owner(UnityEngine.Object o) => o != null && owners != null && owners.TryGetValue(o, out var m) ? m : null;
        static string ByName(string n) => n != null && names != null && names.TryGetValue(Norm(n), out var m) ? m : null;

        /// <summary>"Meme Soundboard", "meme-soundboard" and "memesoundboard" are the same name.</summary>
        static string Norm(string n) => new string(n.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

        /// <summary>LethalLib's public registration lists (Items.shopItems, Items.scrapItems, Unlockables, Enemies):
        /// each entry has a modName, the name of the assembly that called LethalLib. Read with reflection, so
        /// Blame Finder doesn't need LethalLib.</summary>
        static void LoadRegistries()
        {
            owners = new Dictionary<UnityEngine.Object, string>();
            names = new Dictionary<string, string>();
            foreach (var typeName in new[] { "LethalLib.Modules.Items", "LethalLib.Modules.Unlockables", "LethalLib.Modules.Enemies" })
            {
                Type t;
                try { t = ModIndex.GetType(typeName); } catch { continue; }
                if (t == null) continue;
                foreach (var field in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static))
                {
                    if (!(SafeGet(field, null) is IEnumerable list) || list is string) continue;
                    try
                    {
                        foreach (var entry in list)
                        {
                            if (entry == null) continue;
                            var et = entry.GetType();
                            var mod = et.GetField("modName")?.GetValue(entry) as string;
                            if (string.IsNullOrEmpty(mod) || mod == "Unknown") continue;
                            foreach (var f in et.GetFields(BindingFlags.Public | BindingFlags.Instance))
                            {
                                var v = SafeGet(f, entry);
                                if (v is UnityEngine.Object o && o != null)
                                {
                                    if (!owners.ContainsKey(o)) owners[o] = mod;
                                    string n = o is Item item ? item.itemName : o is EnemyType en ? en.enemyName : null;
                                    if (!string.IsNullOrEmpty(n)) names[Norm(n)] = mod;
                                }
                                else if (v is UnlockableItem u && !string.IsNullOrEmpty(u.unlockableName)) names[Norm(u.unlockableName)] = mod;
                            }
                        }
                    }
                    catch { /* a LethalLib list that can't be read: the bad data is still reported, without the name of the mod that added it */ }
                }
            }
        }

        static object SafeGet(FieldInfo f, object o) { try { return f.GetValue(o); } catch { return null; } }
    }
}
