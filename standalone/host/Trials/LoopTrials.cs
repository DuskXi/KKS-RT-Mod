// KKSR Host, WP9 trials T1 and T2 (docs/standalone/控制反转规划.md 8.2). Commands on the host channel (HostCommands.cs):
//
//   playerLoop                                  the engine's main loop as it is now: every phase and its subsystems, by name
//   noRender {frames, remove: [names], baseline} T1: the main loop with the named subsystems taken out (matched by the
//                                               subsystem type's name, anywhere in the tree) for that many frames, then put
//                                               back exactly as it was. Per-frame times with and without (baseline: the same
//                                               number of frames first, untouched)
//   clock {frames, captureFramerate}            T2: what each clock reads per frame (Time.time / deltaTime / unscaledTime /
//                                               unscaledDeltaTime / realtimeSinceStartup) at that capture rate (0: off), then
//                                               the capture rate put back
//
// Nothing here changes a setting for longer than the command runs.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.LowLevel;

namespace KKSR.Host
{
    internal static class LoopTrials
    {
        internal static void Register()
        {
            HostCommands.Register("playerLoop", PlayerLoopTree);
            HostCommands.Register("noRender", NoRender);
            HostCommands.Register("clock", Clock);
        }

        private static string NameOf(PlayerLoopSystem s) => s.type != null ? s.type.Name : "(unnamed)";

        private static IEnumerator PlayerLoopTree(Dictionary<string, object> request, JObj result)
        {
            PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
            var phases = new List<object>();
            foreach (PlayerLoopSystem phase in root.subSystemList ?? new PlayerLoopSystem[0])
                phases.Add(new JObj
                {
                    { "phase", NameOf(phase) },
                    { "systems", (phase.subSystemList ?? new PlayerLoopSystem[0]).Select(s => (object)NameOf(s)).ToList() },
                });
            result["phases"] = phases;
            yield break;
        }

        // the loop with every subsystem whose type name is in `remove` left out (recursively); `found` collects what matched
        private static PlayerLoopSystem Without(PlayerLoopSystem system, HashSet<string> remove, List<string> found, string path)
        {
            if (system.subSystemList == null)
                return system;
            var kept = new List<PlayerLoopSystem>();
            foreach (PlayerLoopSystem sub in system.subSystemList)
            {
                string name = NameOf(sub);
                if (remove.Contains(name))
                {
                    found.Add(path + name);
                    continue;
                }
                kept.Add(Without(sub, remove, found, path + name + "/"));
            }
            system.subSystemList = kept.ToArray();
            return system;
        }

        private static IEnumerator Frames(int n, List<float> ms)
        {
            float last = Time.realtimeSinceStartup;
            for (int i = 0; i < n; i++)
            {
                yield return null;
                float now = Time.realtimeSinceStartup;
                ms.Add((now - last) * 1000f);
                last = now;
            }
        }

        private static JObj Stats(List<float> ms, int frameFrom, int frameTo)
        {
            if (ms.Count == 0)
                return new JObj { { "frames", 0 } };
            var sorted = ms.OrderBy(x => x).ToList();
            return new JObj
            {
                { "frames", ms.Count }, { "frameCountAdvanced", frameTo - frameFrom },
                { "msMean", Math.Round(ms.Average(), 2) }, { "msMedian", Math.Round(sorted[sorted.Count / 2], 2) },
                { "msMax", Math.Round(sorted[sorted.Count - 1], 2) }, { "msTotal", Math.Round(ms.Sum(), 1) },
            };
        }

        private static IEnumerator NoRender(Dictionary<string, object> request, JObj result)
        {
            int frames = HostCommands.Int(request, "frames", 120);
            var remove = new HashSet<string>(HostCommands.Strings(request, "remove"));
            if (remove.Count == 0)
                remove.Add("FinishFrameRendering");
            bool baseline = !request.TryGetValue("baseline", out object b) || !(b is bool bb) || bb;
            if (baseline)
            {
                var before = new List<float>();
                int f0 = Time.frameCount;
                IEnumerator e = Frames(frames, before);
                while (e.MoveNext())
                    yield return e.Current;
                result["baseline"] = Stats(before, f0, Time.frameCount);
            }
            PlayerLoopSystem original = PlayerLoop.GetCurrentPlayerLoop();
            var found = new List<string>();
            PlayerLoopSystem changed = Without(original, remove, found, "");
            result["removed"] = found.Cast<object>().ToList();
            result["notFound"] = remove.Where(r => !found.Any(f => f.EndsWith("/" + r, StringComparison.Ordinal) || f == r)).Cast<object>().ToList();
            var during = new List<float>();
            int f1 = Time.frameCount;
            int cameras = Camera.allCamerasCount;
            PlayerLoop.SetPlayerLoop(changed);
            try
            {
                IEnumerator e = Frames(frames, during);
                while (true)
                {
                    bool more;
                    try
                    {
                        more = e.MoveNext();
                    }
                    catch
                    {
                        PlayerLoop.SetPlayerLoop(original);
                        throw;
                    }
                    if (!more)
                        break;
                    yield return e.Current;
                }
            }
            finally
            {
                PlayerLoop.SetPlayerLoop(original);
            }
            result["without"] = Stats(during, f1, Time.frameCount);
            result["camerasBefore"] = cameras;
            result["camerasAfter"] = Camera.allCamerasCount;
            result["mainCamera"] = Camera.main != null ? Camera.main.name : "none";
            // a few frames with the loop back, so a picture after this is drawn as usual
            var after = new List<float>();
            int f2 = Time.frameCount;
            IEnumerator a = Frames(10, after);
            while (a.MoveNext())
                yield return a.Current;
            result["afterRestore"] = Stats(after, f2, Time.frameCount);
        }

        private static IEnumerator Clock(Dictionary<string, object> request, JObj result)
        {
            int frames = HostCommands.Int(request, "frames", 300);
            int rate = HostCommands.Int(request, "captureFramerate", 0);
            int was = Time.captureFramerate;
            Time.captureFramerate = rate;
            var rows = new List<float[]>();
            float realFrom = Time.realtimeSinceStartup, timeFrom = Time.time, unscaledFrom = Time.unscaledTime;
            try
            {
                for (int i = 0; i < frames; i++)
                {
                    yield return null;
                    rows.Add(new[] { Time.deltaTime, Time.unscaledDeltaTime, Time.realtimeSinceStartup, Time.time, Time.unscaledTime });
                }
            }
            finally
            {
                Time.captureFramerate = was;
            }
            float real = Time.realtimeSinceStartup - realFrom;
            result["captureFramerate"] = rate;
            result["frames"] = rows.Count;
            result["realSeconds"] = Math.Round(real, 3);
            result["timeSeconds"] = Math.Round(Time.time - timeFrom, 3);
            result["unscaledSeconds"] = Math.Round(Time.unscaledTime - unscaledFrom, 3);
            result["deltaMean"] = Math.Round(rows.Average(r => r[0]), 5);
            result["unscaledDeltaMean"] = Math.Round(rows.Average(r => r[1]), 5);
            result["realPerFrameMean"] = Math.Round(real / Math.Max(1, rows.Count), 5);
            result["timeScale"] = Time.timeScale;
            result["first"] = string.Join(" | ", rows.Take(3).Select(r => string.Join(",", r.Select(x => x.ToString("0.0000", CultureInfo.InvariantCulture)).ToArray())).ToArray());
        }
    }
}
