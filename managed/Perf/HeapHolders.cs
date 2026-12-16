// KKS RT Bridge, VRAM line (2026-12-12: the single instance's memory is to come down further). What the managed heap is made of.
//
// A light scene's instance keeps about 4.6 GB of private memory in RAM; its managed heap is the largest part, about 2 GB (1.3-2.1
// GB live, 1.6-1.8 GB of it still at the title after a walk). [Performance] Find holders of the managed heap walks, once, from
// every static field of the loaded plugins and the game and every field of every live component, through plain managed objects,
// arrays and collections (one visited set, depth 12, at most 40 s), stopping at Unity objects, and reports:
//   - per root field: the MB of primitive arrays and strings of BigBytes or more first reached from it;
//   - the largest single arrays, with the path's last field names;
//   - per type: how many instances were reached and their shallow size (estimated from the fields), for the many-small-objects case.
// An object is credited to the first root that reaches it (statics before components). What the walk does not reach - locals,
// finalizer queues, thread stacks, objects only Unity's native side holds - is the gap to the live heap, printed too.
//
// A diagnostic for test runs: seconds of stall, and reading static fields runs their types' static constructors. Plugin and type
// names appear in what it reports, as they must to find the holder; whatever is done about it is judged by shape.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class HeapHolders
    {
        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const int MaxDepth = 12;
        private const double MaxSeconds = 40.0;
        private const int BigBytes = 64 * 1024;

        private readonly ConfigEntry<bool> _now;
        private readonly ManualLogSource _log;
        private bool _was;

        private Dictionary<object, int> _seen;
        private readonly Dictionary<Type, FieldInfo[]> _fields = new Dictionary<Type, FieldInfo[]>();
        private readonly Dictionary<Type, long> _typeSize = new Dictionary<Type, long>();
        private Dictionary<Type, long[]> _types; // type -> instances, shallow bytes
        private List<KeyValuePair<long, string>> _largest;
        private System.Diagnostics.Stopwatch _clock;
        private long _rootBytes, _walked, _smallBytes;
        private string _lastField, _rootName;
        // 2026-12-12: which root fields still reach a card's data object (ChaFile), and whether a character the game lists uses it:
        // the extended save data (ExtendedSave.internalCharaDictionary, weak keys) lives exactly as long as its ChaFile does
        private Dictionary<string, HashSet<object>> _chaFiles;

        internal static void Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var h = new HeapHolders(config, log);
            host.StartCoroutine(h.EveryFrame());
        }

        private HeapHolders(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _now = config.Bind("Performance", "Find holders of the managed heap", false,
                "2026-12-12 (VRAM line): turning this on runs one walk of the managed heap from the plugins' and the game's static fields " +
                "and every live component, and logs which fields hold its large arrays, the largest arrays, and the most numerous types. " +
                "Up to 40 s of stall: for test runs.");
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null;
                bool on = _now.Value;
                if (on && !_was)
                {
                    try { Walk(); }
                    catch (Exception e) { _log.LogWarning("Managed heap: failed (" + e.GetType().Name + ": " + e.Message + ")"); }
                    _seen = null;
                    _types = null;
                    _chaFiles = null;
                    _saved = null;
                    _largest = null;
                }
                _was = on;
            }
        }

        private void Walk()
        {
            double live = GC.GetTotalMemory(true) / 1048576.0;
            _clock = System.Diagnostics.Stopwatch.StartNew();
            _seen = new Dictionary<object, int>(Identity.Instance);
            _types = new Dictionary<Type, long[]>();
            _largest = new List<KeyValuePair<long, string>>();
            _walked = _smallBytes = 0;
            _chaFiles = new Dictionary<string, HashSet<object>>();
            ReadSaveData(); // right after the collection: the walk below holds what it meets
            var roots = new Dictionary<string, long>();
            long total = 0;

            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                string name = assembly.GetName().Name;
                if (Skipped(name))
                    continue;
                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types; }
                catch (Exception) { continue; }
                foreach (Type type in types)
                {
                    if (type == null || type.ContainsGenericParameters)
                        continue;
                    FieldInfo[] fields;
                    try { fields = type.GetFields(Statics); }
                    catch (Exception) { continue; }
                    foreach (FieldInfo field in fields)
                    {
                        if (field.IsLiteral || field.FieldType.IsPrimitive || field.FieldType.IsEnum || field.FieldType.IsPointer)
                            continue;
                        object value;
                        try { value = field.GetValue(null); }
                        catch (Exception) { continue; }
                        total += Root(roots, name + ":" + type.FullName + "." + field.Name + " (static)", value, field.Name);
                    }
                }
            }
            foreach (MonoBehaviour b in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (b == null)
                    continue;
                for (Type t = b.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    if (Skipped(t.Assembly.GetName().Name))
                        break;
                    foreach (FieldInfo field in t.GetFields(Instances))
                    {
                        if (field.FieldType.IsPrimitive || field.FieldType.IsEnum || field.FieldType.IsPointer)
                            continue;
                        object value;
                        try { value = field.GetValue(b); }
                        catch (Exception) { continue; }
                        // one line per component type and field, not per component
                        total += Root(roots, t.Assembly.GetName().Name + ":" + t.FullName + "." + field.Name + " (components)", value, field.Name);
                    }
                }
            }

            var byRoot = new List<KeyValuePair<string, long>>(roots);
            byRoot.Sort((a, b) => b.Value.CompareTo(a.Value));
            _largest.Sort((a, b) => b.Key.CompareTo(a.Key));
            LogChaFiles();
            var byType = new List<KeyValuePair<Type, long[]>>(_types);
            byType.Sort((a, b) => b.Value[1].CompareTo(a.Value[1]));
            _log.LogInfo("Managed heap (" + _clock.ElapsedMilliseconds + " ms" + (_clock.Elapsed.TotalSeconds > MaxSeconds ? ", STOPPED at the time cap" : "") +
                         "): " + _walked + " objects reached; large arrays and strings " + Mb(total) + " MB, small objects about " + Mb(_smallBytes) +
                         " MB; live heap " + live.ToString("0", CultureInfo.InvariantCulture) + " MB");
            for (int i = 0; i < Math.Min(25, byRoot.Count); i++)
                if (byRoot[i].Value >= 1 << 20)
                    _log.LogInfo("Managed heap:   root " + Mb(byRoot[i].Value) + " MB  " + byRoot[i].Key);
            for (int i = 0; i < Math.Min(15, _largest.Count); i++)
                _log.LogInfo("Managed heap:   array " + Mb(_largest[i].Key) + " MB  " + _largest[i].Value);
            for (int i = 0; i < Math.Min(15, byType.Count); i++)
                _log.LogInfo("Managed heap:   type " + Mb(byType[i].Value[1]) + " MB in " + byType[i].Value[0] + "  " + byType[i].Key.FullName);
        }

        private Dictionary<object, long> _saved;
        private int _deadCards;
        private long _deadBytes;

        /// <summary>ExtendedSave's cards and the bytes of each. Its WeakKeyDictionary drops a collected card's data only when another
        /// card's is set, and its enumerator leaves such cards out: the entries are read from its own table instead.</summary>
        private void ReadSaveData()
        {
            _saved = new Dictionary<object, long>(Identity.Instance);
            _deadCards = 0;
            _deadBytes = 0;
            try
            {
                Type save = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    save = save ?? a.GetType("ExtensibleSaveFormat.ExtendedSave", false);
                object weak = save?.GetField("internalCharaDictionary", Statics)?.GetValue(null);
                if (!(weak?.GetType().GetField("_items", Instances)?.GetValue(weak) is IDictionary items))
                {
                    _log.LogInfo("Managed heap:   ExtendedSave's table not found");
                    return;
                }
                foreach (object bucket in items.Values)
                    foreach (object entry in (IEnumerable)bucket)
                    {
                        Type pair = entry.GetType();
                        object card = ((WeakReference)pair.GetProperty("Key").GetValue(entry, null)).Target;
                        long bytes = SavedBytes(pair.GetProperty("Value").GetValue(entry, null) as IDictionary);
                        if (card == null)
                        {
                            _deadCards++;
                            _deadBytes += bytes;
                        }
                        else
                            _saved[card] = bytes;
                    }
            }
            catch (Exception e)
            {
                _log.LogInfo("Managed heap:   ExtendedSave's table not read (" + e.GetType().Name + ": " + e.Message + ")");
            }
        }

        // plugin id -> PluginData { Dictionary<string, object> data }: the arrays and strings directly in it (the textures are byte[])
        private static long SavedBytes(IDictionary plugins)
        {
            long bytes = 0;
            if (plugins != null)
                foreach (object plugin in plugins.Values)
                    if (plugin?.GetType().GetField("data")?.GetValue(plugin) is IDictionary data)
                        foreach (object value in data.Values)
                            bytes += value is byte[] raw ? raw.LongLength : value is string text ? text.Length * 2L : 0L;
            return bytes;
        }

        private void LogChaFiles()
        {
            var used = new HashSet<object>(Identity.Instance);
            int characters = 0;
            foreach (ChaControl cha in Resources.FindObjectsOfTypeAll<ChaControl>())
                if (cha != null)
                {
                    characters++;
                    if (cha.chaFile != null)
                        used.Add(cha.chaFile);
                }
            var reached = new HashSet<object>(Identity.Instance);
            foreach (HashSet<object> files in _chaFiles.Values)
                reached.UnionWith(files);
            int inUse = 0, held = 0, unknown = 0;
            long inUseBytes = 0, heldBytes = 0, unknownBytes = 0;
            foreach (KeyValuePair<object, long> card in _saved)
                if (used.Contains(card.Key)) { inUse++; inUseBytes += card.Value; }
                else if (reached.Contains(card.Key)) { held++; heldBytes += card.Value; }
                else { unknown++; unknownBytes += card.Value; }
            _log.LogInfo("Managed heap:   extended save data (" + characters + " characters alive): card collected, data still kept " + _deadCards + " = " +
                         Mb(_deadBytes) + " MB; card of a live character " + inUse + " = " + Mb(inUseBytes) + " MB; card of no live character, held by a root below " +
                         held + " = " + Mb(heldBytes) + " MB; alive, holder not found " + unknown + " = " + Mb(unknownBytes) + " MB");
            var holders = new List<KeyValuePair<string, HashSet<object>>>(_chaFiles);
            holders.Sort((a, b) => b.Value.Count.CompareTo(a.Value.Count));
            foreach (KeyValuePair<string, HashSet<object>> h in holders.GetRange(0, Math.Min(15, holders.Count)))
            {
                int orphans = 0;
                long bytes = 0;
                foreach (object f in h.Value)
                    if (!used.Contains(f))
                    {
                        orphans++;
                        if (_saved.TryGetValue(f, out long own))
                            bytes += own;
                    }
                _log.LogInfo("Managed heap:   card objects reached from " + h.Key + ": " + h.Value.Count + ", of no live character " + orphans + " (extended data " + Mb(bytes) + " MB)");
            }
        }

        private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture);

        private long Root(Dictionary<string, long> roots, string where, object value, string field)
        {
            if (value == null || _clock.Elapsed.TotalSeconds > MaxSeconds)
                return 0;
            _rootBytes = 0;
            _rootName = where;
            _lastField = field;
            Visit(value, 0);
            if (_rootBytes > 0)
            {
                roots.TryGetValue(where, out long had);
                roots[where] = had + _rootBytes;
            }
            return _rootBytes;
        }

        private void Big(object array, long bytes)
        {
            _rootBytes += bytes;
            _largest.Add(new KeyValuePair<long, string>(bytes, array.GetType().Name + " via ." + _lastField));
            if (_largest.Count > 4000)
            {
                _largest.Sort((a, b) => b.Key.CompareTo(a.Key));
                _largest.RemoveRange(200, _largest.Count - 200);
            }
        }

        private void Visit(object o, int depth)
        {
            if (o == null || depth > MaxDepth || ((_walked & 1023) == 0 && _clock.Elapsed.TotalSeconds > MaxSeconds))
                return;
            // a live component is a root of its own, and a texture's memory is native; a destroyed one is only its managed half now,
            // and what it still points at (a gone character's card data) stays alive through it - walked like any object
            if (o is UnityEngine.Object u && u != null)
                return;
            Type t = o.GetType();
            if (o is ChaFile)
            {
                if (!_chaFiles.TryGetValue(_rootName, out HashSet<object> files))
                    _chaFiles[_rootName] = files = new HashSet<object>(Identity.Instance);
                files.Add(o);
            }
            if (o is string s)
            {
                if (_seen.ContainsKey(s))
                    return;
                _seen[s] = depth;
                long bytes = 24 + 2L * s.Length;
                if (bytes >= BigBytes)
                    Big(s, bytes);
                else
                    _smallBytes += bytes;
                return;
            }
            if (t.IsPrimitive || t.IsEnum || t == typeof(decimal) || t.IsPointer || typeof(Delegate).IsAssignableFrom(t))
                return;
            if (!t.IsValueType)
            {
                if (_seen.TryGetValue(o, out int was) && was <= depth)
                    return;
                bool first = !_seen.ContainsKey(o);
                _seen[o] = depth;
                if (first)
                {
                    _walked++;
                    long shallow = Shallow(o, t);
                    if (!_types.TryGetValue(t, out long[] a))
                        _types[t] = a = new long[2];
                    a[0]++;
                    a[1] += shallow;
                    if (!(o is Array && shallow >= BigBytes))
                        _smallBytes += shallow;
                }
                else if (o is Array)
                    return; // re-expanded shallower for its elements only below; its own bytes are counted once
            }
            if (o is Array array)
            {
                Type e = t.GetElementType();
                long size = Shallow(o, t);
                if (e.IsPrimitive || e.IsEnum)
                {
                    if (size >= BigBytes)
                        Big(array, size);
                    return;
                }
                if (size >= BigBytes && e.IsValueType)
                    Big(array, size);
                if (e.IsValueType && !HasReferences(e))
                    return;
                foreach (object item in array)
                    Visit(item, depth + 1);
                return;
            }
            if (o is IDictionary dictionary)
            {
                try
                {
                    foreach (DictionaryEntry entry in dictionary)
                    {
                        Visit(entry.Key, depth + 1);
                        Visit(entry.Value, depth + 1);
                    }
                }
                catch (Exception)
                {
                }
                return;
            }
            foreach (FieldInfo f in FieldsOf(t))
            {
                object v;
                try { v = f.GetValue(o); }
                catch (Exception) { continue; }
                if (v == null)
                    continue;
                _lastField = f.Name;
                Visit(v, depth + 1);
            }
        }

        private readonly Dictionary<Type, bool> _references = new Dictionary<Type, bool>();

        private bool HasReferences(Type valueType)
        {
            if (_references.TryGetValue(valueType, out bool has))
                return has;
            _references[valueType] = false;
            foreach (FieldInfo f in valueType.GetFields(Instances))
                if (!f.FieldType.IsValueType || (!f.FieldType.IsPrimitive && !f.FieldType.IsEnum && HasReferences(f.FieldType)))
                    has = true;
            return _references[valueType] = has;
        }

        private FieldInfo[] FieldsOf(Type t)
        {
            if (_fields.TryGetValue(t, out FieldInfo[] cached))
                return cached;
            var list = new List<FieldInfo>();
            try
            {
                for (Type x = t; x != null && x != typeof(object); x = x.BaseType)
                    foreach (FieldInfo f in x.GetFields(Instances))
                        if (!f.FieldType.IsPrimitive && !f.FieldType.IsEnum && !f.FieldType.IsPointer && f.FieldType != typeof(decimal) &&
                            !typeof(Delegate).IsAssignableFrom(f.FieldType))
                            list.Add(f);
            }
            catch (Exception)
            {
            }
            return _fields[t] = list.ToArray();
        }

        // an estimate: header and the fields' own sizes; an array's elements
        private long Shallow(object o, Type t)
        {
            if (o is Array a)
            {
                Type e = t.GetElementType();
                long item = e.IsValueType ? SizeOf(e) : IntPtr.Size;
                return 24 + a.LongLength * item;
            }
            if (_typeSize.TryGetValue(t, out long size))
                return size;
            size = 16;
            try
            {
                for (Type x = t; x != null && x != typeof(object); x = x.BaseType)
                    foreach (FieldInfo f in x.GetFields(Instances))
                        size += f.FieldType.IsValueType ? SizeOf(f.FieldType) : IntPtr.Size;
            }
            catch (Exception)
            {
            }
            return _typeSize[t] = size;
        }

        private long SizeOf(Type t)
        {
            if (t.IsEnum)
                t = Enum.GetUnderlyingType(t);
            if (t == typeof(bool) || t == typeof(byte) || t == typeof(sbyte)) return 1;
            if (t == typeof(char) || t == typeof(short) || t == typeof(ushort)) return 2;
            if (t == typeof(int) || t == typeof(uint) || t == typeof(float)) return 4;
            if (t == typeof(long) || t == typeof(ulong) || t == typeof(double)) return 8;
            if (t == typeof(IntPtr) || t == typeof(UIntPtr)) return IntPtr.Size;
            try { return Marshal.SizeOf(t); }
            catch (Exception)
            {
                long size = 0;
                foreach (FieldInfo f in t.GetFields(Instances))
                    size += f.FieldType.IsValueType ? (f.FieldType == t ? 0 : SizeOf(f.FieldType)) : IntPtr.Size;
                return Math.Max(1, size);
            }
        }

        private static bool Skipped(string assembly) =>
            assembly.StartsWith("System", StringComparison.Ordinal) || assembly == "mscorlib" || assembly.StartsWith("Mono.", StringComparison.Ordinal) ||
            assembly.StartsWith("UnityEngine", StringComparison.Ordinal) || assembly.StartsWith("Unity.", StringComparison.Ordinal) ||
            assembly == "0Harmony" || assembly.StartsWith("MonoMod", StringComparison.Ordinal) || assembly.StartsWith("netstandard", StringComparison.Ordinal);

        private sealed class Identity : IEqualityComparer<object>
        {
            internal static readonly Identity Instance = new Identity();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
