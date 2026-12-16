// KKS RT Bridge, VRAM line (2026-11-13). Who still holds characters that are gone.
//
// What the measurements of 11-13 left: at the title after a walk of four maps, with unified shading off, 7.2 GB of render
// textures and 7.5 GB of live managed heap remained, and Unity's unload of unused assets plus a full collection freed none
// of it - all of it still referenced. With unified shading off the bridge's material dictionaries hold nothing. A destroyed
// character's managed ChaControl object, if anything keeps it reachable, still points at her materials, her composites
// (CustomTextureCreate's render textures) and her card data: that alone would hold both. Unity's FindObjectsOfType cannot
// see such an object - it is destroyed on the native side - so the only way to find it is to look at what holds it.
//
// This looks, once, when the switch goes on: every static field of every loaded type, and every instance field of every live
// MonoBehaviour, whose DECLARED type can hold a ChaControl - a ChaControl itself, a collection or array whose element type
// is or contains ChaControl, or an untyped collection - one level into collections, and one more into their elements'
// ChaControl-typed fields (a list of controllers, each with its character). A ChaControl that compares equal to null under
// Unity's operator but is not a null reference is a destroyed one still held. Reported per field: how many destroyed, how
// many live. Only fields whose declared type qualifies are read, so a type that cannot hold a character is never touched
// (reading a static field runs its type's static constructor).
//
// A diagnostic: plugin and type names appear in what it reports, as they must to find the holder. Whatever is done about it
// afterwards is judged by shape, not by those names.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class CharacterHolders
    {
        private const BindingFlags Statics = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private const BindingFlags Instances = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        internal sealed class Holder
        {
            internal string Where;
            internal int Destroyed, Live;
        }

        /// <summary>The fields holding at least one character, most destroyed first; and the distinct destroyed ones found.</summary>
        internal static List<Holder> Scan(out int distinctDestroyed, out int fieldsRead, out long ms)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var found = new List<Holder>();
            var destroyed = new HashSet<ChaControl>(ReferenceComparer.Instance);
            fieldsRead = 0;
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
                        if (field.IsLiteral || !MayHold(field.FieldType))
                            continue;
                        object value;
                        try { value = field.GetValue(null); fieldsRead++; }
                        catch (Exception) { continue; }
                        Count(value, name + ":" + type.FullName + "." + field.Name + " (static)", found, destroyed);
                    }
                }
            }
            // live components: plugin controllers, the game's managers
            foreach (MonoBehaviour behaviour in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (behaviour == null)
                    continue;
                Type type = behaviour.GetType();
                if (Skipped(type.Assembly.GetName().Name))
                    continue;
                for (Type t = type; t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    foreach (FieldInfo field in t.GetFields(Instances | BindingFlags.DeclaredOnly))
                    {
                        if (!MayHold(field.FieldType))
                            continue;
                        object value;
                        try { value = field.GetValue(behaviour); fieldsRead++; }
                        catch (Exception) { continue; }
                        // a component's own character is not a holder of a gone one unless that character is destroyed
                        Count(value, t.Assembly.GetName().Name + ":" + t.FullName + "." + field.Name + " (on " + behaviour.gameObject.name + ")",
                              found, destroyed);
                    }
                }
            }
            found.Sort((a, b) => b.Destroyed != a.Destroyed ? b.Destroyed.CompareTo(a.Destroyed) : b.Live.CompareTo(a.Live));
            distinctDestroyed = destroyed.Count;
            ms = watch.ElapsedMilliseconds;
            return found;
        }

        private static bool Skipped(string assembly) =>
            assembly.StartsWith("System", StringComparison.Ordinal) || assembly == "mscorlib" || assembly.StartsWith("Mono.", StringComparison.Ordinal) ||
            assembly.StartsWith("UnityEngine", StringComparison.Ordinal) || assembly.StartsWith("Unity.", StringComparison.Ordinal) ||
            assembly == "0Harmony" || assembly.StartsWith("MonoMod", StringComparison.Ordinal) || assembly.StartsWith("netstandard", StringComparison.Ordinal);

        // a field whose declared type could hold a character, directly or one collection deep
        private static bool MayHold(Type t)
        {
            if (t == typeof(ChaControl) || typeof(ChaControl).IsAssignableFrom(t))
                return true;
            if (t.IsArray)
                return MayHoldElement(t.GetElementType());
            if (t.IsGenericType)
                foreach (Type arg in t.GetGenericArguments())
                    if (MayHoldElement(arg))
                        return true;
            // untyped collections: could hold anything
            return t == typeof(IDictionary) || t == typeof(IList) || t == typeof(ArrayList) || t == typeof(Hashtable) || t == typeof(ICollection);
        }

        private static bool MayHoldElement(Type t) =>
            t == typeof(ChaControl) || typeof(ChaControl).IsAssignableFrom(t) || t == typeof(object) || HasCharacterField(t);

        // an element type with its own ChaControl field (a controller holding its character)
        private static readonly Dictionary<Type, FieldInfo[]> CharacterFields = new Dictionary<Type, FieldInfo[]>();

        private static bool HasCharacterField(Type t) => t != null && !t.IsPrimitive && t != typeof(string) && FieldsOf(t).Length > 0;

        private static FieldInfo[] FieldsOf(Type t)
        {
            if (CharacterFields.TryGetValue(t, out FieldInfo[] cached))
                return cached;
            var list = new List<FieldInfo>();
            try
            {
                for (Type x = t; x != null && x != typeof(object) && x != typeof(MonoBehaviour); x = x.BaseType)
                    foreach (FieldInfo f in x.GetFields(Instances | BindingFlags.DeclaredOnly))
                        if (f.FieldType == typeof(ChaControl) || typeof(ChaControl).IsAssignableFrom(f.FieldType))
                            list.Add(f);
            }
            catch (Exception)
            {
            }
            return CharacterFields[t] = list.ToArray();
        }

        private static void Count(object value, string where, List<Holder> found, HashSet<ChaControl> destroyed)
        {
            if (value == null)
                return;
            var h = new Holder { Where = where };
            if (value is ChaControl single)
                Note(single, h, destroyed);
            else if (value is IDictionary dictionary)
            {
                foreach (DictionaryEntry e in dictionary)
                {
                    Item(e.Key, h, destroyed);
                    Item(e.Value, h, destroyed);
                }
            }
            else if (value is IEnumerable items && !(value is string))
            {
                foreach (object item in items)
                    Item(item, h, destroyed);
            }
            if (h.Destroyed > 0 || h.Live > 0)
                found.Add(h);
        }

        private static void Item(object item, Holder h, HashSet<ChaControl> destroyed)
        {
            if (item == null)
                return;
            if (item is ChaControl c)
            {
                Note(c, h, destroyed);
                return;
            }
            Type t = item.GetType();
            if (t.IsPrimitive || item is string || t.IsEnum)
                return;
            foreach (FieldInfo f in FieldsOf(t)) // one more level: an element's own character
            {
                object v;
                try { v = f.GetValue(item); }
                catch (Exception) { continue; }
                if (v is ChaControl inner)
                    Note(inner, h, destroyed);
            }
        }

        private static void Note(ChaControl c, Holder h, HashSet<ChaControl> destroyed)
        {
            if (ReferenceEquals(c, null))
                return;
            if (c == null) // Unity's operator: the native object is gone, the managed one is still held here
            {
                h.Destroyed++;
                destroyed.Add(c);
            }
            else
                h.Live++;
        }

        private sealed class ReferenceComparer : IEqualityComparer<ChaControl>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();
            public bool Equals(ChaControl a, ChaControl b) => ReferenceEquals(a, b);
            public int GetHashCode(ChaControl c) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(c);
        }
    }
}
