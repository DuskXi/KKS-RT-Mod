// KKSR Host: the texture cache (2026-11-17, the asset cache's first block; docs/standalone/进度.md "资产缓存"). On only in an
// instance started with the environment variable KKSR_TEXCACHE=<folder>; the game and the test copy never load this.
//
// ImageConversion.LoadImage (every PNG/JPG the game and its mods decode: skin overlays, Sideloader PNGs, ...): the image
// file's bytes hashed (xxHash64, in kksr_texcache.dll, Rust), the key also holding what Unity's result depends on besides the
// bytes (the texture's format and whether it has mips). A hit: the texture is sized and filled with the bytes Unity's decoder
// made the first time (memory-mapped from the cache, LoadRawTextureData, Apply as LoadImage does): no decode. A miss: decoded
// as always, then Unity's result stored (written by the DLL's own thread). Nothing else is changed: same texture object, same
// format, size, mip chain, readable or not as LoadImage leaves it.
// KKSR_TEXCACHE_VERIFY=1: every hit is also decoded the old way into a spare texture and compared byte for byte (a check run).
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx.Logging;
using HarmonyLib;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using UnityEngine;

namespace KKSR.Host
{
    internal static unsafe class TexCache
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

        [DllImport("kksr_texcache")]
        private static extern void tc_hash128(byte* p, UIntPtr n, ulong* out128);

        [DllImport("kksr_texcache")]
        private static extern int tc_equal(void* a, void* b, UIntPtr n);

        [DllImport("kksr_texcache", CharSet = CharSet.Unicode)]
        private static extern int tc_open(string path, out Entry e);

        [DllImport("kksr_texcache")]
        private static extern void tc_close(ref Entry e);

        [DllImport("kksr_texcache", CharSet = CharSet.Unicode)]
        private static extern int tc_store(string path, uint w, uint h, int format, int mips, void* data, ulong length);

        [DllImport("kksr_texcache")]
        private static extern long tc_pending();

