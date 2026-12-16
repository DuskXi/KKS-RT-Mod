// KKS RT Bridge, VRAM line (2026-11-13). Measures - does not change - whether the bridge's own Material-keyed dictionaries
// are keeping a leaked character's materials, and through them her render textures, alive.
//
// Why (the review, <notes>/reports/复查_20261113.md section 5): the measured leak grows about 2.47 GB per hop of the
// route, about 130 MB per character per load, and the three categories that leak (UncensorSelector's composites, Material
// Editor's ConvertNormalMap, the game's outfit composites) are all character materials unified shading takes over. Three
// dictionaries in the bridge hold such materials by strong reference and drop an entry only when the material is
// DESTROYED:
//   UnifiedShading._swaps   (UnifiedShading.cs, pruned in ForgetChanged when the key is null or its shader was changed)
//   Leftovers.Materials     (Materials/Leftovers.cs, pruned in ApplyAll when the key is null)
//   ExtraParams.Applied     (Creator/ExtraParams.cs, pruned when the key is null)
// A character's instantiated material that is left behind - on no renderer, never destroyed - stays in them for good. A
// managed reference is a root for Resources.UnloadUnusedAssets, so that material is not unloaded, and neither are the
// textures its properties point to. MaterialEngine.cs already moved to WeakReference for this reason.
//
// What this reports, per census: for each dictionary, its entries; how many keys are destroyed (waiting for the prune);
// how many are materials on no renderer at all (active or not); and the render textures only those off-renderer entries
// reach, in MB. Beside it, the same for every off-renderer material in the process, held or not: if the dictionaries'
// share is close to the whole, they are the leak; if it is small, they are not.
//
// Read-only: the dictionaries are reached by reflection and only enumerated. The census runs on the main thread, as do all
// three owners, so nothing changes under the enumeration. Off with the ledger.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class MaterialHolds
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        internal sealed class Result
        {
            internal string Name;
            internal int Entries, Destroyed, OffRenderer;
            internal long OffRendererBytes; // render textures reached only through this dictionary's off-renderer entries
            internal bool Found;
        }

        private static RtBridgePlugin _plugin;
        private static readonly List<int> PropertyIds = new List<int>();

        /// <summary>Counts for each dictionary, and (as the last entry, Name "all off-renderer materials") the same for every
        /// material in the process that no renderer uses.</summary>
        internal static List<Result> Measure()
        {
            var results = new List<Result>();
            // every material any renderer references at all - active or not, enabled or not
            var onARenderer = new HashSet<int>();
            foreach (Renderer renderer in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (renderer == null)
                    continue;
                foreach (Material material in renderer.sharedMaterials)
                    if (material != null)
                        onARenderer.Add(material.GetInstanceID());
            }
            if (_plugin == null)
                _plugin = UnityEngine.Object.FindObjectOfType<RtBridgePlugin>();
            object unified = _plugin != null ? typeof(RtBridgePlugin).GetField("_unified", Any)?.GetValue(_plugin) : null;
            results.Add(Count("UnifiedShading._swaps", unified != null ? unified.GetType().GetField("_swaps", Any)?.GetValue(unified) as IDictionary : null,
                              onARenderer));
            results.Add(Count("Leftovers.Materials", typeof(Leftovers).GetField("Materials", Any)?.GetValue(null) as IDictionary, onARenderer));
            results.Add(Count("ExtraParams.Applied", typeof(Creator.ExtraParams).GetField("Applied", Any)?.GetValue(null) as IDictionary, onARenderer));
            // the whole off-renderer population, held or not, for scale
            var all = new Result { Name = "all off-renderer materials", Found = true };
            var reached = new HashSet<int>();
            foreach (Material material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (material == null)
                    continue;
                all.Entries++;
                if (onARenderer.Contains(material.GetInstanceID()))
                    continue;
                all.OffRenderer++;
                all.OffRendererBytes += TextureBytes(material, reached);
            }
            results.Add(all);
            return results;
        }

        private static Result Count(string name, IDictionary dictionary, HashSet<int> onARenderer)
        {
            var result = new Result { Name = name, Found = dictionary != null };
            if (dictionary == null)
                return result;
            var reached = new HashSet<int>();
            foreach (object key in dictionary.Keys)
            {
                result.Entries++;
                var material = key as Material;
                if (material == null) // destroyed: Unity's == says null while the managed key is still in the dictionary
                {
                    result.Destroyed++;
                    continue;
                }
                if (onARenderer.Contains(material.GetInstanceID()))
                    continue;
                result.OffRenderer++;
                result.OffRendererBytes += TextureBytes(material, reached);
            }
            return result;
        }

        // the render textures this material's properties point to, each counted once per dictionary
        private static long TextureBytes(Material material, HashSet<int> reached)
        {
            long bytes = 0;
            material.GetTexturePropertyNameIDs(PropertyIds);
            foreach (int id in PropertyIds)
            {
                if (!(material.GetTexture(id) is RenderTexture rt) || rt == null || !reached.Add(rt.GetInstanceID()))
                    continue;
                bytes += MemoryLedger.Bytes(rt);
            }
            return bytes;
        }

        internal static string Describe(List<Result> results)
        {
            var parts = new List<string>();
            foreach (Result r in results)
                parts.Add(r.Found
                    ? r.Name + " " + r.Entries + " (" + r.Destroyed + " destroyed, " + r.OffRenderer + " on no renderer, reaching " +
                      (r.OffRendererBytes / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB of render textures)"
                    : r.Name + " not found");
            return "Material dictionaries: " + string.Join("; ", parts.ToArray());
        }
    }
}
