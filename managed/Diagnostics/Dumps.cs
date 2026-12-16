// KKS RT Bridge, release prep (2026-11-10: a rendering debug dump and a performance dump, the latter by hand on the web page or by a trigger,
// with a limit on the dumps' size on disk). Two kinds of dump into BepInEx\KKS_RTBridge_dumps, each a folder of its own:
//
// perf_<time>_<reason>: what the frames were doing when they got slow - every frame's time over the last two minutes
//   (frames.csv), the bridge's metrics 20 a second over the last minute (metrics.jsonl: RT GPU per step, video memory per
//   module), the summary (summary.json: the trigger, frame-time statistics, the machine, the scene, the settings changed from
//   their defaults), every setting (settings.json), the log (log.txt), a picture (screenshot.jpg), and the performance probe's
//   CSV files of this session so far. By hand (the web page's button) or by a trigger, each one switched on its own:
//     - one frame longer than N ms (a hitch),
//     - every frame longer than N ms for at least S seconds (a slow stretch),
//     - the mean frame rate over the last S seconds below N.
//   A trigger waits a few seconds (what came after is in the dump too), never fires while a scene loads, the game is not in
//   front, or in the first seconds after either; at most one every so many seconds and so many a session.
// hang_<time>: the GPU took the device away (2026-12-12: a probe dumped by itself at a hang, to look into it later). The
//   native side writes its part at once, before the plugin even knows (native/HangDump.h: hang.txt, frames.csv, the top levels,
//   records and constants of the frames in flight, every mesh); then the plugin adds what a performance dump has and the meshes'
//   names (mesh_names.csv), and 8 s later the log once more (log_after.txt: did the ray tracing come back). Always on unless
//   switched off; not counted with the triggers' limits; the last to go when the folder is over its size.
// render_<time>: what each step of the picture looks like - the picture (final.png), each chosen debug view (the ray-traced
//   room and characters' _KKSU_RoomDebug, docs/ARCHITECTURE.md §6; the skin's own), each given its frames to settle, the
//   bridge's intermediate textures as EXR (occlusion, indirect light, reflections, the air, lights 4 - 15), the scene record
//   (SceneRecord: a render bot job that loads the same scene again), the settings and the log. The views are put back after.
//
// The folder's size is held under its limit: after each dump the oldest dumps (only perf_* and render_* folders) go first.
// Files are written on a worker thread; what Unity has to give (the picture, the textures, the settings) is read on the main
// thread first.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KKSRTBridge.Diagnostics
{
    internal sealed class Dumps
    {
        internal const string Section = "Dumps";
        private const int FramesKept = 1 << 15;  // every frame's time: over two minutes at 240 fps
        private const float FramesBefore = 120f;  // seconds of frames in a performance dump
        private const float SettleAfterLoad = 5f; // s: no trigger right after a load or coming back to the game
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly int RoomDebugId = Shader.PropertyToID("_KKSU_RoomDebug");

        private readonly ManualLogSource _log;
        private readonly ConfigFile _config;
        private readonly MonoBehaviour _host;
        private readonly Func<string[]> _recentMetrics;
        private readonly Func<List<object>> _recentLogs;
        private readonly Func<IDictionary<string, object>> _metrics;
        private readonly Func<bool> _steady;
        private readonly Func<string[]> _perfFiles;
        private readonly Func<IEnumerable<KeyValuePair<string, Texture>>> _intermediates;
        private readonly string _version;
        private readonly bool _release;

        private readonly ConfigEntry<bool> _hangs; // 2026-12-12
        private readonly ConfigEntry<bool> _auto, _spikeOn, _slowOn, _meanOn, _screenshot;
        private readonly ConfigEntry<float> _spikeMs, _slowMs, _slowSeconds, _meanFps, _meanSeconds, _after, _cooldown;
        private readonly ConfigEntry<int> _perSession, _perScene, _limitMb, _settleFrames;

        private readonly float[] _frameT = new float[FramesKept], _frameMs = new float[FramesKept];
        private int _frameHead, _frameCount;
        private float _steadySince = -1f, _slowSince = -1f, _nextMeanCheck, _lastAutoAt = -1e9f;
        private int _autoCount;
        // 2026-11-13 (the live test of 11:48): automatic dumps per scene, so one cause that repeats in one scene cannot use up
        // the session's - the title's stutter every 2 s took all ten by 12:07 and the 17 minutes in the game that followed, the
        // device losses and the slow map entries among them, had none. Keyed by the loaded scenes' names, worked out again only
        // after a load (each load starts a new steady stretch: _sceneKeyFor)
        private readonly Dictionary<string, int> _autoPerScene = new Dictionary<string, int>();
        private string _sceneKey = "";
        private float _sceneKeyFor = float.NaN;
        private Pending _pending;
        private volatile bool _writing;
        private volatile string _renderProgress; // null: no render dump running
        private volatile string _lastTrigger = "", _lastDump = "", _lastError = "";

        private sealed class Pending
        {
            public string Name, Reason, Detail, Note;
            public bool Auto;
            public float TriggerAt, WriteAt;
            public Dictionary<string, object> TriggerMetrics;
        }

        internal string Root => Path.Combine(Paths.BepInExRootPath, "KKS_RTBridge_dumps");

        internal Dumps(ConfigFile config, ManualLogSource log, MonoBehaviour host, Func<string[]> recentMetrics, Func<List<object>> recentLogs,
                       Func<IDictionary<string, object>> metrics, Func<bool> steady, Func<string[]> perfFiles,
                       Func<IEnumerable<KeyValuePair<string, Texture>>> intermediates, string version, bool release)
        {
            _config = config;
            _log = log;
            _host = host;
            _recentMetrics = recentMetrics;
            _recentLogs = recentLogs;
            _metrics = metrics;
            _steady = steady;
            _perfFiles = perfFiles;
            _intermediates = intermediates;
            _version = version;
            _release = release;
            _hangs = config.Bind(Section, "Dump when the GPU hangs", true,
                "2026-12-12: when the graphics device is lost (a GPU hang), what the ray tracing was doing is written at once to " +
                "BepInEx\\KKS_RTBridge_dumps\\hang_* (a few MB: the last 256 frames, the frames in flight, the settings, the log). " +
                "Nothing is sent anywhere. Costs nothing measurable while no hang comes.");
            _hangs.SettingChanged += (s, e) => HangsChanged?.Invoke();
            _auto = config.Bind(Section, "Automatic performance dumps", false,
                "A performance dump (BepInEx\\KKS_RTBridge_dumps\\perf_*) whenever one of the triggers below fires: every frame's time " +
                "over the last two minutes, the bridge's metrics over the last minute, the machine, the scene, the settings, the log, " +
                "a picture. Not while a scene loads or the game is in the background.");
            _spikeOn = config.Bind(Section, "Trigger: one long frame", true, "Fire on a single frame longer than the time below (a hitch).");
            _spikeMs = config.Bind(Section, "Long frame (ms)", 250f, new ConfigDescription(
                "How long one frame has to take to count as a hitch.", new AcceptableValueRange<float>(20f, 5000f)));
            _slowOn = config.Bind(Section, "Trigger: slow frames in a row", true,
                "Fire when every frame takes longer than the time below for at least the seconds below (a slow stretch).");
            _slowMs = config.Bind(Section, "Slow frame (ms)", 50f, new ConfigDescription(
                "A frame longer than this is slow (50 ms: below 20 fps).", new AcceptableValueRange<float>(5f, 1000f)));
            _slowSeconds = config.Bind(Section, "Slow for at least (s)", 3f, new ConfigDescription(
                "How long the frames have to stay slow, every one of them.", new AcceptableValueRange<float>(0.2f, 60f)));
            _meanOn = config.Bind(Section, "Trigger: low mean frame rate", false,
                "Fire when the mean frame rate over the last seconds below is lower than the rate below.");
            _meanFps = config.Bind(Section, "Mean frame rate below (fps)", 30f, new ConfigDescription(
                "The frame rate the mean has to fall under.", new AcceptableValueRange<float>(1f, 240f)));
            _meanSeconds = config.Bind(Section, "Mean over (s)", 10f, new ConfigDescription(
                "Over how many seconds the frame rate is averaged.", new AcceptableValueRange<float>(1f, 120f)));
            _after = config.Bind(Section, "Seconds recorded after a trigger", 3f, new ConfigDescription(
                "A triggered dump is written this long after the trigger, so what followed is in it too.", new AcceptableValueRange<float>(0f, 30f)));
            _cooldown = config.Bind(Section, "Least seconds between automatic dumps", 120f, new ConfigDescription(
                "After an automatic dump no trigger fires for this long.", new AcceptableValueRange<float>(5f, 3600f)));
            _perSession = config.Bind(Section, "Automatic dumps per session at most", 10, new ConfigDescription(
                "No more automatic dumps after this many since the game started (by hand: no limit).", new AcceptableValueRange<int>(1, 1000)));
            _perScene = config.Bind(Section, "Automatic dumps per scene at most", 4, new ConfigDescription(
                "No more automatic dumps in one scene (the scenes loaded together, by name) after this many, so a cause that repeats in " +
                "one place leaves dumps for the others (2026-11-13: the title's stutter took a whole session's). Within the limit per " +
                "session above.", new AcceptableValueRange<int>(1, 1000)));
            _screenshot = config.Bind(Section, "Picture in performance dumps", true,
                "A JPEG of the screen in each performance dump (taken when it is written).");
            _limitMb = config.Bind(Section, "Dump folder size limit (MB)", 2048, new ConfigDescription(
                "The dumps together stay under this: after each dump the oldest go first (only the perf_* and render_* folders the " +
                "bridge made).", new AcceptableValueRange<int>(50, 200000)));
            _settleFrames = config.Bind(Section, "Render dump: frames per view", 12, new ConfigDescription(
                "Frames each debug view of a render dump is given before its picture (the ray-traced steps blend over frames).",
                new AcceptableValueRange<int>(1, 240)));
        }

        // ---- every frame

        internal void Update()
        {
            float now = Time.realtimeSinceStartup;
            float ms = Time.unscaledDeltaTime * 1000f;
            _frameT[_frameHead] = now;
            _frameMs[_frameHead] = ms;
            _frameHead = (_frameHead + 1) & (FramesKept - 1);
            if (_frameCount < FramesKept)
                _frameCount++;

            bool steady;
            try { steady = _steady() && Application.isFocused; }
            catch (Exception) { steady = false; }
            if (!steady)
            {
                _steadySince = -1f;
                _slowSince = -1f;
            }
            else if (_steadySince < 0f)
                _steadySince = now;

            if (_pending != null && now >= _pending.WriteAt && !_writing && _renderProgress == null)
            {
                Pending p = _pending;
                _pending = null;
                _host.StartCoroutine(WritePerf(p));
            }
            if (!_auto.Value || _pending != null || _writing || _renderProgress != null)
                return;
            if (!steady || now - _steadySince < SettleAfterLoad || now - _lastAutoAt < _cooldown.Value || _autoCount >= _perSession.Value)
            {
                _slowSince = -1f;
                return;
            }
            string reason = null, detail = null;
            if (_spikeOn.Value && ms > _spikeMs.Value)
            {
                reason = "hitch";
                detail = "one frame " + ms.ToString("0.0", Inv) + " ms (over " + _spikeMs.Value.ToString("0.#", Inv) + " ms)";
            }
            if (_slowOn.Value)
            {
                if (ms > _slowMs.Value)
                {
                    if (_slowSince < 0f)
                        _slowSince = now - ms / 1000f;
                    if (reason == null && now - _slowSince >= _slowSeconds.Value)
                    {
                        reason = "slow";
                        detail = "every frame over " + _slowMs.Value.ToString("0.#", Inv) + " ms for " + (now - _slowSince).ToString("0.0", Inv) + " s";
                    }
                }
                else
                    _slowSince = -1f;
            }
            if (reason == null && _meanOn.Value && now >= _nextMeanCheck)
            {
                _nextMeanCheck = now + 0.25f;
                float window = _meanSeconds.Value;
                if (now - _steadySince >= window + SettleAfterLoad && MeanOver(now, window, out float fps) && fps < _meanFps.Value)
                {
                    reason = "lowfps";
                    detail = "mean " + fps.ToString("0.0", Inv) + " fps over " + window.ToString("0.#", Inv) + " s (under " + _meanFps.Value.ToString("0.#", Inv) + ")";
                }
            }
            if (reason == null)
                return;
            if (!_sceneKeyFor.Equals(_steadySince))
            {
                _sceneKeyFor = _steadySince;
                var names = new List<string>();
                for (int i = 0; i < SceneManager.sceneCount; i++)
                    names.Add(SceneManager.GetSceneAt(i).name);
                _sceneKey = string.Join("+", names.ToArray());
            }
            _autoPerScene.TryGetValue(_sceneKey, out int inScene);
            if (inScene >= _perScene.Value)
                return; // said once, when the last one it allowed was taken
            _autoPerScene[_sceneKey] = inScene + 1;
            if (inScene + 1 >= _perScene.Value)
                _log.LogInfo("Dumps: " + (inScene + 1) + " automatic dumps in " + _sceneKey + ": no more there (" + _perScene.Definition.Key +
                             "); other scenes still get theirs");
            _lastAutoAt = now;
            _autoCount++;
            _slowSince = -1f;
            Schedule(reason, detail, null, true, _after.Value);
        }

        private bool MeanOver(float now, float window, out float fps)
        {
            fps = 0f;
            double sumMs = 0.0;
            int n = 0;
            bool covered = false;
            for (int i = 1; i <= _frameCount; i++)
            {
                int k = (_frameHead - i) & (FramesKept - 1);
                if (now - _frameT[k] > window)
                {
                    covered = true;
                    break;
                }
                sumMs += _frameMs[k];
                n++;
            }
            if (!covered || n == 0 || sumMs <= 0.0)
                return false;
            fps = (float)(n / (sumMs / 1000.0));
            return true;
        }

        // ---- the web page's requests (main thread)

        internal object RequestPerf(string note)
        {
            if (_pending != null || _writing)
                return Result(false, "a performance dump is being written; try again in a moment");
            string name = Schedule("manual", "by hand", note, false, 0f);
            return Result(true, name);
        }

        private string Schedule(string reason, string detail, string note, bool auto, float after)
        {
            float now = Time.realtimeSinceStartup;
            string name = "perf_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv) + "_" + reason;
            Dictionary<string, object> at = null;
            try { at = _metrics() != null ? new Dictionary<string, object>(_metrics()) : null; }
            catch (Exception) { }
            _pending = new Pending { Name = name, Reason = reason, Detail = detail, Note = note, Auto = auto, TriggerAt = now, WriteAt = now + after, TriggerMetrics = at };
            _lastTrigger = DateTime.Now.ToString("HH:mm:ss", Inv) + " " + reason + ": " + detail;
            _log.LogInfo("Dumps: " + (auto ? "trigger " + reason + " (" + detail + ")" : "by hand") + " -> " + name +
                         (after > 0f ? " in " + after.ToString("0.#", Inv) + " s" : ""));
            return name;
        }

        internal object RequestRender(List<int> roomViews, List<int> skinViews, bool textures, int settle)
        {
            if (_renderProgress != null || _writing)
                return Result(false, "a dump is being made; try again when it is done");
            string name = "render_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv);
            _renderProgress = "starting";
            _host.StartCoroutine(Render(name, roomViews ?? new List<int>(), skinViews ?? new List<int>(), textures,
                settle > 0 ? Mathf.Clamp(settle, 1, 240) : _settleFrames.Value));
            return Result(true, name);
        }

        private static Dictionary<string, object> Result(bool ok, string text)
        {
            return new Dictionary<string, object> { { "ok", ok }, { ok ? "name" : "error", text } };
        }

        // ---- a GPU hang's dump (2026-12-12)

        /// <summary>Whether a lost device is dumped: the native side is told where, before and whenever it changes.</summary>
        internal bool HangsOn => _hangs.Value;
        internal Action HangsChanged;

        /// <summary>The device was lost and the native side wrote its part into folder: the plugin's part added now, before the bridge
        /// is closed (the meshes' names go with it). names: CSV lines.</summary>
        internal void Hang(string folder, string why, string names)
        {
            try
            {
                var files = new Dictionary<string, byte[]>();
                var summary = new Dictionary<string, object>
                {
                    { "kind", "hang" }, { "name", Path.GetFileName(folder) }, { "reason", why },
                    { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv) }, { "secondsSinceStart", Math.Round(Time.realtimeSinceStartup, 1) },
                };
                try { summary["metrics"] = _metrics(); }
                catch (Exception e) { summary["metrics"] = e.Message; }
                summary["systemReports"] = SystemReports();
                var csv = new StringBuilder("seconds_before,frame_ms\n");
                float now = Time.realtimeSinceStartup;
                for (int i = _frameCount; i >= 1; i--)
                {
                    int k = (_frameHead - i) & (FramesKept - 1);
                    if (now - _frameT[k] <= FramesBefore)
                        csv.Append((now - _frameT[k]).ToString("0.0000", Inv)).Append(',').Append(_frameMs[k].ToString("0.000", Inv)).Append('\n');
                }
                files["frame_times.csv"] = Encoding.UTF8.GetBytes(csv.ToString());
                files["metrics.jsonl"] = Encoding.UTF8.GetBytes(string.Join("\n", _recentMetrics?.Invoke() ?? new string[0]) + "\n");
                files["mesh_names.csv"] = Encoding.UTF8.GetBytes(names ?? "");
                Common(summary, files);
                files["summary.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(summary));
                _lastTrigger = DateTime.Now.ToString("HH:mm:ss", Inv) + " hang: " + why;
                Save(folder, files, null);
            }
            catch (Exception e)
            {
                _lastError = Path.GetFileName(folder) + ": " + e.Message;
                _log.LogWarning("Dumps: the hang's dump: " + e);
            }
            _host.StartCoroutine(HangAfter(folder));
        }

        // what came of it: the log 8 s later
        private IEnumerator HangAfter(string folder)
        {
            yield return new WaitForSecondsRealtime(8f);
            while (_writing)
                yield return null;
            Save(folder, new Dictionary<string, byte[]> { { "log_after.txt", LogText() } }, null);
        }

        // Windows' own reports of a graphics driver's reset (their names only: minidumps for a debugger), when they may be read
        private static List<object> SystemReports()
        {
            var found = new List<object>();
            try
            {
                string root = Path.Combine(Environment.GetEnvironmentVariable("SystemRoot") ?? "C:\\Windows", "LiveKernelReports");
                foreach (string path in Directory.GetFiles(root, "*.dmp", SearchOption.AllDirectories).OrderByDescending(p => File.GetLastWriteTimeUtc(p)).Take(5))
                    found.Add(path + " " + File.GetLastWriteTime(path).ToString("yyyy-MM-dd HH:mm:ss", Inv));
            }
            catch (Exception e)
            {
                found.Add("not readable: " + e.Message);
            }
            return found;
        }

        // ---- the performance dump

        private IEnumerator WritePerf(Pending p)
        {
            _writing = true;
            byte[] jpeg = null;
            var files = new Dictionary<string, byte[]>();
            var summary = new Dictionary<string, object>();
            string folder = Path.Combine(Root, p.Name);
            yield return new WaitForEndOfFrame();
            try
            {
                if (_screenshot.Value)
                    jpeg = Screenshot(true);
                float now = Time.realtimeSinceStartup;
                // every frame since FramesBefore before the trigger
                var t = new List<float>();
                var ms = new List<float>();
                for (int i = _frameCount; i >= 1; i--)
                {
                    int k = (_frameHead - i) & (FramesKept - 1);
                    if (p.TriggerAt - _frameT[k] <= FramesBefore)
                    {
                        t.Add(_frameT[k]);
                        ms.Add(_frameMs[k]);
                    }
                }
                var csv = new StringBuilder("seconds_from_trigger,frame_ms\n");
                for (int i = 0; i < t.Count; i++)
                    csv.Append((t[i] - p.TriggerAt).ToString("0.0000", Inv)).Append(',').Append(ms[i].ToString("0.000", Inv)).Append('\n');
                files["frames.csv"] = Encoding.UTF8.GetBytes(csv.ToString());
                summary["kind"] = "performance";
                summary["name"] = p.Name;
                summary["reason"] = p.Reason;
                summary["detail"] = p.Detail;
                if (!string.IsNullOrEmpty(p.Note))
                    summary["note"] = p.Note;
                summary["automatic"] = p.Auto;
                summary["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv);
                summary["secondsRecordedAfter"] = Math.Round(now - p.TriggerAt, 2);
                summary["frames"] = new Dictionary<string, object>
                {
                    { "last10sBefore", Stats(t, ms, p.TriggerAt - 10f, p.TriggerAt) },
                    { "after", Stats(t, ms, p.TriggerAt, now + 1f) },
                    { "all", Stats(t, ms, float.MinValue, float.MaxValue) },
                };
                if (p.TriggerMetrics != null)
                    summary["metricsAtTrigger"] = p.TriggerMetrics;
                try { summary["metricsNow"] = _metrics(); }
                catch (Exception e) { summary["metricsNow"] = e.Message; }
                Common(summary, files, !p.Auto); // a manual dump also takes the managed heap's live size (a full collection)
                string[] metrics = _recentMetrics?.Invoke() ?? new string[0];
                files["metrics.jsonl"] = Encoding.UTF8.GetBytes(string.Join("\n", metrics) + "\n");
                if (jpeg != null)
                    files["screenshot.jpg"] = jpeg;
                files["summary.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(summary));
            }
            catch (Exception e)
            {
                _lastError = p.Name + ": " + e.Message;
                _log.LogWarning("Dumps: " + p.Name + ": " + e);
            }
            string[] probeFiles = null;
            try { probeFiles = _perfFiles?.Invoke(); }
            catch (Exception) { }
            Save(folder, files, probeFiles);
        }

        private static Dictionary<string, object> Stats(List<float> t, List<float> ms, float from, float to)
        {
            var list = new List<float>();
            for (int i = 0; i < t.Count; i++)
                if (t[i] >= from && t[i] < to)
                    list.Add(ms[i]);
            var d = new Dictionary<string, object> { { "frames", list.Count } };
            if (list.Count == 0)
                return d;
            double sum = 0.0;
            int over33 = 0, over50 = 0, over100 = 0;
            foreach (float v in list)
            {
                sum += v;
                if (v > 33.3f) over33++;
                if (v > 50f) over50++;
                if (v > 100f) over100++;
            }
            list.Sort();
            Func<double, double> pct = q => Math.Round(list[Mathf.Clamp((int)Math.Ceiling(q * list.Count) - 1, 0, list.Count - 1)], 2);
            d["meanMs"] = Math.Round(sum / list.Count, 2);
            d["meanFps"] = Math.Round(1000.0 * list.Count / sum, 1);
            d["p50Ms"] = pct(0.5);
            d["p95Ms"] = pct(0.95);
            d["p99Ms"] = pct(0.99);
            d["maxMs"] = Math.Round(list[list.Count - 1], 2);
            d["over33ms"] = over33;
            d["over50ms"] = over50;
            d["over100ms"] = over100;
            return d;
        }

        // the machine, the scene, the settings, the log: read on the main thread. collect: a full garbage collection for the
        // managed heap's live size (a stall: manual dumps only)
        private void Common(Dictionary<string, object> summary, Dictionary<string, byte[]> files, bool collect = false)
        {
            // 2026-11-13 (VRAM line: the probe goes into the web page's automatic dumps): every render texture classed, what the bridge's
            // own material dictionaries hold, the process's commit and working set, the managed heap - taken now, whether the
            // render texture ledger is on or not (Perf/RenderTextureLedger.Snapshot)
            try
            {
                files["memory.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(Perf.RenderTextureLedger.Snapshot(collect)));
            }
            catch (Exception e)
            {
                _log.LogWarning("Dumps: the memory snapshot: " + e.Message);
            }
            // 2026-11-11: the video memory taken apart (VramCensus): the process, the bridge's modules, Unity's own by user
            try
            {
                var modules = new Dictionary<string, double>();
                var ledger = new double[PerformanceProbe.LedgerNames.Length];
                if (Native.RTB_GetMemoryLedger(ledger, ledger.Length, new int[4]) >= 0.0)
                    for (int i = 0; i < ledger.Length; i++)
                        modules[PerformanceProbe.LedgerNames[i]] = ledger[i];
                var process = new double[4];
                bool known = Native.RTB_GetMemoryStats(process, new int[3]) == 0;
                files["vram.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(VramCensus.DumpReport(known ? process[0] : 0.0, known ? process[1] : 0.0, modules)));
            }
            catch (Exception e)
            {
                _log.LogWarning("Dumps: the video memory census: " + e.Message);
            }
            summary["plugin"] = new Dictionary<string, object> { { "version", _version }, { "build", _release ? "release" : "development" } };
            summary["machine"] = new Dictionary<string, object>
            {
                { "gpu", SystemInfo.graphicsDeviceName }, { "gpuMemoryMb", SystemInfo.graphicsMemorySize },
                { "graphicsApi", SystemInfo.graphicsDeviceVersion }, { "cpu", SystemInfo.processorType },
                { "cpuThreads", SystemInfo.processorCount }, { "memoryMb", SystemInfo.systemMemorySize }, { "os", SystemInfo.operatingSystem },
                { "screen", Screen.width + "x" + Screen.height }, { "refreshHz", Screen.currentResolution.refreshRate },
                { "fullScreen", Screen.fullScreen }, { "vSync", QualitySettings.vSyncCount }, { "targetFrameRate", Application.targetFrameRate },
                { "quality", QualitySettings.names.Length > QualitySettings.GetQualityLevel() ? QualitySettings.names[QualitySettings.GetQualityLevel()] : "" },
                { "unity", Application.unityVersion }, { "game", Application.version },
            };
            var scenes = new List<object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
                scenes.Add(SceneManager.GetSceneAt(i).name);
            Camera camera = Camera.main;
            summary["scene"] = new Dictionary<string, object>
            {
                { "active", SceneManager.GetActiveScene().name }, { "loaded", scenes },
                { "camera", camera != null ? (object)new List<object> { camera.transform.position.x, camera.transform.position.y, camera.transform.position.z } : null },
            };
            var all = new List<object>();
            var changed = new List<object>();
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in _config)
            {
                string value, def;
                try
                {
                    value = pair.Value.GetSerializedValue();
                    def = TomlTypeConverter.ConvertToString(pair.Value.DefaultValue, pair.Value.SettingType);
                }
                catch (Exception)
                {
                    continue;
                }
                var row = new Dictionary<string, object> { { "section", pair.Key.Section }, { "key", pair.Key.Key }, { "value", value }, { "default", def } };
                all.Add(row);
                if (value != def)
                    changed.Add(row);
            }
            summary["settingsChanged"] = changed;
            files["settings.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(all));
            files["log.txt"] = LogText();
        }

        private byte[] LogText()
        {
            var log = new StringBuilder();
            foreach (object line in _recentLogs?.Invoke() ?? new List<object>())
                if (line is Dictionary<string, object> d)
                    log.Append('[').Append(d["time"]).Append("] [").Append(d["level"]).Append("] [").Append(d["source"]).Append("] ").Append(d["text"]).Append('\n');
            return Encoding.UTF8.GetBytes(log.ToString());
        }

        // the screen as it is at this frame's end (call after WaitForEndOfFrame); jpeg or png
        private static byte[] Screenshot(bool jpeg)
        {
            Texture2D shot = ScreenCapture.CaptureScreenshotAsTexture();
            try
            {
                return jpeg ? shot.EncodeToJPG(88) : shot.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.Destroy(shot);
            }
        }

        // ---- the render dump

        private static readonly string[] RoomNames =
        {
            "off", "indirect", "occlusion", "light0_visibility", "specular_term", "material", "raw_reflection", "primary_hit",
            "forced_mirror", "specular_hit_parts", "reflection_threshold", "specular_path", "unfiltered", "hit_normal",
            "diffuse_colour", "painted_shadow_lines_occlusion", "directional_indirect", "lights1_3_visibility", "lights4_15_glow",
            "many_lights_specular", "card_surface", "hair_fibres",
        };

        private static readonly string[] SkinNames =
        {
            "off", "scattered", "scatter_cover", "region_mask", "transmission", "fuzz", "uv", "region_colours", "region_params", "veins",
            "smoothness", "specular", "normal", "colour", "environment", "liquid", "under_liquid", "liquid_front_light",
            "liquid_around", "liquid_back_light", "base_readout",
        };

        private IEnumerator Render(string name, List<int> roomViews, List<int> skinViews, bool textures, int settle)
        {
            var files = new Dictionary<string, byte[]>();
            var summary = new Dictionary<string, object>();
            string folder = Path.Combine(Root, name);
            float roomBefore = Shader.GetGlobalVector(RoomDebugId).x;
            ConfigEntry<int> skin = null;
            _config.TryGetEntry(new ConfigDefinition("Skin", "Debug view"), out skin);
            int skinBefore = skin != null ? skin.Value : 0;
            var taken = new List<object>();
            try
            {
                Shader.SetGlobalVector(RoomDebugId, Vector4.zero);
                if (skin != null)
                    skin.Value = 0;
                _renderProgress = "the picture";
            }
            catch (Exception e)
            {
                _lastError = name + ": " + e.Message;
            }
            for (int f = 0; f < settle; f++)
                yield return null;
            yield return new WaitForEndOfFrame();
            TryShot(files, "final.png", taken);
            int step = 0, steps = roomViews.Count + skinViews.Count;
            foreach (int view in roomViews)
            {
                if (view <= 0 || view >= RoomNames.Length)
                    continue;
                _renderProgress = "ray-traced view " + view + " (" + (++step) + " / " + steps + ")";
                Shader.SetGlobalVector(RoomDebugId, new Vector4(view, 0f, 0f, 0f));
                for (int f = 0; f < settle; f++)
                    yield return null;
                yield return new WaitForEndOfFrame();
                TryShot(files, "rt_" + view.ToString("00", Inv) + "_" + RoomNames[view] + ".png", taken);
            }
            Shader.SetGlobalVector(RoomDebugId, Vector4.zero);
            if (skin != null)
                foreach (int view in skinViews)
                {
                    if (view <= 0 || view >= SkinNames.Length)
                        continue;
                    _renderProgress = "skin view " + view + " (" + (++step) + " / " + steps + ")";
                    skin.Value = view;
                    for (int f = 0; f < settle; f++)
                        yield return null;
                    yield return new WaitForEndOfFrame();
                    TryShot(files, "skin_" + view.ToString("00", Inv) + "_" + SkinNames[view] + ".png", taken);
                }
            // the views as they were
            Shader.SetGlobalVector(RoomDebugId, new Vector4(roomBefore, 0f, 0f, 0f));
            if (skin != null)
                skin.Value = skinBefore;
            try
            {
                if (textures)
                {
                    _renderProgress = "the bridge's textures";
                    foreach (KeyValuePair<string, Texture> pair in _intermediates?.Invoke() ?? Enumerable.Empty<KeyValuePair<string, Texture>>())
                    {
                        byte[] exr = Exr(pair.Value);
                        if (exr == null)
                            continue;
                        files["tex_" + pair.Key + ".exr"] = exr;
                        taken.Add("tex_" + pair.Key + " " + pair.Value.width + "x" + pair.Value.height);
                    }
                }
                _renderProgress = "the scene record";
                string record = SceneRecord.Capture(_log, skinBefore);
                if (!string.IsNullOrEmpty(record) && File.Exists(record))
                    files["scene_record.txt"] = File.ReadAllBytes(record);
                summary["kind"] = "render";
                summary["name"] = name;
                summary["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", Inv);
                summary["framesPerView"] = settle;
                summary["taken"] = taken;
                summary["note"] = "Some debug views are upside down (docs/ARCHITECTURE.md §6). scene_record.txt ends with a render bot job " +
                                  "(tools/rtbot) that loads the same scene.";
                try { summary["metrics"] = _metrics(); }
                catch (Exception) { }
                Common(summary, files);
                files["summary.json"] = Encoding.UTF8.GetBytes(Web.Json.Write(summary));
            }
            catch (Exception e)
            {
                _lastError = name + ": " + e.Message;
                _log.LogWarning("Dumps: " + name + ": " + e);
            }
            _renderProgress = "writing";
            _writing = true;
            Save(folder, files, null, () => _renderProgress = null);
        }

        private void TryShot(Dictionary<string, byte[]> files, string file, List<object> taken)
        {
            try
            {
                files[file] = Screenshot(false);
                taken.Add(file);
            }
            catch (Exception e)
            {
                _lastError = file + ": " + e.Message;
            }
        }

        // a texture of the bridge's as it is (linear, half floats) into EXR
        private static byte[] Exr(Texture texture)
        {
            if (texture == null || texture.width <= 0 || texture.height <= 0)
                return null;
            RenderTexture rt = RenderTexture.GetTemporary(texture.width, texture.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            RenderTexture previous = RenderTexture.active;
            var read = new Texture2D(texture.width, texture.height, TextureFormat.RGBAHalf, false, true);
            try
            {
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, texture.width, texture.height), 0, 0, false);
                read.Apply(false);
                return read.EncodeToEXR(Texture2D.EXRFlags.CompressZIP);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(read);
            }
        }

        // ---- writing, the size limit, the list

        private void Save(string folder, Dictionary<string, byte[]> files, string[] copy, Action done = null)
        {
            _writing = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    foreach (KeyValuePair<string, byte[]> file in files)
                        File.WriteAllBytes(Path.Combine(folder, file.Key), file.Value);
                    foreach (string path in copy ?? new string[0])
                        CopyShared(path, Path.Combine(folder, Path.GetFileName(path)));
                    _lastDump = Path.GetFileName(folder);
                    _log.LogInfo("Dumps: " + folder + " (" + (FolderBytes(folder) / 1048576.0).ToString("0.0", Inv) + " MB)");
                    Enforce(folder);
                }
                catch (Exception e)
                {
                    _lastError = Path.GetFileName(folder) + ": " + e.Message;
                    _log.LogWarning("Dumps: writing " + folder + ": " + e.Message);
                }
                finally
                {
                    _writing = false;
                    done?.Invoke();
                }
            });
        }

        // the probe's CSV files are open for writing: read with sharing
        private static void CopyShared(string from, string to)
        {
            if (!File.Exists(from))
                return;
            using (var input = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var output = new FileStream(to, FileMode.Create, FileAccess.Write))
                input.CopyTo(output);
        }

        private static long FolderBytes(string folder)
        {
            long bytes = 0;
            foreach (string file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                try { bytes += new FileInfo(file).Length; }
                catch (Exception) { }
            return bytes;
        }

        private static bool OurFolder(string name)
        {
            return name.StartsWith("perf_", StringComparison.Ordinal) || name.StartsWith("render_", StringComparison.Ordinal) || HangFolder(name);
        }

        private static bool HangFolder(string name) => name.StartsWith("hang_", StringComparison.Ordinal);

        // oldest first until the folder is under its limit; the dump just written stays
        private void Enforce(string keep)
        {
            long limit = (long)_limitMb.Value * 1048576L;
            var dumps = Directory.GetDirectories(Root).Where(d => OurFolder(Path.GetFileName(d)))
                .Select(d => new { Path = d, Bytes = FolderBytes(d), Made = Directory.GetCreationTimeUtc(d) })
                .OrderBy(d => HangFolder(Path.GetFileName(d.Path)) ? 1 : 0).ThenBy(d => d.Made).ToList(); // 2026-12-12: a hang's dumps last
            long total = dumps.Sum(d => d.Bytes);
            foreach (var d in dumps)
            {
                if (total <= limit)
                    break;
                if (string.Equals(d.Path, keep, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    Directory.Delete(d.Path, true);
                    total -= d.Bytes;
                    _log.LogInfo("Dumps: " + Path.GetFileName(d.Path) + " removed (the folder over its " + _limitMb.Value + " MB)");
                }
                catch (Exception e)
                {
                    _log.LogWarning("Dumps: could not remove " + d.Path + ": " + e.Message);
                }
            }
        }

        // the web page's list (any thread: files only)
        internal object List()
        {
            var dumps = new List<object>();
            long total = 0;
            if (Directory.Exists(Root))
                foreach (string dir in Directory.GetDirectories(Root).Where(d => OurFolder(Path.GetFileName(d))).OrderByDescending(d => Directory.GetCreationTimeUtc(d)))
                {
                    var files = new List<object>();
                    long bytes = 0;
                    foreach (string file in Directory.GetFiles(dir).OrderBy(f => f, StringComparer.Ordinal))
                    {
                        long size = new FileInfo(file).Length;
                        bytes += size;
                        files.Add(new Dictionary<string, object> { { "name", Path.GetFileName(file) }, { "bytes", size } });
                    }
                    total += bytes;
                    string name = Path.GetFileName(dir);
                    string detail = "";
                    string summary = Path.Combine(dir, "summary.json");
                    try
                    {
                        if (File.Exists(summary) && Web.Json.Read(File.ReadAllText(summary, Encoding.UTF8)) is Dictionary<string, object> s)
                            detail = (s.TryGetValue("detail", out object v) ? v as string : null) ?? (s.TryGetValue("taken", out object tk) && tk is List<object> l ? l.Count + " pictures and textures" : "");
                    }
                    catch (Exception) { }
                    dumps.Add(new Dictionary<string, object>
                    {
                        { "name", name }, { "kind", name.StartsWith("perf_", StringComparison.Ordinal) ? "perf" : "render" },
                        { "made", Directory.GetCreationTime(dir).ToString("yyyy-MM-dd HH:mm:ss", Inv) }, { "bytes", bytes }, { "detail", detail }, { "files", files },
                    });
                }
            return new Dictionary<string, object>
            {
                { "root", Root }, { "bytes", total }, { "limitBytes", (long)_limitMb.Value * 1048576L }, { "dumps", dumps },
                { "writing", _writing }, { "render", _renderProgress }, { "pending", _pending != null ? _pending.Name : null },
                { "automatic", _auto.Value }, { "automaticSoFar", _autoCount }, { "lastTrigger", _lastTrigger }, { "lastDump", _lastDump },
                { "lastError", _lastError },
            };
        }

        private string DumpFolder(string name)
        {
            if (string.IsNullOrEmpty(name) || !OurFolder(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
                return null;
            string path = Path.Combine(Root, name);
            return Directory.Exists(path) ? path : null;
        }

        internal object Delete(string name)
        {
            string path = DumpFolder(name);
            if (path == null)
                return Result(false, "no dump " + name);
            Directory.Delete(path, true);
            _log.LogInfo("Dumps: " + name + " removed (web page)");
            return Result(true, name);
        }

        internal object Open(string name)
        {
            string path = string.IsNullOrEmpty(name) ? Root : DumpFolder(name);
            if (path == null)
                return Result(false, "no dump " + name);
            Directory.CreateDirectory(path);
            System.Diagnostics.Process.Start("explorer.exe", "\"" + path + "\"");
            return Result(true, path);
        }

        // one file of a dump for the page (its name only: no paths)
        internal byte[] ReadFile(string name, string file, out string type)
        {
            type = null;
            string folder = DumpFolder(name);
            if (folder == null || string.IsNullOrEmpty(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || file.Contains(".."))
                return null;
            string path = Path.Combine(folder, file);
            if (!File.Exists(path))
                return null;
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".jpg": type = "image/jpeg"; break;
                case ".png": type = "image/png"; break;
                case ".json": type = "application/json; charset=utf-8"; break;
                case ".txt": case ".csv": case ".jsonl": type = "text/plain; charset=utf-8"; break;
                default: type = "application/octet-stream"; break;
            }
            return File.ReadAllBytes(path);
        }
    }
}
