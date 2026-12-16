// KKSR Host: the card textures' final BC7 blocks kept by content (2026-11-18, WP9 9E item 4; docs/standalone/进度.md).
// On only in an instance with KKSR_TEXCACHE=<folder> and KKSR_BC7CACHE=1; the game never loads this, and the mod's hooks
// (KKSRTBridge.Perf.CardTextureHooks) stay null there: nothing changes.
//
// Material Editor's TextureFromBytes(card bytes, format, mipmaps) decodes the card's PNG, blits it into a render texture with
// mips, and the bridge encodes that to BC7 on the GPU (CardTextureCompression). Here:
//   a miss    the mod's Store hook: the BC7 view read back on Unity's render thread (standalone\loader readback.rs) and kept
//             under the key, with the texture's properties (sRGB, name, wrap, filter, aniso, bias) in a 256-byte header
//   a hit     the mod's Lookup hook, before Material Editor's call: the kept blocks made into the same texture the encoder
//             makes (BC7_TYPELESS, its UNORM / UNORM_SRGB view, every mip: kksr_loader_create_bc7) and handed to Unity
//             (Texture2D.CreateExternalTexture as the mod does); decode, blit and encode skipped
// Key: the card bytes' 128-bit hash and length, the call's format and mipmaps argument; the folder name holds what else the
// result depends on and proves the same code (2026-11-18 rule: a reuse is keyed on code identity): the 128-bit hash of the
// bridge's native DLL (the encoder, Bc7.hlsl compiled into it) and of its managed DLL (Candidates, the target's settings),
// Material Editor's DLL, the graphics device and driver, the colour space, Unity's version.
// KKSR_BC7CACHE_VERIFY=1: no hit is used; every texture is made the old way, read back and compared byte for byte (and the
// properties) with the kept blocks (the parity proof). The textures made here are let go on the render thread once
// Material Editor destroyed their Unity object (a sweep every 2 s).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace KKSR.Host
{
    internal static unsafe class Bc7Cache
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Entry
        {
            public IntPtr Data;
            public ulong Length;
            public uint Width, Height;
            public int Format, Mips;
            public IntPtr View;
        }

        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryW(string path);

        [DllImport("kksr_texcache")] private static extern void tc_hash128(byte* p, UIntPtr n, ulong* out128);
        [DllImport("kksr_texcache")] private static extern int tc_equal(void* a, void* b, UIntPtr n);
        [DllImport("kksr_texcache", CharSet = CharSet.Unicode)] private static extern int tc_open(string path, out Entry e);
        [DllImport("kksr_texcache")] private static extern void tc_close(ref Entry e);
        [DllImport("kksr_texcache", CharSet = CharSet.Unicode)] private static extern int tc_store(string path, uint w, uint h, int format, int mips, void* data, ulong length);

        [DllImport("kksr_loader")] private static extern IntPtr kksr_loader_device_from(IntPtr texture);
        [DllImport("kksr_loader")] private static extern int kksr_loader_create_bc7(IntPtr device, uint w, uint h, uint mips, byte* data, UIntPtr length, int srgb, out IntPtr view);
        [DllImport("kksr_loader")] private static extern int kksr_loader_release_later(IntPtr obj);
        [DllImport("kksr_loader")] private static extern int kksr_loader_readback_begin(IntPtr texture);
        [DllImport("kksr_loader")] private static extern IntPtr kksr_loader_render_event();
        [DllImport("kksr_loader")] private static extern long kksr_loader_readback_take(int id, byte* output, UIntPtr length);

        private const string FormatVersion = "kkbc1";
        private const int Header = 256, Magic = 0x3143424B; // "KBC1"
        private static ManualLogSource _log;
        private static string _dir;
        private static bool _verify, _wanted, _hooked;
        private static int _tries;
        private static IntPtr _device, _event;

        private struct Pending
        {
            public int Id;
            public string Path;
            public uint Width, Height;
            public int Mips;
            public byte[] Head;
        }

        private struct Made
        {
            public Texture2D Texture;
            public IntPtr View;
        }

        private static readonly List<Pending> Readbacks = new List<Pending>();
        private static readonly List<Made> Live = new List<Made>();
        [ThreadStatic] private static byte[] _askedBytes;
        [ThreadStatic] private static string _askedPath;
        [ThreadStatic] private static long _askedAt;
        private static int _hits, _misses, _stored, _verifyOk, _verifyBad, _verifyNone, _failed, _released;
        private static long _hitTicks, _missTicks, _hitBytes;
        private static float _nextSweep;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            string root = Environment.GetEnvironmentVariable("KKSR_TEXCACHE");
            if (string.IsNullOrEmpty(root) || Environment.GetEnvironmentVariable("KKSR_BC7CACHE") != "1")
                return;
            _verify = Environment.GetEnvironmentVariable("KKSR_BC7CACHE_VERIFY") == "1";
            string here = Path.GetDirectoryName(typeof(Bc7Cache).Assembly.Location);
            foreach (string dll in new[] { "kksr_texcache.dll", "kksr_loader.dll" })
                if (LoadLibraryW(Path.Combine(here, dll)) == IntPtr.Zero)
                {
                    log.LogWarning("KKSR Host: BC7 cache off: " + dll + " not loaded (" + Marshal.GetLastWin32Error() + ")");
                    return;
                }
            _dir = root;
            _wanted = true; // the hooks are set once the mod is attached (Tick)
        }

        // the mod's assembly is loaded late (HostPlugin.Attach): looked for every 300 frames until found (at most 40 tries)
        internal static void Tick()
        {
            if (_wanted && !_hooked && _tries < 40 && Time.frameCount % 300 == 0)
            {
                _tries++;
                Hook();
            }
            if (!_hooked)
                return;
            TakeReadbacks();
            if (Time.unscaledTime >= _nextSweep)
            {
                _nextSweep = Time.unscaledTime + 2f;
                Sweep();
            }
        }

        private static void Hook()
        {
            Type hooks = null;
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if ((hooks = a.GetType("KKSRTBridge.Perf.CardTextureHooks", false)) != null)
                    break;
            if (hooks == null)
                return;
            try
            {
                string bridgeDir = Path.GetDirectoryName(hooks.Assembly.Location);
                Type me = null;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                    if ((me = a.GetType("KK_Plugins.TextureContainerManager", false)) != null)
                        break;
                // what the result depends on besides the card's bytes, by the code's own bytes
                var identity = new StringBuilder();
                identity.Append(FileHash(Path.Combine(bridgeDir, "KKS_RTBridgeNative.dll"))).Append('|')
                        .Append(FileHash(hooks.Assembly.Location)).Append('|')
                        .Append(me != null ? FileHash(me.Assembly.Location) : "noME").Append('|')
                        .Append(SystemInfo.graphicsDeviceName).Append('|').Append(SystemInfo.graphicsDeviceVersion).Append('|')
                        .Append(SystemInfo.graphicsDeviceVendorID).Append(':').Append(SystemInfo.graphicsDeviceID).Append('|')
                        .Append(QualitySettings.activeColorSpace).Append('|').Append(Application.unityVersion);
                string salt = Hex(Encoding.UTF8.GetBytes(identity.ToString())).Substring(0, 16);
                _dir = Path.Combine(_dir, FormatVersion + "_" + salt);
                Directory.CreateDirectory(_dir);
                File.WriteAllText(Path.Combine(_dir, "identity.txt"), identity.ToString());
                _device = kksr_loader_device_from(Texture2D.whiteTexture.GetNativeTexturePtr());
                _event = kksr_loader_render_event();
                if (_device == IntPtr.Zero || _event == IntPtr.Zero)
                {
                    _log.LogWarning("KKSR Host: BC7 cache off: no device / render event");
                    _wanted = false;
                    return;
                }
                hooks.GetField("Lookup").SetValue(null, (Func<byte[], TextureFormat, bool, Texture>)Lookup);
                hooks.GetField("Store").SetValue(null, (Action<byte[], TextureFormat, bool, IntPtr, bool, Texture2D>)Store);
                _hooked = true;
                _log.LogInfo("KKSR Host: BC7 cache on: " + _dir + (_verify ? " (verify: no hit used; every texture made the old way and compared)" : ""));
            }
            catch (Exception e)
            {
                _wanted = false;
                _log.LogWarning("KKSR Host: BC7 cache off: " + e);
            }
        }

        private static string FileHash(string path)
        {
            if (!File.Exists(path))
                return "missing:" + Path.GetFileName(path);
            return Hex(File.ReadAllBytes(path));
        }

        private static string Hex(byte[] data)
        {
            ulong* h = stackalloc ulong[2];
            fixed (byte* p = data)
                tc_hash128(p, (UIntPtr)data.Length, h);
            return h[0].ToString("x16") + h[1].ToString("x16");
        }

        private static string Key(byte[] bytes, TextureFormat format, bool mipmaps)
        {
            string hex = Hex(bytes);
            return Path.Combine(Path.Combine(_dir, hex.Substring(0, 2)), hex + "_" + bytes.Length + "_f" + (int)format + "_m" + (mipmaps ? 1 : 0) + ".bc");
        }

        // ---- the header: what CreateExternalTexture and the mod set besides the blocks
        private static byte[] HeadOf(Texture2D t, bool srgb)
        {
            var head = new byte[Header];
            using (var w = new BinaryWriter(new MemoryStream(head)))
            {
                w.Write(Magic);
                w.Write(srgb ? 1 : 0);
                w.Write((int)t.wrapModeU);
                w.Write((int)t.wrapModeV);
                w.Write((int)t.wrapModeW);
                w.Write((int)t.filterMode);
                w.Write(t.anisoLevel);
                w.Write(t.mipMapBias);
                byte[] name = Encoding.UTF8.GetBytes(t.name ?? "");
                int n = Math.Min(name.Length, Header - 40);
                w.Write(n);
                w.Write(name, 0, n);
            }
            return head;
        }

        private struct Props
        {
            public bool Srgb;
            public TextureWrapMode U, V, W;
            public FilterMode Filter;
            public int Aniso;
            public float Bias;
            public string Name;
        }

        private static bool ReadHead(byte* p, out Props props)
        {
            props = default(Props);
            var head = new byte[Header];
            Marshal.Copy((IntPtr)p, head, 0, Header);
            using (var r = new BinaryReader(new MemoryStream(head)))
            {
                if (r.ReadInt32() != Magic)
                    return false;
                props.Srgb = r.ReadInt32() != 0;
                props.U = (TextureWrapMode)r.ReadInt32();
                props.V = (TextureWrapMode)r.ReadInt32();
                props.W = (TextureWrapMode)r.ReadInt32();
                props.Filter = (FilterMode)r.ReadInt32();
                props.Aniso = r.ReadInt32();
                props.Bias = r.ReadSingle();
                int n = r.ReadInt32();
                if (n < 0 || n > Header - 40)
                    return false;
                props.Name = Encoding.UTF8.GetString(r.ReadBytes(n));
            }
            return true;
        }

        // ---- the mod's hooks (main thread)
        private static Texture Lookup(byte[] bytes, TextureFormat format, bool mipmaps)
        {
            long start = Stopwatch.GetTimestamp();
            _askedBytes = null;
            if (bytes == null || bytes.Length < 8)
                return null;
            string path = Key(bytes, format, mipmaps);
            if (!_verify && tc_open(path, out Entry e) == 1)
            {
                try
                {
                    if (e.Length > Header && ReadHead((byte*)e.Data, out Props props) &&
                        kksr_loader_create_bc7(_device, e.Width, e.Height, (uint)e.Mips, (byte*)e.Data + Header, (UIntPtr)(e.Length - Header),
                                               props.Srgb ? 1 : 0, out IntPtr view) >= 0 && view != IntPtr.Zero)
                    {
                        Texture2D t = Texture2D.CreateExternalTexture((int)e.Width, (int)e.Height, TextureFormat.BC7, e.Mips > 1, !props.Srgb, view);
                        t.name = props.Name;
                        t.wrapModeU = props.U;
                        t.wrapModeV = props.V;
                        t.wrapModeW = props.W;
                        t.filterMode = props.Filter;
                        t.anisoLevel = props.Aniso;
                        t.mipMapBias = props.Bias;
                        Live.Add(new Made { Texture = t, View = view });
                        _hits++;
                        _hitBytes += (long)e.Length;
                        _hitTicks += Stopwatch.GetTimestamp() - start;
                        return t;
                    }
                    _failed++;
                }
                finally
                {
                    tc_close(ref e);
                }
            }
            // a miss (or verify): Material Editor's call runs; its Store below takes this path
            _askedBytes = bytes;
            _askedPath = path;
            _askedAt = start;
            return null;
        }

        private static void Store(byte[] bytes, TextureFormat format, bool mipmaps, IntPtr view, bool srgb, Texture2D packed)
        {
            if (!ReferenceEquals(bytes, _askedBytes) || view == IntPtr.Zero || packed == null)
                return;
            _askedBytes = null;
            _misses++;
            _missTicks += Stopwatch.GetTimestamp() - _askedAt; // Material Editor's decode and blit and the encode's queueing
            int id = kksr_loader_readback_begin(view);
            if (id == 0)
                return;
            // queued after the mod's encode (Graphics.ExecuteCommandBuffer before this): the render thread reads the blocks
            GL.IssuePluginEvent(_event, id);
            Readbacks.Add(new Pending { Id = id, Path = _askedPath, Width = (uint)packed.width, Height = (uint)packed.height, Mips = packed.mipmapCount, Head = HeadOf(packed, srgb) });
        }

        // the blocks read back: kept (a miss) or compared with what is kept (verify)
        private static void TakeReadbacks()
        {
            for (int i = Readbacks.Count - 1; i >= 0; i--)
            {
                Pending p = Readbacks[i];
                long n = kksr_loader_readback_take(p.Id, null, UIntPtr.Zero);
                if (n == 0)
                    continue;
                Readbacks.RemoveAt(i);
                if (n < 0)
                {
                    _failed++;
                    continue;
                }
                var all = new byte[Header + n];
                Buffer.BlockCopy(p.Head, 0, all, 0, Header);
                fixed (byte* a = all)
                {
                    if (kksr_loader_readback_take(p.Id, a + Header, (UIntPtr)n) != n)
                    {
                        _failed++;
                        continue;
                    }
                    if (_verify)
                        Compare(p, a, all.Length);
                    else if (tc_store(p.Path, p.Width, p.Height, 97, p.Mips, a, (ulong)all.Length) == 1)
                        _stored++;
                }
            }
        }

        private static void Compare(Pending p, byte* fresh, int length)
        {
            if (tc_open(p.Path, out Entry e) != 1)
            {
                // nothing kept yet: kept now (a verify run on an empty cache fills it; the next verify compares)
                _verifyNone++;
                tc_store(p.Path, p.Width, p.Height, 97, p.Mips, fresh, (ulong)length);
                return;
            }
            try
            {
                var why = new List<string>();
                if (e.Width != p.Width || e.Height != p.Height || e.Mips != p.Mips)
                    why.Add("kept " + e.Width + "x" + e.Height + " mips " + e.Mips + "; made " + p.Width + "x" + p.Height + " mips " + p.Mips);
                if ((long)e.Length != length)
                    why.Add("length kept " + e.Length + " / made " + length);
                else if (tc_equal((void*)e.Data, fresh, (UIntPtr)Header) != 1)
                    why.Add("properties differ (sRGB, wrap, filter, aniso, bias or name)");
                else if (tc_equal((byte*)e.Data + Header, fresh + Header, (UIntPtr)(length - Header)) != 1)
                    why.Add("blocks differ");
                if (why.Count == 0)
                    _verifyOk++;
                else
                {
                    _verifyBad++;
                    _log.LogWarning("KKSR Host: BC7 cache VERIFY MISMATCH " + Path.GetFileName(p.Path) + ": " + string.Join("; ", why.ToArray()));
                }
            }
            finally
            {
                tc_close(ref e);
            }
        }

        // the textures made here whose Unity object Material Editor destroyed: their view let go after the draws queued before
        private static void Sweep()
        {
            for (int i = Live.Count - 1; i >= 0; i--)
            {
                if (Live[i].Texture != null)
                    continue;
                int id = kksr_loader_release_later(Live[i].View);
                if (id != 0)
                    GL.IssuePluginEvent(_event, id);
                Live.RemoveAt(i);
                _released++;
            }
            WriteCounts();
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 1);

        private static string _lastLine;

        private static void WriteCounts()
        {
            string json = "{\"hits\": " + _hits + ", \"hitMs\": " + Ms(_hitTicks).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                          ", \"hitMB\": " + Math.Round(_hitBytes / 1048576.0, 1).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                          ", \"misses\": " + _misses + ", \"missMs\": " + Ms(_missTicks).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                          ", \"stored\": " + _stored + ", \"failed\": " + _failed + ", \"live\": " + Live.Count + ", \"released\": " + _released +
                          ", \"pending\": " + Readbacks.Count + ", \"verifySame\": " + _verifyOk + ", \"verifyDiffer\": " + _verifyBad +
                          ", \"verifyNothingKept\": " + _verifyNone + "}";
            if (json == _lastLine)
                return;
            _lastLine = json;
            _log.LogInfo("KKSR Host: BC7 cache " + json);
            try
            {
                if (HostPlugin.Session != null)
                    File.WriteAllText(Path.Combine(HostPlugin.Session, "bc7cache.json"), json);
            }
            catch (Exception)
            {
            }
        }
    }
}
