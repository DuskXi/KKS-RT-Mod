// KKS RT Bridge, the liquid line: the dry traces a liquid leaves (the wetness atlas' residue channel, micrometres of dry
// matter) kept by character across scenes (2026-12-14: the dry traces last the whole free H or the game's H, she
// still carries them after the H, until the game's day changes).
//
// The atlas lives in the native side's device, its rectangles by renderer instance: a scene's load (into and out of an H
// scene the bridge restarts) loses all of it. Here: every few seconds each character renderer's rectangle is copied to a
// small target and read back asynchronously (no wait on the main thread); what would be left dry - the residue and the
// turbid film's solids, as if it had dried meanwhile - is kept under the character's card, the renderer's and its mesh's
// names. A renderer of the same names met later (another scene, the atlas made anew) gets its trace back: rows of runs,
// each a DepositSurface request with a negative clear film (the native side then adds the turbid value to the residue
// alone). Cleared when the game's day changes (ActionScene.Cycle.nowWeek) and at the title.
using System;
using System.Collections.Generic;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace KKSRTBridge.Liquid
{
    internal sealed partial class LiquidSystem
    {
        private sealed class DryTrace
        {
            public int W, H;
            public float[] Um; // dry matter, micrometres (row 0 first, as read back)
            public float[] Shown; // as written back: Um through a 3 x 3 binomial filter (below)
            public float[] Base; // of it, what the films and the residue make (never less on a later read, below)
            public float Most;
        }

        // one renderer's trace being written back: its rows from Row on
        private sealed class TraceRestore
        {
            public int Renderer;
            public DryTrace Trace;
            public int Row, Column;
        }

        private static readonly Dictionary<string, DryTrace> Traces = new Dictionary<string, DryTrace>();
        private static string _traceDay = "";
        private readonly HashSet<int> _traceSeen = new HashSet<int>();      // renderers looked up in the store this scene
        private readonly HashSet<int> _traceWaiting = new HashSet<int>();   // their trace not written back whole yet (not read meanwhile)
        private readonly List<TraceRestore> _traceRestores = new List<TraceRestore>();
        private readonly Dictionary<int, int> _rectIndex = new Dictionary<int, int>();
        private float _nextTraceRead, _nextTraceDay, _nextTraceScan;
        private int _traceReads, _traceLogged;
        private float _traceStaysUm = 400f;
        private readonly float[] _typeSolids = new float[32], _typeStaysUm = new float[32];
        private float _traceSolids = 0.055f; // the turbid liquid's non-volatile part (PushRules: the pack's)
        private ActionScene _traceAction;
        private IntPtr _traceAtlas;
        private int _traceGeneration;
        private int _traceMissLogged;
        private int _traceDoneLogged;
        private static int _traceEpoch;
        // bot / tests: "1" reads the traces now and logs them, "2" forgets every trace
        internal static int TraceCommand;

        private static string TraceKey(ChaControl c, Renderer r)
        {
            string card = "", name = "";
            try
            {
                card = c.chaFile != null ? c.chaFile.charaFileName ?? "" : "";
                name = c.fileParam != null ? c.fileParam.fullname ?? "" : "";
            }
            catch (Exception)
            {
            }
            // which of her renderers of that name, in the hierarchy's order (two hair parts of one name were one trace). Not
            // where it hangs nor its mesh: her body's trace from the H was not found on her in the main game's scene by
            // those (renders 20261214_090029: the hair's was)
            int which = 0;
            KeyScratch.Clear();
            c.GetComponentsInChildren(true, KeyScratch);
            foreach (Renderer o in KeyScratch)
            {
                if (o == r)
                    break;
                if (o != null && o.name == r.name)
                    which++;
            }
            return c.sex + "|" + (name != "" ? name : card) + "|" + r.name + "|" + which;
        }
        private static readonly List<Renderer> KeyScratch = new List<Renderer>();

        // each frame (Commit, after UpdateAtlas)
        private void UpdateTraces(ChaControl[] characters)
        {
            if (Time.unscaledTime >= _nextTraceDay)
            {
                _nextTraceDay = Time.unscaledTime + 2f;
                CheckTraceDay();
            }
            if (TraceCommand == 2)
            {
                TraceCommand = 0;
                _log.LogInfo("Liquid: " + Traces.Count + " dry traces forgotten (asked)");
                Traces.Clear();
            }
            if (characters == null)
                return;
            // another atlas (the native side started anew - twice on the way into an H scene -, or made it again after
            // letting it go): empty, whatever was written into the last one. Every renderer's trace once more
            IntPtr atlas = _atlasTexture != null ? _atlasView : IntPtr.Zero;
            // (or packed again: its generation - a rectangle laid anew lost what was written)
            if (atlas != _traceAtlas || _atlasGeneration != _traceGeneration)
            {
                _traceAtlas = atlas;
                _traceGeneration = _atlasGeneration;
                if (atlas != IntPtr.Zero && Traces.Count > 0)
                {
                    _traceSeen.Clear();
                    _traceWaiting.Clear();
                    _traceRestores.Clear();
                    _nextTraceScan = 0f;
                    _nextTraceRead = Time.unscaledTime + 5f;
                }
            }
            RestoreTraces(characters);
            PumpTraces();
            bool asked = TraceCommand == 1;
            if (_atlasTexture == null || (!asked && Time.unscaledTime < _nextTraceRead) || !SystemInfo.supportsAsyncGPUReadback)
                return;
            TraceCommand = 0;
            _nextTraceRead = Time.unscaledTime + 5f;
            ReadTraces(characters, asked);
        }

        // (2026-12-15, a live test: stutter with liquid on her; measured, a frame of 0.9 s every 5 s for as long as
        // any liquid was there - renders kksr 20261215_191633) Every 5 s every renderer's rectangle was read in one frame
        // and each answer worked through on the main thread - a million texels a body, nine neighbours each, twice. Now
        // one rectangle is asked for a frame, and its answer is worked through on a pool thread: the main thread copies
        // the answer and, when the work is done, keeps the trace
        private struct TraceAsk
        {
            public ChaControl Character;
            public Renderer Renderer;
        }
        private sealed class TraceDone
        {
            public string Key, Line;
            public DryTrace Trace;
            public int Epoch;
            public bool Log;
        }
        private readonly Queue<TraceAsk> _traceAsks = new Queue<TraceAsk>();
        private readonly Queue<TraceDone> _traceDone = new Queue<TraceDone>(); // (locked: filled by the pool's threads)
        private bool _traceAsksLog;
        private int _traceAsked, _traceAnswers;

        private void PumpTraces()
        {
            // what the pool finished: kept here, on the main thread (asked the day before: not this day's)
            while (true)
            {
                TraceDone done;
                lock (_traceDone)
                {
                    if (_traceDone.Count == 0)
                        break;
                    done = _traceDone.Dequeue();
                }
                _traceAnswers++;
                if (done.Epoch != _traceEpoch)
                    continue;
                if (done.Trace != null)
                    Traces[done.Key] = done.Trace;
                if (done.Line != null && (done.Log || _traceLogged < 40))
                {
                    _traceLogged++;
                    _log.LogInfo(done.Line + " (" + Traces.Count + " kept)");
                }
            }
            if (_traceAsks.Count == 0 || _atlasTexture == null)
                return;
            int n = LiquidNative.RTB_LiquidGetRects(_rectIds, _rectSt, _rectUv, _rectIds.Length);
            n = Math.Min(n, _rectIds.Length);
            _rectIndex.Clear();
            for (int i = 0; i < n; i++)
                _rectIndex[_rectIds[i]] = i;
            // one rectangle a frame (those without one cost nothing: passed over)
            while (_traceAsks.Count > 0)
            {
                TraceAsk ask = _traceAsks.Dequeue();
                if (ask.Character != null && ask.Renderer != null && AskTrace(ask.Character, ask.Renderer, _traceAsksLog))
                {
                    _traceAsked++;
                    break;
                }
            }
            if (_traceAsks.Count == 0)
            {
                _traceReads++;
                // (the first rounds say so: that the reads still run is seen in a log)
                if (_traceAsksLog || _traceReads <= 3)
                    _log.LogInfo("Liquid: dry traces: round " + _traceReads + ", " + _traceAnswers + " answers worked through so far; " + _traceAsked + " rectangles asked for (" + Traces.Count + " traces kept)");
            }
        }

        // the game's day: another one, or the title - the traces go
        private void CheckTraceDay()
        {
            string day = _traceDay;
            try
            {
                if (SceneManager.GetActiveScene().name == "Title")
                    day = "title";
                else
                {
                    if (_traceAction == null)
                        _traceAction = UnityEngine.Object.FindObjectOfType<ActionScene>();
                    if (_traceAction != null && _traceAction.Cycle != null)
                        day = _traceAction.Cycle.nowWeek.ToString();
                }
            }
            catch (Exception)
            {
            }
            if (day == _traceDay)
                return;
            if (_traceDay != "" && Traces.Count > 0)
            {
                _log.LogInfo("Liquid: the day changed (" + _traceDay + " -> " + day + "): " + Traces.Count + " dry traces forgotten");
                Traces.Clear();
                _traceRestores.Clear();
                _traceWaiting.Clear();
                _traceEpoch++;
                // and what is on the surfaces now (films, soaked, residue): a character still standing there from the day
                // before would have its residue read and kept again
                try { LiquidNative.RTB_LiquidReset(); } catch (Exception) { }
                _nextTraceRead = Time.unscaledTime + 5f;
            }
            _traceDay = day;
        }

        private void ReadTraces(ChaControl[] characters, bool log)
        {
            // (a round still being asked for: it goes on; the next one starts when it is through)
            if (_traceAsks.Count > 0)
                return;
            _traceAsksLog = log;
            _traceAsked = 0;
            foreach (ChaControl c in characters)
            {
                if (c == null)
                    continue;
                _rendererScratch.Clear();
                c.GetComponentsInChildren(true, _rendererScratch);
                foreach (Renderer r in _rendererScratch)
                    if (r != null)
                        _traceAsks.Enqueue(new TraceAsk { Character = c, Renderer = r });
            }
        }

        // one renderer's rectangle asked for (false: it has none, or its trace is still being written back)
        private bool AskTrace(ChaControl c, Renderer r, bool log)
        {
            if (!_rectIndex.TryGetValue(r.GetInstanceID(), out int i) || _traceWaiting.Contains(r.GetInstanceID()))
                return false;
            float atlasW = _atlasTexture.width, atlasH = _atlasTexture.height;
            bool coded = _atlasTexture.format != TextureFormat.RGBAHalf;
            float solids = _traceSolids;
            float stays = _traceStaysUm;
            Vector2 scale = new Vector2(_rectSt[i * 4], _rectSt[i * 4 + 1]), offset = new Vector2(_rectSt[i * 4 + 2], _rectSt[i * 4 + 3]);
            int pw = Mathf.RoundToInt(scale.x * atlasW), ph = Mathf.RoundToInt(scale.y * atlasH);
            if (pw < 4 || ph < 4)
                return false;
            // at most 1024 a side, a whole number of the rectangle's texels a cell (written back as texel blocks)
            int d = 1;
            while (Math.Max(pw, ph) / d > 1024)
                d *= 2;
            int w = Math.Max(pw / d, 1), h = Math.Max(ph / d, 1);
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            rt.filterMode = FilterMode.Point;
            FilterMode was = _atlasTexture.filterMode;
            _atlasTexture.filterMode = coded ? FilterMode.Point : FilterMode.Bilinear; // (a code does not blend)
            Graphics.Blit(_atlasTexture, rt, scale, offset);
            _atlasTexture.filterMode = was;
            string key = TraceKey(c, r);
            string shown = r.name;
            int epoch = _traceEpoch;
            // the network's liquid lying on it (the types texture's b: its layer in steps of 20 um, a: fresh), asked
            // first - its answer is there when the films' comes
            byte[][] lain = new byte[1][];
            if (_atlasTypesTexture != null && _atlasTypesTexture.format == TextureFormat.RGBA32)
            {
                RenderTexture lt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                lt.filterMode = FilterMode.Point;
                FilterMode wasT = _atlasTypesTexture.filterMode;
                _atlasTypesTexture.filterMode = FilterMode.Point;
                Graphics.Blit(_atlasTypesTexture, lt, scale, offset);
                _atlasTypesTexture.filterMode = wasT;
                AsyncGPUReadback.Request(lt, 0, TextureFormat.RGBA32, request =>
                {
                    try
                    {
                        if (!request.hasError)
                            lain[0] = request.GetData<byte>().ToArray();
                    }
                    catch (Exception)
                    {
                    }
                    RenderTexture.ReleaseTemporary(lt);
                });
            }
            AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBAFloat, request =>
            {
                try
                {
                    if (!request.hasError && epoch == _traceEpoch) // (asked the day before: not this day's)
                        TraceArrived(key, shown, w, h, request.GetData<float>(), lain[0], coded, solids, stays, log);
                }
                catch (Exception e)
                {
                    _log.LogWarning("Liquid: a dry trace's read failed: " + e.Message);
                }
                RenderTexture.ReleaseTemporary(rt);
            });
            return true;
        }

        // on the main thread: the answer copied, the trace kept so far taken, the work handed to the pool
        private void TraceArrived(string key, string shown, int w, int h, NativeArray<float> answer, byte[] lain, bool coded, float solids, float stays, bool log)
        {
            if (answer.Length < w * h * 4)
                return;
            var data = new float[w * h * 4];
            NativeArray<float>.Copy(answer, data, data.Length);
            Traces.TryGetValue(key, out DryTrace kept);
            if (kept != null && kept.Base == null)
                kept = null;
            int epoch = _traceEpoch;
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    TraceWork(key, shown, w, h, data, lain, coded, solids, stays, log, kept, epoch);
                }
                catch (Exception e)
                {
                    lock (_traceDone)
                        _traceDone.Enqueue(new TraceDone { Key = key, Epoch = epoch, Log = true, Line = "Liquid: a dry trace's work failed: " + e.Message });
                }
            });
        }

        // on a pool thread: nothing of Unity's, nothing shared but what it was handed (the kept trace's arrays are never
        // written after they are made; the types' solids are set with the packs)
        private void TraceWork(string key, string shown, int w, int h, float[] data, byte[] lain, bool coded, float solids, float stays, bool log, DryTrace kept, int epoch)
        {
            var um = new float[w * h];
            float most = 0f;
            double sum = 0.0;
            // the lying liquid's layer: the reports' footprints leave single cells out (a layer is whole): each cell the most
            // of itself and its eight neighbours
            byte[] layer = null;
            if (lain != null && lain.Length >= w * h * 4)
            {
                layer = new byte[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        byte m = 0;
                        for (int oy = -1; oy <= 1; oy++)
                            for (int ox = -1; ox <= 1; ox++)
                            {
                                int qx = x + ox, qy = y + oy;
                                if (qx < 0 || qy < 0 || qx >= w || qy >= h)
                                    continue;
                                int q = (qy * w + qx) * 4;
                                if (lain[q + 3] > 0 && lain[q + 2] > m)
                                    m = lain[q + 2];
                            }
                        layer[y * w + x] = m;
                    }
            }
            // What is dry or drying on her does not go within the day: a read is never less than the trace kept (its films'
            // and residue's part). The atlas does lose it - packed again in the main game's scene, her body's rectangle came
            // out empty after her trace was written back whole (renders 20261214_095411), and a read of that would have been
            // her trace from then on. The lying liquid's part is this read's alone (liquid that ran off left its film)
            // a check's own look at the atlas: KKS_LIQUID_ATLAS_DUMP names a directory, each rectangle read goes there as
            // little-endian floats (rgba as stored; the name carries its size and whether the films are coded)
            string dumpTo = Environment.GetEnvironmentVariable("KKS_LIQUID_ATLAS_DUMP");
            if (!string.IsNullOrEmpty(dumpTo))
            {
                try
                {
                    var bytes = new byte[w * h * 16];
                    Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
                    string safe = shown;
                    foreach (char ch in System.IO.Path.GetInvalidFileNameChars())
                        safe = safe.Replace(ch, '_');
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(dumpTo, safe + "_" + w + "x" + h + (coded ? "_coded" : "_plain") + ".f32"), bytes);
                }
                catch (Exception e)
                {
                    if (_traceLogged < 40)
                        _log.LogWarning("Liquid: atlas dump to " + dumpTo + " failed: " + e.Message);
                }
            }
            var baseUm = new float[w * h];
            float mostSoaked = 0f, mostFilm = 0f;
            for (int i = 0; i < w * h; i++)
            {
                float film = data[i * 4 + 1], dry = data[i * 4 + 3];
                if (coded)
                {
                    film = Mathf.Pow(2f, 10f * film) - 1f;
                    dry = Mathf.Pow(2f, 10f * dry) - 1f;
                }
                // (of a film thicker than its yield stress holds - on cloth they stand to 2 mm - the rest runs off or soaks
                // in before it dries, as of a lying layer below)
                // the texel's turbid liquid's own solids and yield stress (the types texture's g: its type + 1)
                float solidsHere = solids, staysHere = stays;
                if (lain != null && lain.Length >= w * h * 4)
                {
                    int type = lain[i * 4 + 1] - 1;
                    if (type >= 0 && type < _typeSolids.Length && _typeSolids[type] > 0f)
                    {
                        solidsHere = _typeSolids[type];
                        staysHere = _typeStaysUm[type];
                    }
                }
                // (what the atlas holds of the trace written back is the filtered one: not this read's own)
                int keptAt = kept != null ? Math.Min(i / w * kept.H / h, kept.H - 1) * kept.W + Math.Min(i % w * kept.W / w, kept.W - 1) : 0;
                if (kept != null && kept.Shown != null)
                    dry = Mathf.Max(dry - kept.Shown[keptAt], 0f);
                float v = dry + Mathf.Min(film, staysHere) * solidsHere;
                // the clear film's dissolved solids (its own liquid's: the types texture's r; water where it names none)
                float clear = data[i * 4];
                if (coded)
                    clear = Mathf.Pow(2f, 10f * clear) - 1f;
                if (clear > 0f && !float.IsInfinity(clear))
                {
                    int clearType = lain != null && lain.Length >= w * h * 4 ? Math.Max(lain[i * 4] - 1, 0) : 0;
                    // (of a clear film only what stays when the rest has run off: 50 um, an estimate of a drained film on skin -
                    // water stood 5 mm deep between her breasts and was read as 86 um of salt, renders 20261214_211224)
                    v += Mathf.Min(clear, 50f) * (clearType < _typeSolids.Length ? _typeSolids[clearType] : 0f);
                }
                float soakedHere = data[i * 4 + 2];
                if (soakedHere > mostSoaked && !float.IsInfinity(soakedHere))
                    mostSoaked = soakedHere;
                if (film > mostFilm && !float.IsInfinity(film))
                    mostFilm = film;
                if (!(v > 0.02f) || float.IsInfinity(v))
                    v = 0f;
                // (12-14: the thick liquid under her breast left no trace) and the network's liquid lying there
                // now: what it would leave dried where it lies
                // Of a layer thicker than its yield stress holds, the rest runs off before it dries: 5 mm lying on her dress
                // came back as a white crust of 280 um a scene later (renders 20261214_100351, "2.734 mL dry traces")
                if (layer != null)
                    // the film and the layer over it together hold what the yield stress holds, once (each counted to it
                    // was two levels, 21.9 and 43.8 um, texel by texel: white bars along her belt's stretched texels,
                    // renders 20261214_105014)
                    v += Mathf.Max(Mathf.Min(layer[i] * 20f, stays - Mathf.Min(film, stays)), 0f) * solids;
                if (!(v > 0.02f) || float.IsInfinity(v)) // (NaN too)
                    v = 0f;
                if (kept != null)
                    v = Mathf.Max(v, kept.Base[keptAt]);
                um[i] = baseUm[i] = Mathf.Min(v, 2000f);
                most = Mathf.Max(most, um[i]);
                sum += um[i];
            }
            if (most <= 0f)
            {
                // nothing on it now: a trace kept from before stays only while it is still being written back
                lock (_traceDone)
                    _traceDone.Enqueue(new TraceDone { Key = key, Epoch = epoch }); // (counted: an answer worked through)
                return;
            }
            // Written back through a 3 x 3 binomial filter: a trace is a texel of the garment's rectangle at the finest (5 mm
            // on her belt), and its cells came back as white squares with cut corners (renders 20261214_113041)
            var soft = new float[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    float a = 0f;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = Math.Min(Math.Max(x + dx, 0), w - 1), yy = Math.Min(Math.Max(y + dy, 0), h - 1);
                            a += um[yy * w + xx] * ((dx == 0 ? 2f : 1f) * (dy == 0 ? 2f : 1f) / 16f);
                        }
                    soft[y * w + x] = a > 0.02f ? a : 0f;
                }
            var done = new TraceDone
            {
                Key = key, Epoch = epoch, Log = log,
                Trace = new DryTrace { W = w, H = h, Um = um, Shown = soft, Base = baseUm, Most = most },
                Line = "Liquid: dry trace kept: " + shown + " " + w + "x" + h + ", most " + most.ToString("0.0") + " um, mean " +
                       (sum / (w * h)).ToString("0.000") + " um; the atlas there: film to " + mostFilm.ToString("0") + " um, soaked to " +
                       mostSoaked.ToString("0.00") + " of its capacity",
            };
            lock (_traceDone)
                _traceDone.Enqueue(done);
        }

        // renderers met for the first time this scene: their trace from the store, written back a few hundred runs a frame
        private void RestoreTraces(ChaControl[] characters)
        {
            // (met with no trace kept: not written to later - its own trace, read in this scene, is on it already)
            if (Time.unscaledTime >= _nextTraceScan && _traceSeen.Count < 8192)
            {
                _nextTraceScan = Time.unscaledTime + 1f;
                foreach (ChaControl c in characters)
                {
                    if (c == null)
                        continue;
                    _rendererScratch.Clear();
                    c.GetComponentsInChildren(true, _rendererScratch);
                    foreach (Renderer r in _rendererScratch)
                    {
                        if (r == null || !_traceSeen.Add(r.GetInstanceID()))
                            continue;
                        if (!Traces.TryGetValue(TraceKey(c, r), out DryTrace t) || t.Most <= 0f)
                        {
                            if (Traces.Count > 0 && _traceMissLogged < 6 && r.name.StartsWith("o_body"))
                            {
                                _traceMissLogged++;
                                string first = "";
                                foreach (string k in Traces.Keys) { first = k; break; }
                                _log.LogInfo("Liquid: no dry trace kept for " + TraceKey(c, r) + " (" + Traces.Count + " kept, e.g. " + first + ")");
                            }
                            continue;
                        }
                        _renderersById[r.GetInstanceID()] = r;
                        _traceRestores.Add(new TraceRestore { Renderer = r.GetInstanceID(), Trace = t });
                        _traceWaiting.Add(r.GetInstanceID());
                        _log.LogInfo("Liquid: dry trace written back: " + r.name + " " + t.W + "x" + t.H + ", most " + t.Most.ToString("0.0") + " um");
                    }
                }
            }
            int budget = 2048; // (384: her body's trace with the lying liquid's part was a band of it after 14 s)
            while (_traceRestores.Count > 0 && budget > 0)
            {
                TraceRestore job = _traceRestores[0];
                DryTrace t = job.Trace;
                bool full = false;
                while (job.Row < t.H && budget > 0 && !full)
                {
                    int x = job.Column;
                    // a run: cells within a quarter of its first one's value, written as their mean
                    while (x < t.W && !(t.Shown[job.Row * t.W + x] > 0f))
                        x++;
                    if (x >= t.W)
                    {
                        job.Row++;
                        job.Column = 0;
                        continue;
                    }
                    float first = t.Shown[job.Row * t.W + x], sum = 0f;
                    int end = x;
                    while (end < t.W && t.Shown[job.Row * t.W + end] > 0f && Mathf.Abs(t.Shown[job.Row * t.W + end] - first) <= 0.25f * first)
                        sum += t.Shown[job.Row * t.W + end++];
                    // (a quarter and a half texel in: the native side cuts the rectangle's texels off downwards)
                    float u0 = (x + 0.25f / 16f) / t.W, u1 = (end + 0.5f / 16f) / t.W;
                    float v0 = (job.Row + 0.25f / 16f) / t.H, v1 = (job.Row + 1 + 0.5f / 16f) / t.H;
                    if (LiquidNative.RTB_LiquidDepositSurface(job.Renderer, u0, v0, u1, v1, -1f, sum / (end - x)) != 0)
                    {
                        full = true; // the native side's queue is full: on from here next frame
                        break;
                    }
                    budget--;
                    job.Column = end;
                }
                if (full)
                    break;
                if (job.Row >= t.H)
                {
                    _traceRestores.RemoveAt(0);
                    _traceWaiting.Remove(job.Renderer);
                    if (_traceDoneLogged++ < 12)
                        _log.LogInfo("Liquid: dry trace written back whole: " + t.W + "x" + t.H + " (" + _traceRestores.Count + " more waiting)");
                }
            }
        }

        // a scene's load (SceneLoading): the renderers are other ones after it
        private void TracesSceneLoading()
        {
            _traceSeen.Clear();
            _traceWaiting.Clear();
            _traceRestores.Clear();
            _traceAction = null;
            _nextTraceRead = 0f;
            _nextTraceScan = 0f;
        }
    }
}
