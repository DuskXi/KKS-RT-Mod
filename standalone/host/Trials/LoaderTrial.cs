// KKSR Host, WP9 trial T7 (docs/standalone/控制反转规划.md 8.2): textures made on worker threads with Unity's own D3D11 device
// (standalone\loader, Rust), the main thread only wrapping each in Texture2D.CreateExternalTexture.
//
//   texWorker {count=100, threads=8, rounds=3, minSize=64}
//
// The textures: the scene's readable RGBA32 textures (cards' decoded images, at least minSize), their raw bytes copied once
// (GetRawTextureData: the input both paths get). Each round:
//   Unity's path   new Texture2D + LoadRawTextureData + Apply(false, true), main thread timed; the next frame timed
//   the new path   kksr_loader_create on `threads` threads (timed: what would run beside the main thread), then
//                  CreateExternalTexture per view on the main thread (timed); the next frame timed
//   compared       each pair drawn into an RGBA32 render texture and read back: equal bytes, or how many differ
// The device's creation flags first: SINGLETHREADED (0x1) set = the device's methods are not safe from other threads; the
// trial then stops (the fallback of the plan: workers decode only, the upload stays Unity's).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;

namespace KKSR.Host
{
    internal static class LoaderTrial
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Job
        {
            public uint Width, Height, Mips, DxgiFormat;
            public IntPtr Data;
            public UIntPtr Length;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        [DllImport("kksr_loader")]
        private static extern IntPtr kksr_loader_device_from(IntPtr texture);

        [DllImport("kksr_loader")]
        private static extern int kksr_loader_creation_flags(IntPtr device);

        [DllImport("kksr_loader")]
        private static extern int kksr_loader_create(IntPtr device, [In] Job[] jobs, int count, int threads, [Out] IntPtr[] views, [Out] int[] hr);

        [DllImport("kksr_loader")]
        private static extern uint kksr_loader_release(IntPtr obj);

        private static bool _loaded;

        internal static void Register()
        {
            HostCommands.Register("texWorker", TexWorker);
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 2);

        private static IEnumerator TexWorker(Dictionary<string, object> request, JObj result)
        {
            int count = HostCommands.Int(request, "count", 100);
            int threads = HostCommands.Int(request, "threads", 8);
            int rounds = HostCommands.Int(request, "rounds", 3);
            int minSize = HostCommands.Int(request, "minSize", 64);
            if (!_loaded)
            {
                string dll = Path.Combine(Path.GetDirectoryName(typeof(LoaderTrial).Assembly.Location), "kksr_loader.dll");
                if (LoadLibraryW(dll) == IntPtr.Zero)
                    throw new Exception(dll + " not loaded (" + Marshal.GetLastWin32Error() + "): build standalone\\loader (cargo) first");
                _loaded = true;
            }
            result["graphics"] = SystemInfo.graphicsDeviceType.ToString() + " " + SystemInfo.graphicsDeviceVersion;
            if (SystemInfo.graphicsDeviceType != UnityEngine.Rendering.GraphicsDeviceType.Direct3D11)
                throw new Exception("not D3D11");
            // the source textures and their bytes: the scene's readable RGBA32 ones, or (synthetic = a side) count made-up
            // ones of that side with full mip chains in `format` (RGBA32 or BC7), filled with a fixed pseudo-random sequence
            int synthetic = HostCommands.Int(request, "synthetic", 0);
            string formatName = HostCommands.Str(request, "format", "RGBA32");
            TextureFormat format = formatName == "BC7" ? TextureFormat.BC7 : TextureFormat.RGBA32;
            uint dxgi = format == TextureFormat.BC7 ? 98u : 28u; // BC7_UNORM, R8G8B8A8_UNORM (linear, as both paths' textures)
            var sizes = new List<(int w, int h, int mips)>();
            var bytes = new List<byte[]>();
            Texture2D anyTexture = null;
            if (synthetic > 0)
            {
                var rng = new System.Random(1118);
                for (int i = 0; i < count; i++)
                {
                    var probe = new Texture2D(synthetic, synthetic, format, true, true);
                    int mips = probe.mipmapCount;
                    byte[] data = probe.GetRawTextureData();
                    UnityEngine.Object.Destroy(probe);
                    rng.NextBytes(data);
                    sizes.Add((synthetic, synthetic, mips));
                    bytes.Add(data);
                }
            }
            else
            {
                format = TextureFormat.RGBA32;
                dxgi = 28u;
                foreach (Texture2D t in Resources.FindObjectsOfTypeAll<Texture2D>()
                             .Where(t => t != null && t.isReadable && t.format == TextureFormat.RGBA32 && t.width >= minSize && t.height >= minSize)
                             .GroupBy(t => t.GetInstanceID()).Select(g => g.First()).Take(count))
                {
                    sizes.Add((t.width, t.height, t.mipmapCount));
                    bytes.Add(t.GetRawTextureData());
                }
            }
            if (sizes.Count == 0)
                throw new Exception("no source textures");
            anyTexture = Resources.FindObjectsOfTypeAll<Texture2D>().FirstOrDefault(t => t != null && t.GetNativeTexturePtr() != IntPtr.Zero);
            result["textures"] = sizes.Count;
            result["format"] = format.ToString();
            result["MB"] = Math.Round(bytes.Sum(b => (long)b.Length) / 1048576.0, 1);
            result["mipped"] = sizes.Count(t => t.mips > 1);
            IntPtr device = kksr_loader_device_from(anyTexture.GetNativeTexturePtr());
            if (device == IntPtr.Zero)
                throw new Exception("no device from the texture's native pointer");
            int flags = kksr_loader_creation_flags(device);
            result["creationFlags"] = "0x" + flags.ToString("x");
            if ((flags & 0x1) != 0)
            {
                kksr_loader_release(device);
                result["verdict"] = "the device is single-threaded: textures may not be made on other threads";
                yield break;
            }
            var handles = bytes.Select(b => GCHandle.Alloc(b, GCHandleType.Pinned)).ToList();
            var roundsOut = new List<object>();
            try
            {
                for (int r = 0; r < rounds; r++)
                {
                    var rj = new JObj();
                    roundsOut.Add(rj);
                    // Unity's path
                    var unityMade = new List<Texture2D>();
                    long t0 = Stopwatch.GetTimestamp();
                    for (int i = 0; i < sizes.Count; i++)
                    {
                        var t = new Texture2D(sizes[i].w, sizes[i].h, format, sizes[i].mips > 1, true);
                        t.LoadRawTextureData(bytes[i]);
                        t.Apply(false, true);
                        unityMade.Add(t);
                    }
                    long t1 = Stopwatch.GetTimestamp();
                    yield return null;
                    long t2 = Stopwatch.GetTimestamp();
                    rj["unityMainMs"] = Ms(t1 - t0);
                    rj["unityNextFrameMs"] = Ms(t2 - t1);
                    // the new path
                    var jobs = new Job[sizes.Count];
                    for (int i = 0; i < sizes.Count; i++)
                        jobs[i] = new Job
                        {
                            Width = (uint)sizes[i].w, Height = (uint)sizes[i].h, Mips = (uint)sizes[i].mips,
                            DxgiFormat = dxgi,
                            Data = handles[i].AddrOfPinnedObject(), Length = (UIntPtr)bytes[i].Length,
                        };
                    var views = new IntPtr[jobs.Length];
                    var hrs = new int[jobs.Length];
                    yield return null;
                    long t3 = Stopwatch.GetTimestamp();
                    int made = kksr_loader_create(device, jobs, jobs.Length, threads, views, hrs);
                    long t4 = Stopwatch.GetTimestamp();
                    var external = new List<Texture2D>();
                    for (int i = 0; i < views.Length; i++)
                        external.Add(views[i] != IntPtr.Zero
                            ? Texture2D.CreateExternalTexture(sizes[i].w, sizes[i].h, format, sizes[i].mips > 1, true, views[i])
                            : null);
                    long t5 = Stopwatch.GetTimestamp();
                    yield return null;
                    long t6 = Stopwatch.GetTimestamp();
                    rj["workersMs"] = Ms(t4 - t3);
                    rj["wrapMainMs"] = Ms(t5 - t4);
                    rj["newNextFrameMs"] = Ms(t6 - t5);
                    rj["made"] = made;
                    var failed = hrs.Where(h => h < 0).Distinct().Select(h => (object)("0x" + h.ToString("x8"))).ToList();
                    if (failed.Count > 0)
                        rj["failedHr"] = failed;
                    // compared, mip 0
                    int same = 0, differ = 0;
                    long differingBytes = 0;
                    for (int i = 0; i < sizes.Count; i++)
                    {
                        if (external[i] == null)
                            continue;
                        byte[] a = Read(unityMade[i]), b = Read(external[i]);
                        int d = 0;
                        for (int k = 0; k < a.Length; k++)
                            if (a[k] != b[k])
                                d++;
                        if (d == 0)
                            same++;
                        else
                        {
                            differ++;
                            differingBytes += d;
                        }
                    }
                    rj["same"] = same;
                    rj["differ"] = differ;
                    rj["differingBytes"] = differingBytes;
                    foreach (Texture2D t in unityMade)
                        UnityEngine.Object.Destroy(t);
                    foreach (Texture2D t in external)
                        if (t != null)
                            UnityEngine.Object.Destroy(t);
                    yield return null;
                    yield return null;
                    foreach (IntPtr v in views)
                        if (v != IntPtr.Zero)
                            kksr_loader_release(v);
                }
            }
            finally
            {
                foreach (GCHandle h in handles)
                    h.Free();
                kksr_loader_release(device);
            }
            result["rounds"] = roundsOut;
        }

        private static byte[] Read(Texture texture)
        {
            var rt = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            Graphics.Blit(texture, rt);
            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            var t = new Texture2D(texture.width, texture.height, TextureFormat.RGBA32, false, true);
            t.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0, false);
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);
            byte[] data = t.GetRawTextureData();
            UnityEngine.Object.Destroy(t);
            return data;
        }
    }
}
