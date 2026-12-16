// KKS RT Bridge, 2026-11-11 (the plugin's metrics record the video memory in use, broken down live, and a dump carries the
// breakdown too, for optimising VRAM): the process's video memory taken apart.
//
// - the process: DXGI's local segment usage and budget (RTB_GetMemoryStats, through the bridge's own adapter object). Corrected
//   2026-11-13 (VRAM line): NOT Unity's D3D11 and the bridge's D3D12 together - Windows' per-process counter held the game at
//   16.5 - 17.9 GB while this read 3.4 - 12.6 GB; what it counts is not established (PerformanceProbe.cs header);
// - the bridge's D3D12 by module (RTB_GetMemoryLedger, counted natively);
// - Unity's own (D3D11), counted here from its objects: textures by who uses them (a character's materials, the map's, the
//   rest), render targets (the bridge's own Unity-side targets apart), meshes (vertex and index buffers);
// - what none of these accounts for (the driver, shaders, Unity's internals, skinning output, swap chains).
//
// Unity's part is a count of sizes (format, size, mip levels), not the driver's own figure: the release player has no profiler
// API for it. Counted every five seconds while someone looks (the web page's metrics, the panel) and for every dump, on the
// main thread; how long it took is reported with it.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace KKSRTBridge.Diagnostics
{
    internal static class VramCensus
    {
        internal sealed class Entry
        {
            internal string Name, Kind, Format, Owner;
            internal int Width, Height, Mips;
            internal double Mb;
        }

        internal sealed class Snapshot
        {
            internal float At;
            internal double Ms;
            internal double CharactersMb, MapMb, OtherTexturesMb, RenderTargetsMb, TemporaryTargetsMb, BridgeTargetsMb, MeshesMb;
            internal int Textures, RenderTargets, Meshes;
            internal readonly Dictionary<string, double> PerCharacter = new Dictionary<string, double>();
            internal readonly List<Entry> Top = new List<Entry>();
            internal readonly List<Entry> TopMeshes = new List<Entry>();
            internal double UnityMb => CharactersMb + MapMb + OtherTexturesMb + RenderTargetsMb + TemporaryTargetsMb + BridgeTargetsMb + MeshesMb;
        }

        // the scene's characters and the map's renderers (set by the plugin)
        internal static Func<IEnumerable<ChaControl>> Characters;
        internal static Func<IEnumerable<Renderer>> Room;

        internal static Snapshot Latest;
        private static float _next, _wantedUntil;

        // someone looks (the web page's metrics, the panel): count for the next few seconds
        internal static void Want() => _wantedUntil = Time.unscaledTime + 3f;

        internal static void Tick()
        {
            float now = Time.unscaledTime;
            if (now > _wantedUntil || now < _next)
                return;
            _next = now + 5f;
            try
            {
                Latest = Take(20, 10);
            }
            catch (Exception)
            {
                _next = now + 30f;
            }
        }

        private const double Mib = 1048576.0;

        internal static Snapshot Take(int topTextures, int topMeshes)
        {
            var clock = Stopwatch.StartNew();
            var snap = new Snapshot { At = Time.unscaledTime };
            // who uses which texture: each character's materials, then the map's
            var owner = new Dictionary<Texture, string>();
            var ids = new List<int>();
            var materials = new List<Material>();
            void Claim(Renderer r, string who)
            {
                if (r == null)
                    return;
                r.GetSharedMaterials(materials);
                foreach (Material m in materials)
                {
                    if (m == null)
                        continue;
                    m.GetTexturePropertyNameIDs(ids);
                    foreach (int id in ids)
                    {
                        Texture t = m.GetTexture(id);
                        if (t != null && !owner.ContainsKey(t))
                            owner[t] = who;
                    }
                }
            }
            IEnumerable<ChaControl> characters = Characters?.Invoke();
            if (characters != null)
                foreach (ChaControl c in characters)
                {
                    if (c == null)
                        continue;
                    string who = "character: " + CharacterName(c);
                    foreach (Renderer r in c.GetComponentsInChildren<Renderer>(true))
                        Claim(r, who);
                }
            IEnumerable<Renderer> room = Room?.Invoke();
            if (room != null)
                foreach (Renderer r in room)
                    Claim(r, "map");
            var entries = new List<Entry>();
            foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                if (t == null)
                    continue;
                double bytes = TextureBytes(t, out int mips);
                if (bytes <= 0.0)
                    continue;
                double mb = bytes / Mib;
                var rt = t as RenderTexture;
                owner.TryGetValue(t, out string who);
                string kind = rt != null ? "render target" : t is Cubemap ? "cubemap" : t is Texture2DArray ? "array" : t is Texture3D ? "3D" : "texture";
                if (who != null && who.StartsWith("character: ", StringComparison.Ordinal))
                {
                    snap.CharactersMb += mb;
                    string name = who.Substring(11);
                    snap.PerCharacter.TryGetValue(name, out double sum);
                    snap.PerCharacter[name] = sum + mb;
                }
                else if (who == "map")
                    snap.MapMb += mb;
                // the bridge's own Unity-side textures and targets (its names: "KKS RT ...")
                else if (t.name.StartsWith("KKS RT", StringComparison.Ordinal) || t.name.StartsWith("KKSU", StringComparison.Ordinal))
                {
                    snap.BridgeTargetsMb += mb;
                    who = "the bridge (Unity side)";
                }
                // Unity's pool of temporary targets (its own names: "TempBuffer <n> <w>x<h>", the image effects'): made and
                // released every frame, kept for reuse; counted apart (resident or not, the census cannot tell)
                else if (rt != null && (rt.name.StartsWith("TempBuffer", StringComparison.Ordinal) || rt.name.StartsWith("ImageEffects Temp", StringComparison.Ordinal)))
                {
                    snap.TemporaryTargetsMb += mb;
                    who = "temporary targets (Unity's pool)";
                }
                else if (rt != null)
                {
                    snap.RenderTargetsMb += mb;
                    who = "render targets";
                }
                else
                {
                    snap.OtherTexturesMb += mb;
                    who = "other";
                }
                if (rt != null)
                    snap.RenderTargets++;
                else
                    snap.Textures++;
                entries.Add(new Entry { Name = t.name, Kind = kind, Format = SafeFormat(t), Owner = who, Width = t.width, Height = t.height, Mips = mips, Mb = mb });
            }
            entries.Sort((a, b) => b.Mb.CompareTo(a.Mb));
            for (int i = 0; i < entries.Count && i < topTextures; i++)
                snap.Top.Add(entries[i]);
            var meshes = new List<Entry>();
            foreach (Mesh mesh in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                double bytes = MeshBytes(mesh);
                if (bytes <= 0.0)
                    continue;
                snap.MeshesMb += bytes / Mib;
                snap.Meshes++;
                meshes.Add(new Entry { Name = mesh.name, Kind = "mesh", Format = mesh.indexFormat.ToString(), Owner = "", Width = mesh.vertexCount, Mb = bytes / Mib });
            }
            meshes.Sort((a, b) => b.Mb.CompareTo(a.Mb));
            for (int i = 0; i < meshes.Count && i < topMeshes; i++)
                snap.TopMeshes.Add(meshes[i]);
            snap.Ms = clock.Elapsed.TotalMilliseconds;
            return snap;
        }

        private static string CharacterName(ChaControl c)
        {
            try
            {
                return c.fileParam != null && !string.IsNullOrEmpty(c.fileParam.fullname) ? c.fileParam.fullname : c.name;
            }
            catch (Exception)
            {
                return c.name;
            }
        }

        private static string SafeFormat(Texture t)
        {
            try
            {
                return t.graphicsFormat.ToString();
            }
            catch (Exception)
            {
                return "?";
            }
        }

        // the bytes a texture takes on the GPU: its levels by the format's block size (compressed formats by their blocks); a
        // render target with its depth buffer and samples
        internal static double TextureBytes(Texture t, out int mips)
        {
            mips = 1;
            try
            {
                if (t is RenderTexture rt)
                {
                    if (!rt.IsCreated())
                        return 0.0;
                    int samples = Mathf.Max(1, rt.antiAliasing);
                    double pixels = (double)rt.width * rt.height * Mathf.Max(1, rt.volumeDepth) * (rt.dimension == UnityEngine.Rendering.TextureDimension.Cube ? 6 : 1);
                    double colour = rt.graphicsFormat == GraphicsFormat.None ? 0.0 : GraphicsFormatUtility.GetBlockSize(rt.graphicsFormat);
                    double depth = rt.depth >= 24 ? 4.0 : rt.depth >= 16 ? 2.0 : 0.0;
                    double bytes = pixels * (colour + depth) * samples;
                    if (rt.useMipMap)
                    {
                        bytes *= 4.0 / 3.0;
                        mips = 1 + (int)Math.Floor(Math.Log(Math.Max(rt.width, rt.height), 2.0));
                    }
                    return bytes;
                }
                GraphicsFormat f = t.graphicsFormat;
                double block = GraphicsFormatUtility.GetBlockSize(f);
                int bw = Mathf.Max(1, (int)GraphicsFormatUtility.GetBlockWidth(f)), bh = Mathf.Max(1, (int)GraphicsFormatUtility.GetBlockHeight(f));
                int layers = t is Cubemap ? 6 : t is Texture2DArray array ? array.depth : t is Texture3D volume ? volume.depth : 1;
                mips = t is Texture2D t2 ? t2.mipmapCount : t is Cubemap cube ? cube.mipmapCount : 1;
                double sum = 0.0;
                int w = t.width, h = t.height;
                for (int level = 0; level < Mathf.Max(1, mips); level++)
                {
                    sum += Math.Ceiling(w / (double)bw) * Math.Ceiling(h / (double)bh) * block;
                    w = Mathf.Max(1, w >> 1);
                    h = Mathf.Max(1, h >> 1);
                }
                return sum * layers;
            }
            catch (Exception)
            {
                return (double)t.width * t.height * 4.0;
            }
        }

        // vertex streams and index buffer
        internal static double MeshBytes(Mesh mesh)
        {
            if (mesh == null)
                return 0.0;
            try
            {
                // a vertex: its attributes' components by their format (this Unity has no GetVertexBufferStride)
                int stride = 0;
                foreach (UnityEngine.Rendering.VertexAttributeDescriptor a in mesh.GetVertexAttributes())
                    stride += a.dimension * FormatBytes(a.format);
                double bytes = (double)mesh.vertexCount * stride;
                int indexSize = mesh.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4 : 2;
                for (int s = 0; s < mesh.subMeshCount; s++)
                    bytes += (double)mesh.GetIndexCount(s) * indexSize;
                return bytes;
            }
            catch (Exception)
            {
                return 0.0;
            }
        }

        private static int FormatBytes(UnityEngine.Rendering.VertexAttributeFormat f)
        {
            switch (f)
            {
                case UnityEngine.Rendering.VertexAttributeFormat.Float32:
                case UnityEngine.Rendering.VertexAttributeFormat.UInt32:
                case UnityEngine.Rendering.VertexAttributeFormat.SInt32:
                    return 4;
                case UnityEngine.Rendering.VertexAttributeFormat.Float16:
                case UnityEngine.Rendering.VertexAttributeFormat.UNorm16:
                case UnityEngine.Rendering.VertexAttributeFormat.SNorm16:
                case UnityEngine.Rendering.VertexAttributeFormat.UInt16:
                case UnityEngine.Rendering.VertexAttributeFormat.SInt16:
                    return 2;
                default:
                    return 1;
            }
        }

        // the metrics (20 a second): the last census with the process and the bridge, all in MiB
        internal static Dictionary<string, object> Metrics(double processMb, double budgetMb, double bridgeMb, Snapshot snapshot = null)
        {
            var m = new Dictionary<string, object>
            {
                { "processMb", Math.Round(processMb, 0) }, { "budgetMb", Math.Round(budgetMb, 0) }, { "bridgeMb", Math.Round(bridgeMb, 0) },
            };
            Snapshot s = snapshot ?? Latest;
            if (s != null)
            {
                m["unity"] = new Dictionary<string, object>
                {
                    { "characters", Math.Round(s.CharactersMb, 0) }, { "map", Math.Round(s.MapMb, 0) }, { "otherTextures", Math.Round(s.OtherTexturesMb, 0) },
                    { "renderTargets", Math.Round(s.RenderTargetsMb, 0) }, { "temporaryTargets", Math.Round(s.TemporaryTargetsMb, 0) },
                    { "bridgeTargets", Math.Round(s.BridgeTargetsMb, 0) }, { "meshes", Math.Round(s.MeshesMb, 0) },
                };
                m["unityMb"] = Math.Round(s.UnityMb, 0);
                // below 0: Unity's count is more than the process has resident (pooled targets, multisampled surfaces, textures
                // not uploaded): shown as it is
                if (processMb > 0.0)
                    m["unaccountedMb"] = Math.Round(processMb - bridgeMb - s.UnityMb, 0);
                m["censusAgo"] = Math.Round(Time.unscaledTime - s.At, 1);
                m["censusMs"] = Math.Round(s.Ms, 1);
            }
            return m;
        }

        // a dump's vram.json: a fresh census with its long lists, the process and the bridge's modules
        internal static Dictionary<string, object> DumpReport(double processMb, double budgetMb, IDictionary<string, double> bridgeModules)
        {
            Snapshot s = Take(150, 60);
            double bridge = 0.0;
            var modules = new Dictionary<string, object>();
            if (bridgeModules != null)
                foreach (KeyValuePair<string, double> e in bridgeModules)
                {
                    modules[e.Key] = Math.Round(e.Value, 1);
                    if (e.Key != "system")
                        bridge += e.Value;
                }
            var report = Metrics(processMb, budgetMb, bridge, s);
            if (Latest == null)
                Latest = s;
            report["bridgeModulesMb"] = modules;
            report["counts"] = new Dictionary<string, object> { { "textures", s.Textures }, { "renderTargets", s.RenderTargets }, { "meshes", s.Meshes } };
            var people = new List<KeyValuePair<string, double>>(s.PerCharacter);
            people.Sort((a, b) => b.Value.CompareTo(a.Value));
            var perCharacter = new List<object>();
            foreach (KeyValuePair<string, double> p in people)
                perCharacter.Add(new Dictionary<string, object> { { "character", p.Key }, { "texturesMb", Math.Round(p.Value, 1) } });
            report["perCharacter"] = perCharacter;
            report["largestTextures"] = Rows(s.Top);
            report["largestMeshes"] = Rows(s.TopMeshes);
            report["note"] = "MiB. process: DXGI local segment usage of this process (D3D11 and D3D12); bridge: the D3D12 modules' ledger; unity: " +
                             "counted from Unity's objects (formats, sizes, mip levels), not the driver's figure; unaccounted: the rest " +
                             "(driver, shaders, Unity internals, skinning output, swap chains).";
            return report;
        }

        private static List<object> Rows(List<Entry> entries)
        {
            var rows = new List<object>();
            foreach (Entry e in entries)
                rows.Add(new Dictionary<string, object>
                {
                    { "name", e.Name }, { "kind", e.Kind }, { "owner", e.Owner }, { "format", e.Format },
                    { "size", e.Kind == "mesh" ? e.Width + " vertices" : e.Width + "x" + e.Height }, { "mips", e.Mips }, { "mb", Math.Round(e.Mb, 2) },
                });
            return rows;
        }
    }
}
