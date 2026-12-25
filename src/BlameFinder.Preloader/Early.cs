using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BepInEx;
using BepInEx.Logging;

namespace BlameFinderLaunch
{
    /// <summary>One error or exception logged before the Blame Finder plugin's Awake.</summary>
    public sealed class EarlyError
    {
        public string Level, Source, Message;
        public StackTrace Stack;   // taken while the code that logged it was still running
        public DateTime Time;
    }

    /// <summary>Errors logged before the plugin loads. BepInEx loads plugins in GUID order, so most mods (GUIDs before
    /// "nine78.blamefinder") run their Awake first, and an error there (a bundle that won't load, a LogError) would
    /// never reach the plugin's listeners. This listener runs from the preloader on, keeps those errors with a stack
    /// taken on the spot, and hands them to the plugin, which then takes over. It only reads the log.</summary>
    public static class EarlyErrors
    {
        const int Max = 2000, MaxStacks = 300;
        static readonly object gate = new object();
        static List<EarlyError> kept = new List<EarlyError>();
        static volatile bool open;
        static int dropped, stacks;
        static Listener listener;

        internal static void Start()
        {
            if (AppDomain.CurrentDomain.GetData("nine78.blamefinder.early") != null) return;   // a second copy installed
            AppDomain.CurrentDomain.SetData("nine78.blamefinder.early", "on");
            if (!SettingOn()) return;
            open = true;
            try { Logger.Listeners.Add(listener = new Listener()); } catch { open = false; }
        }

        /// <summary>Called once by the plugin's Awake, after its own listeners are in place: everything kept so far.
        /// The early listener stops and is removed.</summary>
        public static List<EarlyError> TakeOver(out int lost)
        {
            List<EarlyError> result;
            lock (gate) { open = false; result = kept; kept = new List<EarlyError>(); lost = dropped; }
            try { if (listener != null) Logger.Listeners.Remove(listener); } catch { /* already removed */ }
            listener = null;
            return result;
        }

        /// <summary>The plugin's "Blame errors" setting (Parts section), read from its config file: on unless it says false.</summary>
        static bool SettingOn()
        {
            try
            {
                string cfg = Path.Combine(Paths.ConfigPath, "nine78.blamefinder.cfg");
                if (!File.Exists(cfg)) return true;
                foreach (var l in File.ReadAllLines(cfg))
                {
                    var t = l.Trim();
                    if (t.StartsWith("Blame errors", StringComparison.OrdinalIgnoreCase) && t.Contains("="))
                        return !t.Substring(t.IndexOf('=') + 1).Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch { /* no readable cfg (a first launch): the default applies */ }
            return true;
        }

        sealed class Listener : ILogListener
        {
            [ThreadStatic] static bool busy;

            public void LogEvent(object sender, LogEventArgs e)
            {
                if (!open || (e.Level & (LogLevel.Error | LogLevel.Fatal)) == 0 || busy) return;
                busy = true;
                try
                {
                    var rec = new EarlyError { Level = e.Level.ToString(), Source = e.Source?.SourceName ?? "?", Message = e.Data?.ToString() ?? "", Time = DateTime.Now };
                    lock (gate)
                    {
                        if (!open) return;
                        if (kept.Count >= Max) { dropped++; return; }
                        if (stacks < MaxStacks) { stacks++; try { rec.Stack = new StackTrace(1, false); } catch { /* no stack: kept without one */ } }
                        kept.Add(rec);
                    }
                }
                catch { /* inside the log path: an error thrown here would be logged and come straight back */ }
                finally { busy = false; }
            }

            public void Dispose() { }
        }
    }
}