        private const string FormatVersion = "kktc1";
        private static ManualLogSource _log;
        private static string _dir;
        private static bool _verify;
        [ThreadStatic] private static string _pending;
        [ThreadStatic] private static bool _bypass;
        private static int _compressed;
        private static int _hits, _misses, _stored, _unreadable, _failed, _verifyOk, _verifyBad, _verifySkipped, _events;
        private static long _hitTicks, _missTicks;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            _dir = Environment.GetEnvironmentVariable("KKSR_TEXCACHE");
            if (string.IsNullOrEmpty(_dir))
                return;
            _verify = Environment.GetEnvironmentVariable("KKSR_TEXCACHE_VERIFY") == "1";
            // the cache format's version and the Unity version in the folder: either changed = all new keys (2026-11-17)
            _dir = Path.Combine(_dir, FormatVersion + "_unity" + Application.unityVersion);
            string dll = Path.Combine(Path.GetDirectoryName(typeof(TexCache).Assembly.Location), "kksr_texcache.dll");
            if (LoadLibraryW(dll) == IntPtr.Zero)
            {
                log.LogWarning("KKSR Host: texture cache off: " + dll + " not loaded (" + Marshal.GetLastWin32Error() + ")");
                return;
            }
            MethodInfo m = typeof(ImageConversion).GetMethod("LoadImage", BindingFlags.Public | BindingFlags.Static, null,
                                                             new[] { typeof(Texture2D), typeof(byte[]), typeof(bool) }, null);
            if (m == null)
            {
                log.LogWarning("KKSR Host: texture cache off: no ImageConversion.LoadImage(Texture2D, byte[], bool)");
                return;
            }
            // last prefix (the probe's timers measure from before it), first postfix (a miss's store is in the measured time)
            new Harmony("kksr.host.texcache").Patch(m, prefix: new HarmonyMethod(typeof(TexCache), nameof(Prefix)) { priority = Priority.Last },
                                                    postfix: new HarmonyMethod(typeof(TexCache), nameof(Postfix)) { priority = Priority.First });
            log.LogInfo("KKSR Host: texture cache on: " + _dir + (_verify ? " (verify: every hit decoded again and compared)" : ""));
        }

        // 2026-11-17: the key holds everything Unity's result may depend on - the bytes (128-bit hash and their
        // length), LoadImage's argument (markNonReadable), the texture's format and mip setting before the call; the cache
        // format's and Unity's versions are in the folder. Any of them different: a miss.
        private static string Key(byte[] data, TextureFormat format, bool mips, bool markNonReadable)
        {
            ulong* h = stackalloc ulong[2];
            fixed (byte* p = data)
                tc_hash128(p, (UIntPtr)data.Length, h);
            string hex = h[0].ToString("x16") + h[1].ToString("x16");
            return Path.Combine(Path.Combine(_dir, hex.Substring(0, 2)),
                                hex + "_" + data.Length + "_f" + (int)format + "_m" + (mips ? 1 : 0) + "_n" + (markNonReadable ? 1 : 0) + ".tc");
        }

        // what a texture carries besides its pixels that plugins read (Material Editor among them): compared in verify mode
        private struct Look
        {
            public FilterMode Filter;
            public TextureWrapMode WrapU, WrapV, WrapW;
            public int Aniso;
            public float Bias;
            public string Name;

            public static Look Of(Texture2D t) => new Look
            {
                Filter = t.filterMode, WrapU = t.wrapModeU, WrapV = t.wrapModeV, WrapW = t.wrapModeW, Aniso = t.anisoLevel, Bias = t.mipMapBias, Name = t.name,
            };

            public void Put(Texture2D t)
            {
                t.filterMode = Filter;
                t.wrapModeU = WrapU;
                t.wrapModeV = WrapV;
                t.wrapModeW = WrapW;
                t.anisoLevel = Aniso;
                t.mipMapBias = Bias;
                t.name = Name;
            }

            public string Diff(Look o)
            {
                var d = new System.Collections.Generic.List<string>();
                if (Filter != o.Filter) d.Add("filterMode " + Filter + "/" + o.Filter);
                if (WrapU != o.WrapU || WrapV != o.WrapV || WrapW != o.WrapW) d.Add("wrapMode " + WrapU + "," + WrapV + "," + WrapW + "/" + o.WrapU + "," + o.WrapV + "," + o.WrapW);
                if (Aniso != o.Aniso) d.Add("anisoLevel " + Aniso + "/" + o.Aniso);
                if (Bias != o.Bias) d.Add("mipMapBias " + Bias + "/" + o.Bias);
                if (Name != o.Name) d.Add("name " + Name + "/" + o.Name);
                return string.Join(", ", d.ToArray());
            }
        }

        private static bool Prefix(Texture2D tex, byte[] data, bool markNonReadable, ref bool __result)
        {
            _pending = null;
            if (_bypass || tex == null || data == null || data.Length < 8)
                return true;
            long start = Stopwatch.GetTimestamp();
            TextureFormat format = tex.format;
            if (Compressed(format))
            {
                _compressed++; // Unity 2019's Resize refuses a compressed format (DXT5 seen): decoded (and compressed) as always
                return true;
            }
            bool mips = tex.mipmapCount > 1;
            Look before = _verify ? Look.Of(tex) : default(Look);
            string path;
            try
            {
                path = Key(data, format, mips, markNonReadable);
            }
            catch (Exception e)
            {
                Warn("key: " + e.Message);
                return true;
            }
            if (tc_open(path, out Entry entry) == 1)
            {
                bool filled = false;
                try
                {
                    bool sized = tex.Resize((int)entry.Width, (int)entry.Height, (TextureFormat)entry.Format, entry.Mips > 1);
                    if (sized && tex.mipmapCount == entry.Mips)
                    {
                        tex.LoadRawTextureData(entry.Data, (int)entry.Length);
                        tex.Apply(false, markNonReadable);
                        filled = true;
                    }
                    else if (_failed < 20)
                        Warn("not filled " + Path.GetFileName(path) + ": Resize to " + entry.Width + "x" + entry.Height + " " + (TextureFormat)entry.Format + " mips " +
                             entry.Mips + " from " + format + (sized ? " gave mips " + tex.mipmapCount : " refused"));
                }
                catch (Exception e)
                {
                    Warn("fill " + Path.GetFileName(path) + ": " + e.Message);
                }
                finally
                {
                    tc_close(ref entry);
                }
                if (filled)
                {
                    _hits++;
                    long took = Stopwatch.GetTimestamp() - start;
                    _hitTicks += took;
                    Event('H', path, (long)entry.Length + 32, took);
                    __result = true;
                    if (_verify)
                        Verify(tex, data, format, mips, markNonReadable, before, Path.GetFileName(path));
                    Count();
                    return false;
                }
                _failed++; // decoded the old way below; its store replaces the entry
            }
            _pending = path;
            _missStart = start;
            _missTicks -= start; // the miss's time: until its postfix
            return true;
        }

        private static void Postfix(Texture2D tex, bool __result)
        {
            string path = _pending;
            _pending = null;
            if (path == null)
                return;
            try
            {
                _misses++;
                if (!__result || tex == null)
                    return;
                if (!tex.isReadable)
                {
                    _unreadable++; // marked non-readable: Unity's result cannot be read back (decoded every time)
                    return;
                }
                long decoded = Stopwatch.GetTimestamp() - _missStart; // what a hit on this block saves (the decode, not the store)
                NativeArray<byte> raw = tex.GetRawTextureData<byte>();
                if (tc_store(path, (uint)tex.width, (uint)tex.height, (int)tex.format, tex.mipmapCount, NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(raw), (ulong)raw.Length) == 1)
                {
                    _stored++;
                    Event('M', path, raw.Length + 32L, decoded);
                }
            }
            catch (Exception e)
            {
                Warn("store: " + e.Message);
            }
            finally
            {
                _missTicks += Stopwatch.GetTimestamp();
                Count();
            }
        }

        // the hit's texture against LoadImage itself: a spare texture made as the caller's was before the call (format, mips,
        // filter, wrap, aniso, bias, name), decoded the old way with the same argument; then pixels, size, format, mip count,
        // readable and the other properties compared
        private static void Verify(Texture2D got, byte[] data, TextureFormat format, bool mips, bool markNonReadable, Look before, string name)
        {
            var fresh = new Texture2D(2, 2, format, mips);
            before.Put(fresh);
            try
            {
                _bypass = true;
                bool ok = fresh.LoadImage(data, markNonReadable);
                _bypass = false;
                var why = new System.Collections.Generic.List<string>();
                if (!ok)
                    why.Add("the old decode failed");
                if (fresh.width != got.width || fresh.height != got.height || fresh.format != got.format || fresh.mipmapCount != got.mipmapCount)
                    why.Add("cached " + got.width + "x" + got.height + " " + got.format + " mips " + got.mipmapCount + "; decoded " + fresh.width + "x" + fresh.height +
                            " " + fresh.format + " mips " + fresh.mipmapCount);
                if (fresh.isReadable != got.isReadable)
                    why.Add("isReadable " + got.isReadable + "/" + fresh.isReadable);
                string props = Look.Of(got).Diff(Look.Of(fresh));
                if (props.Length > 0)
                    why.Add(props);
                if (got.isReadable && fresh.isReadable)
                {
                    NativeArray<byte> a = got.GetRawTextureData<byte>(), b = fresh.GetRawTextureData<byte>();
                    if (a.Length != b.Length || tc_equal(NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(a), NativeArrayUnsafeUtility.GetUnsafeReadOnlyPtr(b), (UIntPtr)a.Length) != 1)
                        why.Add("pixels differ (" + a.Length + " / " + b.Length + " B)");
                }
                else
                    _verifySkipped++; // not readable: the pixels not compared (the rest is)
                if (why.Count == 0)
                    _verifyOk++;
                else
                {
                    _verifyBad++;
                    _log.LogWarning("KKSR Host: texture cache VERIFY MISMATCH " + name + ": " + string.Join("; ", why.ToArray()));
                }
            }
            finally
            {
                _bypass = false;
                UnityEngine.Object.Destroy(fresh);
            }
        }

        private static bool Compressed(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.Alpha8: case TextureFormat.ARGB4444: case TextureFormat.RGB24: case TextureFormat.RGBA32: case TextureFormat.ARGB32:
                case TextureFormat.RGB565: case TextureFormat.R16: case TextureFormat.RGBA4444: case TextureFormat.BGRA32: case TextureFormat.RHalf:
                case TextureFormat.RGHalf: case TextureFormat.RGBAHalf: case TextureFormat.RFloat: case TextureFormat.RGFloat: case TextureFormat.RGBAFloat:
                case TextureFormat.RG16: case TextureFormat.R8:
                    return false;
                default:
                    return true;
            }
        }

        private static void Warn(string what)
        {
            _log.LogWarning("KKSR Host: texture cache: " + what);
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 1);

        // a summary every 25 decodes asked for (the log is the record: hits, misses, stored, time on each side)
        // 2026-11-17 (the cache store's accounting, docs/standalone/进度.md "缓存库设计"): one line per hit and per stored miss -
        // H|M, the block's file (relative to the cache folder), its bytes on disk, the milliseconds it took (a hit: the fill;
        // a miss: the decode a later hit saves), Unix seconds - appended to stats\<process>.log by each instance on its own (no
        // lock between instances); cache_stats.py reads them all (hit rate, value = decayed hits x time saved / bytes, clean-up)
        [ThreadStatic] private static long _missStart;
        private static readonly System.Text.StringBuilder Events = new System.Text.StringBuilder();
        private static string _statsFile;

        private static void Event(char kind, string path, long bytes, long ticks)
        {
            string rel = path.StartsWith(_dir, StringComparison.OrdinalIgnoreCase) ? path.Substring(_dir.Length).TrimStart('\\', '/') : path;
            Events.Append(kind).Append('\t').Append(rel).Append('\t').Append(bytes).Append('\t')
                  .Append((ticks * 1000.0 / Stopwatch.Frequency).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)).Append('\t')
                  .Append((long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds).Append('\n');
        }

        private static void Flush()
        {
            if (Events.Length == 0)
                return;
            try
            {
                if (_statsFile == null)
                {
                    Directory.CreateDirectory(Path.Combine(_dir, "stats"));
                    _statsFile = Path.Combine(Path.Combine(_dir, "stats"), DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Process.GetCurrentProcess().Id + ".log");
                }
                File.AppendAllText(_statsFile, Events.ToString());
                Events.Length = 0;
            }
            catch (Exception e)
            {
                Warn("stats: " + e.Message);
            }
            // this run's counts in the session folder (the bot's / reference.py's report reads it)
            try
            {
                if (HostPlugin.Session != null)
                    File.WriteAllText(Path.Combine(HostPlugin.Session, "texcache.json"),
                        "{\"hits\": " + _hits + ", \"hitMs\": " + Ms(_hitTicks).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        ", \"misses\": " + _misses + ", \"stored\": " + _stored + ", \"notReadable\": " + _unreadable + ", \"compressed\": " + _compressed +
                        ", \"fillFailed\": " + _failed + ", \"verifySame\": " + _verifyOk + ", \"verifyDiffer\": " + _verifyBad + "}");
            }
            catch (Exception)
            {
            }
        }

        internal static void Tick()
        {
            if (_dir != null && Events.Length > 0)
                Flush();
        }

        private static void Count()
        {
            if (++_events % 25 != 0)
                return;
            Summary();
        }

        internal static void Summary()
        {
            if (_dir == null)
                return;
            Flush();
            _log.LogInfo("KKSR Host: texture cache: hits " + _hits + " (" + Ms(_hitTicks) + " ms), misses " + _misses + " (" + Ms(_missTicks) + " ms, decode and store), stored " +
                         _stored + ", not readable " + _unreadable + ", fill failed " + _failed + ", compressed target (not cached) " + _compressed + (_verify ? ", verify same " + _verifyOk + " / differ " + _verifyBad + " / pixels not readable " + _verifySkipped : "") +
                         ", writes pending " + tc_pending());
        }
    }
}
