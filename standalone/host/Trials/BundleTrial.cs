// KKSR Host, WP9 trial T6 (docs/standalone/控制反转规划.md 8.2): what is slow inside AssetBundle.LoadAsset - texture data, mesh
// data or the object graph.
//
//   bundleSplit {bundles: [name, ...], manifest, rounds}
//
// For each bundle (by the game's name, opened through the game's AssetBundleManager so Sideloader's redirection to the zipmod
// applies as in a load): open it, read only one kind of its assets (LoadAllAssets(Texture2D), (Mesh), (Material), (GameObject),
// everything), close it with its objects (Unload(true)), next kind. rounds times; the first round reads the file cold, the
// later ones from the OS cache. A bundle the game has open already is skipped (its objects come from Unity's cache: not a read).
// Must run in a process that has not loaded these bundles yet (at the title, before any character).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEngine;

namespace KKSR.Host
{
    internal static class BundleTrial
    {
        internal static void Register()
        {
            HostCommands.Register("bundleSplit", BundleSplit);
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        private static readonly (string name, Type type)[] Kinds =
        {
            ("textures", typeof(Texture2D)), ("meshes", typeof(Mesh)), ("materials", typeof(Material)), ("prefabs", typeof(GameObject)),
            ("all", typeof(UnityEngine.Object)),
        };

        private static IEnumerator BundleSplit(Dictionary<string, object> request, JObj result)
        {
            List<string> bundles = HostCommands.Strings(request, "bundles");
            string manifest = HostCommands.Str(request, "manifest", null);
            int rounds = Math.Max(1, HostCommands.Int(request, "rounds", 2));
            var outList = new List<object>();
            foreach (string name in bundles)
            {
                var bj = new JObj { ["bundle"] = name };
                outList.Add(bj);
                if (AssetBundleManager.GetLoadedAssetBundle(name, manifest) != null)
                {
                    bj["skipped"] = "open already";
                    continue;
                }
                var roundsOut = new List<object>();
                for (int r = 0; r < rounds; r++)
                {
                    var rj = new JObj();
                    foreach ((string kind, Type type) in Kinds)
                    {
                        var kj = new JObj();
                        long t0 = Stopwatch.GetTimestamp();
                        LoadedAssetBundle lb = AssetBundleManager.LoadAssetBundle(name, manifest);
                        long t1 = Stopwatch.GetTimestamp();
                        AssetBundle ab = lb?.Bundle;
                        if (ab == null)
                        {
                            kj["error"] = "not opened";
                            rj[kind] = kj;
                            continue;
                        }
                        UnityEngine.Object[] objs = ab.LoadAllAssets(type);
                        long t2 = Stopwatch.GetTimestamp();
                        long bytes = 0, vertices = 0;
                        int textures = 0, meshes = 0;
                        foreach (UnityEngine.Object o in objs)
                        {
                            if (o is Texture2D tex)
                            {
                                textures++;
                                bytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(tex);
                            }
                            else if (o is Mesh m)
                            {
                                meshes++;
                                vertices += m.vertexCount;
                            }
                        }
                        long t3 = Stopwatch.GetTimestamp();
                        AssetBundleManager.UnloadAssetBundle(name, true, manifest, true);
                        long t4 = Stopwatch.GetTimestamp();
                        kj["openMs"] = Ms(t1 - t0);
                        kj["readMs"] = Ms(t2 - t1);
                        kj["closeMs"] = Ms(t4 - t3);
                        kj["objects"] = objs.Length;
                        if (textures > 0)
                        {
                            kj["textures"] = textures;
                            kj["textureMB"] = Math.Round(bytes / 1048576.0, 2);
                        }
                        if (meshes > 0)
                        {
                            kj["meshes"] = meshes;
                            kj["vertices"] = vertices;
                        }
                        rj[kind] = kj;
                        yield return null;
                    }
                    roundsOut.Add(rj);
                }
                bj["rounds"] = roundsOut;
            }
            result["bundles"] = outList;
        }
    }
}
