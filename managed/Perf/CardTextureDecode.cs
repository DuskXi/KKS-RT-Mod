// KKS RT Bridge (2026-11-13; a live test: entering the main game's map from a save, about 40 s of white screen).
// The performance probe's slow frames showed 10.6 s of it in "LoadImage KKS_MaterialEditor:ImageHelper.LoadTexture2DFromBytes",
// 1 - 3.6 s a frame while 16 characters loaded: Material Editor 3.9 decodes every card texture on the main thread, one after
// another. Read from its IL: new TextureContainer(byte[]) -> TextureContainerManager.Acquire(byte[]) (a token shared by
// texture bytes, refcounted); the texture is made only when first asked for, Token.Texture -> TextureFromBytes(bytes,
// ARGB32, mips): ImageHelper.LoadTexture2DFromBytes (WebP by its own decoder, anything else new Texture2D + LoadImage, which
// also makes CPU mips), then a render texture of that size, Graphics.Blit into it, the Texture2D destroyed.
//
// Here the decoding moves to worker threads, ahead of the asking:
//   - Acquire (postfix): a token with no texture yet whose bytes are a PNG or a JPEG (by their first bytes, the size read
//     from the header) is queued; max(2, cores / 2) worker threads decode it with Windows' own codecs (native ImageDecode.h,
//     WIC) into RGBA8 rows bottom-up. Material Editor builds a character's whole texture dictionary first and applies it
//     in a coroutine afterwards, so the decodes run while the game goes on.
//   - TextureFromBytes (prefix): when a decode of these very bytes (the same array) is done, or under way (waited for; a
//     queued one goes first and past the memory limit), the texture is made from its pixels without decoding:
//     new Texture2D(RGBA32, no mips, sRGB as Material Editor's) + LoadRawTextureData + Apply, then exactly Material
//     Editor's tail (its render texture, the blit, the Texture2D destroyed). Anything else - WebP, a refused or failed
//     decode, the switch off, the native bridge not loaded - Material Editor's own path, unchanged. CardTextureCompression's
//     postfix on the same method still runs (Harmony runs postfixes when a prefix skips the original).
// Decoded pixels waiting to be asked for are held to 1.5 GB (an eighth of the memory on smaller machines; the workers wait
// beyond it); those not asked for within a minute, or whose token Material Editor let go, are dropped.
//
// Generality: by what the bytes are, never by card, texture or shader names; Material Editor's own TextureFromBytes for every
// texture it makes of card bytes (characters, coordinates, studio scenes). The same pixels as LoadImage's (BridgeTest
// --image: every PNG kind equal to PIL's decode, 16-bit within one level, JPEG equal to libjpeg-turbo's); PNGs Unity's decoder
// would refuse (cut off, damaged) are refused here too, and go to LoadImage as before.

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace KKSRTBridge.Perf
{
    internal static class CardTextureDecode
    {
        private const int Queued = 0, Running = 1, Done = 2, Failed = 3;
        private const double KeepSeconds = 60.0; // a decode not asked for within this is dropped
        private const int WaitLimitMs = 20000; // the main thread never waits longer for one decode: then Material Editor's path
        private const int MaxSide = 16384; // native ImageDecode.h MaxSide

        private sealed class Job
        {
            public byte[] Data;
            public object Token; // Material Editor's token for these bytes (its refCount says when it is let go)
            public int Width, Height;
            public long Bytes;
            public int State;
            public bool Abandoned; // nobody takes it any more: the worker frees it when done
            public IntPtr Pixels;
            public long DoneTicks;
            public int Result;
        }

        private static Harmony _harmony;
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _enabled;
        private static FieldInfo _tokenKey, _tokenTexture, _tokenRefCount, _keyData;
        private static int _mainThread;
        private static long _budget;
        private static int _workerCount;
        private static Thread[] _workers;
        private static volatile bool _nativeBroken;
        private static string _nativeError;
        private static readonly object Gate = new object();
        // Jobs: added and removed on the main thread only; Queue and the jobs' fields under Gate
        private static readonly Dictionary<byte[], Job> Jobs = new Dictionary<byte[], Job>();
        private static readonly List<Job> Queue = new List<Job>();
        private static long _reserved, _peakReserved;

        // counts since the last log line (under Gate where the workers write them)
        private static int _queued, _decoded, _failed, _ready, _waited, _fallbacks, _dropped, _other;
        private static int _decodedHere; // 2026-11-14: decoded by the main thread itself, no worker had started them
        private static double _makeCreateMs, _makeUploadMs, _makeTargetMs, _makeDestroyMs; // 2026-11-14: the making's steps (main thread)
        private static double _workerMs, _longestMs, _waitMs, _makeMs;
        private static float _lastActivity = -1f, _nextSweep;
        private static bool _unlogged;
        private static string _scene = "";
        private static bool _warnedMake;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _log = log;
            _enabled = config.Bind("Performance", "Decode card textures in parallel", true,
                "2026-11-13: the PNG and JPEG textures Material Editor loads from cards decoded on worker threads (Windows' own " +
                "image codecs) as soon as a character's card is read, instead of one after another on the main thread when they " +
                "are applied (entering a map with sixteen characters spent 10.6 s of the main thread on them). The same pixels; " +
                "WebP and anything the decoder refuses go Material Editor's own way. Takes effect for textures loaded after the change.");
            _mainThread = Thread.CurrentThread.ManagedThreadId;
            long systemBytes = (long)Math.Max(SystemInfo.systemMemorySize, 2048) * 1048576L;
            // 2026-11-14 (the route: entering a map with 17 characters, the decoded pixels held at 1584 MB, the workers stopped at
            // the limit, and 123 of 259 textures were still queued when asked for - the main thread decoded them itself, 2.2 s):
            // an eighth of the memory up to 4 GB (64 GB: 4 GB; 16 GB: 2 GB), was capped at 1.5 GB
            _budget = Math.Max(256L * 1048576L, Math.Min(4096L * 1048576L, systemBytes / 8));
            _workerCount = Math.Max(2, Environment.ProcessorCount / 2);

            Type manager = AccessTools.TypeByName("KK_Plugins.TextureContainerManager");
            Type token = manager?.GetNestedType("Token", BindingFlags.Public | BindingFlags.NonPublic);
            Type key = manager?.GetNestedType("TextureKey", BindingFlags.Public | BindingFlags.NonPublic);
            MethodInfo acquire = manager == null ? null : AccessTools.Method(manager, "Acquire", new[] { typeof(byte[]) });
            MethodInfo fromBytes = manager == null ? null : AccessTools.Method(manager, "TextureFromBytes", new[] { typeof(byte[]), typeof(TextureFormat), typeof(bool) });
            _tokenKey = token == null ? null : AccessTools.Field(token, "key");
            _tokenTexture = token == null ? null : AccessTools.Field(token, "_texture");
            _tokenRefCount = token == null ? null : AccessTools.Field(token, "refCount");
            _keyData = key == null ? null : AccessTools.Field(key, "data");
            if (acquire == null || fromBytes == null || !typeof(Texture).IsAssignableFrom(fromBytes.ReturnType) || _tokenKey == null ||
                _tokenTexture == null || _tokenRefCount == null || _keyData == null || _tokenRefCount.FieldType != typeof(int) ||
                _keyData.FieldType != typeof(byte[]))
            {
                if (manager != null)
                    log.LogInfo("Card texture decode: Material Editor's texture manager is not the one known (another version?): its own decoding stays");
                return;
            }
            _harmony = new Harmony("kks.rtbridge.cardtexturedecode");
            try
            {
                _harmony.Patch(acquire, postfix: new HarmonyMethod(typeof(CardTextureDecode).GetMethod(nameof(AfterAcquire), BindingFlags.Static | BindingFlags.NonPublic)));
                _harmony.Patch(fromBytes, prefix: new HarmonyMethod(typeof(CardTextureDecode).GetMethod(nameof(BeforeTextureFromBytes), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                log.LogWarning("Card texture decode: not patched (" + e.Message + "): Material Editor's own decoding stays");
                _harmony.UnpatchSelf();
                return;
            }
            log.LogInfo("Card texture decode: Material Editor's PNG / JPEG card textures decoded on " + _workerCount + " worker threads (decoded pixels held to " +
                        (_budget / 1048576) + " MB)");
        }

        // ---- main thread: Material Editor's token made or shared for these bytes

        private static void AfterAcquire(object __result)
        {
            try
            {
                if (__result == null || _enabled == null || !_enabled.Value || _nativeBroken || RtBridgePlugin.RenderEventAndDataFunc == IntPtr.Zero ||
                    Thread.CurrentThread.ManagedThreadId != _mainThread)
                    return;
                object key = _tokenKey.GetValue(__result);
                byte[] data = key == null ? null : _keyData.GetValue(key) as byte[];
                if (data == null || data.Length == 0)
                    return;
                if (Jobs.TryGetValue(data, out Job known))
                {
                    known.Token = __result; // the same bytes: the newest token decides when they are let go
                    return;
                }
                if (_tokenTexture.GetValue(__result) is Texture made && made != null)
                    return; // made already (another character holds it)
                Activity();
                if (!HeaderSize(data, out int width, out int height))
                {
                    _other++; // WebP or anything else: Material Editor's own decoder
                    return;
                }
                var job = new Job { Data = data, Token = __result, Width = width, Height = height, Bytes = (long)width * height * 4 };
                Jobs.Add(data, job);
                lock (Gate)
                {
                    Queue.Add(job);
                    _queued++;
                    Monitor.PulseAll(Gate);
                }
                StartWorkers();
            }
            catch (Exception e)
            {
                _nativeBroken = true;
                _log.LogWarning("Card texture decode: stopped (" + e.GetType().Name + ": " + e.Message + "): Material Editor's own decoding from now on");
            }
        }

        // the size from a PNG's IHDR or a JPEG's frame header (SOFn); false: neither (the native decoder confirms it)
        private static bool HeaderSize(byte[] d, out int width, out int height)
        {
            width = height = 0;
            if (d.Length >= 33 && d[0] == 0x89 && d[1] == 0x50 && d[2] == 0x4E && d[3] == 0x47 && d[4] == 0x0D && d[5] == 0x0A && d[6] == 0x1A && d[7] == 0x0A &&
                d[12] == 0x49 && d[13] == 0x48 && d[14] == 0x44 && d[15] == 0x52)
            {
                width = (d[16] << 24) | (d[17] << 16) | (d[18] << 8) | d[19];
                height = (d[20] << 24) | (d[21] << 16) | (d[22] << 8) | d[23];
            }
            else if (d.Length >= 4 && d[0] == 0xFF && d[1] == 0xD8 && d[2] == 0xFF)
            {
                for (int at = 2; at + 9 < d.Length;)
                {
                    if (d[at] != 0xFF)
                        return false;
                    int marker = d[at + 1];
                    if (marker == 0xFF)
                    {
                        at++; // fill byte
                        continue;
                    }
                    if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD8))
                    {
                        at += 2; // no length
                        continue;
                    }
                    if (marker == 0xD9 || marker == 0xDA)
                        return false; // the image data before any frame header
                    int length = (d[at + 2] << 8) | d[at + 3];
                    if (marker >= 0xC0 && marker <= 0xCF && marker != 0xC4 && marker != 0xC8 && marker != 0xCC)
                    {
                        height = (d[at + 5] << 8) | d[at + 6];
                        width = (d[at + 7] << 8) | d[at + 8];
                        break;
                    }
                    if (length < 2)
                        return false;
                    at += 2 + length;
                }
            }
            return width > 0 && height > 0 && width <= MaxSide && height <= MaxSide;
        }

        // ---- main thread: Material Editor makes the texture of these bytes

        private static bool BeforeTextureFromBytes(byte[] __0, TextureFormat __1, bool __2, ref Texture __result)
        {
            if (__0 == null || Jobs.Count == 0 || Thread.CurrentThread.ManagedThreadId != _mainThread || !Jobs.TryGetValue(__0, out Job job))
                return true;
            Jobs.Remove(__0);
            Activity();
            // Material Editor asks for ARGB32 (TextureKey); another 8-bit RGBA layout gives the same render texture
            if (!_enabled.Value || (__1 != TextureFormat.ARGB32 && __1 != TextureFormat.RGBA32 && __1 != TextureFormat.BGRA32))
            {
                lock (Gate)
                {
                    Discard(job);
                    _fallbacks++;
                }
                return true;
            }
            long started = Stopwatch.GetTimestamp();
            bool wasDone;
            IntPtr pixels;
            // 2026-11-14 (a live test: entering MinsyukuOutside with 17 characters, 221 of 285 textures waited for, the
            // main thread 3.7 s in all, under the game's white loading fade): a job no worker has started is decoded here and
            // now - the main thread pays only its own decode, not the wait for one of the busy workers to come free
            bool decodeHere = false;
            lock (Gate)
            {
                wasDone = job.State == Done;
                if (job.State == Queued)
                {
                    Queue.Remove(job);
                    job.State = Running;
                    _reserved += job.Bytes;
                    _peakReserved = Math.Max(_peakReserved, _reserved);
                    decodeHere = true;
                    _decodedHere++;
                }
            }
            if (decodeHere)
                DecodeTaken(job);
            lock (Gate)
            {
                while (job.State == Queued || job.State == Running)
                {
                    int left = WaitLimitMs - (int)Milliseconds(Stopwatch.GetTimestamp() - started);
                    if (left <= 0)
                        break;
                    Monitor.Wait(Gate, left);
                }
                if (job.State != Done)
                {
                    Discard(job); // failed, or still not done: Material Editor's own path
                    _fallbacks++;
                    return true;
                }
                pixels = job.Pixels;
                job.Pixels = IntPtr.Zero;
            }
            double waited = Milliseconds(Stopwatch.GetTimestamp() - started);
            long making = Stopwatch.GetTimestamp();
            bool made = false;
            RenderTexture rt = null;
            try
            {
                // 2026-11-14: each step timed (making 259 textures took 3.2 - 4 s of the main thread under the loading fade)
                long t0 = Stopwatch.GetTimestamp();
                Texture2D tex = new Texture2D(job.Width, job.Height, TextureFormat.RGBA32, false);
                long t1 = Stopwatch.GetTimestamp();
                try
                {
                    tex.LoadRawTextureData(pixels, (int)job.Bytes);
                    tex.Apply(false, false);
                    long t2 = Stopwatch.GetTimestamp();
                    // Material Editor's own tail of TextureFromBytes
                    rt = new RenderTexture(job.Width, job.Height, 0);
                    rt.useMipMap = __2;
                    Graphics.Blit(tex, rt);
                    long t3 = Stopwatch.GetTimestamp();
                    __result = rt;
                    made = true;
                    _makeCreateMs += Milliseconds(t1 - t0);
                    _makeUploadMs += Milliseconds(t2 - t1);
                    _makeTargetMs += Milliseconds(t3 - t2);
                }
                finally
                {
                    long t4 = Stopwatch.GetTimestamp();
                    UnityEngine.Object.Destroy(tex);
                    _makeDestroyMs += Milliseconds(Stopwatch.GetTimestamp() - t4);
                }
            }
            catch (Exception e)
            {
                if (rt != null && !made)
                    UnityEngine.Object.Destroy(rt);
                if (!_warnedMake)
                {
                    _warnedMake = true;
                    _log.LogWarning("Card texture decode: a " + job.Width + "x" + job.Height + " texture left to Material Editor (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pixels);
                lock (Gate)
                {
                    _reserved -= job.Bytes;
                    if (made)
                    {
                        if (wasDone)
                            _ready++;
                        else
                        {
                            _waited++;
                            _waitMs += waited;
                        }
                        _makeMs += Milliseconds(Stopwatch.GetTimestamp() - making);
                    }
                    else
                        _fallbacks++;
                    Monitor.PulseAll(Gate);
                }
            }
            return !made;
        }

        // under Gate: the job taken out of everything; its pixels freed now or, while a worker still decodes it, by the worker
        private static void Discard(Job job)
        {
            if (job.State == Queued)
                Queue.Remove(job);
            else if (job.State == Running)
                job.Abandoned = true;
            else if (job.State == Done && job.Pixels != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(job.Pixels);
                job.Pixels = IntPtr.Zero;
                _reserved -= job.Bytes;
            }
            job.State = job.State == Running ? Running : Failed;
            Monitor.PulseAll(Gate);
        }

        // ---- worker threads

        private static void StartWorkers()
        {
            if (_workers != null)
                return;
            _workers = new Thread[_workerCount];
            for (int i = 0; i < _workers.Length; i++)
            {
                _workers[i] = new Thread(Work) { IsBackground = true, Name = "KKS RT card texture decode " + (i + 1) };
                _workers[i].Start();
            }
        }

        // under Gate: the oldest one while the decoded pixels stay under the limit (a job the main thread asks for before any
        // worker started it is taken out of the queue and decoded by the main thread itself, 2026-11-14)
        private static Job Next()
        {
            if (Queue.Count == 0)
                return null;
            Job first = Queue[0];
            return _reserved == 0 || _reserved + first.Bytes <= _budget ? first : null;
        }

        private static void Work()
        {
            for (;;)
            {
                Job job;
                lock (Gate)
                {
                    while ((job = Next()) == null)
                        Monitor.Wait(Gate);
                    Queue.Remove(job);
                    job.State = Running;
                    _reserved += job.Bytes;
                    _peakReserved = Math.Max(_peakReserved, _reserved);
                }
                DecodeTaken(job);
            }
        }

        // a job taken out of the queue (Running, its bytes reserved) decoded on this thread, its outcome recorded under Gate.
        // 2026-11-14: also the main thread's, for a job it waits for that no worker has started (DecodeNow)
        private static void DecodeTaken(Job job)
        {
            long started = Stopwatch.GetTimestamp();
            IntPtr pixels = IntPtr.Zero;
            int result;
            try
            {
                pixels = Marshal.AllocHGlobal(new IntPtr(job.Bytes));
                GCHandle pin = GCHandle.Alloc(job.Data, GCHandleType.Pinned);
                try
                {
                    IntPtr data = pin.AddrOfPinnedObject();
                    result = Native.RTB_ImageSize(data, job.Data.Length, out int width, out int height);
                    if (result == 0 && (width != job.Width || height != job.Height))
                        result = -100; // the header read here and the decoder disagree: left alone
                    if (result == 0)
                        result = Native.RTB_ImageDecode(data, job.Data.Length, pixels, job.Bytes);
                }
                finally
                {
                    pin.Free();
                }
            }
            catch (Exception e)
            {
                result = -101;
                if (e is DllNotFoundException || e is EntryPointNotFoundException)
                {
                    _nativeError = e.GetType().Name + ": " + e.Message;
                    _nativeBroken = true;
                }
            }
            double ms = Milliseconds(Stopwatch.GetTimestamp() - started);
            lock (Gate)
            {
                job.Result = result;
                job.DoneTicks = Stopwatch.GetTimestamp();
                _workerMs += ms;
                _longestMs = Math.Max(_longestMs, ms);
                if (result == 0 && !job.Abandoned)
                {
                    job.Pixels = pixels;
                    job.State = Done;
                    _decoded++;
                }
                else
                {
                    if (pixels != IntPtr.Zero)
                        Marshal.FreeHGlobal(pixels);
                    _reserved -= job.Bytes;
                    job.State = Failed;
                    if (result != 0)
                        _failed++;
                    else
                        _dropped++;
                }
                Monitor.PulseAll(Gate);
            }
        }

        private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

        private static void Activity()
        {
            _lastActivity = Time.unscaledTime;
            _unlogged = true;
            if (_scene.Length == 0)
                _scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
        }

        /// <summary>Every frame (the plugin's Update): once a second decodes not asked for within a minute, or whose token Material
        /// Editor let go, are dropped; a log line once loading has been quiet for 5 s (in practice one per scene).</summary>
        internal static void Update()
        {
            if (_harmony == null || Time.unscaledTime < _nextSweep)
                return;
            _nextSweep = Time.unscaledTime + 1f;
            if (_nativeError != null)
            {
                _log.LogWarning("Card texture decode: the native decoder is missing (" + _nativeError + "): Material Editor's own decoding from now on");
                _nativeError = null;
            }
            if (Jobs.Count > 0)
            {
                try
                {
                    List<byte[]> gone = null;
                    long now = Stopwatch.GetTimestamp();
                    lock (Gate)
                    {
                        foreach (KeyValuePair<byte[], Job> pair in Jobs)
                        {
                            Job job = pair.Value;
                            bool released = job.Token != null && (int)_tokenRefCount.GetValue(job.Token) <= 0;
                            // a refused one stays as long (its bytes are not queued again when another character shares them)
                            bool stale = (job.State == Done || job.State == Failed) && Milliseconds(now - job.DoneTicks) > KeepSeconds * 1000.0;
                            if (released || stale || !_enabled.Value || _nativeBroken)
                                (gone ?? (gone = new List<byte[]>())).Add(pair.Key);
                        }
                        if (gone != null)
                            foreach (byte[] data in gone)
                            {
                                Job job = Jobs[data];
                                Jobs.Remove(data);
                                if (job.State == Queued || job.State == Done)
                                    _dropped++; // a running one is counted by its worker, a refused one was
                                Discard(job);
                            }
                    }
                }
                catch (Exception e)
                {
                    _nativeBroken = true;
                    _log.LogWarning("Card texture decode: stopped (" + e.GetType().Name + ": " + e.Message + "): Material Editor's own decoding from now on");
                }
            }
            bool busy;
            lock (Gate)
                busy = Queue.Count > 0;
            if (_unlogged && !busy && Time.unscaledTime - _lastActivity > 5f)
                LogLine();
        }

        private static void LogLine()
        {
            string line;
            lock (Gate)
            {
                line = "Card texture decode (" + (_scene.Length > 0 ? _scene : "?") + "): " + _queued + " PNG / JPEG queued, " + _decoded + " decoded on " +
                       _workerCount + " worker threads (" + _workerMs.ToString("0") + " ms there, the longest " + _longestMs.ToString("0") + " ms), " + _failed +
                       " refused by the decoder; used " + (_ready + _waited) + " (" + _ready + " ready, " + _waited + " waited for, " + _decodedHere +
                       " of them decoded by the main thread itself: the main thread waited " +
                       _waitMs.ToString("0") + " ms, made the textures in " + _makeMs.ToString("0") + " ms: new " + _makeCreateMs.ToString("0") +
                       ", pixels in " + _makeUploadMs.ToString("0") + ", render texture and blit " + _makeTargetMs.ToString("0") + ", destroy " +
                       _makeDestroyMs.ToString("0") + "); " + _fallbacks +
                       " asked for went Material Editor's own way (refused, not done in time or the switch off); " + _dropped + " dropped unused; " + _other +
                       " other images (WebP...) left to Material Editor; decoded pixels held at most " + (_peakReserved / 1048576) + " MB";
                _queued = _decoded = _failed = _ready = _waited = _fallbacks = _dropped = _other = _decodedHere = 0;
                _workerMs = _longestMs = _waitMs = _makeMs = 0.0;
                _makeCreateMs = _makeUploadMs = _makeTargetMs = _makeDestroyMs = 0.0;
                _peakReserved = _reserved;
            }
            _unlogged = false;
            _scene = "";
            _log.LogInfo(line);
        }
    }
}
