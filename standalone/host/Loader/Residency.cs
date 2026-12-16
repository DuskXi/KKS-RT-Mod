// KKSR Host, WP9 item ③ (instance asset residency, 2026-11-18; its conditions: no Unity internals, references held
// in the instance, memory growth recorded and counted against the slot, parity).
//
// Measured first (trials/reload_timing.py, 4 characters, the same scene three times in one process: 18.1, 14.5, 14.1 s): the
// game closes about 85 of its ~167 asset bundles on leaving a scene and opens them again on the next (LoadFromFile 510 calls,
// 1.2 s; AssetBundle.LoadAsset 1225 calls, 2.6 s every time). Here, with KKSR_RESIDENT=1:
//   - the game's AssetBundleManager.UnloadAssetBundle is skipped: its bundles stay open (and in its own tables, so it finds
//     them open next time instead of reading the file again);
//   - every object AssetBundle.LoadAsset hands out is held, so Resources.UnloadUnusedAssets does not drop it and the next
//     LoadAsset of it is answered from memory by Unity itself.
// Together with KKSR_ASSET_REPEAT=1 (AssetRepeat.cs) a repeated LoadAsset skips the redirector's hooks too. The counts go to
// the log; the memory this holds is the instance's (counted by the slot's video memory measure).
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    internal static class Residency
    {
        private static readonly HashSet<UnityEngine.Object> Held = new HashSet<UnityEngine.Object>();
        private static int _skipped, _patched;
        private static ManualLogSource _log;

        internal static bool On { get; private set; }

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            if (Environment.GetEnvironmentVariable("KKSR_RESIDENT") != "1")
                return;
            var harmony = new Harmony("kksr.host.loader.residency");
            foreach (MethodInfo m in typeof(AssetBundleManager).GetMethods(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                if (m.Name == "UnloadAssetBundle" && !m.IsAbstract && !m.ContainsGenericParameters)
                {
                    harmony.Patch(m, prefix: new HarmonyMethod(typeof(Residency), nameof(Skip)));
                    _patched++;
                }
            MethodInfo load = typeof(AssetBundle).GetMethod("LoadAsset", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string), typeof(Type) }, null);
            harmony.Patch(load, postfix: new HarmonyMethod(typeof(Residency), nameof(Hold)) { priority = Priority.Last });
            MethodInfo asset = typeof(AssetBundleRequest).GetProperty("asset")?.GetGetMethod();
            if (asset != null)
                harmony.Patch(asset, postfix: new HarmonyMethod(typeof(Residency), nameof(Hold)) { priority = Priority.Last });
            // 2026-12-11 (diagnosis: Free H on map 18 never loads with residency on - HandCtrl.LoadItemObject's
            // AssetBundleManager.LoadAsset throws KeyNotFoundException): a finalizer that only reports, the call's arguments and
            // where the bundle stands in the manager's tables, the unloads of it skipped
            MethodInfo managerLoad = typeof(AssetBundleManager).GetMethod("LoadAsset", BindingFlags.Static | BindingFlags.Public, null,
                new[] { typeof(string), typeof(string), typeof(Type), typeof(string) }, null);
            if (managerLoad != null)
                harmony.Patch(managerLoad, finalizer: new HarmonyMethod(typeof(Residency), nameof(LoadFailed)));
            // 2026-12-11 (the fix): a bundle whose unload was skipped, asked for under another manifest - the skipped unload done
            // now (LateUnload), so that bundle stands as the game's own flow leaves it
            MethodInfo check = AccessTools.Method(typeof(AssetBundleManager), "IsLoadAssetBundleInternalLoaded");
            if (check != null)
                harmony.Patch(check, prefix: new HarmonyMethod(typeof(Residency), nameof(LateUnload)) { priority = Priority.First });
            else
                log.LogWarning("KKSR Host: residency: AssetBundleManager.IsLoadAssetBundleInternalLoaded not found - a bundle kept under one manifest and asked for under another fails (Free H map 18)");
            On = true;
            log.LogInfo("KKSR Host: residency on (KKSR_RESIDENT=1): " + _patched + " AssetBundleManager.UnloadAssetBundle overloads skipped, loaded assets held");
        }

        private static readonly Dictionary<string, string> SkippedBy = new Dictionary<string, string>();
        private static bool _late;
        private static int _lateUnloads;

        private static bool Skip(object[] __args)
        {
            if (_late)
                return true; // LateUnload's own call: the game's unload runs
            _skipped++;
            object first = __args != null && __args.Length > 0 ? __args[0] : null;
            string name = first as string ?? (first == null ? null : AccessTools.Property(first.GetType(), "bundle")?.GetValue(first, null) as string);
            if (name != null)
                SkippedBy[name] = string.Join(", ", Array.ConvertAll(__args, a => a == null ? "null" : a.ToString()));
            return false;
        }

        // The game unloads a bundle and loads it again under another manifest (HandCtrl.LoadItemObject: h/common/01.unity3d under
        // abdata, force-unloaded, then its hand items under add01). Kept open under abdata, the manager's names set still had it,
        // so the add01 load took it for loaded and its table lookup threw (Free H never finished loading). Here, before the
        // manager checks a bundle under a manifest: if that manifest's pack does not hold it, another does, and its unload was
        // skipped, that unload is done now, with the game's own function - for this bundle the state the game's flow has.
        private static void LateUnload(string bundle, string manifest)
        {
            if (bundle == null || !SkippedBy.ContainsKey(bundle))
                return;
            try
            {
                string asked = string.IsNullOrEmpty(manifest) ? AssetBundleManager.MAIN_MANIFEST_NAME : manifest;
                var packs = AccessTools.Property(typeof(AssetBundleManager), "manifestBundlePack")?.GetValue(null, null) as System.Collections.IDictionary;
                if (packs == null)
                    return;
                if (packs.Contains(asked) && HoldsBundle(packs[asked], bundle))
                    return; // kept where it is asked for: residency's gain
                var holders = new List<string>();
                foreach (System.Collections.DictionaryEntry e in packs)
                    if (!Equals(e.Key, asked) && HoldsBundle(e.Value, bundle))
                        holders.Add((string)e.Key);
                foreach (string other in holders)
                {
                    _late = true;
                    try
                    {
                        AssetBundleManager.UnloadAssetBundle(bundle, true, other, false);
                    }
                    finally
                    {
                        _late = false;
                    }
                    _lateUnloads++;
                    _log.LogInfo("KKSR Host: residency: '" + bundle + "' asked for under manifest '" + asked + "' while kept under '" + other +
                                 "': its skipped unload done now (" + SkippedBy[bundle] + ")");
                }
                if (holders.Count > 0)
                    SkippedBy.Remove(bundle);
            }
            catch (Exception e)
            {
                _log.LogWarning("KKSR Host: residency: late unload of '" + bundle + "' failed: " + e.Message);
            }
        }

        private static bool HoldsBundle(object pack, string bundle) =>
            pack != null && AccessTools.Property(pack.GetType(), "LoadedAssetBundles")?.GetValue(pack, null) is System.Collections.IDictionary d && d.Contains(bundle);

        private static Exception LoadFailed(Exception __exception, string assetBundleName, string assetName, string manifestAssetBundleName)
        {
            if (__exception == null)
                return null;
            try
            {
                string manifest = string.IsNullOrEmpty(manifestAssetBundleName) ? AssetBundleManager.MAIN_MANIFEST_NAME : manifestAssetBundleName;
                var packs = AccessTools.Property(typeof(AssetBundleManager), "manifestBundlePack")?.GetValue(null, null) as System.Collections.IDictionary;
                object pack = packs != null && packs.Contains(manifest) ? packs[manifest] : null;
                var loaded = pack == null ? null : AccessTools.Property(pack.GetType(), "LoadedAssetBundles")?.GetValue(pack, null) as System.Collections.IDictionary;
                var names = AccessTools.Property(typeof(AssetBundleManager), "allLoadedAssetBundleNames")?.GetValue(null, null) as ICollection<string>;
                var inPacks = new List<string>();
                if (packs != null)
                    foreach (System.Collections.DictionaryEntry e in packs)
                    {
                        var d = AccessTools.Property(e.Value.GetType(), "LoadedAssetBundles")?.GetValue(e.Value, null) as System.Collections.IDictionary;
                        if (d != null && d.Contains(assetBundleName))
                            inPacks.Add((string)e.Key);
                    }
                SkippedBy.TryGetValue(assetBundleName ?? "", out string skipped);
                _log.LogWarning("KKSR Host: residency diagnosis: AssetBundleManager.LoadAsset('" + assetBundleName + "', '" + assetName + "', manifest '" +
                                manifestAssetBundleName + "') threw " + __exception.GetType().Name + "; manifest pack '" + manifest + "' " +
                                (pack == null ? "missing" : "there") + ", in its loaded bundles " + (loaded != null && loaded.Contains(assetBundleName)) +
                                ", in the names set " + (names != null && names.Contains(assetBundleName)) + ", loaded in packs [" + string.Join(", ", inPacks.ToArray()) +
                                "], unload skipped: " + (skipped ?? "never"));
            }
            catch (Exception e)
            {
                _log.LogWarning("KKSR Host: residency diagnosis failed: " + e.Message);
            }
            return __exception;
        }

        private static void Hold(UnityEngine.Object __result)
        {
            if (__result != null)
                Held.Add(__result);
        }

        internal static string Line() => On ? "residency: " + Held.Count + " assets held, " + _skipped + " bundle unloads skipped, " + _lateUnloads +
                                              " done late (asked for under another manifest)" : null;
    }
}
