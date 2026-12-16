// KKSR Host, WP9 item ③ (instance asset residency), the measurement first (2026-11-18): what stays loaded between scenes.
//
//   bundles {}  ->  {unity: loaded AssetBundles, manager: AssetBundleManager's open bundles, textures, meshes, materials,
//                    gameObjects: objects of each kind alive (Resources.FindObjectsOfTypeAll), textureMB: their sizes (profiler)}
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using UnityEngine.Profiling;

namespace KKSR.Host
{
    internal static class BundleCount
    {
        internal static void Register()
        {
            HostCommands.Register("bundles", Count);
        }

        private static IEnumerator Count(Dictionary<string, object> request, JObj result)
        {
            AssetBundle[] all = AssetBundle.GetAllLoadedAssetBundles().ToArray();
            result["unity"] = all.Length;
            int manager = -1;
            foreach (FieldInfo f in typeof(AssetBundleManager).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                if (f.GetValue(null) is IDictionary d && f.FieldType.Name.StartsWith("Dictionary") && d.Count >= 0)
                {
                    int n = 0;
                    foreach (DictionaryEntry e in d)
                        n += e.Value is IDictionary inner ? inner.Count : 1;
                    if (f.Name.IndexOf("Loaded", StringComparison.OrdinalIgnoreCase) >= 0)
                        manager = Math.Max(manager, n);
                    result["field_" + f.Name] = n;
                }
            result["manager"] = manager;
            Texture[] textures = Resources.FindObjectsOfTypeAll<Texture>();
            long bytes = 0;
            foreach (Texture t in textures)
                bytes += Profiler.GetRuntimeMemorySizeLong(t);
            result["textures"] = textures.Length;
            result["textureMB"] = Math.Round(bytes / 1048576.0, 1);
            result["meshes"] = Resources.FindObjectsOfTypeAll<Mesh>().Length;
            result["materials"] = Resources.FindObjectsOfTypeAll<Material>().Length;
            result["gameObjects"] = Resources.FindObjectsOfTypeAll<GameObject>().Length;
            yield break;
        }
    }
}
