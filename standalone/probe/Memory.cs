// KKSR Probe: the memory account (2026-11-17, the multi-instance work: what a process's private memory and video memory go to,
// which decides how many instances run at once). Read-only, only when asked for ({"sections": ["memory"]}).
//   process   private, working set, the managed heap
//   unity     Unity's own totals (Profiler: allocated, reserved, Mono heap, graphics driver)
//   textures  every Texture2D / Cubemap / Texture2DArray / RenderTexture: an estimate from size, format and mips; the readable ones
//             (isReadable: a CPU copy kept beside the GPU one) on their own; by format
//   meshes    every Mesh: vertices x stride + indices; the readable ones (a CPU copy) on their own
//   bridge    the mod's own ledger by module (RTB_GetMemoryLedger) and DXGI's figures (RTB_GetMemoryStatsBoth)
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Profiling;

namespace KKSR.Probe
{
    internal static class MemoryAccount
    {
        [DllImport("KKS_RTBridgeNative")] private static extern double RTB_GetMemoryLedger(double[] mb, int count, int[] counts4);
        [DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetMemoryStatsBoth(double[] mb8);

        private static readonly string[] LedgerNames =
        {
            "fullSizeTargets", "halfSizeTargets", "reservoirs", "skin", "fixed", "accelerationStructures", "micromaps", "skinning",
            "textureCopies", "viewsKeptAfterResize", "waitingRelease", "liquid", "systemMemory",
        };

        private static double Mb(long bytes) => Math.Round(bytes / 1048576.0, 1);

        // bits a pixel by format (the common ones; compressed per their block size); 32 when not known
        private static double Bits(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.DXT1: case TextureFormat.BC4: case TextureFormat.DXT1Crunched: return 4;
                case TextureFormat.DXT5: case TextureFormat.BC5: case TextureFormat.BC6H: case TextureFormat.BC7: case TextureFormat.DXT5Crunched: return 8;
                case TextureFormat.Alpha8: case TextureFormat.R8: return 8;
                case TextureFormat.RGB24: return 24;
                case TextureFormat.RGBA32: case TextureFormat.ARGB32: case TextureFormat.BGRA32: return 32;
                case TextureFormat.RHalf: case TextureFormat.R16: case TextureFormat.RG16: return 16;
                case TextureFormat.RGBAHalf: case TextureFormat.RGFloat: return 64;
                case TextureFormat.RGBAFloat: return 128;
                case TextureFormat.RFloat: case TextureFormat.RGHalf: return 32;
                default: return 32;
            }
        }

        private static double Bits(RenderTextureFormat f)
        {
            switch (f)
            {
                case RenderTextureFormat.ARGBFloat: return 128;
                case RenderTextureFormat.ARGBHalf: case RenderTextureFormat.RGFloat: return 64;
                case RenderTextureFormat.RFloat: case RenderTextureFormat.RGHalf: case RenderTextureFormat.ARGB2101010: case RenderTextureFormat.RInt: return 32;
                case RenderTextureFormat.RHalf: case RenderTextureFormat.R16: case RenderTextureFormat.RG16: return 16;
                case RenderTextureFormat.R8: return 8;
                case RenderTextureFormat.Depth: case RenderTextureFormat.Shadowmap: return 32;
                default: return 32;
            }
        }

        private static long TextureBytes(Texture t)
        {
            double pixels = (double)t.width * t.height;
            double mips = t.mipmapCount > 1 ? 4.0 / 3.0 : 1.0;
            if (t is Texture2D t2)
                return (long)(pixels * Bits(t2.format) / 8 * mips);
            if (t is Cubemap c)
                return (long)(pixels * 6 * Bits(c.format) / 8 * mips);
            if (t is Texture2DArray a)
                return (long)(pixels * a.depth * Bits(a.format) / 8 * mips);
            if (t is RenderTexture r)
            {
                double depthBits = r.depth >= 24 ? 32 : r.depth;
                double bits = (Bits(r.format) + depthBits) * Math.Max(1, r.antiAliasing);
                double layers = r.dimension == UnityEngine.Rendering.TextureDimension.Cube ? 6 : Math.Max(1, r.volumeDepth);
                return (long)(pixels * layers * bits / 8 * (r.useMipMap ? 4.0 / 3.0 : 1.0));
            }
            return (long)(pixels * 4 * mips);
        }

