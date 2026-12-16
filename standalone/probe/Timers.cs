// KKSR Probe: load timing (WP8, docs/standalone/开发任务书.md: "先做一件事：给宿主的加载过程加计时"). Read-only: every method named
// in timers.txt beside the DLL (one "Type::Method" a line, all overloads of that name; "*OnReload" = every KKAPI character
// controller's OnReload) gets a Harmony prefix and postfix that only count calls and time (inclusive: a nested call is in its
// caller's time too). Nothing is changed. Only in a session (a bot run, a renderer instance), in the game's test copy and in an
// instance alike, so their numbers compare. Read with the dump section "timing" ({"sections": ["timing"], "reset": true}).
// Coroutines (IEnumerator methods) are timed for their creation only - their work is in the frames after.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace KKSR.Probe
{
    internal static class Timers
    {
        private sealed class Stat
        {
            internal string Name;
            internal long Calls;
            internal long Ticks;
            internal long Inner; // 2026-12-12: of it in other timed methods it called (main thread): Ticks - Inner is its own
            internal long MaxTicks;
            internal long FirstAt = -1, LastAt;
            internal Dictionary<string, int> Callers; // "Type::Method <- Type::Method" by count, for the lines marked !callers
        }

        private static readonly Dictionary<MethodBase, Stat> Stats = new Dictionary<MethodBase, Stat>();
        private static readonly object Gate = new object();
        private static readonly long Origin = Stopwatch.GetTimestamp();
        private static readonly List<string> Missing = new List<string>();
        private static int _patched;

        internal static void Install(string listPath, ManualLogSource log)
        {
            _main = System.Threading.Thread.CurrentThread.ManagedThreadId;
            if (!File.Exists(listPath))
            {
                log.LogInfo("KKSR Probe: no timers.txt: load timing off");
                return;
            }
            var harmony = new Harmony("kksr.probe.timers");
            var pre = new HarmonyMethod(typeof(Timers), nameof(Pre));
            var post = new HarmonyMethod(typeof(Timers), nameof(Post));
            foreach (string raw in File.ReadAllLines(listPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                    continue;
                // 2026-11-17 (WP8 8e / 8a): "Type::Method !callers" also counts who calls it (two frames up)
                bool callers = line.EndsWith("!callers", StringComparison.Ordinal);
                if (callers)
                    line = line.Substring(0, line.Length - "!callers".Length).Trim();
                foreach (MethodBase m in Resolve(line))
                {
                    try
                    {
                        lock (Gate)
                            if (Stats.ContainsKey(m))
                                continue;
                        harmony.Patch(m, prefix: pre, postfix: post);
                        lock (Gate)
                            Stats[m] = new Stat
                            {
                                Name = m.DeclaringType.FullName + "::" + m.Name + "(" + string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name).ToArray()) + ")",
                                Callers = callers ? new Dictionary<string, int>() : null,
                            };
                        _patched++;
                    }
                    catch (Exception e)
                    {
                        Missing.Add(line + ": " + e.GetType().Name + " " + e.Message);
                    }
                }
            }
            log.LogInfo("KKSR Probe: load timing on " + _patched + " methods" + (Missing.Count > 0 ? "; not found or not patched: " + string.Join("; ", Missing.ToArray()) : ""));
        }

        private static IEnumerable<MethodBase> Resolve(string line)
        {
            if (line == "*OnReload")
            {
                Type baseType = AccessTools.TypeByName("KKAPI.Chara.CharaCustomFunctionController");
                if (baseType == null)
                {
                    Missing.Add("*OnReload: no KKAPI");
                    yield break;
                }
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try
                    {
                        types = a.GetTypes();
                    }
                    catch (ReflectionTypeLoadException e)
                    {
                        types = e.Types.Where(t => t != null).ToArray();
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    foreach (Type t in types)
                    {
                        if (t == null || t.IsAbstract || !baseType.IsAssignableFrom(t))
                            continue;
                        MethodInfo m = t.GetMethod("OnReload", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        if (m != null && !m.IsAbstract)
                            yield return m;
                    }
                }
                yield break;
            }
            int sep = line.LastIndexOf("::", StringComparison.Ordinal);
            if (sep <= 0)
            {
                Missing.Add(line + ": not Type::Method");
                yield break;
            }
            Type type = AccessTools.TypeByName(line.Substring(0, sep));
            string name = line.Substring(sep + 2);
            if (type == null)
            {
                Missing.Add(line + ": no type");
                yield break;
            }
            int found = 0;
            foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (m.Name == name && !m.IsAbstract && !m.ContainsGenericParameters)
                {
                    found++;
                    yield return m;
                }
            if (found == 0)
                Missing.Add(line + ": no method");
        }

        // 2026-12-12: the timed methods open now on the main thread, innermost last: (start, time in timed methods called from it).
        // One that threw never closes: it is dropped when one opened before it closes (by its start)
        private static readonly List<KeyValuePair<long, long>> Open = new List<KeyValuePair<long, long>>();
        private static int _main = -1;

        private static void Pre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
            if (System.Threading.Thread.CurrentThread.ManagedThreadId == _main)
                Open.Add(new KeyValuePair<long, long>(__state, 0));
        }

        private static void Post(MethodBase __originalMethod, long __state)
        {
            long now = Stopwatch.GetTimestamp();
            long took = now - __state, inner = 0;
            if (System.Threading.Thread.CurrentThread.ManagedThreadId == _main)
            {
                int at = Open.FindLastIndex(o => o.Key == __state);
                if (at >= 0)
                {
                    inner = Open[at].Value;
                    Open.RemoveRange(at, Open.Count - at);
                    if (at > 0)
                        Open[at - 1] = new KeyValuePair<long, long>(Open[at - 1].Key, Open[at - 1].Value + took);
                }
            }
            lock (Gate)
            {
                if (__originalMethod == null || !Stats.TryGetValue(__originalMethod, out Stat s))
                    return;
                s.Calls++;
                s.Ticks += took;
                s.Inner += inner;
                if (took > s.MaxTicks)
                    s.MaxTicks = took;
                if (s.FirstAt < 0)
                    s.FirstAt = __state - Origin;
                s.LastAt = now - Origin;
                if (s.Callers != null)
                {
                    string who = Caller();
                    s.Callers[who] = s.Callers.TryGetValue(who, out int n) ? n + 1 : 1;
                }
            }
        }

        // the two frames above the timed method (the Harmony wrapper and this patch's frames skipped)
        internal static string Caller(Type skip = null)
        {
            var names = new List<string>();
            foreach (StackFrame f in new StackTrace(2, false).GetFrames() ?? new StackFrame[0])
            {
                MethodBase m = f.GetMethod();
                if (m == null || m.DeclaringType == typeof(Timers) || (skip != null && m.DeclaringType == skip))
                    continue;
                string n = (m.DeclaringType != null ? m.DeclaringType.FullName : "?") + "::" + m.Name;
                if (n.Contains("DMD<") || n.StartsWith("HarmonyLib", StringComparison.Ordinal))
                    continue;
                names.Add(n);
                if (names.Count == 3)
                    break;
            }
            return string.Join(" <- ", names.ToArray());
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        // the counts so far, slowest first; reset: from zero again afterwards
        internal static object Snapshot(bool reset)
        {
            var rows = new List<object>();
            lock (Gate)
            {
                foreach (Stat s in Stats.Values.Where(x => x.Calls > 0).OrderByDescending(x => x.Ticks))
                {
                    var row = new JObj
                    {
                        { "method", s.Name }, { "calls", s.Calls }, { "ms", Ms(s.Ticks) }, { "selfMs", Ms(s.Ticks - s.Inner) }, { "maxMs", Ms(s.MaxTicks) },
                        { "firstS", Math.Round(s.FirstAt / (double)Stopwatch.Frequency, 2) }, { "lastS", Math.Round(s.LastAt / (double)Stopwatch.Frequency, 2) },
                    };
                    if (s.Callers != null)
                        row["callers"] = s.Callers.OrderByDescending(k => k.Value).Select(k => (object)(k.Value + " x " + k.Key)).ToList();
                    rows.Add(row);
                }
                if (reset)
                    foreach (Stat s in Stats.Values)
                    {
                        s.Calls = s.Ticks = s.Inner = s.MaxTicks = s.LastAt = 0;
                        s.FirstAt = -1;
                        s.Callers?.Clear();
                    }
            }
            return new JObj { { "patched", _patched }, { "missing", Missing.Select(x => (object)x).ToList() }, { "methods", rows }, { "phases", Phases.Snapshot(reset) } };
        }
    }
}
