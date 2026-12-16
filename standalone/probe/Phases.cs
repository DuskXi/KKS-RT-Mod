// KKSR Probe: where a frame's main thread goes, by Unity's own phases (2026-12-12, WP9 9E: a load's time had to add up before
// anything is replaced). A mark is put in front of every system of the player loop's second level; the time from one mark to the
// next belongs to the system between them (its native part and every script in it). Read-only: the systems stay as they are, in
// their order. Read and reset with the dump section "timing", beside the methods' times (Timers.cs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.LowLevel;

namespace KKSR.Probe
{
    internal static class Phases
    {
        private struct Mark
        {
        }

        private static readonly List<string> Names = new List<string>();
        private static long[] _ticks = new long[0], _max = new long[0];
        private static int _current = -1;
        private static long _since, _frames, _from, _longest;
        private static readonly long[] FrameOver = new long[4]; // frames over 50, 100, 250, 1000 ms
        private static long _frameStart;
        // each frame since the last reset: when it began (ms), how long, its three longest systems, the game's own "now loading"
        private static long[] _before = new long[0];
        private static readonly List<object> Trace = new List<object>();
        private const int TraceMax = 4000;

        internal static void Install(ManualLogSource log)
        {
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                for (int p = 0; p < root.subSystemList.Length; p++)
                {
                    PlayerLoopSystem phase = root.subSystemList[p];
                    if (phase.subSystemList == null)
                        continue;
                    var with = new List<PlayerLoopSystem>();
                    foreach (PlayerLoopSystem s in phase.subSystemList)
                    {
                        int id = Names.Count;
                        Names.Add((phase.type != null ? phase.type.Name : "?") + "." + (s.type != null ? s.type.Name : "?"));
                        with.Add(new PlayerLoopSystem { type = typeof(Mark), updateDelegate = () => Enter(id) });
                        with.Add(s);
                    }
                    phase.subSystemList = with.ToArray();
                    root.subSystemList[p] = phase;
                }
                _ticks = new long[Names.Count];
                _max = new long[Names.Count];
                _before = new long[Names.Count];
                _from = Stopwatch.GetTimestamp();
                PlayerLoop.SetPlayerLoop(root);
                Camera.onPreCull += c => Cam(c, 0);
                Camera.onPreRender += c => Cam(c, 1);
                Camera.onPostRender += c => Cam(c, 2);
                log.LogInfo("KKSR Probe: main thread by phase, " + Names.Count + " systems");
            }
            catch (Exception e)
            {
                log.LogWarning("KKSR Probe: the player loop not marked: " + e.Message);
            }
        }

        private static void Enter(int id)
        {
            long now = Stopwatch.GetTimestamp();
            if (_current >= 0)
            {
                long took = now - _since;
                _ticks[_current] += took;
                if (took > _max[_current])
                    _max[_current] = took;
            }
            if (id == 0)
            {
                if (_frameStart != 0)
                {
                    long frame = now - _frameStart;
                    _frames++;
                    _longest = Math.Max(_longest, frame);
                    double ms = frame * 1000.0 / Stopwatch.Frequency;
                    if (Trace.Count < TraceMax && _frameStart >= _from)
                    {
                        var top = new[] { -1, -1, -1 };
                        for (int i = 0; i < _ticks.Length; i++)
                        {
                            long d = _ticks[i] - _before[i];
                            for (int k = 0; k < 3; k++)
                                if (top[k] < 0 || d > _ticks[top[k]] - _before[top[k]])
                                {
                                    for (int m = 2; m > k; m--)
                                        top[m] = top[m - 1];
                                    top[k] = i;
                                    break;
                                }
                        }
                        bool loading = false;
                        try { loading = Manager.Scene.IsNowLoading; } catch (Exception) { }
                        Trace.Add(new List<object> { Ms(_frameStart - _from), Math.Round(ms, 1), loading ? 1 : 0,
                                                     string.Join("; ", top.Where(i => _ticks[i] > _before[i]).Select(i => Names[i] + " " + Ms(_ticks[i] - _before[i])).ToArray()) });
                    }
                    Array.Copy(_ticks, _before, _ticks.Length);
                    if (ms > 50) FrameOver[0]++;
                    if (ms > 100) FrameOver[1]++;
                    if (ms > 250) FrameOver[2]++;
                    if (ms > 1000) FrameOver[3]++;
                }
                _frameStart = now;
            }
            _current = id;
            _since = now;
        }

