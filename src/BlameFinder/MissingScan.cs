using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading;
using BepInEx;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace BlameFinderMod
{
    /// <summary>One call (or field, or type) a mod uses that the installed game or mod doesn't have.</summary>
    internal sealed class MissingRef
    {
        internal ModId Mod;
        internal string File, Member, Key, Target, Kind;
        internal List<string> UsedIn = new List<string>();
    }

    /// <summary>The startup scan, on a background thread: reads every DLL under BepInEx/plugins with Mono.Cecil (it
    /// ships with BepInEx) and checks each reference into the game's assemblies, and into other installed mods, against
    /// what's really installed. A mod built for an older game version that calls a method v81 removed or changed
    /// otherwise only shows up as "MissingMethodException: Method not found", often with no stack at all.
    /// A reference is only reported if Cecil can't resolve it on disk AND the loaded assembly in memory hasn't got it
    /// either (preloader patchers can add members). References into mods that aren't installed (soft dependencies)
    /// are skipped: that's normal.
    /// Each DLL's result is kept on disk with what it depended on (<see cref="ScanCache"/>), so a later launch only reads
    /// the DLLs that are new or changed, or that refer to one that is.</summary>
    internal static class MissingScan
    {
        internal static volatile bool Done;
        internal static readonly List<MissingRef> Found = new List<MissingRef>();
        internal static int Files, Skipped;
        /// <summary>How many of <see cref="Files"/> were read with Cecil this launch; the rest came from the last launch's results.</summary>
        internal static int FilesRead;
        internal static double Seconds;
        internal static string Failure;
        /// <summary>DLLs whose loaded copy came from another file (scanned there instead), and ones loaded from memory
        /// as a different build than the file (not scanned: what runs can't be read).</summary>
        internal static readonly List<string> LoadedFromElsewhere = new List<string>(), LoadedFromMemory = new List<string>();
        /// <summary>Missing types that only sit in a DLL's reference table: no code, signature, field or attribute uses
        /// them, so the game never looks them up (F# lists every auto-opened module it saw, e.g. Mirage's FSharp.Core
        /// TaskBuilderExtensions.LowPlusPriority). Not problems; listed in the log so nothing is hidden.</summary>
        internal static readonly List<string> UnusedTypes = new List<string>();
        static volatile bool cancel;
        static Thread thread;

        static readonly Regex NotFoundMember = new Regex(@"(?:Method|Field) not found:\s*([^\r\n(]+)", RegexOptions.Compiled);
        static readonly Regex NotFoundType = new Regex(@"Could not load type '([^']+)'", RegexOptions.Compiled);
        static readonly Regex Framework = new Regex(@"^(mscorlib|netstandard|System(\..*)?|Mono\..*|Microsoft\..*|BepInEx(\..*)?|0Harmony.*|HarmonyX.*|MonoMod(\..*)?)$", RegexOptions.IgnoreCase);

        internal static void Start()
        {
            thread = new Thread(Run) { IsBackground = true, Name = "Blame Finder scan", Priority = System.Threading.ThreadPriority.BelowNormal };
            thread.Start();
        }

        internal static void Cancel() => cancel = true;

        /// <summary>"EnemyAI.EnableEnemyMesh" (short type name + member) from a Missing*Exception message, or
        /// "type:Name" from a TypeLoadException; null if the message is neither.</summary>
        internal static string Key(string message)
        {
            if (string.IsNullOrEmpty(message)) return null;
            var m = NotFoundMember.Match(message);
            if (m.Success)
            {
                string s = m.Groups[1].Value.Trim();
                int sp = s.LastIndexOf(' ');
                if (sp >= 0) s = s.Substring(sp + 1);
                var parts = s.Trim('.').Split('.', '/', '+').Where(p => p.Length > 0).ToArray();
                return parts.Length >= 2 ? parts[parts.Length - 2] + "." + parts[parts.Length - 1] : null;
            }
            var t = NotFoundType.Match(message);
            if (t.Success) return "type:" + Short(t.Groups[1].Value);
            return null;
        }

        internal static List<MissingRef> Match(string message)
        {
            string key = Key(message);
            if (key == null || !Done) return new List<MissingRef>();
            lock (Found) return Found.Where(f => f.Key == key).ToList();
        }

        static string Short(string typeName)
        {
            var parts = typeName.Split('.', '/', '+');
            return parts[parts.Length - 1];
        }

        static void Run()
        {
            var sw = Stopwatch.StartNew();
            DefaultAssemblyResolver resolver = null;
            try
            {
                var files = Directory.GetFiles(Paths.PluginPath, "*.dll", SearchOption.AllDirectories);

                // what a reference can point into: the game's assemblies and the installed mods' DLLs (HookGen's MMHOOK too)
                var targets = new HashSet<string>(Directory.GetFiles(Paths.ManagedPath, "*.dll").Select(Path.GetFileNameWithoutExtension).Where(n => !Framework.IsMatch(n)), StringComparer.OrdinalIgnoreCase);
                foreach (var f in files) targets.Add(Path.GetFileNameWithoutExtension(f));
                var loaded = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
                foreach (var a in AppDomain.CurrentDomain.GetAssemblies())
                    try { if (!a.IsDynamic && !loaded.ContainsKey(a.GetName().Name)) loaded[a.GetName().Name] = a; } catch { /* an assembly that won't give its name can't be what a reference points into */ }

                var stamps = new ScanStamps(files, loaded);
                ulong patchers = ScanStamps.OfPatchers();
                var remembered = Plugin.RememberScan ? ScanCache.Read(patchers) : new Dictionary<string, ScanEntry>();
                var entries = new List<ScanEntry>();
                string root = Path.GetFullPath(Paths.PluginPath).TrimEnd('\\', '/');

                foreach (var file in files)
                {
                    if (cancel) { Failure = "stopped (the game was closing)"; return; }
                    string name = Path.GetFileNameWithoutExtension(file);
                    if (name.StartsWith("MMHOOK_", StringComparison.OrdinalIgnoreCase)) continue;   // generated for this game version
                    var info = new FileInfo(file);
                    string rel = Path.GetFullPath(file).Substring(root.Length + 1).Replace('\\', '/');
                    if (!remembered.TryGetValue(rel, out var entry) || !StillTrue(entry, file, info, loaded, stamps))
                    {
                        if (resolver == null) resolver = MakeResolver(files);
                        entry = new ScanEntry { Path = rel, Size = info.Length, Ticks = info.LastWriteTimeUtc.Ticks };
                        try
                        {
                            FilesRead++;
                            if (!ScanFile(file, entry, resolver, targets, loaded, stamps)) { Files++; continue; }   // stopped part-way
                        }
                        catch (BadImageFormatException) { entry.NotDotNet = true; }    // not a .NET DLL (native library)
                        catch (Exception) { Skipped++; continue; }
                    }
                    entries.Add(entry);
                    if (entry.NotDotNet) { Skipped++; continue; }
                    AddResult(file, entry);
                    Files++;
                }
                if (Plugin.RememberScan && (FilesRead > 0 || entries.Count != remembered.Count))
                    try { ScanCache.Write(patchers, entries); } catch { }   // not saved: read again next launch
            }
            catch (Exception e) { Failure = e.GetType().Name + ": " + e.Message; }
            finally
            {
                try { resolver?.Dispose(); } catch { }   // lets go of every module Cecil read
                Seconds = sw.Elapsed.TotalSeconds;
                Done = true;
            }
        }

        /// <summary>Only made when some DLL has to be read.</summary>
        static DefaultAssemblyResolver MakeResolver(string[] files)
        {
            var resolver = new DefaultAssemblyResolver();
            foreach (var d in resolver.GetSearchDirectories()) resolver.RemoveSearchDirectory(d);
            resolver.AddSearchDirectory(Paths.ManagedPath);
            resolver.AddSearchDirectory(Path.Combine(Paths.BepInExRootPath, "core"));
            foreach (var dir in files.Select(Path.GetDirectoryName).Distinct(StringComparer.OrdinalIgnoreCase)) resolver.AddSearchDirectory(dir);
            return resolver;
        }

        /// <summary>Whether a result from an earlier launch still holds: the DLL, the copy the game loaded and every
        /// assembly it refers to are the same files as then.</summary>
        static bool StillTrue(ScanEntry e, string file, FileInfo info, Dictionary<string, Assembly> loaded, ScanStamps stamps)
        {
            if (e.Size != info.Length || e.Ticks != info.LastWriteTimeUtc.Ticks) return false;
            if (e.NotDotNet) return true;
            string other = LoadedElsewhere(file, e.Assembly, e.Mvid, loaded, out bool fromMemory);
            if (fromMemory != e.FromMemory || (other == null ? null : Shown(other)) != e.LoadedFrom) return false;
            if (other != null && ScanStamps.OfFile(other) != e.LoadedFromStamp) return false;
            foreach (var reference in e.References)
                if (stamps.Of(reference.Key) != reference.Value) return false;
            return true;
        }

        /// <summary>Adds one DLL's result (fresh or remembered) to what the report shows.</summary>
        static void AddResult(string file, ScanEntry e)
        {
            string dll = Path.GetFileName(file);
            var mod = e.Missing.Count > 0 ? ModIndex.ForFile(file) : null;
            lock (Found)
            {
                if (e.FromMemory) { LoadedFromMemory.Add(dll); return; }
                if (e.LoadedFrom != null) LoadedFromElsewhere.Add(dll + " (loaded from " + e.LoadedFrom + ")");
                UnusedTypes.AddRange(e.Unused);
                foreach (var x in e.Missing) { x.Mod = mod; x.File = dll; Found.Add(x); }
            }
        }

        static AssemblyDefinition Read(string file, IAssemblyResolver resolver) =>
            AssemblyDefinition.ReadAssembly(file, new ReaderParameters { AssemblyResolver = resolver, ReadingMode = ReadingMode.Deferred, InMemory = true, ReadSymbols = false });

        /// <summary>The file the game really loaded this assembly from, when that isn't the DLL under plugins/: a preloader
        /// patcher may load a fixed copy from somewhere else (BepInEx/cache) in its place. Null when the loaded copy is this
        /// file, or the assembly isn't loaded. Sets <paramref name="fromMemory"/> when it was loaded from bytes (no file)
        /// and isn't the same build as the file, so the file on disk says nothing about what runs.</summary>
        static string LoadedElsewhere(string file, string assembly, Guid mvid, Dictionary<string, Assembly> loaded, out bool fromMemory)
        {
            fromMemory = false;
            if (!loaded.TryGetValue(assembly, out var a)) return null;
            string loc = null;
            try { loc = a.Location; } catch { /* an assembly made in memory has no location */ }
            if (string.IsNullOrEmpty(loc))
            {
                try { fromMemory = a.ManifestModule.ModuleVersionId != mvid; } catch { /* builds can't be compared: taken as the same build */ }
                return null;
            }
            try
            {
                string full = Path.GetFullPath(loc);
                if (string.Equals(full, Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) return null;
                return full;
            }
            catch { return null; }
        }

        /// <summary>A path inside BepInEx/ as "BepInEx/cache/...", so the report never shows the player's user folder.</summary>
        static string Shown(string path)
        {
            try
            {
                string root = Path.GetFullPath(Paths.BepInExRootPath).TrimEnd('\\', '/');
                if (path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return "BepInEx/" + path.Substring(root.Length + 1).Replace('\\', '/');
            }
            catch { /* a path that can't be shortened is shown by its file name */ }
            return Path.GetFileName(path);
        }

        /// <summary>Reads one DLL into <paramref name="e"/>. False if the game began closing part-way (the result isn't whole).</summary>
        static bool ScanFile(string file, ScanEntry e, IAssemblyResolver resolver, HashSet<string> targets, Dictionary<string, Assembly> loaded, ScanStamps stamps)
        {
            var asm = Read(file, resolver);
            try
            {
                e.Assembly = asm.Name.Name; e.Mvid = asm.MainModule.Mvid;
                // scan what actually runs: if the game loaded this assembly from another file (a preloader's fixed copy), read that
                string other = LoadedElsewhere(file, e.Assembly, e.Mvid, loaded, out e.FromMemory);
                if (e.FromMemory) return true;
                if (other != null)
                {
                    var copy = Read(other, resolver);
                    asm.Dispose(); asm = copy;
                    e.LoadedFrom = Shown(other); e.LoadedFromStamp = ScanStamps.OfFile(other);
                }
                foreach (var name in asm.MainModule.AssemblyReferences.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase))
                    e.References.Add(new KeyValuePair<string, ulong>(name, stamps.Of(name)));
                return ScanAssembly(file, asm, e, resolver, targets, loaded);
            }
            finally { asm.Dispose(); }
        }

        static bool ScanAssembly(string file, AssemblyDefinition asm, ScanEntry e, IAssemblyResolver resolver, HashSet<string> targets, Dictionary<string, Assembly> loaded)
        {
            {
                var module = asm.MainModule;
                var missing = new Dictionary<string, MissingRef>();
                string self = asm.Name.Name;

                foreach (var tr in module.GetTypeReferences())
                {
                    if (cancel) return false;
                    string scope = ScopeOf(tr);
                    if (scope == null || scope == self || !targets.Contains(scope)) continue;
                    if (!Installed(scope, loaded, resolver)) continue;
                    if (SafeResolve(tr) != null) continue;
                    if (RuntimeHasType(tr, scope, loaded)) continue;
                    string display = TypeDisplay(tr);
                    if (!missing.ContainsKey(tr.FullName)) missing[tr.FullName] = new MissingRef { Member = display, Key = "type:" + tr.Name, Target = scope, Kind = "type" };
                }
                foreach (var mr in module.GetMemberReferences())
                {
                    if (cancel) return false;
                    if (!(mr is MethodReference) && !(mr is FieldReference)) continue;
                    var dt = mr.DeclaringType;
                    if (dt == null || dt.IsArray || dt.GetElementType().IsArray) continue;
                    string scope = ScopeOf(dt);
                    if (scope == null || scope == self || !targets.Contains(scope)) continue;
                    if (!Installed(scope, loaded, resolver)) continue;
                    object resolved = mr is MethodReference m ? (object)SafeResolve(m) : SafeResolve((FieldReference)mr);
                    if (resolved != null) continue;
                    if (SafeResolve(dt) == null) continue;   // the type itself is missing: already listed as a type
                    if (RuntimeHasMember(mr, scope, loaded)) continue;
                    string key = dt.GetElementType().Name.Split('`')[0] + "." + mr.Name;
                    if (!missing.ContainsKey(mr.FullName))
                        missing[mr.FullName] = new MissingRef { Member = MemberDisplay(mr), Key = key, Target = scope, Kind = mr is MethodReference ? "method" : "field" };
                }
                // a missing type nothing in the DLL uses is never loaded, so it can't fail (QUEUE 5ak, Mirage)
                var typeKeys = missing.Where(kv => kv.Value.Kind == "type").Select(kv => kv.Key).ToList();
                if (typeKeys.Count > 0)
                {
                    var used = UsedTypes(module);
                    foreach (var k in typeKeys)
                        if (!used.Contains(k))
                        {
                            e.Unused.Add($"{missing[k].Member} in {Path.GetFileName(file)}");
                            missing.Remove(k);
                        }
                }
                if (missing.Count == 0) return true;

                // where each one is used (only for the few DLLs that have any)
                foreach (var t in module.GetTypes())
                    foreach (var meth in t.Methods)
                    {
                        if (!meth.HasBody) continue;
                        Mono.Collections.Generic.Collection<Instruction> body;
                        try { body = meth.Body.Instructions; } catch { continue; }
                        foreach (var ins in body)
                        {
                            string full = (ins.Operand as MemberReference)?.FullName;
                            if (full == null) continue;
                            if (ins.Operand is GenericInstanceMethod gim) full = gim.ElementMethod.FullName;
                            if (missing.TryGetValue(full, out var hit) && hit.UsedIn.Count < 3)
                            {
                                string where = t.Name + "." + meth.Name;
                                if (!hit.UsedIn.Contains(where)) hit.UsedIn.Add(where);
                            }
                        }
                    }
                e.Missing.AddRange(missing.Values);
                return true;
            }
        }

        /// <summary>Full names of every type the module's code really uses: base types, interfaces, fields, properties,
        /// events, method signatures, generic constraints, locals, exception handlers, instruction operands, attributes
        /// and the declaring types and signatures of member references. Each type's parts (generic arguments, array
        /// and by-ref element types, declaring types) count as used too.</summary>
        static HashSet<string> UsedTypes(ModuleDefinition module)
        {
            var used = new HashSet<string>(StringComparer.Ordinal);
            void T(TypeReference t, int depth = 0)
            {
                if (t == null || depth > 20) return;
                if (t is TypeSpecification spec)
                {
                    if (t is GenericInstanceType git) foreach (var a in git.GenericArguments) T(a, depth + 1);
                    if (t is IModifierType mt) T(mt.ModifierType, depth + 1);
                    T(spec.ElementType, depth + 1);
                    return;
                }
                if (t is GenericParameter) return;
                if (!used.Add(t.FullName)) return;
                T(t.DeclaringType, depth + 1);
            }
            void Attrs(Mono.Cecil.ICustomAttributeProvider p)
            {
                if (p == null || !p.HasCustomAttributes) return;
                foreach (var a in p.CustomAttributes)
                {
                    T(a.AttributeType);
                    try { foreach (var arg in a.ConstructorArguments) { T(arg.Type); if (arg.Value is TypeReference tv) T(tv); } } catch { /* attribute arguments Cecil can't decode (their type isn't installed): the attribute's own type is already counted */ }
                }
            }
            void Sig(IMethodSignature m)
            {
                T(m.ReturnType);
                if (m.HasParameters) foreach (var p in m.Parameters) T(p.ParameterType);
            }
            void Generic(IGenericParameterProvider g)
            {
                if (!g.HasGenericParameters) return;
                foreach (var gp in g.GenericParameters) foreach (var c in gp.Constraints) T(c);
            }
            void Member(MemberReference mr)
            {
                if (mr == null) return;
                T(mr.DeclaringType);
                if (mr is GenericInstanceMethod gim) { foreach (var a in gim.GenericArguments) T(a); Member(gim.ElementMethod); return; }
                if (mr is MethodReference m) Sig(m);
                else if (mr is FieldReference f) T(f.FieldType);
            }
            Attrs(module); Attrs(module.Assembly);
            foreach (var t in module.GetTypes())
            {
                T(t.BaseType); Attrs(t); Generic(t);
                foreach (var i in t.Interfaces) T(i.InterfaceType);
                foreach (var f in t.Fields) { T(f.FieldType); Attrs(f); }
                foreach (var pr in t.Properties) { T(pr.PropertyType); Attrs(pr); }
                foreach (var e in t.Events) { T(e.EventType); Attrs(e); }
                foreach (var m in t.Methods)
                {
                    Sig(m); Attrs(m); Generic(m);
                    foreach (var o in m.Overrides) Member(o);
                    if (m.HasParameters) foreach (var p in m.Parameters) Attrs(p);
                    if (!m.HasBody) continue;
                    Mono.Cecil.Cil.MethodBody body;
                    try { body = m.Body; } catch { continue; }
                    foreach (var v in body.Variables) T(v.VariableType);
                    foreach (var h in body.ExceptionHandlers) T(h.CatchType);
                    foreach (var ins in body.Instructions)
                    {
                        if (ins.Operand is TypeReference tr) T(tr);
                        else if (ins.Operand is MemberReference mr) Member(mr);
                        else if (ins.Operand is CallSite cs) Sig(cs);
                    }
                }
            }
            // member references can also hang off attributes and signatures we didn't reach above
            foreach (var mr in module.GetMemberReferences()) Member(mr);
            return used;
        }

        static string ScopeOf(TypeReference t)
        {
            while (t.DeclaringType != null) t = t.DeclaringType;
            t = t.GetElementType();
            return (t.Scope as AssemblyNameReference)?.Name ?? (t.Scope as ModuleDefinition)?.Assembly?.Name?.Name;
        }

        /// <summary>Only check references into something that is installed: a missing optional mod isn't a problem.</summary>
        static bool Installed(string scope, Dictionary<string, Assembly> loaded, IAssemblyResolver resolver)
        {
            if (loaded.ContainsKey(scope)) return true;
            try { return resolver.Resolve(new AssemblyNameReference(scope, null)) != null; } catch { return false; }
        }

        static TypeDefinition SafeResolve(TypeReference t) { try { return t.Resolve(); } catch { return null; } }
        static MethodDefinition SafeResolve(MethodReference m) { try { return m.Resolve(); } catch { return null; } }
        static FieldDefinition SafeResolve(FieldReference f) { try { return f.Resolve(); } catch { return null; } }

        static string RuntimeName(TypeReference t)
        {
            t = t.GetElementType();
            return t.DeclaringType != null ? RuntimeName(t.DeclaringType) + "+" + t.Name : (string.IsNullOrEmpty(t.Namespace) ? t.Name : t.Namespace + "." + t.Name);
        }

        static Type RuntimeType(TypeReference t, string scope, Dictionary<string, Assembly> loaded)
        {
            if (!loaded.TryGetValue(scope, out var a)) return null;
            try { return a.GetType(RuntimeName(t), false); } catch { return null; }
        }

        static bool RuntimeHasType(TypeReference t, string scope, Dictionary<string, Assembly> loaded) => RuntimeType(t, scope, loaded) != null;

        /// <summary>The loaded assembly has a member of that name (and, for methods, the same number of parameters
        /// with the same type names)? Then it's there, whatever the file on disk says.</summary>
        static bool RuntimeHasMember(MemberReference mr, string scope, Dictionary<string, Assembly> loaded)
        {
            var t = RuntimeType(mr.DeclaringType, scope, loaded);
            if (t == null) return !loaded.ContainsKey(scope);   // assembly not loaded: trust Cecil
            const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            try
            {
                for (var cur = t; cur != null; cur = cur.BaseType)
                {
                    if (mr is FieldReference) { if (cur.GetField(mr.Name, all | BindingFlags.DeclaredOnly) != null) return true; continue; }
                    var m = (MethodReference)mr;
                    IEnumerable<MethodBase> cands = m.Name == ".ctor" || m.Name == ".cctor"
                        ? cur.GetConstructors(all | BindingFlags.DeclaredOnly).Cast<MethodBase>()
                        : cur.GetMethods(all | BindingFlags.DeclaredOnly).Where(x => x.Name == m.Name).Cast<MethodBase>();
                    foreach (var c in cands)
                    {
                        var ps = c.GetParameters();
                        if (ps.Length != m.Parameters.Count) continue;
                        bool same = true;
                        for (int i = 0; i < ps.Length && same; i++)
                        {
                            var want = m.Parameters[i].ParameterType;
                            if (want.IsGenericParameter || want.ContainsGenericParameter || ps[i].ParameterType.IsGenericParameter) continue;
                            same = Bare(ps[i].ParameterType.Name) == Bare(want.Name);
                        }
                        if (same) return true;
                    }
                }
            }
            catch { return true; }   // can't tell: don't accuse
            return false;
        }

        static string Bare(string n) => n.TrimEnd('&', '*').Replace("[]", "").Split('`')[0];

        static readonly Dictionary<string, string> Keywords = new Dictionary<string, string>
        {
            ["System.Void"] = "void",
            ["System.Boolean"] = "bool",
            ["System.Single"] = "float",
            ["System.Double"] = "double",
            ["System.Int32"] = "int",
            ["System.UInt32"] = "uint",
            ["System.Int64"] = "long",
            ["System.UInt64"] = "ulong",
            ["System.Int16"] = "short",
            ["System.UInt16"] = "ushort",
            ["System.Byte"] = "byte",
            ["System.SByte"] = "sbyte",
            ["System.String"] = "string",
            ["System.Object"] = "object",
            ["System.Char"] = "char",
        };

        static string TypeDisplay(TypeReference t)
        {
            if (t == null) return "?";
            if (t is ByReferenceType br) return "ref " + TypeDisplay(br.ElementType);
            if (t is ArrayType at) return TypeDisplay(at.ElementType) + "[]";
            if (t is GenericInstanceType git) return TypeDisplay(git.ElementType).Split('`')[0] + "<" + string.Join(", ", git.GenericArguments.Select(TypeDisplay)) + ">";
            if (Keywords.TryGetValue(t.FullName, out var k)) return k;
            return (t.DeclaringType != null ? TypeDisplay(t.DeclaringType) + "." : "") + t.Name;
        }

        static string MemberDisplay(MemberReference mr)
        {
            string owner = TypeDisplay(mr.DeclaringType);
            if (mr is MethodReference m) return owner + "." + m.Name + "(" + string.Join(", ", m.Parameters.Select(p => TypeDisplay(p.ParameterType))) + ")";
            return owner + "." + mr.Name + " (field)";
        }
    }
}
