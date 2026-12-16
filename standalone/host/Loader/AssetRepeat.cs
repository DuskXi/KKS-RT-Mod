// KKSR Host, WP9 9E (docs/standalone/控制反转规划.md 8.6 item 6's first part, 2026-11-18): the same asset asked again.
//
// Trial T6: of a 4-character load's 1916 AssetBundle.LoadAsset calls, 1320 asked for an asset the bundle had already handed out
// (the same bundle, name and type) - 1.19 s, about 0.9 ms each, most of it the resource redirector's and Sideloader's hooks
// deciding again what they decided the first time. Unity hands out the same object for an asset already loaded from a bundle
// still open, so the answer is known: the object of the first call, while it lives and its bundle is open. That object is
// returned here and the call skipped - once a second call has given the very same object (a redirected asset may be made anew
// on every call: 11-18's verify run found one, a mod's eye line texture Sideloader makes from a PNG; such a key is never
// answered). Checked with KKSR_VERIFY=1 (the original call made as well and the two objects compared by reference, every time).
//
// On with KKSR_ASSET_REPEAT=1 (the instance's environment; launch.py's cache switch sets it). Only AssetBundle.LoadAsset(string,
// Type) - the other overloads end there; LoadAllAssets and the asynchronous requests are left alone. A bundle's entries are
// dropped as it is unloaded.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    internal static class AssetRepeat
    {
        private struct Key : IEquatable<Key>
        {
            internal int Bundle;
            internal string Name;
            internal Type Type;

            public bool Equals(Key o) => Bundle == o.Bundle && Type == o.Type && string.Equals(Name, o.Name, StringComparison.Ordinal);
            public override bool Equals(object o) => o is Key k && Equals(k);
            public override int GetHashCode() => (Bundle * 397) ^ (Name != null ? Name.GetHashCode() : 0) ^ (Type != null ? Type.GetHashCode() : 0);
        }

        private static readonly Dictionary<Key, UnityEngine.Object> Seen = new Dictionary<Key, UnityEngine.Object>();
        private static readonly HashSet<Key> Stable = new HashSet<Key>(); // a second call gave the same object
        private static readonly HashSet<Key> Fresh = new HashSet<Key>();  // a second call gave another: never answered
        private static bool _on, _verify;
        private static int _hits, _misses, _verified, _differed;
        private static ManualLogSource _log;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            _on = Environment.GetEnvironmentVariable("KKSR_ASSET_REPEAT") == "1";
            if (!_on)
                return;
            _verify = Environment.GetEnvironmentVariable("KKSR_VERIFY") == "1";
            var harmony = new Harmony("kksr.host.loader.assetrepeat");
            MethodInfo load = typeof(AssetBundle).GetMethod("LoadAsset", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string), typeof(Type) }, null);
            MethodInfo unload = typeof(AssetBundle).GetMethod("Unload", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(bool) }, null);
            // first of all prefixes: a repeat skips the redirector's and Sideloader's hooks as well (they decided the first time)
            harmony.Patch(load, prefix: new HarmonyMethod(typeof(AssetRepeat), nameof(LoadPrefix)) { priority = Priority.First },
                          postfix: new HarmonyMethod(typeof(AssetRepeat), nameof(LoadPostfix)) { priority = Priority.Last });
            harmony.Patch(unload, prefix: new HarmonyMethod(typeof(AssetRepeat), nameof(UnloadPrefix)));
            log.LogInfo("KKSR Host: asset repeats answered from the first call (KKSR_ASSET_REPEAT=1" + (_verify ? ", verified" : "") + ")");
        }

        private const bool _verifying = false; // the verify mode lets the original run and compares in the postfix

        private static bool LoadPrefix(AssetBundle __instance, string name, Type type, ref UnityEngine.Object __result, out UnityEngine.Object __state)
        {
            __state = null;
            if (_verifying || __instance == null || name == null)
                return true;
            var key = new Key { Bundle = __instance.GetInstanceID(), Name = name, Type = type };
            if (Stable.Contains(key) && Seen.TryGetValue(key, out UnityEngine.Object known) && known != null)
            {
                if (_verify)
                {
                    __state = known; // the original runs; the postfix compares
                    return true;
                }
                _hits++;
                __result = known;
                return false;
            }
            return true;
        }

        private static void LoadPostfix(AssetBundle __instance, string name, Type type, UnityEngine.Object __result, UnityEngine.Object __state)
        {
            if (_verifying || __instance == null || name == null)
                return;
            if (__state != null)
            {
                if (ReferenceEquals(__state, __result))
                    _verified++;
                else
                {
                    _differed++;
                    if (_differed <= 20)
                        _log?.LogWarning("KKSR Host: asset repeat DIFFERS: " + __instance.name + " | " + name + " (" + type?.Name + "): " +
                                         (__state != null ? __state.GetInstanceID().ToString() : "null") + " / " + (__result != null ? __result.GetInstanceID().ToString() : "null"));
                }
                return;
            }
            if (__result == null)
                return;
            _misses++;
            var key = new Key { Bundle = __instance.GetInstanceID(), Name = name, Type = type };
            if (Fresh.Contains(key))
                return;
            if (Seen.TryGetValue(key, out UnityEngine.Object first) && first != null)
            {
                if (ReferenceEquals(first, __result))
                    Stable.Add(key);
                else
                {
                    Fresh.Add(key);
                    Seen.Remove(key);
                }
                return;
            }
            Seen[key] = __result;
            Stable.Remove(key);
        }

        private static void UnloadPrefix(AssetBundle __instance)
        {
            if (__instance == null || Seen.Count == 0)
                return;
            int id = __instance.GetInstanceID();
            var drop = new List<Key>();
            foreach (Key k in Seen.Keys)
                if (k.Bundle == id)
                    drop.Add(k);
            foreach (Key k in drop)
            {
                Seen.Remove(k);
                Stable.Remove(k);
                Fresh.Remove(k);
            }
        }

        // for the host's accounting (written with the texture cache's every 300 frames)
        internal static string Line() => _on ? "asset repeats: " + _hits + " answered, " + _misses + " calls made, " + Stable.Count + " stable, " + Fresh.Count + " made anew each call" +
                                               (_verify ? ", verified " + _verified + ", differed " + _differed : "") : null;
    }
}