        // 2026-12-12 (WP9 9E): the rendering phase by camera - from its onPreCull to its onPreRender (the scripts' pre-cull work and
        // the culling), and from there to its onPostRender (the drawing: shaders made at their first draw, textures sent). A camera
        // rendered inside another (a probe's) counts in both. Each longest one with the moment it happened
        private sealed class CameraTime
        {
            internal int Calls;
            internal long Cull, Render, MaxCull, MaxRender, MaxCullAt, MaxRenderAt, T0, T1;
        }

        private static readonly Dictionary<string, CameraTime> Cameras = new Dictionary<string, CameraTime>();

        private static void Cam(Camera camera, int step)
        {
            if (camera == null)
                return;
            string name = camera.name;
            if (!Cameras.TryGetValue(name, out CameraTime t))
                Cameras[name] = t = new CameraTime();
            long now = Stopwatch.GetTimestamp();
            if (step == 0)
            {
                t.T0 = now;
                t.T1 = 0;
            }
            else if (step == 1 && t.T0 != 0)
            {
                t.T1 = now;
                t.Cull += now - t.T0;
                if (now - t.T0 > t.MaxCull)
                {
                    t.MaxCull = now - t.T0;
                    t.MaxCullAt = t.T0;
                }
            }
            else if (step == 2 && t.T1 != 0)
            {
                t.Calls++;
                t.Render += now - t.T1;
                if (now - t.T1 > t.MaxRender)
                {
                    t.MaxRender = now - t.T1;
                    t.MaxRenderAt = t.T1;
                }
                t.T0 = t.T1 = 0;
            }
        }

        private static double Ms(long ticks) => Math.Round(ticks * 1000.0 / Stopwatch.Frequency, 1);

        internal static JObj Snapshot(bool reset)
        {
            long now = Stopwatch.GetTimestamp();
            var rows = Enumerable.Range(0, Names.Count).Where(i => _ticks[i] > 0).OrderByDescending(i => _ticks[i])
                                 .Select(i => (object)new JObj { { "system", Names[i] }, { "ms", Ms(_ticks[i]) }, { "maxMs", Ms(_max[i]) } }).ToList();
            var result = new JObj
            {
                { "seconds", Math.Round((now - _from) / (double)Stopwatch.Frequency, 2) }, { "frames", _frames }, { "longestMs", Ms(_longest) },
                { "framesOver50_100_250_1000ms", FrameOver.Select(x => (object)x).ToList() }, { "systems", rows }, { "trace", Trace.ToList() },
                { "cameras", Cameras.OrderByDescending(k => k.Value.Cull + k.Value.Render).Select(k => (object)new JObj
                    {
                        { "camera", k.Key }, { "calls", k.Value.Calls }, { "cullMs", Ms(k.Value.Cull) }, { "renderMs", Ms(k.Value.Render) },
                        { "maxCullMs", Ms(k.Value.MaxCull) }, { "maxCullAt", Ms(k.Value.MaxCullAt - _from) },
                        { "maxRenderMs", Ms(k.Value.MaxRender) }, { "maxRenderAt", Ms(k.Value.MaxRenderAt - _from) },
                    }).ToList() },
            };
            if (reset)
            {
                Array.Clear(_ticks, 0, _ticks.Length);
                Array.Clear(_max, 0, _max.Length);
                Array.Clear(_before, 0, _before.Length);
                Trace.Clear();
                Cameras.Clear();
                Array.Clear(FrameOver, 0, FrameOver.Length);
                _frames = _longest = 0;
                _from = now;
            }
            return result;
        }
    }
}
