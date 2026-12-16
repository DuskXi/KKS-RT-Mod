// KKS RT Bridge, VRAM line (2026-12-12: the single instance's memory is to come down further). [Performance] Account for memory now.
//
// One moment's account of the process's private bytes by what holds them, as far as it can be told from inside, and the rest:
//   - the managed heap: live after a full collection, and the heap's size (Mono's Boehm heap grows and is never given back, so its
//     size counts, not only what lives in it);
//   - Unity's native side: Profiler's totals (allocated, reserved, reserved but unused);
//   - textures with a CPU copy (isReadable: GetPixels possible), by the bytes of that copy, and the largest of them;
//     (an upper bound: a texture made with CreateExternalTexture, the bridge's BC7 card textures among them, reports readable
//     though Unity keeps no copy of it);
//   - meshes with CPU buffers (isReadable), vertex and index bytes;
//   - audio clips loaded with their samples decompressed in memory;
//   - the bridge's own system memory (RTB_GetMemoryLedger: upload and readback heaps - committed system memory, part of the
//     process's private bytes) and its texture cache;
//   - asset bundles open (files mapped, not private, but a measure of what residency keeps).
// Private bytes minus the parts above is printed as "not found here": the display driver, D3D11's staging, native plugins, thread
// stacks, and whatever else; tools/vram/regions.ps1 splits that by region from outside.
//
// The sizes of textures and meshes are formulas (format, mips, vertex layout), not read from the allocator. Seconds of stall with a
// large scene: for test runs.

