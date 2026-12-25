using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;

namespace BlameFinderMod
{
    /// <summary>What the startup scan found in one DLL, and what that answer depended on: the DLL itself, the copy the
    /// game really loaded, and every assembly it refers to.</summary>
    internal sealed class ScanEntry
    {
        internal string Path;            // under BepInEx/plugins
        internal long Size, Ticks;
        internal bool NotDotNet;         // a native library: nothing to scan
        internal string Assembly;        // its assembly name
        internal Guid Mvid;              // and build id, as on disk
        internal bool FromMemory;        // the game runs another build of it, loaded from memory: not scanned
        internal string LoadedFrom;      // "BepInEx/cache/..." when the game loaded a copy from another file (that copy was scanned)
        internal ulong LoadedFromStamp;
        internal readonly List<KeyValuePair<string, ulong>> References = new List<KeyValuePair<string, ulong>>();
        internal readonly List<MissingRef> Missing = new List<MissingRef>();
        internal readonly List<string> Unused = new List<string>();
    }

    /// <summary>Cheap fingerprints of the files a scan result depends on: path, size and last-write time, never the
    /// contents. An assembly's stamp covers every file of that name the scan can resolve it to, and the loaded copy
    /// when the game didn't load it from one of those files.</summary>
    internal sealed class ScanStamps
    {
        readonly Dictionary<string, ulong> byAssembly = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Assembly> loaded;
        readonly Dictionary<string, ulong> answers = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);

        internal ScanStamps(string[] pluginFiles, Dictionary<string, Assembly> loaded)
        {
            this.loaded = loaded;
            Add(Directory.GetFiles(Paths.ManagedPath, "*.dll"));
            Add(Directory.GetFiles(System.IO.Path.Combine(Paths.BepInExRootPath, "core"), "*.dll"));
            Add(pluginFiles);
        }

        void Add(string[] dlls)
        {
            foreach (var file in dlls)
            {
                string name = System.IO.Path.GetFileNameWithoutExtension(file);
                byAssembly.TryGetValue(name, out ulong sum);
                byAssembly[name] = sum + OfFile(file);   // a sum: the order the files are listed in doesn't matter
                files.Add(System.IO.Path.GetFullPath(file));
            }
        }

        /// <summary>0 for an assembly that isn't installed.</summary>
        internal ulong Of(string assembly)
        {
            if (answers.TryGetValue(assembly, out ulong stamp)) return stamp;
            byAssembly.TryGetValue(assembly, out stamp);
            // what the game runs isn't always one of those files: a preloader can load a changed copy from memory or from elsewhere
            if (loaded.TryGetValue(assembly, out var a))
                try
                {
                    string at = a.Location;
                    if (string.IsNullOrEmpty(at)) stamp += Hash(a.ManifestModule.ModuleVersionId.ToString());
                    else if (!files.Contains(System.IO.Path.GetFullPath(at))) stamp += OfFile(at);
                }
                catch { /* an assembly that can't be stamped is left out; the DLL's own stamp still guards the entry */ }
            return answers[assembly] = stamp;
        }

        /// <summary>Every DLL under BepInEx/patchers: a preloader patcher can change what any assembly has once loaded.</summary>
        internal static ulong OfPatchers()
        {
            ulong sum = 0;
            try { foreach (var file in Directory.GetFiles(Paths.PatcherPluginPath, "*.dll", SearchOption.AllDirectories)) sum += OfFile(file); } catch { /* no patchers folder: nothing to stamp */ }
            return sum;
        }

        internal static ulong OfFile(string file)
        {
            try
            {
                var info = new FileInfo(file);
                return info.Exists ? Hash(System.IO.Path.GetFullPath(file).ToLowerInvariant() + "|" + info.Length + "|" + info.LastWriteTimeUtc.Ticks) : 0;
            }
            catch { return 0; }
        }

        static ulong Hash(string s)
        {
            ulong h = 14695981039346656037UL;   // FNV-1a
            foreach (char c in s) { h ^= c; h *= 1099511628211UL; }
            return h;
        }
    }

    /// <summary>The scan's results from the last launch: BepInEx/cache/BlameFinder/scan.bin. A list written by another
    /// Blame Finder version, or with other preloader patchers installed, is ignored, and so is a damaged one.</summary>
    internal static class ScanCache
    {
        const string Magic = "BLAMEFINDERSCAN";
        const int Format = 1;

        static string FilePath => System.IO.Path.Combine(Paths.CachePath, "BlameFinder", "scan.bin");

        internal static Dictionary<string, ScanEntry> Read(ulong patchers)
        {
            var result = new Dictionary<string, ScanEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(FilePath)) return result;
                using (var r = new BinaryReader(File.OpenRead(FilePath), Encoding.UTF8))
                {
                    if (r.ReadString() != Magic || r.ReadInt32() != Format || r.ReadString() != Plugin.Version || r.ReadUInt64() != patchers) return result;
                    for (int n = r.ReadInt32(); n > 0; n--)
                    {
                        var e = new ScanEntry { Path = r.ReadString(), Size = r.ReadInt64(), Ticks = r.ReadInt64(), NotDotNet = r.ReadBoolean(), Assembly = r.ReadString(), Mvid = new Guid(r.ReadBytes(16)), FromMemory = r.ReadBoolean() };
                        string from = r.ReadString();
                        e.LoadedFrom = from.Length > 0 ? from : null;
                        e.LoadedFromStamp = r.ReadUInt64();
                        for (int i = r.ReadInt32(); i > 0; i--) e.References.Add(new KeyValuePair<string, ulong>(r.ReadString(), r.ReadUInt64()));
                        for (int i = r.ReadInt32(); i > 0; i--)
                        {
                            var m = new MissingRef { Member = r.ReadString(), Key = r.ReadString(), Target = r.ReadString(), Kind = r.ReadString() };
                            for (int u = r.ReadInt32(); u > 0; u--) m.UsedIn.Add(r.ReadString());
                            e.Missing.Add(m);
                        }
                        for (int i = r.ReadInt32(); i > 0; i--) e.Unused.Add(r.ReadString());
                        result[e.Path] = e;
                    }
                }
            }
            catch { result.Clear(); }   // damaged: every DLL is read again
            return result;
        }

        internal static void Write(ulong patchers, List<ScanEntry> entries)
        {
            string temp = FilePath + ".tmp";
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath));
            using (var w = new BinaryWriter(File.Create(temp), Encoding.UTF8))
            {
                w.Write(Magic); w.Write(Format); w.Write(Plugin.Version); w.Write(patchers); w.Write(entries.Count);
                foreach (var e in entries)
                {
                    w.Write(e.Path); w.Write(e.Size); w.Write(e.Ticks); w.Write(e.NotDotNet); w.Write(e.Assembly ?? ""); w.Write(e.Mvid.ToByteArray()); w.Write(e.FromMemory);
                    w.Write(e.LoadedFrom ?? ""); w.Write(e.LoadedFromStamp);
                    w.Write(e.References.Count);
                    foreach (var reference in e.References) { w.Write(reference.Key); w.Write(reference.Value); }
                    w.Write(e.Missing.Count);
                    foreach (var m in e.Missing)
                    {
                        w.Write(m.Member); w.Write(m.Key); w.Write(m.Target); w.Write(m.Kind);
                        w.Write(m.UsedIn.Count);
                        foreach (var where in m.UsedIn) w.Write(where);
                    }
                    w.Write(e.Unused.Count);
                    foreach (var type in e.Unused) w.Write(type);
                }
            }
            if (File.Exists(FilePath)) File.Delete(FilePath);
            File.Move(temp, FilePath);
        }
    }
}
