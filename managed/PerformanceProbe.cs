// KKS RT Bridge, 0.10.67: the performance probe (2026-11-02: the mod goes out under MIT to machines with 12 or 8 GB of
// video memory; a full VRAM and performance probe that records by itself while the user plays, and a few figures beside the badge).
//
// What it records, once a second, into BepInEx\KKS_RTBridge_perf\perf_<start>.csv:
//   - the frame: frames per second, frame time (mean, 95th / 99th percentile, worst) over the second
//   - the bridge's GPU time, every step on its own (RTB_GetStepMs), its CPU scene time
//   - video memory: DXGI's QueryVideoMemoryInfo, local segment (vram_used_mb / vram_budget_mb) and non-local
//     (system_used_mb / system_budget_mb), read through the bridge's OWN adapter object (made from a new DXGI factory when the
//     bridge starts). **They are NOT the whole process's figures** (corrected 2026-11-13 evening, VRAM line): with 17
//     characters on one map, Windows' per-process counter (GPU Process Memory, Dedicated Usage) held the game at a steady
//     16.5 - 17.9 GB while vram_used_mb swung 3.4 - 12.6 GB from second to second, and vram_budget_mb stayed at 23370 MB with
//     the card at 22.9 of 24 GB. What part of the process they do count is not established yet; so a row where used is near
//     budget is not "over budget", and one far from it is not "room left". The last two columns, vram_used_unity_view_mb /
//     vram_budget_unity_view_mb, read the same query through the adapter of Unity's own D3D11 device at the same moment, to
//     find out. For the process's real figure use the Windows counter (tools/vram/gpu_by_process.ps1). vram_headroom_mb is
//     budget minus used of these same columns. bridge_vram_mb is the bridge's own allocations, counted by the bridge.
//     The texture columns (render_textures_mb and the rest) are sizes added up by the census, not read from the driver, and
//     they ran far above vram_used_mb that day. Why is not established: they rank and attribute; they do not measure.
//   - the bridge's own memory by module (RTB_GetMemoryLedger: counted from its resources every two seconds) and what other
//     modules registered (MemoryLedger below: the skin line's render textures, the liquid line's)
//   - Unity's textures and render textures by kind (a census every minute and on each new scene: textures_<start>.csv lists
//     the largest and the duplicates), Unity's own allocations.
//     **READ THIS BEFORE USING THOSE COLUMNS.** unity_textures_mb, unity_uncompressed_mb, unity_duplicates_mb and
//     render_textures_mb are written on every row but only CHANGE when the census runs - about every 71 s in the play
//     session of 2026-11-13, 31 times in 2199 rows. Every row in between repeats the last census's figures while the video
//     memory columns beside them are live to the second. So a row picked for being interesting - a device loss, a stutter, a
//     frame spike - is exactly a row where the resident figure has moved and the census has not, and anything computed
//     across the two (census minus resident, say) comes out wrong there: one second after a map loads it reads -11360 MB,
//     because the census predates the map. Use only the rows where the census value actually changed. Set
//     [Performance] Texture census interval (s) lower if a run needs them closer together.
//   - where: the loaded scenes, how many characters, the screen size
// Each scene's peaks and averages go into summary_<start>.csv and the log when the scene changes. Unity's quality settings
// (MSAA, shadows, reflection probes) are logged with each new scene: the candidates for 8 / 12 GB cards (docs\显存与性能方案.md).
//
// 0.10.69 (after the first test, docs\显存与性能方案.md 实测): the census groups every texture of 4 MB and more by who made it
// (TextureOrigins) and who uses it (a character by name, another material, a camera, or no material at all), with sums by maker
// and by user; the bridge's own external textures are counted apart. Per row also the bridge's main-thread time (Update,
// LateUpdate, onPreCull), the main thread's texture work (LoadImage / Apply / ReadPixels), Unity's profiler markers where this
// player records them, and the frames of 250 ms and more; each such frame is logged with what took its time.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KKSRTBridge
{
    /// <summary>Video memory other modules hold (render textures, buffers made outside the bridge's native side), by module and
    /// item, for the performance probe. Main thread. Module names: the short English words of docs\显存与性能方案.md 2.1
    /// (rt-full, skin, liquid, ...). Set an item again when it changes size; Remove it when it is released.</summary>
    public static class MemoryLedger
    {
        private static readonly Dictionary<string, Dictionary<string, long>> Items = new Dictionary<string, Dictionary<string, long>>();

        public static void Set(string module, string item, long bytes)
        {
            if (string.IsNullOrEmpty(module) || string.IsNullOrEmpty(item))
                return;
            if (!Items.TryGetValue(module, out Dictionary<string, long> items))
                Items[module] = items = new Dictionary<string, long>();
            if (bytes > 0)
                items[item] = bytes;
            else
                items.Remove(item);
        }

        public static void Remove(string module, string item) => Set(module, item, 0);

        /// <summary>A render texture's bytes as the probe counts them (colour, depth, MSAA samples, mips).</summary>
        public static long Bytes(RenderTexture texture) => PerformanceProbe.RenderTextureBytes(texture);

        // 0.10.69: Unity textures wrapping video memory a module already counts (Texture2D.CreateExternalTexture over the bridge's
        // shared resources): the census lists them apart instead of counting them twice as Unity's
        private static readonly HashSet<int> SharedIds = new HashSet<int>();

        /// <summary>Mark a Unity texture that only wraps memory a module counts already (an external texture); returns it.</summary>
        public static T MarkShared<T>(T texture) where T : Texture
        {
            if (texture != null)
                SharedIds.Add(texture.GetInstanceID());
            return texture;
        }

        internal static bool IsShared(Texture texture) => texture != null && SharedIds.Contains(texture.GetInstanceID());

        internal static long ModuleBytes(string module)
        {
            if (!Items.TryGetValue(module, out Dictionary<string, long> items))
                return 0;
            long sum = 0;
            foreach (long b in items.Values)
                sum += b;
            return sum;
        }

        internal static IEnumerable<string> Modules => Items.Keys;
    }

    internal sealed class PerformanceProbe
    {
        // the native ledger's categories (RTBridge.cpp LedgerCategory) and the steps (RTB_GetStepMs)
        internal static readonly string[] LedgerNames =
        {
            "rt-full", "rt-half", "reservoirs", "skin", "fixed", "as", "omm", "skinning", "texcopies", "kept-views", "garbage", "liquid", "system"
        };
        internal static readonly string[] StepNames =
        {
            "builds", "liquid", "shadows", "occlusion", "probes", "indirect", "reflections", "air", "lights4+", "skin-through", "history", "filter", "preview"
        };
        private static readonly string[] StepNamesZh =
        {
            "构建", "液体", "阴影", "遮蔽", "探针", "间接光", "反射", "空气光", "多灯", "皮肤透光", "历史", "滤波", "预览"
        };
        private const int SystemCategory = 12;

        private readonly ManualLogSource _log;
        private readonly Func<int> _characters;
        private readonly Func<float> _cpuSceneMs;
        private readonly ConfigEntry<bool> _record, _show;
        private readonly ConfigEntry<float> _interval, _censusEvery;
        private readonly ConfigEntry<string> _tierChoice;   // 0.10.68
        private readonly ConfigEntry<float> _simulatedBudget; // 0.10.68
        private readonly ConfigEntry<bool> _origins, _findUsers; // 0.10.69
        private readonly ConfigEntry<float> _newWorkBudget; // 0.10.71
        private readonly ProbeV3 _v3; // 0.10.71: the main thread by player loop system, cameras, memory, the render thread

        // 0.10.69: main-thread time per frame (the bridge's, texture work), Unity's markers, slow frames
        private const float SlowFrameMs = 250f;
        private readonly UnityRecorders _recorders = new UnityRecorders();
        private readonly float[] _bridgeLast = new float[ProbeTimers.Count], _bridgeSum = new float[ProbeTimers.Count], _bridgeMean = new float[ProbeTimers.Count];
        private readonly float[] _workLast = new float[TextureWork.Count], _workSum = new float[TextureWork.Count], _workMean = new float[TextureWork.Count];
        private float[] _unityMean;
        private int _frames, _slowFrames, _slowRow, _slowUnlogged, _gcCount = -1;
        private float _slowLogAt;
        private long _allocatedBefore;
        private bool _censusLastFrame;
        private readonly float[] _unityGpu = new float[UnityGpuTimers.Slots]; // 0.10.70, -1 unknown
        private bool _unityGpuKnown;

        /// <summary>2026-11-13: a timer slot's last second as the probe read it (-1 unknown) - for slots the record leaves out
        /// (12 - 15), whose owners cannot read the timers themselves while the probe does (a read clears them)</summary>
        internal float UnityGpuSlot(int slot) => _unityGpuKnown && slot >= 0 && slot < _unityGpu.Length ? _unityGpu[slot] : -1f;

        private readonly List<float> _frameTimes = new List<float>(256);
        private float _sampleAt, _censusAt = -1f, _displayAt;
        private bool _censusThisFrame;
        private StreamWriter _perf, _summary, _textures;

        // this session's CSV files so far, flushed (the performance dumps copy them: Diagnostics/Dumps.cs). Main thread.
        internal string[] SessionFiles()
        {
            if (_folder == null || _stamp == null)
                return new string[0];
            try
            {
                _perf?.Flush();
                _summary?.Flush();
                _textures?.Flush();
                Perf.RenderTextureLedger.Flush();
            }
            catch (Exception)
            {
                // a write that failed: the file as it is
            }
            var files = new List<string>();
            foreach (string prefix in new[] { "perf_", "summary_", "textures_", "rtledger_" })
            {
                string path = Path.Combine(_folder, prefix + _stamp + ".csv");
                if (File.Exists(path))
                    files.Add(path);
            }
            return files.ToArray();
        }
        private string _stamp, _folder;
        private bool _writeFailed;

        // the latest sample (shown beside the badge)
        private float _fps, _meanMs, _p95Ms, _p99Ms, _worstMs, _gpuMs;
        private readonly float[] _stepMs = new float[13];
        private readonly double[] _ledgerMb = new double[13];
        private readonly int[] _ledgerCounts = new int[4];
        private readonly double[] _memoryMb = new double[4];
        private readonly int[] _memoryCounts = new int[3];
        // 2026-11-13 (VRAM line): the same DXGI figures read through the adapter of Unity's D3D11 device, beside ours above
        // (RTB_GetMemoryStatsBoth): the columns vram_used_unity_view_mb / vram_budget_unity_view_mb at the end of a row
        private readonly double[] _memoryBoth = new double[8];
        private bool _memoryBothKnown;
        private bool _memoryKnown, _ledgerKnown;
        private double _unityTexturesMb, _renderTexturesMb, _uncompressedMb, _duplicateMb;
        private int _textureCount;

        // the current scene's peaks and sums
        private string _context = "";
        private float _contextSince;
        private double _peakVram, _peakBridge, _sumFps, _peakP99, _sumGpu;
        // 2026-11-13 (VRAM line): how close to the card's edge this scene came. The budget is what the system lets this process
        // keep resident, and it is taken away as the card fills (11-13, a play session: 23370 MB down to 19662 MB a
        // moment before the device hung), so the margin matters more than the usage.
        private double _leastHeadroom = double.MaxValue, _lowestBudget = double.MaxValue, _peakSystem;
        private int _samples, _peakCharacters;

        internal PerformanceProbe(ConfigFile config, ManualLogSource log, Func<int> characters, Func<float> cpuSceneMs)
        {
            _log = log;
            _characters = characters;
            _cpuSceneMs = cpuSceneMs;
            // 2026-11-10: off by default in the release (a player turns it on to send a report), on in the development build
            _record = config.Bind("Performance", "Record performance", !RtBridgePlugin.IsReleaseBuild, new ConfigDescription(
                "0.10.67: once a second the frame times, the bridge GPU time of every step, video memory (the whole process, the bridge by " +
                "module, other modules, Unity textures) into BepInEx\\KKS_RTBridge_perf\\perf_<start>.csv; each scene peaks and averages " +
                "into summary_<start>.csv; the largest and duplicated textures into textures_<start>.csv."));
            _show = config.Bind("Performance", "Show metrics next to the badge", true,
                "0.10.67: video memory, frame rate and frame time, the bridge GPU time and its most expensive step, beside the badge.");
            _interval = config.Bind("Performance", "Record interval (s)", 1f, new ConfigDescription(
                "0.10.67: how often a row is written (the frame times in between are summarised in it).", new AcceptableValueRange<float>(0.25f, 10f)));
            _tierChoice = config.Bind("Performance", "VRAM tier", "Auto", new ConfigDescription(
                "0.10.68: how much video memory the ray-traced parts may take (docs/显存与性能方案.md): High (16 GB and up: everything at full " +
                "size), Medium (12 GB), Low (8 GB). Auto: from the budget the system gives this process (at least 14 GB High, at least 9 GB " +
                "Medium, else Low). Each part lowers its sizes or turns off and frees its memory as the tier says.",
                new AcceptableValueList<string>("Auto", "High", "Medium", "Low")));
            _simulatedBudget = config.Bind("Performance", "Simulated VRAM budget (GB)", 0f, new ConfigDescription(
                "0.10.68: for testing the tiers: take the video memory budget as this many GB (0: the real one).", new AcceptableValueRange<float>(0f, 64f)));
            _censusEvery = config.Bind("Performance", "Texture census interval (s)", 60f, new ConfigDescription(
                "0.10.67: how often Unity textures are counted (also 5 s after each new scene); 0: only after a new scene. The count " +
                "takes a few tens of milliseconds: that frame is left out of the frame times.", new AcceptableValueRange<float>(0f, 600f)));
            _origins = config.Bind("Performance", "Record texture makers", true,
                "0.10.69 (needs a restart): which plugin or game code made each large texture (a million pixels and more), and the main " +
                "thread's texture work (LoadImage, Apply, ReadPixels) by caller. The census groups textures by maker.");
            _findUsers = config.Bind("Performance", "Census finds texture users", true,
                "0.10.69: the census also looks up which character (by name), material or camera uses each texture, and which ones no " +
                "material uses. Costs the census frame up to a few hundred milliseconds with many characters.");
            // 2026-11-13 (VRAM line): the whole render-texture population, with what still draws from each one
            Perf.RenderTextureLedger.Install(config, log);
            // 2026-11-14 (VRAM line): the clothes composites the game drops on an outfit change, released when nothing uses them
            Perf.DroppedComposites.Install(config, log);
            Perf.GoneCharacterCards.Install(config, log); // 2026-12-12 (VRAM line, fix F)
            _newWorkBudget = config.Bind("Performance", "New work per frame (ms)", 8f, new ConfigDescription(
                "0.10.71: how long one frame may spend on the render thread making copies of new textures and first builds of new meshes " +
                "(and new characters' skins); the rest waits for the next frames, so a new map, a change of the time of day or many " +
                "characters come in over a few frames instead of one frame stopping for a second. Higher: complete sooner, slower frames " +
                "meanwhile.", new AcceptableValueRange<float>(1f, 100f)));
            try
            {
                Native.RTB_SetNewWorkBudget(_newWorkBudget.Value);
                _newWorkBudget.SettingChanged += (s, e) => Native.RTB_SetNewWorkBudget(_newWorkBudget.Value);
            }
            catch (Exception e)
            {
                log.LogWarning("Performance: new-work budget not set (" + e.Message + ")");
            }
            if (_record.Value && _origins.Value)
            {
                try
                {
                    TextureOrigins.Install(log);
                }
                catch (Exception e)
                {
                    log.LogWarning("Performance: texture makers not recorded (" + e.Message + ")");
                }
            }
            if (_record.Value)
            {
                try
                {
                    _v3 = new ProbeV3(log);
                }
                catch (Exception e)
                {
                    log.LogWarning("Performance: probe v3 not started (" + e.Message + ")");
                }
            }
        }

        internal bool Recording => _record.Value;

        // ---- 0.10.68: the video memory tier (docs\显存与性能方案.md 2.1)

        /// <summary>The tier in force: 0 High, 1 Medium, 2 Low. Read by every part that sizes or turns off its resources.</summary>
        internal static int Tier { get; private set; }

        /// <summary>Raised on the main thread when the tier changes (the new tier): lower sizes, turn off and free.</summary>
        internal static event Action<int> TierChanged;

        private static readonly int VramTierId = Shader.PropertyToID("_KKSU_VramTier");

        // the tier from the setting, or from the budget (Auto); the budget is the system's for this process (QueryVideoMemoryInfo)
        // or the simulated one
        private void UpdateTier()
        {
            int tier;
            switch (_tierChoice.Value)
            {
                case "High": tier = 0; break;
                case "Medium": tier = 1; break;
                case "Low": tier = 2; break;
                default:
                    double budgetGb = _simulatedBudget.Value > 0f ? _simulatedBudget.Value : _memoryKnown ? _memoryMb[1] / 1024.0 : 0.0;
                    tier = budgetGb <= 0.0 ? Tier : budgetGb >= 14.0 ? 0 : budgetGb >= 9.0 ? 1 : 2;
                    break;
            }
            Shader.SetGlobalFloat(VramTierId, tier);
            if (tier == Tier)
                return;
            int previous = Tier;
            Tier = tier;
            _log.LogInfo("Performance: VRAM tier " + (tier == 0 ? "High" : tier == 1 ? "Medium" : "Low") + " (was " +
                         (previous == 0 ? "High" : previous == 1 ? "Medium" : "Low") + "; setting " + _tierChoice.Value +
                         (_simulatedBudget.Value > 0f ? ", simulated budget " + _simulatedBudget.Value.ToString("0.#") + " GB" :
                          _memoryKnown ? ", budget " + (_memoryMb[1] / 1024.0).ToString("0.0") + " GB" : "") + ")");
            try
            {
                TierChanged?.Invoke(tier);
            }
            catch (Exception e)
            {
                _log.LogWarning("Performance: a VRAM tier listener failed: " + e.Message);
            }
        }

        /// <summary>Every frame (main thread).</summary>
        internal void Update()
        {
            float dt = Time.unscaledDeltaTime;
            if (!_censusThisFrame && dt > 0f && dt < 5f)
                _frameTimes.Add(dt * 1000f);
            _censusLastFrame = _censusThisFrame;
            _censusThisFrame = false;
            float now = Time.realtimeSinceStartup;
            Frame(dt * 1000f, now); // 0.10.69

            string context = Context();
            if (context != _context)
            {
                if (_context.Length > 0)
                    WriteSummary(now);
                if (TextureWork.SlowThisScene.Count > 0 && _context.Length > 0) // 0.10.69: the scene's slow texture work by caller
                    _log.LogInfo("Performance: slow texture work in " + _context + ": " + TextureWork.Top(TextureWork.SlowThisScene, 12));
                TextureWork.SlowThisScene.Clear();
                _context = context;
                _contextSince = now;
                _peakVram = _peakBridge = _sumFps = _peakP99 = _sumGpu = _peakSystem = 0;
                _leastHeadroom = _lowestBudget = double.MaxValue;
                _samples = _peakCharacters = 0;
                LogQualitySettings();
                _censusAt = now + 5f; // the new scene's textures, once it has settled
            }
            if (_censusAt >= 0f && now >= _censusAt)
            {
                Census();
                _censusThisFrame = true;
                _censusAt = _censusEvery.Value > 0f ? now + _censusEvery.Value : -1f;
            }
            if (now < _sampleAt)
                return;
            _sampleAt = now + _interval.Value;
            Sample();
            if (_record.Value)
                WriteRow(now);
        }

        // 0.10.69: once a frame, the last frame's main-thread times (they are read at the start of this frame's Update, so they hold
        // the previous frame: the one dt measured); a frame of 250 ms and more is logged with them
        private void Frame(float frameMs, float now)
        {
            _v3?.Frame(); // 0.10.71
            for (int i = 0; i < ProbeTimers.Count; i++)
                _bridgeSum[i] += _bridgeLast[i] = ProbeTimers.Take(i);
            for (int i = 0; i < TextureWork.Count; i++)
                _workSum[i] += _workLast[i] = TextureWork.Take(i);
            _recorders.Frame(_log);
            _frames++;
            int gc = GC.CollectionCount(0);
            int collections = _gcCount >= 0 ? gc - _gcCount : 0;
            _gcCount = gc;
            long allocated = UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong();
            long grown = _allocatedBefore > 0 ? allocated - _allocatedBefore : 0;
            _allocatedBefore = allocated;
            if (frameMs >= SlowFrameMs && !_censusLastFrame && frameMs < 60000f)
            {
                _slowFrames++;
                if (now >= _slowLogAt)
                {
                    _slowLogAt = now + 1f; // at most one line a second
                    var line = new StringBuilder("Performance: slow frame ");
                    line.Append(F(frameMs, "0")).Append(" ms (").Append(_context).Append(", ").Append(_characters()).Append(" characters): bridge update ")
                        .Append(F(_bridgeLast[ProbeTimers.Update], "0.0")).Append(" / late ").Append(F(_bridgeLast[ProbeTimers.LateUpdate], "0.0"))
                        .Append(" / onPreCull ").Append(F(_bridgeLast[ProbeTimers.PreCull], "0.0")).Append(" ms; texture work LoadImage ")
                        .Append(F(_workLast[TextureWork.LoadImage], "0")).Append(" / Apply ").Append(F(_workLast[TextureWork.Apply], "0"))
                        .Append(" / ReadPixels ").Append(F(_workLast[TextureWork.ReadPixels], "0")).Append(" ms");
                    if (_recorders.Available)
                    {
                        line.Append("; Unity");
                        for (int i = 0; i < UnityRecorders.Short.Length; i++)
                            line.Append(i == 0 ? " " : " / ").Append(UnityRecorders.Short[i]).Append(' ').Append(F(_recorders.Last[i], "0"));
                        line.Append(" ms");
                    }
                    line.Append("; GC ").Append(collections).Append("x, Unity allocations ").Append(grown >= 0 ? "+" : "").Append(F(grown / 1048576.0, "0")).Append(" MB");
                    if (TextureWork.SlowThisFrame.Count > 0)
                        line.Append("; slow texture calls: ").Append(TextureWork.Top(TextureWork.SlowThisFrame, 4));
                    if (_v3 != null)
                        line.Append(_v3.SlowFrameText()); // 0.10.71
                    if (_slowUnlogged > 0)
                        line.Append(" (").Append(_slowUnlogged).Append(" more slow frames since the last line)");
                    _slowUnlogged = 0;
                    _log.LogInfo(line.ToString());
                }
                else
                    _slowUnlogged++;
            }
            TextureWork.SlowThisFrame.Clear();
        }

        private void Sample()
        {
            // 0.10.69: means per frame over the row
            for (int i = 0; i < ProbeTimers.Count; i++)
            {
                _bridgeMean[i] = _frames > 0 ? _bridgeSum[i] / _frames : 0f;
                _bridgeSum[i] = 0f;
            }
            for (int i = 0; i < TextureWork.Count; i++)
            {
                _workMean[i] = _frames > 0 ? _workSum[i] / _frames : 0f;
                _workSum[i] = 0f;
            }
            _unityMean = _recorders.Take();
            _v3?.Sample(); // 0.10.71
            _slowRow = _slowFrames;
            _slowFrames = 0;
            _frames = 0;
            if (_frameTimes.Count > 0)
            {
                _frameTimes.Sort();
                float sum = 0f;
                foreach (float t in _frameTimes)
                    sum += t;
                _meanMs = sum / _frameTimes.Count;
                _fps = _meanMs > 0f ? 1000f / _meanMs : 0f;
                _p95Ms = Percentile(_frameTimes, 0.95f);
                _p99Ms = Percentile(_frameTimes, 0.99f);
                _worstMs = _frameTimes[_frameTimes.Count - 1];
                _frameTimes.Clear();
            }
            try
            {
                _gpuMs = Native.RTB_GetGpuMs();
                Native.RTB_GetStepMs(_stepMs, _stepMs.Length);
                _ledgerKnown = Native.RTB_GetMemoryLedger(_ledgerMb, _ledgerMb.Length, _ledgerCounts) >= 0.0;
                _memoryKnown = Native.RTB_GetMemoryStats(_memoryMb, _memoryCounts) == 0;
            }
            catch (Exception) // an older native DLL without the probe's exports
            {
                _ledgerKnown = false;
            }
            try
            {
                _memoryBothKnown = Native.RTB_GetMemoryStatsBoth(_memoryBoth) == 0;
            }
            catch (Exception) // a native DLL from before 2026-11-13
            {
                _memoryBothKnown = false;
            }
            try
            {
                _unityGpuKnown = Native.RTB_GetUnityGpuMs(_unityGpu, _unityGpu.Length) > 0; // 0.10.70
            }
            catch (Exception)
            {
                _unityGpuKnown = false;
            }
            UpdateTier(); // 0.10.68
            double vram = _memoryKnown ? _memoryMb[0] : 0;
            _peakVram = Math.Max(_peakVram, vram);
            if (_memoryKnown)
            {
                _leastHeadroom = Math.Min(_leastHeadroom, _memoryMb[1] - _memoryMb[0]);
                _lowestBudget = Math.Min(_lowestBudget, _memoryMb[1]);
                _peakSystem = Math.Max(_peakSystem, _memoryMb[2]);
            }
            _peakBridge = Math.Max(_peakBridge, BridgeVideoMb() + ManagedMb());
            _peakP99 = Math.Max(_peakP99, _p99Ms);
            _peakCharacters = Math.Max(_peakCharacters, _characters());
            _sumFps += _fps;
            _sumGpu += Math.Max(_gpuMs, 0f);
            _samples++;
        }

        // the bridge's own video memory (the native ledger, system memory left out)
        private double BridgeVideoMb()
        {
            if (!_ledgerKnown)
                return 0;
            double sum = 0;
            for (int i = 0; i < _ledgerMb.Length; i++)
                if (i != SystemCategory)
                    sum += _ledgerMb[i];
            return sum;
        }

        private static double ManagedMb()
        {
            long sum = 0;
            foreach (string module in MemoryLedger.Modules)
                sum += MemoryLedger.ModuleBytes(module);
            return sum / 1048576.0;
        }

        private static float Percentile(List<float> sorted, float p)
        {
            if (sorted.Count == 0)
                return 0f;
            int i = Mathf.Clamp(Mathf.CeilToInt(p * sorted.Count) - 1, 0, sorted.Count - 1);
            return sorted[i];
        }

        // ---- where

        private static string Context()
        {
            var names = new List<string>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded && !string.IsNullOrEmpty(scene.name))
                    names.Add(scene.name);
            }
            return string.Join("+", names.ToArray());
        }

        private void LogQualitySettings()
        {
            Camera camera = Camera.main;
            _log.LogInfo("Performance: scene " + _context + " | screen " + Screen.width + "x" + Screen.height + ", MSAA " + QualitySettings.antiAliasing +
                         "x, shadows " + QualitySettings.shadows + " " + QualitySettings.shadowResolution + ", " + QualitySettings.shadowCascades +
                         " cascades, " + QualitySettings.shadowDistance.ToString("0") + " m, realtime reflection probes " + QualitySettings.realtimeReflectionProbes +
                         ", pixel lights " + QualitySettings.pixelLightCount + ", texture quality " + QualitySettings.masterTextureLimit +
                         (camera != null ? " | main camera " + camera.name + ": HDR " + camera.allowHDR + ", MSAA allowed " + camera.allowMSAA +
                                           ", path " + camera.actualRenderingPath : ""));
        }

        // ---- the texture census

        internal static long RenderTextureBytes(RenderTexture rt)
        {
            if (rt == null || !rt.IsCreated())
                return 0;
            long pixels = (long)rt.width * rt.height * Math.Max(rt.volumeDepth, 1);
            int colourBits = RenderFormatBits(rt.format);
            int depthBits = rt.depth == 0 ? 0 : rt.depth <= 16 ? 16 : 32;
            long bytes = pixels * (colourBits + depthBits) / 8 * Math.Max(rt.antiAliasing, 1);
            if (rt.useMipMap)
                bytes = bytes * 4 / 3;
            if (rt.dimension == UnityEngine.Rendering.TextureDimension.Cube)
                bytes *= 6;
            return bytes;
        }

        private static int RenderFormatBits(RenderTextureFormat f)
        {
            switch (f)
            {
                case RenderTextureFormat.R8: return 8;
                case RenderTextureFormat.RG16: case RenderTextureFormat.RHalf: case RenderTextureFormat.R16: case RenderTextureFormat.RGB565:
                case RenderTextureFormat.ARGB4444: case RenderTextureFormat.ARGB1555: return 16;
                case RenderTextureFormat.ARGBHalf: case RenderTextureFormat.DefaultHDR: case RenderTextureFormat.RGFloat: case RenderTextureFormat.ARGB64:
                    return 64;
                case RenderTextureFormat.ARGBFloat: return 128;
                case RenderTextureFormat.Depth: case RenderTextureFormat.Shadowmap: return 0; // the depth bits count it
                default: return 32; // ARGB32, Default, RGHalf, RFloat, RGB111110Float, ARGB2101010, RInt
            }
        }

        private static int TextureFormatBits(TextureFormat f)
        {
            switch (f)
            {
                case TextureFormat.Alpha8: case TextureFormat.R8: return 8;
                case TextureFormat.DXT1: case TextureFormat.DXT1Crunched: case TextureFormat.BC4: case TextureFormat.ETC_RGB4: case TextureFormat.ETC2_RGB:
                    return 4;
                case TextureFormat.DXT5: case TextureFormat.DXT5Crunched: case TextureFormat.BC5: case TextureFormat.BC6H: case TextureFormat.BC7:
                case TextureFormat.ETC2_RGBA8: return 8;
                case TextureFormat.RGB565: case TextureFormat.ARGB4444: case TextureFormat.RGBA4444: case TextureFormat.R16: case TextureFormat.RHalf:
                case TextureFormat.RG16: return 16;
                case TextureFormat.RGHalf: case TextureFormat.RFloat: return 32;
                case TextureFormat.RGBAHalf: case TextureFormat.RGFloat: return 64;
                case TextureFormat.RGBAFloat: return 128;
                default: return 32; // RGBA32, ARGB32, BGRA32, RGB24 (padded to 32 on the GPU)
            }
        }

        private static bool Uncompressed(TextureFormat f) =>
            f == TextureFormat.RGBA32 || f == TextureFormat.ARGB32 || f == TextureFormat.BGRA32 || f == TextureFormat.RGB24;

        private static long Texture2DBytes(Texture2D t)
        {
            long bytes = (long)t.width * t.height * TextureFormatBits(t.format) / 8;
            return t.mipmapCount > 1 ? bytes * 4 / 3 : bytes;
        }

        // 0.10.69: a census group (textures of 4 MB and more with the same name, size, kind, maker and user), or a sum
        private sealed class CensusGroup
        {
            internal string Name, Size, Kind, Maker, User;
            internal long Bytes;
            internal int Count;
        }

        private static void Add(Dictionary<string, CensusGroup> table, string key, string name, string size, string kind, string maker, string user, long bytes)
        {
            if (!table.TryGetValue(key, out CensusGroup g))
                table[key] = g = new CensusGroup { Name = name, Size = size, Kind = kind, Maker = maker, User = user };
            g.Bytes += bytes;
            g.Count++;
        }

        private static List<CensusGroup> Largest(Dictionary<string, CensusGroup> table, int count)
        {
            var list = new List<CensusGroup>(table.Values);
            list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            return list.Count > count ? list.GetRange(0, count) : list;
        }

        private double _externalMb;

        private void Census()
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            long textures = 0, renderTextures = 0, uncompressed = 0, cubemaps = 0, duplicates = 0, external = 0;
            int count = 0;
            Dictionary<int, string> users = _findUsers.Value ? Users() : null; // 0.10.69
            long usersMs = started.ElapsedMilliseconds;
            var groups = new Dictionary<string, CensusGroup>();
            var byMaker = new Dictionary<string, CensusGroup>();
            var byUser = new Dictionary<string, CensusGroup>();
            var seen = new Dictionary<string, int>();
            foreach (Texture texture in Resources.FindObjectsOfTypeAll<Texture>())
            {
                if (texture == null)
                    continue;
                long bytes = 0;
                string kind;
                bool shared = MemoryLedger.IsShared(texture); // the bridge's external textures: its ledger counts them
                if (texture is RenderTexture rt)
                {
                    bytes = RenderTextureBytes(rt);
                    if (!shared)
                        renderTextures += bytes;
                    kind = "RT " + rt.format + (rt.antiAliasing > 1 ? " MSAA" + rt.antiAliasing : "") + (rt.depth > 0 ? " D" + rt.depth : "") + (rt.useMipMap ? " mips" : "");
                }
                else if (texture is Texture2D t2)
                {
                    bytes = Texture2DBytes(t2);
                    kind = t2.format + (t2.mipmapCount > 1 ? " mips" : "");
                    if (!shared)
                    {
                        textures += bytes;
                        if (Uncompressed(t2.format))
                            uncompressed += bytes;
                        string key = t2.name + "|" + t2.width + "x" + t2.height + "|" + t2.format;
                        seen.TryGetValue(key, out int n);
                        seen[key] = n + 1;
                        if (n > 0 && t2.name.Length > 0)
                            duplicates += bytes;
                    }
                }
                else if (texture is Cubemap cube)
                {
                    bytes = (long)cube.width * cube.height * 6 * TextureFormatBits(cube.format) / 8;
                    if (cube.mipmapCount > 1)
                        bytes = bytes * 4 / 3;
                    cubemaps += bytes;
                    kind = "cube " + cube.format;
                }
                else
                    continue;
                if (shared)
                    external += bytes;
                count++;
                if (bytes < 4L * 1048576)
                    continue;
                string name = texture.name;
                bool cameraBuffer = name.StartsWith("TempBuffer ", StringComparison.Ordinal); // Unity's own camera buffers ("TempBuffer 22 3840x2160")
                string label = name.Length == 0 ? "(unnamed)" : cameraBuffer ? "TempBuffer" : name;
                string maker = shared ? "KKS_RTBridge (external)" : TextureOrigins.Of(texture) ??
                               (cameraBuffer ? "Unity (camera)" : TextureOrigins.Active ? "(earlier / native / asset)" : "");
                string user = shared ? "bridge" : users == null ? "" : users.TryGetValue(texture.GetInstanceID(), out string u) ? u : "(no material)";
                string size = texture.width + "x" + texture.height;
                Add(groups, label + "|" + size + "|" + kind + "|" + maker + "|" + user, label, size, kind, maker, user, bytes);
                Add(byMaker, maker, maker, "", "sum by maker", maker, "", bytes);
                Add(byUser, user, user, "", "sum by user", "", user, bytes);
            }
            _unityTexturesMb = (textures + cubemaps) / 1048576.0;
            _renderTexturesMb = renderTextures / 1048576.0;
            _uncompressedMb = uncompressed / 1048576.0;
            _duplicateMb = duplicates / 1048576.0;
            _externalMb = external / 1048576.0;
            _textureCount = count;
            started.Stop();
            string Mb(long b) => (b / 1048576.0).ToString("0", CultureInfo.InvariantCulture);
            _log.LogInfo("Performance: texture census (" + started.ElapsedMilliseconds + " ms, users " + usersMs + " ms) " + count + " textures: Unity textures " +
                         _unityTexturesMb.ToString("0") + " MB (uncompressed " + _uncompressedMb.ToString("0") + " MB, same name / size / format again " +
                         _duplicateMb.ToString("0") + " MB), render textures " + _renderTexturesMb.ToString("0") + " MB, the bridge's external " +
                         _externalMb.ToString("0") + " MB; 4 MB and more by maker: " +
                         string.Join("; ", Largest(byMaker, 6).Select(g => (g.Maker.Length > 0 ? g.Maker : "?") + " " + g.Count + "x " + Mb(g.Bytes) + " MB").ToArray()) +
                         (users != null ? "; by user: " + string.Join("; ", Largest(byUser, 8).Select(g => g.User + " " + g.Count + "x " + Mb(g.Bytes) + " MB").ToArray()) : ""));
            if (!_record.Value || !EnsureFiles())
                return;
            try
            {
                string when = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
                foreach (CensusGroup g in Largest(groups, 60).Concat(Largest(byMaker, 25)).Concat(Largest(byUser, 40)))
                    _textures.WriteLine(when + "," + Csv(_context) + "," + Csv(g.Name) + "," + g.Size + "," + Csv(g.Kind) + "," +
                                        (g.Bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + "," + g.Count + "," + Csv(g.Maker) + "," + Csv(g.User));
                _textures.Flush();
                Perf.RenderTextureLedger.Census(_folder, _stamp, _context, _memoryKnown ? _memoryMb : null, _v3?.SystemMemory()); // 2026-11-13 (VRAM line): B1 / B2
            }
            catch (Exception e)
            {
                WriteFailed(e);
            }
        }

        // 0.10.69: which character (by name), material or camera uses each texture (by instance id); the first user found wins
        private readonly List<int> _propertyIds = new List<int>();

        private Dictionary<int, string> Users()
        {
            var users = new Dictionary<int, string>();
            var done = new HashSet<int>();
            try
            {
                foreach (ChaControl character in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                {
                    if (character == null)
                        continue;
                    string who = "chara " + (character.fileParam != null ? character.fileParam.fullname : character.name);
                    foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
                        foreach (Material material in renderer.sharedMaterials)
                            NoteUser(users, done, material, who);
                }
                foreach (Material material in Resources.FindObjectsOfTypeAll<Material>())
                    NoteUser(users, done, material, null);
                foreach (Camera camera in Camera.allCameras)
                    if (camera != null && camera.targetTexture != null && !users.ContainsKey(camera.targetTexture.GetInstanceID()))
                        users[camera.targetTexture.GetInstanceID()] = "camera " + camera.name;
            }
            catch (Exception e)
            {
                _log.LogWarning("Performance: texture users not found (" + e.Message + ")");
            }
            return users;
        }

        private void NoteUser(Dictionary<int, string> users, HashSet<int> done, Material material, string who)
        {
            if (material == null || !done.Add(material.GetInstanceID()))
                return;
            material.GetTexturePropertyNameIDs(_propertyIds);
            foreach (int id in _propertyIds)
            {
                Texture texture = material.GetTexture(id);
                if (texture == null)
                    continue;
                int key = texture.GetInstanceID();
                if (!users.ContainsKey(key))
                    users[key] = who ?? "material " + material.name;
            }
        }

        // ---- the files

        private bool EnsureFiles()
        {
            if (_writeFailed)
                return false;
            if (_perf != null)
                return true;
            try
            {
                _folder = Path.Combine(Paths.BepInExRootPath, "KKS_RTBridge_perf");
                Directory.CreateDirectory(_folder);
                _stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                var utf8 = new UTF8Encoding(true);
                _perf = new StreamWriter(Path.Combine(_folder, "perf_" + _stamp + ".csv"), false, utf8);
                var header = new StringBuilder("time,seconds,scene,characters,screen,fps,frame_ms,frame_p95_ms,frame_p99_ms,frame_worst_ms,rt_gpu_ms");
                foreach (string step in StepNames)
                    header.Append(",gpu_").Append(step).Append("_ms");
                header.Append(",cpu_scene_ms,vram_used_mb,vram_budget_mb,system_used_mb,system_budget_mb,vram_headroom_mb,bridge_vram_mb");
                foreach (string category in LedgerNames)
                    header.Append(",bridge_").Append(category).Append("_mb");
                header.Append(",meshes,texture_copies,kept_views,waiting,modules_mb,modules,unity_textures_mb,unity_uncompressed_mb,unity_duplicates_mb,render_textures_mb,unity_allocated_mb,managed_mb");
                // 0.10.69: main-thread time per frame (means over the row), the frames of 250 ms and more, the bridge's external textures
                foreach (string column in ProbeTimers.Columns.Concat(TextureWork.Columns).Concat(UnityRecorders.Columns))
                    header.Append(',').Append(column);
                header.Append(",slow_frames,bridge_external_textures_mb");
                for (int i = 0; i < UnityGpuTimers.Recorded; i++) // 0.10.70: Unity's own GPU time by part of the frame
                    header.Append(",gpu_unity_").Append(UnityGpuTimers.Names[i]).Append("_ms");
                _v3?.AppendHeader(header); // 0.10.71
                header.Append(",upscale"); // 2026-11-12: the super resolution the row ran with (A/B rows of different modes kept apart)
                header.Append(",vram_used_unity_view_mb,vram_budget_unity_view_mb"); // 2026-11-13 (VRAM line): DXGI through Unity's adapter
                _perf.WriteLine(header.ToString());
                _summary = new StreamWriter(Path.Combine(_folder, "summary_" + _stamp + ".csv"), false, utf8);
                _summary.WriteLine("scene,seconds,peak_characters,mean_fps,peak_frame_p99_ms,mean_rt_gpu_ms,peak_vram_mb,vram_budget_mb,peak_bridge_and_modules_mb,least_headroom_mb,lowest_budget_mb,peak_system_mb");
                _textures = new StreamWriter(Path.Combine(_folder, "textures_" + _stamp + ".csv"), false, utf8);
                _textures.WriteLine("time,scene,name,size,kind,mb,count,maker,user"); // 0.10.69: groups (and sums by maker / user)
                _log.LogInfo("Performance: recording into " + _folder + " (" + _stamp + ")");
                return true;
            }
            catch (Exception e)
            {
                WriteFailed(e);
                return false;
            }
        }

        private void WriteFailed(Exception e)
        {
            _writeFailed = true;
            _log.LogWarning("Performance: could not write the record (" + e.Message + "); recording stopped");
        }

        // 2026-11-12: "native MSAA 8x", "Dlss Quality 2560x1440" (running), "Dlss Quality not running" (stretched or failed)
        private static string UpscaleColumn()
        {
            SuperResolution sr = SuperResolution.Instance;
            if (sr == null || sr.Choice == UpscalerChoice.Off)
                return "native MSAA " + QualitySettings.antiAliasing + "x";
            string mode = sr.Choice + " " + sr.Quality + (sr.Substituted ? " (DLSS chosen)" : ""); // 2026-11-14
            if (sr.Choice == UpscalerChoice.Bilinear)
                return mode;
            if (sr.Unavailable) // 2026-11-13: the backend cannot run in this process: the game renders natively
                return "native MSAA " + QualitySettings.antiAliasing + "x (" + sr.Choice + " unavailable)";
            if (sr.BridgeDown) // 2026-11-13: the ray tracing not running: natively until it is
                return "native MSAA " + QualitySettings.antiAliasing + "x (ray tracing not running)";
            int status = Native.RTB_UpscaleStatus(out IntPtr _, out int _, out int _, out int _);
            return status == 1 && sr.RenderWidth > 0 ? mode + " " + sr.RenderWidth + "x" + sr.RenderHeight : mode + " not running";
        }

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "'") + "\"";

        private static string F(double v, string format = "0.00") => v.ToString(format, CultureInfo.InvariantCulture);

        private void WriteRow(float now)
        {
            if (!EnsureFiles())
                return;
            try
            {
                var row = new StringBuilder();
                row.Append(DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append(',').Append(F(now, "0.0")).Append(',').Append(Csv(_context))
                   .Append(',').Append(_characters()).Append(',').Append(Screen.width).Append('x').Append(Screen.height)
                   .Append(',').Append(F(_fps, "0.0")).Append(',').Append(F(_meanMs)).Append(',').Append(F(_p95Ms)).Append(',').Append(F(_p99Ms))
                   .Append(',').Append(F(_worstMs)).Append(',').Append(F(_gpuMs, "0.000"));
                foreach (float ms in _stepMs)
                    row.Append(',').Append(F(ms, "0.000"));
                row.Append(',').Append(F(_cpuSceneMs()))
                   .Append(',').Append(_memoryKnown ? F(_memoryMb[0], "0") : "").Append(',').Append(_memoryKnown ? F(_memoryMb[1], "0") : "")
                   .Append(',').Append(_memoryKnown ? F(_memoryMb[2], "0") : "").Append(',').Append(_memoryKnown ? F(_memoryMb[3], "0") : "")
                   .Append(',').Append(_memoryKnown ? F(_memoryMb[1] - _memoryMb[0], "0") : "").Append(',').Append(F(BridgeVideoMb(), "0.0"));
                foreach (double mb in _ledgerMb)
                    row.Append(',').Append(_ledgerKnown ? F(mb, "0.0") : "");
                row.Append(',').Append(_ledgerCounts[0]).Append(',').Append(_ledgerCounts[1]).Append(',').Append(_ledgerCounts[2]).Append(',').Append(_ledgerCounts[3]);
                var modules = new StringBuilder();
                foreach (string module in MemoryLedger.Modules)
                    modules.Append(modules.Length > 0 ? " " : "").Append(module).Append('=').Append(F(MemoryLedger.ModuleBytes(module) / 1048576.0, "0.0"));
                row.Append(',').Append(F(ManagedMb(), "0.0")).Append(',').Append(Csv(modules.ToString()))
                   .Append(',').Append(F(_unityTexturesMb, "0")).Append(',').Append(F(_uncompressedMb, "0")).Append(',').Append(F(_duplicateMb, "0"))
                   .Append(',').Append(F(_renderTexturesMb, "0"))
                   .Append(',').Append(F(UnityEngine.Profiling.Profiler.GetTotalAllocatedMemoryLong() / 1048576.0, "0"))
                   .Append(',').Append(F(GC.GetTotalMemory(false) / 1048576.0, "0"));
                foreach (float ms in _bridgeMean)
                    row.Append(',').Append(F(ms, "0.00"));
                foreach (float ms in _workMean)
                    row.Append(',').Append(F(ms, "0.00"));
                for (int i = 0; i < UnityRecorders.Columns.Length; i++)
                    row.Append(',').Append(_unityMean != null ? F(_unityMean[i], "0.00") : "");
                row.Append(',').Append(_slowRow).Append(',').Append(F(_externalMb, "0"));
                for (int i = 0; i < UnityGpuTimers.Recorded; i++)
                    row.Append(',').Append(_unityGpuKnown && _unityGpu[i] >= 0f ? F(_unityGpu[i], "0.000") : "");
                _v3?.AppendRow(row); // 0.10.71
                row.Append(',').Append(Csv(UpscaleColumn()));
                row.Append(',').Append(_memoryBothKnown && _memoryBoth[0] >= 0 ? F(_memoryBoth[0], "0") : "")
                   .Append(',').Append(_memoryBothKnown && _memoryBoth[1] >= 0 ? F(_memoryBoth[1], "0") : "");
                _perf.WriteLine(row.ToString());
                _perf.Flush();
            }
            catch (Exception e)
            {
                WriteFailed(e);
            }
        }

        private void WriteSummary(float now)
        {
            if (_samples == 0)
                return;
            string line = Csv(_context) + "," + F(now - _contextSince, "0") + "," + _peakCharacters + "," + F(_sumFps / _samples, "0.0") + "," +
                          F(_peakP99, "0.0") + "," + F(_sumGpu / _samples, "0.00") + "," + F(_peakVram, "0") + "," + (_memoryKnown ? F(_memoryMb[1], "0") : "") +
                          "," + F(_peakBridge, "0") + "," + (_leastHeadroom == double.MaxValue ? "" : F(_leastHeadroom, "0")) + "," +
                          (_lowestBudget == double.MaxValue ? "" : F(_lowestBudget, "0")) + "," + F(_peakSystem, "0");
            _log.LogInfo("Performance: scene " + _context + " over " + F(now - _contextSince, "0") + " s: up to " + _peakCharacters + " characters, " +
                         F(_sumFps / _samples, "0.0") + " fps on average, worst 99th-percentile frame " + F(_peakP99, "0.0") + " ms, bridge GPU " +
                         F(_sumGpu / _samples, "0.00") + " ms on average, video memory up to " + F(_peakVram / 1024.0) + " GB of this process's " +
                         (_lowestBudget == double.MaxValue ? "(budget unknown)" : F(_lowestBudget / 1024.0) + " GB budget at its lowest, " +
                          F(_leastHeadroom / 1024.0) + " GB of margin left at the closest") + ", system memory up to " + F(_peakSystem, "0") +
                         " MB (bridge and modules up to " + F(_peakBridge, "0") + " MB)");
            if (!_record.Value || !EnsureFiles())
                return;
            try
            {
                _summary.WriteLine(line);
                _summary.Flush();
            }
            catch (Exception e)
            {
                WriteFailed(e);
            }
        }

        internal void Close()
        {
            if (_context.Length > 0)
                WriteSummary(Time.realtimeSinceStartup);
            foreach (StreamWriter w in new[] { _perf, _summary, _textures })
                try
                {
                    w?.Dispose();
                }
                catch (Exception)
                {
                }
            _perf = _summary = _textures = null;
        }

        // ---- beside the badge

        private GUIStyle _style;

        /// <summary>The small text round the badge is shown (Show metrics next to the badge).</summary>
        internal bool BadgeText => _show.Value;

        /// <summary>Called from the badge's OnGUI (repaint) with the badge's rectangle: a few lines to its left.</summary>
        internal void DrawNextToBadge(Rect badge, float scale, float fade)
        {
            if (!_show.Value)
                return;
            if (_style == null)
                _style = new GUIStyle(GUI.skin.label) { alignment = TextAnchor.LowerRight, fontStyle = FontStyle.Bold, wordWrap = false };
            _style.fontSize = Mathf.RoundToInt(11f * scale);
            var lines = new List<string>();
            if (_memoryKnown)
                lines.Add("显存 " + F(_memoryMb[0] / 1024.0, "0.0") + " / " + F(_memoryMb[1] / 1024.0, "0.0") + " GB · 光追 " +
                          F((BridgeVideoMb() + ManagedMb()) / 1024.0) + " GB");
            lines.Add(F(_fps, "0") + " fps · " + F(_meanMs, "0.0") + " ms · p99 " + F(_p99Ms, "0.0"));
            int worst = -1;
            for (int i = 0; i < _stepMs.Length; i++)
                if (_stepMs[i] > 0f && (worst < 0 || _stepMs[i] > _stepMs[worst]))
                    worst = i;
            if (_gpuMs >= 0f)
                lines.Add("光追 GPU " + F(_gpuMs) + " ms" + (worst >= 0 ? " · " + StepNamesZh[worst] + " " + F(_stepMs[worst]) : ""));
            if (_unityGpuKnown && _unityGpu[UnityGpuTimers.Camera] >= 0f) // 0.10.70: Unity's side of the GPU frame
                lines.Add("Unity GPU 相机 " + F(_unityGpu[UnityGpuTimers.Camera], "0.0") + " · 不透明 " + F(Math.Max(_unityGpu[UnityGpuTimers.Opaque], 0f), "0.0") +
                          " · 后期 " + F(Math.Max(_unityGpu[UnityGpuTimers.ResolvePost], 0f), "0.0") + " ms");
            string mainThread = _v3?.BadgeLine(); // 0.10.71
            if (mainThread != null)
                lines.Add(mainThread);
            if (_record.Value && !_writeFailed)
                lines.Add("● 记录中");
            float lineHeight = 15f * scale;
            float width = 300f * scale;
            float x = badge.x - width - 8f * scale;
            float y = badge.yMax - lineHeight * lines.Count;
            Color previous = GUI.color;
            for (int i = 0; i < lines.Count; i++)
            {
                var rect = new Rect(x, y + i * lineHeight, width, lineHeight);
                GUI.color = new Color(0f, 0f, 0f, 0.6f * fade);
                GUI.Label(new Rect(rect.x + scale, rect.y + scale, rect.width, rect.height), lines[i], _style);
                bool recording = lines[i].StartsWith("●", StringComparison.Ordinal);
                GUI.color = recording ? new Color(1f, 0.45f, 0.4f, 0.9f * fade) : new Color(0.78f, 0.92f, 1f, 0.9f * fade);
                GUI.Label(rect, lines[i], _style);
            }
            GUI.color = previous;
        }
    }
}
