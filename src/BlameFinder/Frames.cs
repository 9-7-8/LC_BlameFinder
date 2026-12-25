using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;

namespace BlameFinderMod
{
    /// <summary>One line of a stack trace, and what we could find out about it.</summary>
    internal sealed class Frame
    {
        internal string Text;          // the line as shown (trimmed)
        internal string TypeName;      // "Ns.Outer+Inner"
        internal string MethodName;
        internal Assembly Asm;
        internal CodeKind Kind = CodeKind.Infrastructure;
        internal ModId Mod;
        /// <summary>Harmony's patched copy of a method ("DMD&lt;Type::Method&gt;"), or MonoMod's hook/trampoline for one.</summary>
        internal string TargetType, TargetMethod;
        internal bool IsHarmonyCopy, IsMonoModHook;
        /// <summary>A MonoMod/HookGen hook: the method's first parameter is On.Type+orig_Method.</summary>
        internal string HookOf;

        internal string Target => TargetType == null ? null : Short(TargetType) + "." + TargetMethod;
        internal string Where => Pretty(Short(TypeName), MethodName);

        static readonly Regex Coroutine = new Regex(@"^(.+)\+<([^>]+)>d__\d+$");
        static readonly Regex Lambda = new Regex(@"^<([^>]+)>b__");

        /// <summary>"IngamePlayerSettings+&lt;waitToLoadSettings&gt;d__21.MoveNext" reads as
        /// "IngamePlayerSettings.waitToLoadSettings (coroutine)"; lambdas say which method they're in.</summary>
        static string Pretty(string type, string method)
        {
            var c = Coroutine.Match(type);
            if (c.Success) return c.Groups[1].Value + "." + c.Groups[2].Value + " (coroutine)";
            var l = Lambda.Match(method ?? "");
            if (l.Success) return type.Replace("+<>c", "") + "." + l.Groups[1].Value + " (lambda)";
            return type + "." + method;
        }

        internal static string Short(string typeName)
        {
            if (typeName == null) return "?";
            int i = typeName.LastIndexOf('.');
            return i >= 0 ? typeName.Substring(i + 1) : typeName;
        }
    }

    /// <summary>Reads stack traces in both formats a Lethal Company log has: Unity's ("Ns.Type.Method (Args) (at
    /// file:line)") and Mono's exception text ("  at Ns.Type.Method () [0x00006] in &lt;guid&gt;:IL_0006"), and turns
    /// System.Diagnostics stack traces Blame Finder captures itself into the same frames.</summary>
    internal static class Frames
    {
        static readonly Regex Patched = new Regex(@"\b(DMD|Hook|Trampoline)<([^:<>]+)::([^>]+)>", RegexOptions.Compiled);
        static readonly Regex Orig = new Regex(@"\bOn\.([\w.+`]+)\+orig_([\w`]+)", RegexOptions.Compiled);
        static readonly Regex Generic = new Regex(@"\[[^\[\]]*\]", RegexOptions.Compiled);

        /// <summary>Frames from a Unity stack trace (every line) and from "at ..." lines inside the message itself
        /// (mods often log an exception's ToString(), which carries its own stack).</summary>
        internal static List<Frame> FromText(string message, string stack, int max)
        {
            var list = new List<Frame>();
            if (!string.IsNullOrEmpty(message) && message.IndexOf("\n", StringComparison.Ordinal) >= 0)
                foreach (var line in message.Split('\n'))
                {
                    var t = line.Trim();
                    if (t.StartsWith("at ", StringComparison.Ordinal)) Add(list, t, max);
                }
            if (!string.IsNullOrEmpty(stack))
                foreach (var line in stack.Split('\n')) Add(list, line.Trim(), max);
            return list;
        }

        static void Add(List<Frame> list, string line, int max)
        {
            if (list.Count >= max) return;
            var f = Parse(line);
            if (f != null) list.Add(f);
        }