using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace KKSRTBridge.Perf
{
    internal sealed class MemoryAccount
    {
        private readonly ConfigEntry<bool> _now;
        private readonly ManualLogSource _log;
        private bool _was;
        private readonly double[] _ledger = new double[32];

        internal static void Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var account = new MemoryAccount(config, log);
            host.StartCoroutine(account.EveryFrame());
        }

        private MemoryAccount(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _now = config.Bind("Performance", "Account for memory now", false,
                "2026-12-12 (VRAM line): turning this on writes one account of the process's private memory into the log: managed heap " +
                "(live and size), Unity's native memory, textures and meshes with a CPU copy, audio, the bridge's system memory, open " +
                "asset bundles, and what is left over. A full garbage collection and seconds of stall: for test runs.");
        }

        private System.Collections.IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null;
                bool on = _now.Value;
                if (on && !_was)
                {
                    try { Account(); }
                    catch (Exception e) { _log.LogWarning("Memory account: failed (" + e.GetType().Name + ": " + e.Message + ")"); }
                }
                _was = on;
            }
        }

        private static string F(double mb) => mb.ToString("0", CultureInfo.InvariantCulture);

        private void Account()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            float[] process = RenderTextureLedger.ProcessMemoryNow();
            double managedBefore = GC.GetTotalMemory(false) / 1048576.0;
            double managedLive = GC.GetTotalMemory(true) / 1048576.0;
            double monoHeap = Profiler.GetMonoHeapSizeLong() / 1048576.0;
            double unityAllocated = Profiler.GetTotalAllocatedMemoryLong() / 1048576.0;
            double unityReserved = Profiler.GetTotalReservedMemoryLong() / 1048576.0;
            double unityUnused = Profiler.GetTotalUnusedReservedMemoryLong() / 1048576.0;

            // textures with a CPU copy
            double texCpu = 0, texAll = 0;
            int texCpuCount = 0, texCount = 0;
            var largest = new List<KeyValuePair<double, string>>();
            foreach (Texture2D t in Resources.FindObjectsOfTypeAll<Texture2D>())
            {
                if (t == null || MemoryLedger.IsShared(t))
                    continue;
                double mb = TextureMb(t);
                texAll += mb;
                texCount++;
                if (!Readable(t))
                    continue;
                texCpu += mb;
                texCpuCount++;
                largest.Add(new KeyValuePair<double, string>(mb, t.name + " " + t.width + "x" + t.height + " " + t.format));
            }
            largest.Sort((a, b) => b.Key.CompareTo(a.Key));

            // meshes with CPU buffers
            double meshCpu = 0, meshAll = 0;
            int meshCpuCount = 0, meshCount = 0;
            foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>())
            {
                if (m == null)
                    continue;
                double mb = MeshMb(m);
                meshAll += mb;
                meshCount++;
                if (m.isReadable)
                {
                    meshCpu += mb;
                    meshCpuCount++;
                }
            }

            double audio = 0;
            int audioCount = 0;
            foreach (AudioClip c in Resources.FindObjectsOfTypeAll<AudioClip>())
                if (c != null && c.loadState == AudioDataLoadState.Loaded && c.loadType == AudioClipLoadType.DecompressOnLoad)
                {
                    audio += c.samples * c.channels * 2.0 / 1048576.0; // decompressed to 16 bit samples
                    audioCount++;
                }

            int bundles = 0;
            foreach (AssetBundle b in AssetBundle.GetAllLoadedAssetBundles())
                if (b != null)
                    bundles++;

            double bridgeSystem = 0;
            try
            {
                var counts = new int[4];
                if (Native.RTB_GetMemoryLedger(_ledger, _ledger.Length, counts) >= 0)
                    bridgeSystem = _ledger[12]; // "system" - the LedgerCategory order in RTB_GetMemoryLedger
            }
            catch (Exception)
            {
            }

            double privateMb = process != null && process.Length > 2 ? process[2] : 0;
            double workingSet = process != null && process.Length > 3 ? process[3] : 0;
            // Unity's reserved memory holds its textures' and meshes' CPU copies too; they are listed beside it, not added to it
            double known = monoHeap + unityReserved + bridgeSystem;
            _log.LogInfo("Memory account (" + watch.ElapsedMilliseconds + " ms): private " + F(privateMb) + " MB, working set " + F(workingSet) +
                         " MB = managed heap " + F(monoHeap) + " MB (live " + F(managedLive) + ", before the collection " + F(managedBefore) + ") + Unity native reserved " +
                         F(unityReserved) + " MB (allocated " + F(unityAllocated) + ", unused " + F(unityUnused) + ") + the bridge's system memory " + F(bridgeSystem) +
                         " MB + not found here " + F(privateMb - known) + " MB");
            _log.LogInfo("Memory account: inside Unity's (or the driver's) part, by formula: textures with a CPU copy " + F(texCpu) + " MB in " + texCpuCount +
                         " (all textures " + F(texAll) + " MB in " + texCount + "); meshes with CPU buffers " + F(meshCpu) + " MB in " + meshCpuCount +
                         " (all " + F(meshAll) + " MB in " + meshCount + "); audio decompressed " + F(audio) + " MB in " + audioCount + "; asset bundles open " + bundles);
            var top = new List<string>();
            for (int i = 0; i < Math.Min(12, largest.Count); i++)
                top.Add(largest[i].Key.ToString("0.0", CultureInfo.InvariantCulture) + " MB " + largest[i].Value);
            _log.LogInfo("Memory account: largest textures with a CPU copy: " + (top.Count > 0 ? string.Join("; ", top.ToArray()) : "none"));
        }

        private static bool Readable(Texture2D t)
        {
            try { return t.isReadable; }
            catch (Exception) { return false; }
        }

        private static double TextureMb(Texture2D t)
        {
            double bits;
            switch (t.format)
            {
                case TextureFormat.DXT1: case TextureFormat.BC4: case TextureFormat.DXT1Crunched: bits = 4; break;
                case TextureFormat.DXT5: case TextureFormat.BC5: case TextureFormat.BC6H: case TextureFormat.BC7: case TextureFormat.DXT5Crunched: bits = 8; break;
                case TextureFormat.Alpha8: case TextureFormat.R8: bits = 8; break;
                case TextureFormat.RG16: case TextureFormat.R16: case TextureFormat.RHalf: case TextureFormat.RGB565: case TextureFormat.ARGB4444: case TextureFormat.RGBA4444: bits = 16; break;
                case TextureFormat.RGB24: bits = 24; break;
                case TextureFormat.RGHalf: case TextureFormat.RFloat: case TextureFormat.RGB9e5Float: bits = 32; break;
                case TextureFormat.RGBAHalf: case TextureFormat.RGFloat: bits = 64; break;
                case TextureFormat.RGBAFloat: bits = 128; break;
                default: bits = 32; break;
            }
            double mb = (double)t.width * t.height * bits / 8.0 / 1048576.0;
            return t.mipmapCount > 1 ? mb * 4.0 / 3.0 : mb;
        }

        private static double MeshMb(Mesh m)
        {
            double stride = 0;
            foreach (VertexAttributeDescriptor a in m.GetVertexAttributes())
            {
                int size;
                switch (a.format)
                {
                    case VertexAttributeFormat.Float16: case VertexAttributeFormat.UNorm16: case VertexAttributeFormat.SNorm16:
                    case VertexAttributeFormat.UInt16: case VertexAttributeFormat.SInt16: size = 2; break;
                    case VertexAttributeFormat.UNorm8: case VertexAttributeFormat.SNorm8: case VertexAttributeFormat.UInt8: case VertexAttributeFormat.SInt8: size = 1; break;
                    default: size = 4; break;
                }
                stride += size * a.dimension;
            }
            long indices = 0;
            for (int i = 0; i < m.subMeshCount; i++)
                indices += m.GetIndexCount(i);
            double bytes = stride * m.vertexCount + indices * (m.indexFormat == IndexFormat.UInt32 ? 4.0 : 2.0);
            return bytes / 1048576.0;
        }
    }
}