        internal static object Snapshot()
        {
            var o = new JObj();
            var proc = Process.GetCurrentProcess();
            o["process"] = new JObj
            {
                { "privateMb", Mb(proc.PrivateMemorySize64) }, { "workingSetMb", Mb(proc.WorkingSet64) }, { "managedHeapMb", Mb(GC.GetTotalMemory(false)) },
            };
            o["unity"] = new JObj
            {
                { "allocatedMb", Mb(Profiler.GetTotalAllocatedMemoryLong()) }, { "reservedMb", Mb(Profiler.GetTotalReservedMemoryLong()) },
                { "monoHeapMb", Mb(Profiler.GetMonoHeapSizeLong()) }, { "monoUsedMb", Mb(Profiler.GetMonoUsedSizeLong()) },
                { "graphicsDriverMb", Mb(Profiler.GetAllocatedMemoryForGraphicsDriver()) }, { "tempAllocatorMb", Mb(Profiler.GetTempAllocatorSize()) },
                { "currentTextureMemoryMb", Mb((long)Texture.currentTextureMemory) }, { "totalTextureMemoryMb", Mb((long)Texture.totalTextureMemory) },
            };
            // textures
            long gpu = 0, readable = 0, rt = 0;
            int count = 0, readableCount = 0, rtCount = 0;
            var byFormat = new Dictionary<string, long[]>();
            var biggestReadable = new List<KeyValuePair<long, string>>();
            var biggestRt = new List<KeyValuePair<long, string>>();
            foreach (Texture t in Resources.FindObjectsOfTypeAll<Texture>())
            {
                if (t == null)
                    continue;
                long bytes = TextureBytes(t);
                if (t is RenderTexture rtex)
                {
                    rt += bytes;
                    rtCount++;
                    biggestRt.Add(new KeyValuePair<long, string>(bytes, (string.IsNullOrEmpty(rtex.name) ? "(unnamed)" : rtex.name) + " " + rtex.width + "x" + rtex.height + " " +
                                                                        rtex.format + " aa" + rtex.antiAliasing + " depth" + rtex.depth + (rtex.IsCreated() ? "" : " (not created)")));
                    continue;
                }
                count++;
                gpu += bytes;
                string fmt = t is Texture2D t2 ? t2.format.ToString() : t.GetType().Name;
                if (!byFormat.TryGetValue(fmt, out long[] f))
                    byFormat[fmt] = f = new long[2];
                f[0]++;
                f[1] += bytes;
                if (t.isReadable)
                {
                    readable += bytes;
                    readableCount++;
                    biggestReadable.Add(new KeyValuePair<long, string>(bytes, t.name + " " + t.width + "x" + t.height + " " + fmt));
                }
            }
            o["textures"] = new JObj
            {
                { "count", count }, { "estimateMb", Mb(gpu) }, { "readableCount", readableCount }, { "readableCpuCopyMb", Mb(readable) },
                { "renderTextures", rtCount }, { "renderTexturesMb", Mb(rt) },
                { "biggestRenderTextures", biggestRt.OrderByDescending(k => k.Key).Take(25).Select(k => (object)(Mb(k.Key) + " MB " + k.Value)).ToList() },
                { "byFormat", byFormat.OrderByDescending(k => k.Value[1]).Take(12).Select(k => (object)(k.Key + ": " + k.Value[0] + " textures, " + Mb(k.Value[1]) + " MB")).ToList() },
                { "biggestReadable", biggestReadable.OrderByDescending(k => k.Key).Take(10).Select(k => (object)(Mb(k.Key) + " MB " + k.Value)).ToList() },
            };
            // meshes
            long meshBytes = 0, meshReadable = 0;
            int meshCount = 0, meshReadableCount = 0;
            foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                if (m == null)
                    continue;
                long bytes;
                try
                {
                    long stride = 0;
                    foreach (var attr in m.GetVertexAttributes())
                    {
                        int size;
                        switch (attr.format)
                        {
                            case UnityEngine.Rendering.VertexAttributeFormat.Float32: case UnityEngine.Rendering.VertexAttributeFormat.UInt32: case UnityEngine.Rendering.VertexAttributeFormat.SInt32: size = 4; break;
                            case UnityEngine.Rendering.VertexAttributeFormat.Float16: case UnityEngine.Rendering.VertexAttributeFormat.UNorm16: case UnityEngine.Rendering.VertexAttributeFormat.SNorm16:
                            case UnityEngine.Rendering.VertexAttributeFormat.UInt16: case UnityEngine.Rendering.VertexAttributeFormat.SInt16: size = 2; break;
                            default: size = 1; break;
                        }
                        stride += size * attr.dimension;
                    }
                    long indices = 0;
                    for (int s = 0; s < m.subMeshCount; s++)
                        indices += (long)m.GetIndexCount(s);
                    bytes = m.vertexCount * stride + indices * (m.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 ? 4 : 2);
                }
                catch (Exception)
                {
                    bytes = (long)m.vertexCount * 48;
                }
                meshCount++;
                meshBytes += bytes;
                if (m.isReadable)
                {
                    meshReadable += bytes;
                    meshReadableCount++;
                }
            }
            o["meshes"] = new JObj
            {
                { "count", meshCount }, { "estimateMb", Mb(meshBytes) }, { "readableCount", meshReadableCount }, { "readableCpuCopyMb", Mb(meshReadable) },
            };
            o["objects"] = new JObj
            {
                { "materials", Resources.FindObjectsOfTypeAll<Material>().Length }, { "animationClips", Resources.FindObjectsOfTypeAll<AnimationClip>().Length },
                { "audioClips", Resources.FindObjectsOfTypeAll<AudioClip>().Length }, { "gameObjects", Resources.FindObjectsOfTypeAll<GameObject>().Length },
                { "assetBundles", AssetBundle.GetAllLoadedAssetBundles().Count() },
            };
            // the mod's own account
            try
            {
                var mb = new double[LedgerNames.Length];
                var counts = new int[4];
                double age = RTB_GetMemoryLedger(mb, mb.Length, counts);
                var ledger = new JObj { { "ageS", Math.Round(age, 1) }, { "meshes", counts[0] }, { "textureCopies", counts[1] } };
                for (int i = 0; i < LedgerNames.Length; i++)
                    ledger[LedgerNames[i]] = Math.Round(mb[i], 1);
                ledger["totalMb"] = Math.Round(mb.Take(LedgerNames.Length - 1).Sum(), 1);
                var both = new double[8];
                RTB_GetMemoryStatsBoth(both);
                ledger["dxgiUnityLocalMb"] = Math.Round(both[0], 0);
                ledger["dxgiUnityNonLocalMb"] = Math.Round(both[2], 0);
                ledger["dxgiBridgeLocalMb"] = Math.Round(both[4], 0);
                ledger["dxgiBridgeNonLocalMb"] = Math.Round(both[6], 0);
                o["bridge"] = ledger;
            }
            catch (Exception e)
            {
                o["bridge"] = new JObj { { "error", e.GetType().Name + ": " + e.Message } };
            }
            return o;
        }
    }
}
