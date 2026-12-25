using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using BepInEx;
using BepInEx.Bootstrap;

namespace BlameFinderMod
{
    /// <summary>One installed mod, as a player would recognise it: the BepInEx plugin (name, GUID, version) and the
    /// Thunderstore package folder it came from (BepInEx/plugins/Author-Mod/ and that folder's manifest.json version).
    /// A DLL that isn't a plugin itself (a library a package ships) still gets its package.</summary>
    internal sealed class ModId
    {
        internal string Name, Guid, Version, Package, PackageVersion, Dll;

        /// <summary>"DawnLib (TeamXiaolan-DawnLib 0.9.27)", or "SomeLib.dll (Author-Pack 1.0.0)" for a library, or
        /// "DawnLib 0.9.27 (BepInEx/plugins/DawnLib.dll)" when it wasn't installed by a mod manager.</summary>
        public override string ToString()
        {
            string name = Name ?? Dll + ".dll";
            if (Package != null) return $"{name} ({Package}{(PackageVersion != null ? " " + PackageVersion : "")})";
            return $"{name}{(Version != null ? " " + Version : "")}{(Dll != null ? " (" + Dll + ".dll)" : "")}";
        }

        internal string Short => Name ?? Package ?? Dll;
    }

    internal enum CodeKind { Mod, Game, Infrastructure, Self }

    /// <summary>Maps code to the mod it belongs to: assembly to plugin, plugin to package. Built on the main thread once
    /// every plugin has loaded (the first frame); after that it's only read, from any thread.</summary>
    internal static class ModIndex
    {
        static readonly Dictionary<string, ModId> byLocation = new Dictionary<string, ModId>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, ModId> byAssemblyName = new Dictionary<string, ModId>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, ModId> bySourceName = new Dictionary<string, ModId>(StringComparer.OrdinalIgnoreCase);
        static readonly ConcurrentDictionary<Assembly, ModId> byAssembly = new ConcurrentDictionary<Assembly, ModId>();
        static readonly ConcurrentDictionary<Assembly, CodeKind> kinds = new ConcurrentDictionary<Assembly, CodeKind>();
        static readonly ConcurrentDictionary<string, Assembly[]> types = new ConcurrentDictionary<string, Assembly[]>();
        static HashSet<string> managedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static volatile bool Ready;
        internal static int PluginCount;

        /// <summary>Names of the game's own framework assemblies, which are never blamed.</summary>
        static readonly Regex Framework = new Regex(@"^(mscorlib|netstandard|System(\..*)?|Mono\..*|Microsoft\..*|UnityEngine(\..*)?|Unity\..*|BepInEx(\..*)?|0Harmony.*|HarmonyX.*|HarmonyXInterop|MonoMod(\..*)?|MMHOOK_.*|com\.github\.MonoDetour.*|Assembly-CSharp-firstpass|Newtonsoft\.Json|DissonanceVoip|Facepunch.*|ClientNetworkTransform|DunGen.*|AmazingAssets.*|EasyTextEffects)$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        internal static void Build()
        {
            try { managedNames = new HashSet<string>(Directory.GetFiles(Paths.ManagedPath, "*.dll").Select(Path.GetFileNameWithoutExtension), StringComparer.OrdinalIgnoreCase); }
            catch { /* the game's folder can't be listed: assemblies are then judged by where they load from */ }
            // every DLL under plugins/, so assemblies loaded from memory (no Location) still find their package
            try
            {
                foreach (var file in Directory.GetFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories))
                {
                    var id = FromPath(file, null);
                    byLocation[Path.GetFullPath(file)] = id;
                    if (!byAssemblyName.ContainsKey(id.Dll)) byAssemblyName[id.Dll] = id;
                }
            }
            catch { /* the plugins folder can't be listed: plugins are still found through the chainloader below */ }
            foreach (var info in Chainloader.PluginInfos.Values.ToList())
            {
                ModId id;
                string loc = string.IsNullOrEmpty(info.Location) ? null : Path.GetFullPath(info.Location);
                if (loc != null && byLocation.TryGetValue(loc, out var fileId) && fileId.Name == null) id = fileId;
                else { id = FromPath(loc, info); if (loc != null) byLocation[loc] = id; }
                id.Name = info.Metadata.Name; id.Guid = info.Metadata.GUID; id.Version = info.Metadata.Version?.ToString();
                if (id.Dll != null) byAssemblyName[id.Dll] = id;
                bySourceName[info.Metadata.Name] = id;
                bySourceName[info.Metadata.GUID] = id;
                try { if (info.Instance != null) byAssembly[info.Instance.GetType().Assembly] = id; } catch { /* a plugin with no instance: found by its file instead */ }
            }
            PluginCount = Chainloader.PluginInfos.Count;
            Ready = true;
        }

