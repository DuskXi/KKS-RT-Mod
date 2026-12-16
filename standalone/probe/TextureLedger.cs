// KKSR Probe: the texture ledger (2026-11-17, the asset cache's first step, docs/standalone/开发任务书.md). Read-only: every
// PNG/JPG decode into a Texture2D (ImageConversion.LoadImage) is recorded - the bytes' hash, size, the texture's format, mips,
// whether it keeps a CPU copy (readable), the decode's time and its caller - and every later CPU read of such a texture
// (GetPixel(s), GetPixels32, GetPixelBilinear, GetRawTextureData, EncodeToPNG/JPG) is counted by method and caller. It
// answers what a cache keyed by the bytes' content could skip (repeats inside one load, and every decode in a later one) and
// whether a cached texture may be made by native code without a CPU copy (only those no one reads). Nothing is changed.
// Read with the dump section "texload".
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Probe
{
    internal static class TextureLedger
    {
        private sealed class Entry
        {
            internal string Hash, Caller, Format;
            internal int Bytes, Width, Height, Mips;
            internal bool Readable, Ok;
            internal long Ticks;
            internal Dictionary<string, int> Reads;
        }

        private static readonly List<Entry> Entries = new List<Entry>();
        private static readonly Dictionary<int, Entry> ByTexture = new Dictionary<int, Entry>(); // instance id -> its last decode
        internal static readonly object Gate = new object();
        private static int _patched;
        private static readonly List<string> Missing = new List<string>();

        internal static void Install(ManualLogSource log)
        {
            var harmony = new Harmony("kksr.probe.texload");
            Type conv = typeof(ImageConversion);
            foreach (MethodInfo m in conv.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "LoadImage" && m.GetParameters().Length == 3)) // the two-argument one calls this one: counted once
                Patch(harmony, m, nameof(LoadPre), nameof(LoadPost));
            foreach (MethodInfo m in conv.GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.Name == "EncodeToPNG" || m.Name == "EncodeToJPG"))
                Patch(harmony, m, nameof(ReadPreStatic), null);
            foreach (MethodInfo m in typeof(Texture2D).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                         .Where(m => !m.ContainsGenericParameters && (m.Name == "GetPixel" || m.Name == "GetPixels" || m.Name == "GetPixels32" ||
                                                                    m.Name == "GetPixelBilinear" || m.Name == "GetRawTextureData")))
                Patch(harmony, m, nameof(ReadPre), null);
            // 2026-11-17 (ME normal-map cache, step 1): Material Editor's normal-map check - every call of
            // ConvertNormalMap(Texture) and IsUncompressedNormalMap(Texture): time, result, the texture's size and name, and
            // where it came from (a decode this ledger saw, or not: an asset bundle's / a render texture)
            // 2026-11-18 (unit cache, way 1: where the GPU-only assets come from): every object an asset bundle hands out
            // (LoadAsset, LoadAllAssets, an async request's asset) and the textures and meshes inside it, by instance id ->
            // "bundle | asset | how" (Provenance)
            foreach (MethodInfo m in typeof(AssetBundle).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                         .Where(m => !m.ContainsGenericParameters && (m.Name == "LoadAsset" || m.Name == "LoadAllAssets")))
                Patch(harmony, m, nameof(BundlePre), nameof(BundlePost));
            foreach (MethodInfo m in new[] { typeof(AssetBundleRequest).GetProperty("asset")?.GetGetMethod(), typeof(AssetBundleRequest).GetProperty("allAssets")?.GetGetMethod() })
                if (m != null)
                    Patch(harmony, m, null, nameof(RequestPost));
            Type me = AccessTools.TypeByName("MaterialEditorAPI.MaterialEditorPluginBase");
            if (me != null)
                foreach (MethodInfo m in me.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                {
                    ParameterInfo[] ps = m.GetParameters();
                    if (ps.Length == 1 && ps[0].ParameterType == typeof(Texture) && (m.Name == "ConvertNormalMap" || m.Name == "IsUncompressedNormalMap"))
                        Patch(harmony, m, nameof(NormalPre), nameof(NormalPost));
                }
            else
                Missing.Add("MaterialEditorAPI.MaterialEditorPluginBase: no type");
            log.LogInfo("KKSR Probe: texture ledger on " + _patched + " methods" + (Missing.Count > 0 ? "; not patched: " + string.Join("; ", Missing.ToArray()) : ""));
        }

        private static void Patch(Harmony harmony, MethodInfo m, string pre, string post)
        {
            try
            {
                harmony.Patch(m, prefix: pre != null ? new HarmonyMethod(typeof(TextureLedger), pre) : null,
                              postfix: post != null ? new HarmonyMethod(typeof(TextureLedger), post) : null);
                _patched++;
            }
            catch (Exception e)
            {
                Missing.Add(m.Name + ": " + e.GetType().Name + " " + e.Message);
            }
        }

        private static void LoadPre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        private static void LoadPost(Texture2D tex, byte[] data, bool __result, long __state)
        {
            long took = Stopwatch.GetTimestamp() - __state;
            try
            {
                var e = new Entry
                {
                    Hash = data != null ? Fnv(data) : "null", Bytes = data != null ? data.Length : 0, Ticks = took, Ok = __result,
                    Caller = Timers.Caller(typeof(TextureLedger)),
                };
                if (tex != null)
                {
                    e.Width = tex.width;
                    e.Height = tex.height;
                    e.Mips = tex.mipmapCount;
                    e.Format = tex.format.ToString();
                    e.Readable = tex.isReadable;
                }
                lock (Gate)
                {
                    Entries.Add(e);
                    if (tex != null)
                        ByTexture[tex.GetInstanceID()] = e;
                }
            }
            catch (Exception)
            {
                // a ledger miss never breaks the game
            }
        }

        // instance id -> where it came from: "bundle|asset|self" (handed out as itself: loadable by its name) or
        // "bundle|asset|inside" (a texture or mesh inside a prefab or material handed out)
        internal static readonly Dictionary<int, string> Provenance = new Dictionary<int, string>();

        // 2026-11-18 (asset-level cache, bundles): each LoadAsset / LoadAllAssets timed, by bundle and by bundle + asset (how
        // often the same one is asked again); what it handed out (textures and their bytes, meshes and their vertices)
        private sealed class BundleTime
        {
            internal int Calls, Textures, Meshes;
            internal long Ticks, TextureBytes, Vertices;
        }

        private static readonly Dictionary<string, BundleTime> BundleTimes = new Dictionary<string, BundleTime>();
        private static readonly Dictionary<string, int> AssetAsks = new Dictionary<string, int>();

        // 2026-11-18 (WP9 T6: what is slow inside LoadAsset): each call on its own - what it handed out, by kind, for a regression
        // of the time on texture bytes, vertices and objects. Textures counted once per call (a prefab's materials share them)
        private sealed class BundleCall
        {
            internal string Bundle, Asset, Kind;
            internal long Ticks, TextureBytes, Vertices;
            internal int Textures, Meshes, Materials, Transforms, Components, First;
        }

        private static readonly List<BundleCall> BundleCalls = new List<BundleCall>();
        private static readonly HashSet<int> SeenAssets = new HashSet<int>();

        private static BundleCall Describe(string bundle, string asset, object result, long ticks)
        {
            var c = new BundleCall { Bundle = bundle, Asset = asset, Ticks = ticks };
            var textures = new HashSet<Texture>();
            var meshes = new HashSet<Mesh>();
            var materials = new HashSet<Material>();
            bool first = true;
            foreach (UnityEngine.Object o in result is UnityEngine.Object[] all ? all : new[] { result as UnityEngine.Object })
            {
                if (o == null)
                    continue;
                c.Kind = c.Kind ?? o.GetType().Name;
                first &= SeenAssets.Add(o.GetInstanceID());
                if (o is Texture t)
                    textures.Add(t);
                else if (o is Mesh m)
                    meshes.Add(m);
                else if (o is Material mat)
                    materials.Add(mat);
                else if (o is GameObject g)
                {
                    c.Transforms += g.GetComponentsInChildren<Transform>(true).Length;
                    c.Components += g.GetComponentsInChildren<Component>(true).Length;
                    foreach (Renderer r in g.GetComponentsInChildren<Renderer>(true))
                    {
                        Mesh rm = r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
                        if (rm != null)
                            meshes.Add(rm);
                        foreach (Material x in r.sharedMaterials)
                            if (x != null)
                                materials.Add(x);
                    }
                }
            }
            foreach (Material mat in materials)
                if (mat.shader != null)
                    foreach (string p in mat.GetTexturePropertyNames())
                        if (mat.GetTexture(p) is Texture t && t != null)
                            textures.Add(t);
            c.Textures = textures.Count;
            foreach (Texture t in textures)
                c.TextureBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t);
            c.Meshes = meshes.Count;
            foreach (Mesh m in meshes)
                c.Vertices += m.vertexCount;
            c.Materials = materials.Count;
            c.First = first ? 1 : 0;
            return c;
        }

        private static void BundlePre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        private static void BundlePost(AssetBundle __instance, object __result, object[] __args, long __state)
        {
            long ticks = Stopwatch.GetTimestamp() - __state;
            string bundle = __instance != null ? __instance.name : "?";
            Record(bundle, __result);
            try
            {
                if (!BundleTimes.TryGetValue(bundle, out BundleTime bt))
                    BundleTimes[bundle] = bt = new BundleTime();
                bt.Calls++;
                bt.Ticks += ticks;
                foreach (UnityEngine.Object o in __result is UnityEngine.Object[] all ? all : new[] { __result as UnityEngine.Object })
                {
                    if (o is Texture2D t)
                    {
                        bt.Textures++;
                        bt.TextureBytes += UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t);
                    }
                    else if (o is Mesh m)
                    {
                        bt.Meshes++;
                        bt.Vertices += m.vertexCount;
                    }
                    else if (o is GameObject g)
                        foreach (Renderer r in g.GetComponentsInChildren<Renderer>(true))
                        {
                            Mesh rm = r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
                            if (rm != null)
                            {
                                bt.Meshes++;
                                bt.Vertices += rm.vertexCount;
                            }
                        }
                }
                string asset = __args != null && __args.Length > 0 ? __args[0] as string : "*all*";
                string key = bundle + "|" + asset;
                AssetAsks.TryGetValue(key, out int n);
                AssetAsks[key] = n + 1;
                if (BundleCalls.Count < 20000)
                    BundleCalls.Add(Describe(bundle, asset, __result, ticks));
            }
            catch (Exception)
            {
            }
        }

        private static void RequestPost(object __result)
        {
            Record("async", __result);
        }

        private static void Record(string bundle, object result)
        {
            try
            {
                if (result is UnityEngine.Object[] all)
                    foreach (UnityEngine.Object o in all)
                        RecordOne(bundle, o);
                else
                    RecordOne(bundle, result as UnityEngine.Object);
            }
            catch (Exception)
            {
            }
        }

        private static void RecordOne(string bundle, UnityEngine.Object o)
        {
            if (o == null)
                return;
            lock (Gate)
            {
                Provenance[o.GetInstanceID()] = bundle + "|" + o.name + "|self";
                var inside = new List<UnityEngine.Object>();
                if (o is GameObject g)
                    foreach (Renderer r in g.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r is SkinnedMeshRenderer s && s.sharedMesh != null)
                            inside.Add(s.sharedMesh);
                        else if (r.GetComponent<MeshFilter>() is MeshFilter f && f.sharedMesh != null)
                            inside.Add(f.sharedMesh);
                        foreach (Material m in r.sharedMaterials)
                            if (m != null)
                                inside.Add(m);
                    }
                if (o is Material mat)
                    inside.Add(mat);
                foreach (UnityEngine.Object x in inside.ToArray())
                    if (x is Material m && m.shader != null)
                        foreach (string p in m.GetTexturePropertyNames())
                            if (m.GetTexture(p) is Texture t && t != null)
                                inside.Add(t);
                foreach (UnityEngine.Object x in inside)
                    if (x != null && !Provenance.ContainsKey(x.GetInstanceID()))
                        Provenance[x.GetInstanceID()] = bundle + "|" + o.name + "|inside";
            }
        }

        private sealed class Normal
        {
            internal string Method, Name, Source, Result;
            internal int Width, Height, Id;
            internal long Ticks;
        }

        private static readonly List<Normal> Normals = new List<Normal>();

        private static void NormalPre(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        private static void NormalPost(MethodBase __originalMethod, object[] __args, object __result, long __state)
        {
            long took = Stopwatch.GetTimestamp() - __state;
            try
            {
                var tex = __args != null && __args.Length > 0 ? __args[0] as Texture : null;
                string source = "null";
                if (tex != null)
                {
                    lock (Gate)
                        source = tex is Texture2D && ByTexture.ContainsKey(tex.GetInstanceID()) ? "decoded" : tex is RenderTexture ? "render texture" : tex.GetType().Name + " (not a decode)";
                }
                var n = new Normal
                {
                    Method = __originalMethod.Name, Ticks = took, Source = source, Name = tex != null ? tex.name : "", Width = tex != null ? tex.width : 0,
                    Height = tex != null ? tex.height : 0, Id = tex != null ? tex.GetInstanceID() : 0,
                    Result = __result == null ? "null" : __result is bool b ? (b ? "true" : "false") : (ReferenceEquals(__result, tex) ? "same texture" : "new " + __result.GetType().Name),
                };
                lock (Gate)
                    Normals.Add(n);
            }
            catch (Exception)
            {
            }
        }

        private static object NormalSnapshot()
        {
            return Normals.GroupBy(n => n.Method).Select(g => (object)new JObj
            {
                { "method", g.Key }, { "calls", g.Count() }, { "ms", Ms(g.Sum(x => x.Ticks)) },
                { "distinctTextures", g.Select(x => x.Id).Distinct().Count() },
                { "distinctNameSize", g.Select(x => x.Name + "|" + x.Width + "x" + x.Height).Distinct().Count() },
                { "results", g.GroupBy(x => x.Result).Select(r => (object)(r.Count() + " x " + r.Key)).ToList() },
                { "sources", g.GroupBy(x => x.Source).Select(r => (object)(r.Count() + " x " + r.Key + " (" + Ms(r.Sum(x => x.Ticks)) + " ms)")).ToList() },
                { "sizes", g.GroupBy(x => x.Width + "x" + x.Height).OrderByDescending(r => r.Sum(x => x.Ticks)).Take(8)
                            .Select(r => (object)(r.Count() + " x " + r.Key + " (" + Ms(r.Sum(x => x.Ticks)) + " ms)")).ToList() },
                { "topNames", g.GroupBy(x => x.Name).OrderByDescending(r => r.Count()).Take(12).Select(r => (object)(r.Count() + " x " + r.Key)).ToList() },
            }).ToList();
        }

        private static void ReadPre(Texture2D __instance, MethodBase __originalMethod) => Read(__instance, __originalMethod);

        private static void ReadPreStatic(Texture2D tex, MethodBase __originalMethod) => Read(tex, __originalMethod);

        private static void Read(Texture2D tex, MethodBase method)
        {
            if (tex == null)
                return;
            try
            {
                Entry e;
                lock (Gate)
                    if (!ByTexture.TryGetValue(tex.GetInstanceID(), out e))
                        return;
                string key = method.Name + " <- " + Timers.Caller(typeof(TextureLedger));
                lock (Gate)
                {
                    if (e.Reads == null)
                        e.Reads = new Dictionary<string, int>();
                    e.Reads[key] = e.Reads.TryGetValue(key, out int n) ? n + 1 : 1;
                }
            }
            catch (Exception)
            {
            }
        }

        // FNV-1a 64 over the whole file (probe only; the decode's time is taken before hashing, so it is not in it)
        private static string Fnv(byte[] data)
        {
            ulong h = 14695981039346656037UL;
            for (int i = 0; i < data.Length; i++)
                h = (h ^ data[i]) * 1099511628211UL;
            return h.ToString("x16");
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        private static long Decoded(Entry e)
        {
            int bpp = e.Format == "RGBA32" || e.Format == "ARGB32" || e.Format == "BGRA32" ? 4 : e.Format == "RGB24" ? 3 : e.Format == "Alpha8" ? 1 : 4;
            long b = (long)e.Width * e.Height * bpp;
            return e.Mips > 1 ? b * 4 / 3 : b;
        }

        internal static object Snapshot(bool reset)
        {
            lock (Gate)
            {
                var unique = new Dictionary<string, Entry>();
                foreach (Entry e in Entries)
                    if (!unique.ContainsKey(e.Hash))
                        unique[e.Hash] = e;
                var callers = Entries.GroupBy(e => e.Caller).OrderByDescending(g => g.Sum(x => x.Ticks)).Select(g => (object)new JObj
                {
                    { "caller", g.Key }, { "decodes", g.Count() }, { "unique", g.Select(x => x.Hash).Distinct().Count() },
                    { "ms", Ms(g.Sum(x => x.Ticks)) }, { "readable", g.Count(x => x.Readable) },
                    { "readBy", g.Where(x => x.Reads != null).SelectMany(x => x.Reads).GroupBy(r => r.Key).Select(r => (object)(r.Sum(x => x.Value) + " x " + r.Key)).ToList() },
                }).ToList();
                var result = new JObj
                {
                    { "patched", _patched }, { "missing", Missing.Select(x => (object)x).ToList() },
                    { "decodes", Entries.Count }, { "unique", unique.Count }, { "ms", Ms(Entries.Sum(e => e.Ticks)) },
                    { "msUniqueFirst", Ms(unique.Values.Sum(e => e.Ticks)) },
                    { "fileMB", Math.Round(Entries.Sum(e => (long)e.Bytes) / 1048576.0, 1) },
                    { "uniqueFileMB", Math.Round(unique.Values.Sum(e => (long)e.Bytes) / 1048576.0, 1) },
                    { "decodedMB", Math.Round(Entries.Sum(e => Decoded(e)) / 1048576.0, 1) },
                    { "uniqueDecodedMB", Math.Round(unique.Values.Sum(e => Decoded(e)) / 1048576.0, 1) },
                    { "readable", Entries.Count(e => e.Readable) },
                    { "readOnCpu", Entries.Count(e => e.Reads != null) },
                    { "formats", Entries.GroupBy(e => e.Format ?? "?").Select(g => (object)(g.Count() + " x " + g.Key)).ToList() },
                    { "byCaller", callers },
                    { "slowest", Entries.OrderByDescending(e => e.Ticks).Take(30).Select(e => (object)new JObj
                        {
                            { "hash", e.Hash }, { "ms", Ms(e.Ticks) }, { "w", e.Width }, { "h", e.Height }, { "format", e.Format }, { "mips", e.Mips },
                            { "readable", e.Readable }, { "fileKB", e.Bytes / 1024 }, { "caller", e.Caller },
                        }).ToList() },
                };
                result["normalMaps"] = NormalSnapshot();
                result["bundleLoads"] = new JObj
                {
                    { "calls", BundleTimes.Values.Sum(b => b.Calls) }, { "ms", Ms(BundleTimes.Values.Sum(b => b.Ticks)) },
                    { "assetsAsked", AssetAsks.Count }, { "askedAgain", AssetAsks.Values.Sum(v => v - 1) },
                    { "bundles", BundleTimes.OrderByDescending(p => p.Value.Ticks).Select(p => (object)new JObj
                        {
                            { "bundle", p.Key }, { "calls", p.Value.Calls }, { "ms", Ms(p.Value.Ticks) }, { "textures", p.Value.Textures },
                            { "textureMB", Math.Round(p.Value.TextureBytes / 1048576.0, 1) }, { "meshes", p.Value.Meshes }, { "vertices", p.Value.Vertices },
                        }).ToList() },
                    { "mostAsked", AssetAsks.OrderByDescending(p => p.Value).Take(20).Select(p => (object)(p.Value + " x " + p.Key)).ToList() },
                    // each call: bundle, asset, kind, ms, first time this object was handed out (1) or again (0), textures,
                    // texture bytes, meshes, vertices, materials, transforms, components
                    { "callFields", "bundle|asset|kind|ms|first|textures|textureBytes|meshes|vertices|materials|transforms|components" },
                    { "eachCall", BundleCalls.Select(c => (object)string.Join("|", new[]
                        {
                            c.Bundle, c.Asset, c.Kind ?? "null", Ms(c.Ticks).ToString(System.Globalization.CultureInfo.InvariantCulture), c.First.ToString(),
                            c.Textures.ToString(), c.TextureBytes.ToString(), c.Meshes.ToString(), c.Vertices.ToString(), c.Materials.ToString(),
                            c.Transforms.ToString(), c.Components.ToString(),
                        })).ToList() },
                };
                if (reset)
                {
                    BundleTimes.Clear();
                    AssetAsks.Clear();
                    BundleCalls.Clear();
                    Entries.Clear();
                    ByTexture.Clear();
                    Normals.Clear();
                }
                return result;
            }
        }
    }
}
