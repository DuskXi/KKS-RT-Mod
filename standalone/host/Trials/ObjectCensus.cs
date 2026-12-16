// KKSR Host (2026-11-18, the reload leak: every load of the same scene left ~340 MB of textures and ~390 materials alive at the
// title): what is alive, grouped.
//
//   objects {top}  ->  {textures: [[kind|name, count, MB], ...], materials: [[shader|name, count], ...]} the largest groups
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEngine.Profiling;

namespace KKSR.Host
{
    internal static class ObjectCensus
    {
        internal static void Register()
        {
            HostCommands.Register("objects", Census);
        }

        private static IEnumerator Census(Dictionary<string, object> request, JObj result)
        {
            int top = Math.Max(5, HostCommands.Int(request, "top", 30));
            var tex = new Dictionary<string, long[]>();
            foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                string key = t.GetType().Name + "|" + (t.name ?? "") + "|" + t.width + "x" + t.height;
                if (!tex.TryGetValue(key, out long[] v))
                    tex[key] = v = new long[2];
                v[0]++;
                v[1] += Profiler.GetRuntimeMemorySizeLong(t);
            }
            result["textures"] = tex.OrderByDescending(kv => kv.Value[1]).Take(top)
                                    .Select(kv => (object)new List<object> { kv.Key, kv.Value[0], Math.Round(kv.Value[1] / 1048576.0, 1) }).ToList();
            // 2026-11-18: also by count (textures Unity sizes at 0 - external ones - never reach the list by size)
            result["texturesByCount"] = tex.OrderByDescending(kv => kv.Value[0]).Take(top)
                                           .Select(kv => (object)new List<object> { kv.Key, kv.Value[0], Math.Round(kv.Value[1] / 1048576.0, 1) }).ToList();
            var meshes = new Dictionary<string, int>();
            foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                string key = (m.name ?? "") + "|" + m.vertexCount;
                meshes[key] = meshes.TryGetValue(key, out int n) ? n + 1 : 1;
            }
            result["meshesByCount"] = meshes.OrderByDescending(kv => kv.Value).Take(top).Select(kv => (object)new List<object> { kv.Key, kv.Value }).ToList();
            // 2026-11-18: which materials some live renderer uses, and their hide flags (DontUnloadUnusedAsset / DontSave keep an
            // asset from Resources.UnloadUnusedAssets with no reference at all)
            var used = new HashSet<int>();
            var shared = new List<Material>();
            foreach (Renderer r in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (r == null)
                    continue;
                r.GetSharedMaterials(shared);
                foreach (Material sm in shared)
                    if (sm != null)
                        used.Add(sm.GetInstanceID());
            }
            var mats = new Dictionary<string, long>();
            var flags = new Dictionary<string, long>();
            foreach (Material m in Resources.FindObjectsOfTypeAll<Material>())
            {
                string key = (m.shader != null ? m.shader.name : "-") + "|" + (m.name ?? "");
                mats[key] = mats.TryGetValue(key, out long n) ? n + 1 : 1;
                string f = m.hideFlags + "|" + (used.Contains(m.GetInstanceID()) ? "on a renderer" : "on no renderer");
                flags[f] = flags.TryGetValue(f, out long k) ? k + 1 : 1;
            }
            result["materialFlags"] = flags.Select(kv => (object)new List<object> { kv.Key, kv.Value }).ToList();
            var texFlags = new Dictionary<string, long>();
            foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                string f = t.hideFlags.ToString();
                texFlags[f] = texFlags.TryGetValue(f, out long k) ? k + 1 : 1;
            }
            result["textureFlags"] = texFlags.Select(kv => (object)new List<object> { kv.Key, kv.Value }).ToList();
            result["materials"] = mats.OrderByDescending(kv => kv.Value).Take(top).Select(kv => (object)new List<object> { kv.Key, kv.Value }).ToList();
            result["textureCount"] = tex.Values.Sum(v => v[0]);
            result["materialCount"] = mats.Values.Sum();
            yield break;
        }
    }
}