        /// <summary>The mod a DLL file belongs to (its package from the folder under plugins/).</summary>
        static ModId FromPath(string file, PluginInfo info)
        {
            var id = new ModId { Dll = file != null ? Path.GetFileNameWithoutExtension(file) : info?.Metadata.GUID };
            if (file == null) return id;
            try
            {
                string root = Path.GetFullPath(Paths.PluginPath).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                if (!file.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return id;
                string rel = file.Substring(root.Length);
                int cut = rel.IndexOfAny(new[] { '\\', '/' });
                if (cut <= 0) return id;   // straight in plugins/: installed by hand
                id.Package = rel.Substring(0, cut);
                string manifest = Path.Combine(root, id.Package, "manifest.json");
                if (File.Exists(manifest))
                {
                    var m = Regex.Match(File.ReadAllText(manifest), "\"version_number\"\\s*:\\s*\"([^\"]+)\"");
                    if (m.Success) id.PackageVersion = m.Groups[1].Value;
                }
            }
            catch { /* no readable manifest: the mod is named by its DLL alone */ }
            return id;
        }

        internal static ModId ForFile(string file)
        {
            try { return byLocation.TryGetValue(Path.GetFullPath(file), out var id) ? id : FromPath(file, null); }
            catch { return null; }
        }

        internal static ModId ForAssemblyName(string name) =>
            name != null && byAssemblyName.TryGetValue(name, out var id) ? id : null;

        /// <summary>The plugin a BepInEx log source belongs to (plugins log under their name by default).</summary>
        internal static ModId ForSource(string sourceName) =>
            sourceName != null && bySourceName.TryGetValue(sourceName.Trim(), out var id) ? id : null;

        internal static CodeKind KindOf(Assembly asm)
        {
            if (asm == null) return CodeKind.Infrastructure;
            return kinds.GetOrAdd(asm, a =>
            {
                if (a == typeof(ModIndex).Assembly) return CodeKind.Self;
                string name = a.GetName().Name;
                if (name == "BlameFinder.Preloader") return CodeKind.Self;
                if (a.IsDynamic) return CodeKind.Infrastructure;
                if (name.StartsWith("Assembly-CSharp", StringComparison.OrdinalIgnoreCase) && !name.Contains("firstpass")) return CodeKind.Game;
                string loc = "";
                try { loc = a.Location ?? ""; } catch { /* an assembly made in memory has no location */ }
                if (loc.Length > 0)
                {
                    string full = Path.GetFullPath(loc);
                    if (full.StartsWith(Path.GetFullPath(Paths.PluginPath), StringComparison.OrdinalIgnoreCase) && !name.StartsWith("MMHOOK_", StringComparison.OrdinalIgnoreCase)) return CodeKind.Mod;
                    if (full.StartsWith(Path.GetFullPath(Paths.ManagedPath), StringComparison.OrdinalIgnoreCase)) return Framework.IsMatch(name) || !managedNames.Contains(name) ? CodeKind.Infrastructure : CodeKind.Game;
                }
                if (Framework.IsMatch(name)) return CodeKind.Infrastructure;
                if (managedNames.Contains(name)) return CodeKind.Game;
                return CodeKind.Mod;   // from memory or somewhere else: count it as a mod
            });
        }

        internal static ModId ForAssembly(Assembly asm)
        {
            if (asm == null || KindOf(asm) != CodeKind.Mod) return null;
            return byAssembly.GetOrAdd(asm, a =>
            {
                string loc = null;
                try { loc = string.IsNullOrEmpty(a.Location) ? null : a.Location; } catch { /* an assembly made in memory has no location */ }
                if (loc != null && byLocation.TryGetValue(Path.GetFullPath(loc), out var id)) return id;
                var byName = ForAssemblyName(a.GetName().Name);
                if (byName != null) return byName;
                // a plugin class in it?
                foreach (var info in Chainloader.PluginInfos.Values.ToList())
                    try { if (info.Instance != null && info.Instance.GetType().Assembly == a) return ForSource(info.Metadata.GUID); } catch { /* a plugin with no instance: try the next */ }
                return new ModId { Dll = a.GetName().Name };
            });
        }

        static Dictionary<string, Assembly> namespaces;

        /// <summary>The one mod assembly with types in this type's namespace (or the nearest enclosing one), else null.
        /// Built once from every mod assembly's types (as many as load).</summary>
        internal static Assembly ByNamespace(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            var map = namespaces;
            if (map == null)
            {
                var all = new Dictionary<string, Assembly>(StringComparer.Ordinal);
                var shared = new HashSet<string>(StringComparer.Ordinal);
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (KindOf(a) != CodeKind.Mod) continue;
                    Type[] ts;
                    try { ts = a.GetTypes(); } catch (ReflectionTypeLoadException e) { ts = e.Types; } catch { continue; }
                    foreach (var t in ts)
                    {
                        var ns = t?.Namespace;
                        if (string.IsNullOrEmpty(ns) || ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("Microsoft", StringComparison.Ordinal) || ns.StartsWith("UnityEngine", StringComparison.Ordinal)) continue;
                        if (all.TryGetValue(ns, out var had)) { if (had != a) shared.Add(ns); }
                        else all[ns] = a;
                    }
                }
                foreach (var ns in shared) all.Remove(ns);
                if (Ready) namespaces = all;
                map = all;
            }
            string n = typeName.Replace('+', '.');
            for (int d = n.LastIndexOf('.'); d > 0; d = n.LastIndexOf('.', d - 1))
                if (map.TryGetValue(n.Substring(0, d), out var asm)) return asm;
            return null;
        }

        /// <summary>The assemblies that have a type with this full name ("Ns.Outer+Inner"); cached.</summary>
        internal static Assembly[] FindType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return new Assembly[0];
            return types.GetOrAdd(fullName, n =>
            {
                var found = new List<Assembly>();
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { if (a.GetType(n, false) != null) found.Add(a); } catch { /* an assembly that can't look types up doesn't have this one */ }
                }
                return found.ToArray();
            });
        }

        internal static Type GetType(string fullName)
        {
            foreach (var a in FindType(fullName))
                try { var t = a.GetType(fullName, false); if (t != null) return t; } catch { /* an assembly that can't look types up doesn't have this one */ }
            return null;
        }
    }
}
