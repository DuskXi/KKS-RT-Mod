// KKSR Host (2026-11-18, the reload leak: character and map materials and the characters' composed render textures stay alive
// after their scene is gone, Resources.UnloadUnusedAssets running as usual - something managed holds them). Read only.
//
//   holders {assemblies: "KKS_RTBridge,KKSRT.Sdk,KK_Plugins,Assembly-CSharp,..."}  ->  {fields: [[assembly:Type.field, objects, dead], ...]}
//
// Every static field of every type in those assemblies, and every instance field of every live MonoBehaviour of them: a
// field holding a Unity object, or a collection (list, set, dictionary keys and values, arrays; one level into a value that
// is itself a collection) of them, counted - "objects": Unity objects referenced (alive or destroyed), "dead": of those, the
// ones Unity has destroyed (a managed reference to a destroyed object), plus how many are Materials / Textures. Compared
// between two titles, the fields whose counts grow by a load are the holders.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KKSR.Host
{
    internal sealed class ReferenceComparer : IEqualityComparer<object>
    {
        internal static readonly ReferenceComparer Instance = new ReferenceComparer();
        public new bool Equals(object a, object b) => ReferenceEquals(a, b);
        public int GetHashCode(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
    }

    internal static class Holders
    {
        internal static void Register()
        {
            HostCommands.Register("holders", Run);
        }

        private const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            string wanted = HostCommands.Str(request, "assemblies", "KKS_RTBridge,KKSRT.Sdk,KK_Plugins,Assembly-CSharp,KKAPI,KKS_GraphicsPort,KKSR.Host,KKS_RTBot");
            var names = new HashSet<string>(wanted.Split(',').Select(s => s.Trim()), StringComparer.OrdinalIgnoreCase);
            var rows = new List<object[]>();
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
            {
                string an = a.GetName().Name;
                if (!names.Any(n => an.StartsWith(n, StringComparison.OrdinalIgnoreCase)))
                    continue;
                Type[] types;
                try
                {
                    types = a.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    types = e.Types.Where(t => t != null).ToArray();
                }
                foreach (Type t in types)
                {
                    if (t.ContainsGenericParameters)
                        continue;
                    FieldInfo[] fields;
                    try
                    {
                        fields = t.GetFields(All | BindingFlags.Static | BindingFlags.Instance);
                    }
                    catch (Exception)
                    {
                        continue;
                    }
                    List<UnityEngine.Object> instances = null;
                    foreach (FieldInfo f in fields)
                    {
                        if (f.IsLiteral || f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.FieldType.IsEnum)
                            continue;
                        if (f.IsStatic)
                        {
                            object v;
                            try
                            {
                                v = f.GetValue(null);
                            }
                            catch (Exception)
                            {
                                continue;
                            }
                            Add(rows, an + ":" + t.FullName + "." + f.Name, v);
                        }
                        else if (typeof(MonoBehaviour).IsAssignableFrom(t))
                        {
                            if (instances == null)
                                instances = Resources.FindObjectsOfTypeAll(t).ToList();
                            int i = 0;
                            foreach (UnityEngine.Object o in instances)
                            {
                                object v;
                                try
                                {
                                    v = f.GetValue(o);
                                }
                                catch (Exception)
                                {
                                    continue;
                                }
                                Add(rows, an + ":" + t.FullName + "." + f.Name + (instances.Count > 1 ? "#" + i : ""), v);
                                i++;
                            }
                        }
                    }
                }
            }
            int top = HostCommands.Int(request, "top", 80);
            result["fields"] = rows.Where(r => (int)r[1] > 0).OrderByDescending(r => (int)r[1]).Take(top).Select(r => (object)r.ToList()).ToList();
            result["fieldCount"] = rows.Count;
            yield break;
        }

        private static void Add(List<object[]> rows, string name, object v)
        {
            if (v == null)
                return;
            int objects = 0, dead = 0, materials = 0, textures = 0;
            // 2026-11-18: one level into plain objects too (a cache of containers each holding a texture: Material Editor's
            // TextureContainer), with a visited set against cycles
            var visited = new HashSet<object>(ReferenceComparer.Instance);
            void One(object x)
            {
                if (x is UnityEngine.Object u)
                {
                    objects++;
                    if (u == null)
                        dead++;
                    else if (u is Material)
                        materials++;
                    else if (u is Texture)
                        textures++;
                }
            }
            void Walk(object x, int depth)
            {
                if (x == null)
                    return;
                if (x is UnityEngine.Object)
                {
                    One(x);
                    return;
                }
                if (depth > 2 || x is string || x is Delegate || x.GetType().IsPrimitive || x.GetType().IsEnum)
                    return;
                if (!x.GetType().IsValueType && !visited.Add(x))
                    return;
                if (!(x is IEnumerable))
                {
                    // a plain object: its own fields, one level
                    if (depth > 1)
                        return;
                    foreach (FieldInfo f in x.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (f.FieldType.IsPrimitive || f.FieldType == typeof(string) || f.FieldType.IsEnum)
                            continue;
                        object y;
                        try
                        {
                            y = f.GetValue(x);
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        if (y is UnityEngine.Object)
                            One(y);
                        else if (y is IEnumerable && !(y is string))
                            Walk(y, depth + 1);
                    }
                    return;
                }
                if (x is IDictionary d)
                {
                    foreach (DictionaryEntry e in d)
                    {
                        Walk(e.Key, depth + 1);
                        Walk(e.Value, depth + 1);
                    }
                }
                else if (x is IEnumerable en)
                {
                    int n = 0;
                    foreach (object y in en)
                    {
                        Walk(y, depth + 1);
                        if (++n > 200000)
                            break;
                    }
                }
            }
            Walk(v, 0);
            if (objects > 0)
                rows.Add(new object[] { name, objects, dead, materials, textures });
        }
    }
}
