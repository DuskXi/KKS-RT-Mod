// KKS RT Bridge, VRAM line (2026-11-13 evening). Who still reaches the render textures nothing draws from.
//
// What the evening's runs left (docs/vram/泄漏持有者_20261113.md section 8): 17 characters kept on one map, six rounds of outfit
// changes, the game's own way or the bot's - render textures grew 14 -> 29-31 GB with unified shading on or off alike, Unity's
// unload of unused assets plus a full collection freed 0.8-1.8 GB of it, and at the title with no character left 15.5 GB stayed:
// 849 composites made during the outfit changes (10.3 GB), Material Editor's converted normal maps, alpha masks. All of them
// "idle user": some Material object references them, but no enabled renderer on an active object uses that material. Only 8
// destroyed characters were still held by other plugins' statics, too few to hold 849 composites. Something else holds them.
//
// This looks, once, when the switch goes on, in two passes:
//   1. Renderers of every state (Resources.FindObjectsOfTypeAll: disabled, on inactive objects, outside any scene): one whose
//      material reaches such a texture holds it as long as the renderer exists. Grouped by the renderer's root object, its
//      state and its scene - clothes that were deactivated or parked instead of destroyed show here.
//   2. The rest - textures whose materials are on no renderer at all: a bounded walk from every static field of the loaded
//      plugins and the game, and every field of every live component, through plain managed objects, arrays and collections
//      (depth 6, one visited set for the whole scan, at most 30 s), stopping at Unity objects: a Material that reaches such a texture, or the
//      texture itself, is a hit for the field the walk started from. Reported per root field, MB reached (each texture counted
//      once per root).
// What neither pass finds is held natively or through a path deeper than the walk; the report says how much that is.
//
// A diagnostic for test runs: reading a static field runs its type's static constructor, and the walk takes seconds. Plugin and
// type names appear in what it reports, as they must to find the holder; whatever is done about it is judged by shape.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class TextureHolders
    {
        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        // 2026-11-13 23:50: the first scan stopped at a count cap of 200 000 objects because every root walked shared structures
        // again from scratch, so "found from fields: 0" meant "not looked at". Now one visited set for the whole scan (the first
        // root that reaches an object is credited with it), a deeper walk and a time cap instead of a count cap.
        private const int MaxDepth = 6;
        private const double MaxSeconds = 30.0;

        internal sealed class Group
        {
            internal string Where;
            internal long Bytes;
            internal int Textures;
        }

        internal sealed class Result
        {
            internal long TargetBytes, ByRenderersBytes, ByFieldsBytes, UnfoundBytes;
            internal int Targets, ByRenderers, ByFields, Unfound, ObjectsWalked;
            internal bool WalkTimedOut;
            internal long Ms;
            internal readonly List<Group> Renderers = new List<Group>();
            internal readonly List<Group> Fields = new List<Group>();
        }

        /// <summary><paramref name="holders"/>: the ledger's texture instance id -> hold class; the targets are the idle-user ones.</summary>
        internal static Result Scan(Dictionary<int, int> holders, int idleUserClass)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = new Result();
            var targets = new Dictionary<int, long>(); // render texture id -> bytes
            foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (rt == null || !rt.IsCreated())
                    continue;
                int id = rt.GetInstanceID();
                if (holders.TryGetValue(id, out int hold) && hold == idleUserClass)
                    targets[id] = MemoryLedger.Bytes(rt);
            }
            foreach (long b in targets.Values)
                r.TargetBytes += b;
            r.Targets = targets.Count;

            // materials -> the targets each reaches
            var reachedBy = new Dictionary<int, List<int>>();
            var ids = new List<int>();
            foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (m == null)
                    continue;
                List<int> hit = null;
                m.GetTexturePropertyNameIDs(ids);
                foreach (int p in ids)
                {
                    Texture t = m.GetTexture(p);
                    if (t != null && targets.ContainsKey(t.GetInstanceID()))
                        (hit ?? (hit = new List<int>())).Add(t.GetInstanceID());
                }
                if (hit != null)
                    reachedBy[m.GetInstanceID()] = hit;
            }

            // 1. renderers of every state
            var explained = new HashSet<int>();
            var byRoot = new Dictionary<string, KeyValuePair<HashSet<int>, string>>();
            foreach (Renderer renderer in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (renderer == null)
                    continue;
                HashSet<int> mine = null;
                foreach (Material m in renderer.sharedMaterials)
                    if (m != null && reachedBy.TryGetValue(m.GetInstanceID(), out List<int> hit))
                        foreach (int id in hit)
                            (mine ?? (mine = new HashSet<int>())).Add(id);
                if (mine == null)
                    continue;
                GameObject go = renderer.gameObject;
                Transform root = renderer.transform.root;
                string state = (renderer.enabled ? "enabled" : "disabled") + ", " + (go.activeInHierarchy ? "active" : go.activeSelf ? "parent inactive" : "inactive") +
                               ", " + (go.scene.IsValid() ? "scene " + go.scene.name : "no scene") + (go.hideFlags != HideFlags.None ? ", hideFlags " + go.hideFlags : "");
                string key = "root '" + (root != null ? root.name : "?") + "' (" + state + ")";
                if (!byRoot.TryGetValue(key, out var set))
                    byRoot[key] = set = new KeyValuePair<HashSet<int>, string>(new HashSet<int>(), key);
                foreach (int id in mine)
                {
                    set.Key.Add(id);
                    explained.Add(id);
                }
            }
            foreach (var kv in byRoot.Values)
                r.Renderers.Add(GroupOf(kv.Key, kv.Value, targets));
            r.Renderers.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            foreach (int id in explained)
            {
                r.ByRenderers++;
                r.ByRenderersBytes += targets[id];
            }

            // 2. what no renderer holds: walk managed roots
            var rest = new HashSet<int>();
            foreach (int id in targets.Keys)
                if (!explained.Contains(id))
                    rest.Add(id);
            var restMaterials = new Dictionary<int, List<int>>();
            foreach (var kv in reachedBy)
            {
                List<int> left = kv.Value.FindAll(rest.Contains);
                if (left.Count > 0)
                    restMaterials[kv.Key] = left;
            }
            var walker = new Walker(rest, restMaterials);
            var foundByField = new HashSet<int>();
            if (rest.Count > 0)
            {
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
                            if (field.IsLiteral || !Walkable(field.FieldType))
                                continue;
                            object value;
                            try { value = field.GetValue(null); }
                            catch (Exception) { continue; }
                            Root(walker, value, name + ":" + type.FullName + "." + field.Name + " (static)", r, targets, foundByField);
                        }
                    }
                }
                foreach (MonoBehaviour behaviour in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
                {
                    if (behaviour == null)
                        continue;
                    for (Type t = behaviour.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    {
                        if (Skipped(t.Assembly.GetName().Name))
                            break;
                        foreach (FieldInfo field in t.GetFields(Instances))
                        {
                            if (!Walkable(field.FieldType))
                                continue;
                            object value;
                            try { value = field.GetValue(behaviour); }
                            catch (Exception) { continue; }
                            Root(walker, value, t.Assembly.GetName().Name + ":" + t.FullName + "." + field.Name + " (on " + behaviour.gameObject.name +
                                 (behaviour.gameObject.activeInHierarchy ? "" : ", inactive") + ")", r, targets, foundByField);
                        }
                    }
                }
            }
            r.Fields.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            foreach (int id in foundByField)
            {
                r.ByFields++;
                r.ByFieldsBytes += targets[id];
            }
            foreach (int id in rest)
                if (!foundByField.Contains(id))
                {
                    r.Unfound++;
                    r.UnfoundBytes += targets[id];
                }
            r.ObjectsWalked = walker.Walked;
            r.WalkTimedOut = walker.OutOfTime;
            r.Ms = watch.ElapsedMilliseconds;
            return r;
        }

        private static void Root(Walker walker, object value, string where, Result r, Dictionary<int, long> targets, HashSet<int> found)
        {
            if (value == null || walker.OutOfTime)
                return;
            HashSet<int> hits = walker.From(value);
            if (hits.Count == 0)
                return;
            r.Fields.Add(GroupOf(hits, where, targets));
            found.UnionWith(hits);
        }

        private static Group GroupOf(HashSet<int> ids, string where, Dictionary<int, long> targets)
        {
            var g = new Group { Where = where };
            foreach (int id in ids)
            {
                g.Textures++;
                g.Bytes += targets[id];
            }
            return g;
        }

        private static bool Skipped(string assembly) =>
            assembly.StartsWith("System", StringComparison.Ordinal) || assembly == "mscorlib" || assembly.StartsWith("Mono.", StringComparison.Ordinal) ||
            assembly.StartsWith("UnityEngine", StringComparison.Ordinal) || assembly.StartsWith("Unity.", StringComparison.Ordinal) ||
            assembly == "0Harmony" || assembly.StartsWith("MonoMod", StringComparison.Ordinal) || assembly.StartsWith("netstandard", StringComparison.Ordinal);

        private static bool Walkable(Type t) =>
            !(t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || typeof(Delegate).IsAssignableFrom(t) || t.IsPointer);

        private sealed class Walker
        {
            private readonly HashSet<int> _textures;
            private readonly Dictionary<int, List<int>> _materials;
            private readonly Dictionary<Type, FieldInfo[]> _fields = new Dictionary<Type, FieldInfo[]>();
            // 2026-11-14 (review): object -> the shallowest depth it was met at. A plain visited set with a depth cap turned holders
            // into "not found": an object first met deep (its children cut by the cap) was skipped when met again shallower
            private readonly Dictionary<object, int> _seen = new Dictionary<object, int>(Identity.Instance);
            private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
            private HashSet<int> _hits;
            internal int Walked;
            internal bool OutOfTime => _clock.Elapsed.TotalSeconds > MaxSeconds;

            internal Walker(HashSet<int> textures, Dictionary<int, List<int>> materials)
            {
                _textures = textures;
                _materials = materials;
            }

            internal HashSet<int> From(object value)
            {
                _hits = new HashSet<int>();
                Visit(value, 0);
                return _hits;
            }

            private void Visit(object o, int depth)
            {
                if (o == null || ((Walked & 1023) == 0 && OutOfTime))
                    return;
                if (o is UnityEngine.Object u)
                {
                    if (ReferenceEquals(u, null))
                        return;
                    int id;
                    try { id = u.GetInstanceID(); }
                    catch (Exception) { return; }
                    if (_textures.Contains(id))
                        _hits.Add(id);
                    else if (_materials.TryGetValue(id, out List<int> through))
                        _hits.UnionWith(through);
                    return; // never into Unity objects: a component is a root of its own
                }
                Type t = o.GetType();
                if (!Walkable(t) || depth > MaxDepth)
                    return;
                if (!t.IsValueType)
                {
                    if (_seen.TryGetValue(o, out int was) && was <= depth)
                        return;
                    _seen[o] = depth;
                }
                Walked++;
                // 2026-11-14 (review): a collection another thread changes under the walk throws; only that one is given up
                if (o is IDictionary dictionary)
                {
                    try
                    {
                        foreach (DictionaryEntry e in dictionary)
                        {
                            Visit(e.Key, depth + 1);
                            Visit(e.Value, depth + 1);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    return;
                }
                if (o is Array array)
                {
                    if (!Walkable(t.GetElementType()))
                        return;
                    foreach (object item in array)
                        Visit(item, depth + 1);
                    return;
                }
                if (o is ICollection collection) // List<T>, HashSet<T>, Queue<T>...: materialised, not lazy
                {
                    try
                    {
                        foreach (object item in collection)
                            Visit(item, depth + 1);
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
                    Visit(v, depth + 1);
                }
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
                            if (Walkable(f.FieldType))
                                list.Add(f);
                }
                catch (Exception)
                {
                }
                return _fields[t] = list.ToArray();
            }
        }

        private sealed class Identity : IEqualityComparer<object>
        {
            internal static readonly Identity Instance = new Identity();
            public new bool Equals(object a, object b) => ReferenceEquals(a, b);
            public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
        }
    }
}