        internal static Frame Parse(string line)
        {
            if (line.Length == 0 || line.StartsWith("Rethrow as ", StringComparison.Ordinal) || line.StartsWith("---", StringComparison.Ordinal) || line == "Stack trace:") return null;
            string t = line.StartsWith("at ", StringComparison.Ordinal) ? line.Substring(3) : line;
            var f = new Frame { Text = line };
            var pm = Patched.Match(t);
            if (pm.Success)
            {
                f.TargetType = pm.Groups[2].Value; f.TargetMethod = pm.Groups[3].Value;
                f.IsHarmonyCopy = pm.Groups[1].Value == "DMD";
                f.IsMonoModHook = !f.IsHarmonyCopy;
                return f;   // generated code: belongs to nobody, but tells us which game method is patched
            }
            if (t.StartsWith("(wrapper ", StringComparison.Ordinal)) { int w = t.IndexOf(") ", StringComparison.Ordinal); if (w < 0) return null; t = t.Substring(w + 2); }
            var om = Orig.Match(t);
            if (om.Success) f.HookOf = Frame.Short(om.Groups[1].Value.Replace('+', '.')) + "." + om.Groups[2].Value;
            int paren = t.IndexOf('(');
            string name = (paren > 0 ? t.Substring(0, paren) : t).Trim();
            if (name.Length == 0 || name.IndexOf(' ') >= 0) return null;   // not a frame (a message line)
            name = Generic.Replace(name, "").Replace(':', '.');   // Unity writes Debug.LogError stacks as "Type:Method (args)"
            // Ns.Type+Nested.Method; method names can hold dots (explicit interface methods), so try each split
            int dot = name.Length;
            for (int tries = 0; tries < 6; tries++)
            {
                dot = name.LastIndexOf('.', dot - 1);
                if (dot <= 0) break;
                string type = name.Substring(0, dot);
                var found = ModIndex.FindType(type);
                if (found.Length == 0) continue;
                f.TypeName = type; f.MethodName = name.Substring(dot + 1);
                f.Asm = Pick(found);
                break;
            }
            if (f.TypeName == null)
            {
                int d = name.LastIndexOf('.');
                f.TypeName = d > 0 ? name.Substring(0, d) : name; f.MethodName = d > 0 ? name.Substring(d + 1) : "";
                // A type no loaded assembly would hand over by name (it failed to load, or the name is a compiler's) is
                // matched by its namespace to the one mod that has types there; skipping such a frame would hand the blame
                // to a mod further down the stack
                f.Asm = ModIndex.ByNamespace(f.TypeName);
            }
            Classify(f);
            return f;
        }

        /// <summary>The same type name in several assemblies: a mod's copy is the likelier one to be in a stack.</summary>
        static Assembly Pick(Assembly[] found)
        {
            foreach (var a in found) if (ModIndex.KindOf(a) == CodeKind.Mod) return a;
            return found[0];
        }

        static void Classify(Frame f)
        {
            f.Kind = f.Asm == null ? CodeKind.Infrastructure : ModIndex.KindOf(f.Asm);
            if (f.Kind == CodeKind.Mod) f.Mod = ModIndex.ForAssembly(f.Asm);
        }

        /// <summary>The frames of a stack Blame Finder captured itself, without the logging calls on top
        /// (Debug.LogError, ManualLogSource.LogError, Unity's callback and our own handler).</summary>
        internal static List<Frame> FromCaptured(StackTrace st, int max)
        {
            var list = new List<Frame>();
            if (st == null) return list;
            bool started = false;
            for (int i = 0; i < st.FrameCount && list.Count < max; i++)
            {
                MethodBase m = null;
                try { m = st.GetFrame(i)?.GetMethod(); } catch { /* a frame whose method can't be read is treated as having none */ }
                if (m == null) continue;
                var dt = m.DeclaringType;
                string typeName = dt?.FullName ?? "";
                if (!started)
                {
                    if (dt == null) { if (!m.Name.StartsWith("DMD<", StringComparison.Ordinal)) continue; }
                    else if (dt == typeof(Errors) || dt == typeof(Errors.Listener) || dt == typeof(Frames) || typeName.StartsWith("BlameFinderLaunch.", StringComparison.Ordinal) || IsLogging(typeName)) continue;
                    started = true;
                }
                if (dt == null)
                {
                    var p = Parse("(wrapper dynamic-method) " + m.Name + "()");
                    if (p != null) list.Add(p);
                    continue;
                }
                var f = new Frame { Text = typeName + "." + m.Name + " (captured)", TypeName = typeName, MethodName = m.Name, Asm = dt.Assembly };
                var ps = SafeParams(m);
                if (ps.Length > 0 && ps[0].ParameterType.FullName is string pn)
                {
                    var om = Orig.Match(pn);
                    if (om.Success) f.HookOf = Frame.Short(om.Groups[1].Value.Replace('+', '.')) + "." + om.Groups[2].Value;
                }
                var pm = Patched.Match(m.Name);
                if (pm.Success) { f.TargetType = pm.Groups[2].Value; f.TargetMethod = pm.Groups[3].Value; f.IsHarmonyCopy = pm.Groups[1].Value == "DMD"; f.IsMonoModHook = !f.IsHarmonyCopy; }
                else Classify(f);
                list.Add(f);
            }
            return list;
        }

        static ParameterInfo[] SafeParams(MethodBase m) { try { return m.GetParameters(); } catch { return new ParameterInfo[0]; } }

        static bool IsLogging(string t) =>
            t.StartsWith("BepInEx.Logging.", StringComparison.Ordinal) || t == "UnityEngine.Debug" || t == "UnityEngine.Logger" ||
            t == "UnityEngine.DebugLogHandler" || t == "UnityEngine.Application" || t.StartsWith("BepInEx.Logging", StringComparison.Ordinal);
    }
}
