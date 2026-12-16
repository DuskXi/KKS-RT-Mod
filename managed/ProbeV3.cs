// KKS RT Bridge, 0.10.71: the performance probe's third part (docs/显存与性能方案.md 2.3, 1.5).
//
// The second test left busy maps main-thread bound (30 - 60 ms a frame) with no way to say where: in a release player
// Unity's own markers give numbers only for PlayerLoop, waiting for the GPU and GC.Collect (Camera.Render and the scripts'
// markers are "valid" and always 0). So the main thread is timed from inside Unity's player loop: a mark before every system
// of it, and each system's time is the time to the next mark (scripts' Update, animation, scripts' LateUpdate, rendering,
// waiting for the last frame to be presented, ...). Nothing in it knows the game or a plugin by name.
//
// Also: each camera's main-thread render time (onPreCull -> onPostRender; a plugin's extra cameras show up by name), the
// machine's memory load (IllusionFixes unloads unused assets whenever it is above its threshold), the bridge's render-thread
// time by part (RTB_GetRenderThreadMs) and the parts of sending the scene to the bridge (SendStats).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.LowLevel;

namespace KKSRTBridge
{
    internal sealed class ProbeV3
    {
        private readonly ManualLogSource _log; // 2026-11-11: the full camera list (many-character scenes render 22 cameras)
        private float _camerasLoggedAt;

        internal ProbeV3(ManualLogSource log)
        {
            _log = log;
            InstallLoop(log);
            InstallCameras(log);
        }

        // ---- the player loop, every system timed (main thread only)

        private static string[] _systemNames = new string[0];
        private static long[] _systemTicks = new long[0];
        private static int _current = -1;
        private static long _last;
        private static bool _loopInstalled;

        private static void Mark(int index)
        {
            long now = Stopwatch.GetTimestamp();
            if (_current >= 0 && _current < _systemTicks.Length)
                _systemTicks[_current] += now - _last;
            _current = index;
            _last = now;
        }

        private static PlayerLoopSystem Marker(int index) =>
            new PlayerLoopSystem { type = typeof(ProbeV3), updateDelegate = () => Mark(index) };

        private static void InstallLoop(ManualLogSource log)
        {
            if (_loopInstalled)
                return;
            try
            {
                PlayerLoopSystem root = PlayerLoop.GetCurrentPlayerLoop();
                if (root.subSystemList == null || root.subSystemList.Length == 0)
                {
                    log.LogWarning("Performance: the player loop has no systems: not timed");
                    return;
                }
                var names = new List<string>();
                var phases = new PlayerLoopSystem[root.subSystemList.Length];
                for (int p = 0; p < phases.Length; p++)
                {
                    PlayerLoopSystem phase = root.subSystemList[p];
                    string phaseName = phase.type != null ? phase.type.Name : "Phase" + p;
                    var systems = new List<PlayerLoopSystem>();
                    if (phase.subSystemList != null)
                        foreach (PlayerLoopSystem system in phase.subSystemList)
                        {
                            systems.Add(Marker(names.Count));
                            names.Add(phaseName + "." + (system.type != null ? system.type.Name : "?"));
                            systems.Add(system);
                        }
                    systems.Add(Marker(-1)); // the phase's end: the time to the next phase counts nowhere (next to none)
                    phase.subSystemList = systems.ToArray();
                    phases[p] = phase;
                }
                root.subSystemList = phases;
                _systemNames = names.ToArray();
                _systemTicks = new long[_systemNames.Length];
                PlayerLoop.SetPlayerLoop(root);
                _loopInstalled = true;
                log.LogInfo("Performance: the main thread timed by player loop system (" + _systemNames.Length + " systems)");
            }
            catch (Exception e)
            {
                log.LogWarning("Performance: the player loop not timed (" + e.Message + ")");
            }
        }

        // the systems the columns name (Unity's own, the same in every game); a missing one reads 0
        private static readonly string[][] KeySystems =
        {
            new[] { "loop_scripts_fixed_ms", "FixedUpdate.ScriptRunBehaviourFixedUpdate" },
            new[] { "loop_physics_ms", "FixedUpdate.PhysicsFixedUpdate" },
            new[] { "loop_scripts_update_ms", "Update.ScriptRunBehaviourUpdate" },
            new[] { "loop_coroutines_ms", "Update.ScriptRunDelayedDynamicFrameRate", "PostLateUpdate.ScriptRunDelayedDynamicFrameRate" },
            new[] { "loop_animation_ms", "PreLateUpdate.DirectorUpdateAnimationBegin", "PreLateUpdate.LegacyAnimationUpdate", "PreLateUpdate.DirectorUpdateAnimationEnd" },
            new[] { "loop_scripts_late_ms", "PreLateUpdate.ScriptRunBehaviourLateUpdate" },
            new[] { "loop_skinned_meshes_ms", "PostLateUpdate.UpdateAllSkinnedMeshes" },
            new[] { "loop_cloth_ms", "PostLateUpdate.PhysicsSkinnedClothBeginUpdate", "PostLateUpdate.PhysicsSkinnedClothFinishUpdate" },
            new[] { "loop_canvases_ms", "PostLateUpdate.PlayerUpdateCanvases", "PostLateUpdate.PlayerEmitCanvasGeometry" },
            new[] { "loop_rendering_ms", "PostLateUpdate.FinishFrameRendering" },
            new[] { "loop_present_ms", "PostLateUpdate.PresentAfterDraw" },
        };
        private int[][] _keyIndex;

        private float[] _loopFrame = new float[0], _loopSum = new float[0], _loopMax = new float[0], _loopMean = new float[0], _loopRowMax = new float[0];

        private void EnsureLoopArrays()
        {
            int n = _systemNames.Length;
            if (_loopFrame.Length == n && _keyIndex != null)
                return;
            _loopFrame = new float[n];
            _loopSum = new float[n];
            _loopMax = new float[n];
            _loopMean = new float[n];
            _loopRowMax = new float[n];
            _keyIndex = new int[KeySystems.Length][];
            for (int k = 0; k < KeySystems.Length; k++)
            {
                var found = new List<int>();
                for (int s = 1; s < KeySystems[k].Length; s++)
                    for (int i = 0; i < n; i++)
                        if (_systemNames[i] == KeySystems[k][s])
                            found.Add(i);
                _keyIndex[k] = found.ToArray();
            }
        }

        // ---- cameras: each one's main-thread render time (onPreCull -> onPostRender)

        private sealed class CameraTime
        {
            internal string Name;
            internal long Ticks, RowTicks;
            internal int Count, RowCount;
            internal float FrameMs, RowMaxMs;
        }

        private static readonly Dictionary<int, long> CameraStarted = new Dictionary<int, long>();
        private static readonly Dictionary<int, CameraTime> Cameras = new Dictionary<int, CameraTime>();
        private static bool _camerasInstalled;

        private static void InstallCameras(ManualLogSource log)
        {
            if (_camerasInstalled)
                return;
            try
            {
                Camera.onPreCull += CameraPreCull;
                Camera.onPostRender += CameraPostRender;
                _camerasInstalled = true;
            }
            catch (Exception e)
            {
                log.LogWarning("Performance: cameras not timed (" + e.Message + ")");
            }
        }

        private static void CameraPreCull(Camera camera)
        {
            if (camera != null)
                CameraStarted[camera.GetInstanceID()] = Stopwatch.GetTimestamp();
        }

        private static void CameraPostRender(Camera camera)
        {
            if (camera == null)
                return;
            int id = camera.GetInstanceID();
            if (!CameraStarted.TryGetValue(id, out long started))
                return;
            CameraStarted.Remove(id);
            if (!Cameras.TryGetValue(id, out CameraTime time))
                Cameras[id] = time = new CameraTime { Name = camera.name };
            time.Ticks += Stopwatch.GetTimestamp() - started;
            time.Count++;
        }

        // ---- the machine's memory and this process's

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
                           QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

        private float _ramLoad = -1f, _ramAvailableMb = -1f, _privateMb = -1f, _workingSetMb = -1f;

        /// <summary>2026-11-13 (VRAM line): the last sample of the machine's memory and this process's - load %, available MB,
        /// private MB, working set MB - or null before the first one. The census records it beside the card's figures, because
        /// on 11-13 the cost of the per-load leak showed in commit and working set far more than on the card (at the title,
        /// 15 GB of render textures existed with 1.3 GB resident).</summary>
        internal float[] SystemMemory() => _ramLoad < 0f ? null : new[] { _ramLoad, _ramAvailableMb, _privateMb, _workingSetMb };

        private void SampleMemory()
        {
            try
            {
                var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
                if (GlobalMemoryStatusEx(ref status))
                {
                    _ramLoad = status.MemoryLoad;
                    _ramAvailableMb = (float)(status.AvailPhys / 1048576.0);
                }
                var counters = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)) };
                if (GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Cb))
                {
                    _privateMb = (float)(counters.PrivateUsage.ToUInt64() / 1048576.0);
                    _workingSetMb = (float)(counters.WorkingSetSize.ToUInt64() / 1048576.0);
                }
            }
            catch (Exception)
            {
                _ramLoad = -1f;
            }
        }

        // ---- the bridge's render thread (RTB_GetRenderThreadMs) and the parts of sending the scene (SendStats)

        private static readonly string[] RenderThreadColumns =
        {
            "rt_cpu_event_ms", "rt_cpu_event_max_ms", "rt_cpu_meshreads_ms", "rt_cpu_meshreads_max_ms", "rt_cpu_copies_ms", "rt_cpu_copies_max_ms",
            "rt_cpu_skinning_ms", "rt_cpu_skinning_max_ms", "rt_cpu_meshes_ms", "rt_cpu_meshes_max_ms",
            "rt_deferred_meshes", "rt_deferred_copies", "rt_normals_queued", "rt_reads_in_flight"
        };
        private readonly float[] _renderThread = new float[14];
        private bool _renderThreadKnown;

        private double _sendCharactersSum, _sendCharactersMax, _sendBakeSum, _sendRoomSum;
        private long _bakes, _bakesPostponed, _setMeshCalls, _setMeshSkipped;
        private readonly double[] _sendPartSum = new double[SendStats.PartNames.Length]; // 2026-11-11
        private long _sendRenderers, _sendVertices;
        private double _setMeshNative, _setMeshLock;
        private string _sendParts = "";

        // the row's means
        private float _cameraMeanMs, _camerasPerFrame, _sendCharacters, _sendCharactersMaxRow, _sendBake, _sendRoom, _bakesPerFrame,
                      _postponedPerFrame, _callsPerFrame, _skippedPerFrame;
        private string _cameraTop = "", _loopTop = "";

        private int _frames;
        private readonly List<int> _idle = new List<int>();
        private float _cameraFrameMs;
        private int _cameraFrameCount;

        /// <summary>Once a frame (the probe's Update): the last frame's times into the row.</summary>
        internal void Frame()
        {
            EnsureLoopArrays();
            double toMs = 1000.0 / Stopwatch.Frequency;
            for (int i = 0; i < _systemTicks.Length && i < _loopFrame.Length; i++)
            {
                float ms = (float)(_systemTicks[i] * toMs);
                _systemTicks[i] = 0;
                _loopFrame[i] = ms;
                _loopSum[i] += ms;
                if (ms > _loopMax[i])
                    _loopMax[i] = ms;
            }
            _cameraFrameMs = 0f;
            _cameraFrameCount = 0;
            foreach (CameraTime time in Cameras.Values)
            {
                time.FrameMs = (float)(time.Ticks * toMs);
                time.RowTicks += time.Ticks;
                time.RowCount += time.Count;
                time.RowMaxMs = Math.Max(time.RowMaxMs, time.FrameMs);
                _cameraFrameMs += time.FrameMs;
                _cameraFrameCount += time.Count;
                time.Ticks = 0;
                time.Count = 0;
            }
            _sendCharactersSum += SendStats.CharactersMs;
            _sendCharactersMax = Math.Max(_sendCharactersMax, SendStats.CharactersMs);
            _sendBakeSum += SendStats.BakeMs;
            _sendRoomSum += SendStats.RoomMs;
            _bakes += SendStats.Bakes;
            _bakesPostponed += SendStats.BakesPostponed;
            _setMeshCalls += SendStats.SetMeshCalls;
            _setMeshSkipped += SendStats.SetMeshSkipped;
            for (int i = 0; i < _sendPartSum.Length; i++)
                _sendPartSum[i] += SendStats.PartMs[i];
            _sendRenderers += SendStats.Renderers;
            _sendVertices += SendStats.VerticesSent;
            _setMeshNative += SendStats.SetMeshNativeMs;
            _setMeshLock += SendStats.SetMeshLockMs;
            _frames++;
        }

        /// <summary>Once a row: means per frame over it, the render thread's times, memory.</summary>
        internal void Sample()
        {
            int frames = Math.Max(_frames, 1);
            for (int i = 0; i < _loopSum.Length; i++)
            {
                _loopMean[i] = _loopSum[i] / frames;
                _loopRowMax[i] = _loopMax[i];
                _loopSum[i] = 0f;
                _loopMax[i] = 0f;
            }
            _loopTop = Top(_loopMean, _loopRowMax, 8);
            double toMs = 1000.0 / Stopwatch.Frequency;
            float cameraTotal = 0f;
            int cameraCount = 0;
            var cameras = new List<CameraTime>(Cameras.Values);
            foreach (CameraTime time in cameras)
            {
                cameraTotal += (float)(time.RowTicks * toMs);
                cameraCount += time.RowCount;
            }
            cameras.Sort((a, b) => b.RowTicks.CompareTo(a.RowTicks));
            var top = new StringBuilder();
            for (int i = 0; i < cameras.Count && i < 5 && cameras[i].RowTicks > 0; i++)
                top.Append(top.Length > 0 ? " | " : "").Append(cameras[i].Name).Append(' ').Append(F(cameras[i].RowCount / (float)frames, "0.#"))
                   .Append("x ").Append(F(cameras[i].RowTicks * toMs / frames, "0.00")).Append(" ms (max ").Append(F(cameras[i].RowMaxMs, "0.0")).Append(')');
            _cameraTop = top.ToString();
            // 2026-11-11 (M1: seventeen characters rendered 22 cameras a frame, the top five only in the record): every camera
            // that drew in this row, once every 30 s while more than six do
            if (cameras.Count > 6 && Time.unscaledTime >= _camerasLoggedAt)
            {
                _camerasLoggedAt = Time.unscaledTime + 30f;
                var all = new StringBuilder();
                foreach (CameraTime time in cameras)
                    if (time.RowCount > 0)
                        all.Append(all.Length > 0 ? " | " : "").Append(time.Name).Append(' ').Append(F(time.RowCount / (float)frames, "0.#"))
                           .Append("x ").Append(F(time.RowTicks * toMs / frames, "0.00")).Append(" ms");
                _log.LogInfo("Performance: cameras this second (" + cameras.Count + "): " + all);
            }
            _idle.Clear();
            foreach (KeyValuePair<int, CameraTime> entry in Cameras)
            {
                if (entry.Value.RowCount == 0)
                    _idle.Add(entry.Key); // rendered nothing this row (gone with its scene, or off): forgotten
                entry.Value.RowTicks = 0;
                entry.Value.RowCount = 0;
                entry.Value.RowMaxMs = 0f;
            }
            foreach (int id in _idle)
            {
                Cameras.Remove(id);
                CameraStarted.Remove(id);
            }
            _cameraMeanMs = cameraTotal / frames;
            _camerasPerFrame = cameraCount / (float)frames;
            _sendCharacters = (float)(_sendCharactersSum / frames);
            _sendCharactersMaxRow = (float)_sendCharactersMax;
            _sendBake = (float)(_sendBakeSum / frames);
            _sendRoom = (float)(_sendRoomSum / frames);
            _bakesPerFrame = _bakes / (float)frames;
            _postponedPerFrame = _bakesPostponed / (float)frames;
            _callsPerFrame = _setMeshCalls / (float)frames;
            _skippedPerFrame = _setMeshSkipped / (float)frames;
            _sendCharactersSum = _sendCharactersMax = _sendBakeSum = _sendRoomSum = 0.0;
            _bakes = _bakesPostponed = _setMeshCalls = _setMeshSkipped = 0;
            var parts = new StringBuilder();
            parts.Append(F(_sendRenderers / (float)frames, "0")).Append(" renderers, ").Append(F(_sendVertices / (float)frames / 1000f, "0")).Append("k vertices sent")
                 .Append(", native setmesh ").Append(F((float)(_setMeshNative / frames), "0.00")).Append(" (lock ").Append(F((float)(_setMeshLock / frames), "0.00")).Append(")");
            _setMeshNative = _setMeshLock = 0.0;
            for (int i = 0; i < _sendPartSum.Length; i++)
            {
                parts.Append("; ").Append(SendStats.PartNames[i]).Append(' ').Append(F((float)(_sendPartSum[i] / frames), "0.00"));
                _sendPartSum[i] = 0.0;
            }
            _sendParts = parts.ToString();
            _sendRenderers = 0;
            _sendVertices = 0;
            _frames = 0;
            try
            {
                _renderThreadKnown = Native.RTB_GetRenderThreadMs(_renderThread, _renderThread.Length) > 0;
            }
            catch (Exception) // an older native DLL
            {
                _renderThreadKnown = false;
            }
            SampleMemory();
        }

        private string Top(float[] mean, float[] max, int count)
        {
            var order = new List<int>();
            for (int i = 0; i < mean.Length; i++)
                if (mean[i] >= 0.05f || max[i] >= 1f)
                    order.Add(i);
            order.Sort((a, b) => mean[b].CompareTo(mean[a]));
            var text = new StringBuilder();
            for (int k = 0; k < order.Count && k < count; k++)
            {
                int i = order[k];
                text.Append(text.Length > 0 ? " | " : "").Append(_systemNames[i]).Append(' ').Append(F(mean[i], "0.00")).Append(" (max ")
                    .Append(F(max[i], "0.0")).Append(')');
            }
            return text.ToString();
        }

        /// <summary>For the slow-frame line: the last frame's largest systems, cameras, and sending the scene.</summary>
        internal string SlowFrameText()
        {
            var text = new StringBuilder();
            if (_loopFrame.Length > 0)
            {
                var order = new List<int>();
                for (int i = 0; i < _loopFrame.Length; i++)
                    if (_loopFrame[i] >= 1f)
                        order.Add(i);
                order.Sort((a, b) => _loopFrame[b].CompareTo(_loopFrame[a]));
                text.Append("; main thread by system:");
                for (int k = 0; k < order.Count && k < 6; k++)
                    text.Append(k == 0 ? " " : " / ").Append(_systemNames[order[k]]).Append(' ').Append(F(_loopFrame[order[k]], "0"));
                text.Append(" ms");
            }
            if (_cameraFrameCount > 0)
            {
                var cameras = new List<CameraTime>(Cameras.Values);
                cameras.Sort((a, b) => b.FrameMs.CompareTo(a.FrameMs));
                text.Append("; cameras ").Append(_cameraFrameCount).Append(" rendered in ").Append(F(_cameraFrameMs, "0")).Append(" ms");
                for (int k = 0; k < cameras.Count && k < 3 && cameras[k].FrameMs >= 0.5f; k++)
                    text.Append(k == 0 ? " (" : ", ").Append(cameras[k].Name).Append(' ').Append(F(cameras[k].FrameMs, "0"));
                if (cameras.Count > 0 && cameras[0].FrameMs >= 0.5f)
                    text.Append(')');
            }
            text.Append("; sending characters ").Append(F(SendStats.CharactersMs, "0.0")).Append(" ms (bakes ").Append(SendStats.Bakes).Append(" in ")
                .Append(F(SendStats.BakeMs, "0.0")).Append(" ms, ").Append(SendStats.BakesPostponed).Append(" postponed), room ")
                .Append(F(SendStats.RoomMs, "0.0")).Append(" ms");
            return text.ToString();
        }

        internal void AppendHeader(StringBuilder header)
        {
            EnsureLoopArrays();
            foreach (string[] key in KeySystems)
                header.Append(',').Append(key[0]);
            header.Append(",loop_top,cameras_cpu_ms,cameras_per_frame,cameras_top,ram_load_pct,ram_available_mb,process_private_mb,process_working_set_mb");
            foreach (string column in RenderThreadColumns)
                header.Append(',').Append(column);
            header.Append(",send_characters_ms,send_characters_max_ms,send_bake_ms,send_bakes,send_bakes_postponed,send_setmesh_calls,send_setmesh_skipped,send_room_ms,send_parts");
        }

        internal void AppendRow(StringBuilder row)
        {
            EnsureLoopArrays();
            for (int k = 0; k < KeySystems.Length; k++)
            {
                float sum = 0f;
                foreach (int i in _keyIndex[k])
                    if (i < _loopMean.Length)
                        sum += _loopMean[i];
                row.Append(',').Append(_loopInstalled ? F(sum, "0.00") : "");
            }
            row.Append(',').Append(Csv(_loopTop)).Append(',').Append(F(_cameraMeanMs, "0.00")).Append(',').Append(F(_camerasPerFrame, "0.0"))
               .Append(',').Append(Csv(_cameraTop))
               .Append(',').Append(_ramLoad >= 0f ? F(_ramLoad, "0") : "").Append(',').Append(_ramLoad >= 0f ? F(_ramAvailableMb, "0") : "")
               .Append(',').Append(_privateMb >= 0f ? F(_privateMb, "0") : "").Append(',').Append(_workingSetMb >= 0f ? F(_workingSetMb, "0") : "");
            for (int i = 0; i < RenderThreadColumns.Length; i++)
                row.Append(',').Append(_renderThreadKnown ? F(_renderThread[i], i < 10 ? "0.00" : "0") : "");
            row.Append(',').Append(F(_sendCharacters, "0.00")).Append(',').Append(F(_sendCharactersMaxRow, "0.0")).Append(',').Append(F(_sendBake, "0.00"))
               .Append(',').Append(F(_bakesPerFrame, "0.0")).Append(',').Append(F(_postponedPerFrame, "0.0")).Append(',').Append(F(_callsPerFrame, "0"))
               .Append(',').Append(F(_skippedPerFrame, "0")).Append(',').Append(F(_sendRoom, "0.00")).Append(',').Append(Csv(_sendParts));
        }

        /// <summary>For the badge: the main thread's largest system this row and the machine's memory load.</summary>
        internal string BadgeLine()
        {
            if (!_loopInstalled || _loopMean.Length == 0)
                return null;
            int best = -1;
            for (int i = 0; i < _loopMean.Length; i++)
                if (best < 0 || _loopMean[i] > _loopMean[best])
                    best = i;
            if (best < 0)
                return null;
            string name = _systemNames[best];
            int dot = name.IndexOf('.');
            return "主线程最大 " + (dot >= 0 ? name.Substring(dot + 1) : name) + " " + F(_loopMean[best], "0.0") + " ms" +
                   (_ramLoad >= 0f ? " · 内存 " + F(_ramLoad, "0") + " %" : "");
        }

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "'") + "\"";

        private static string F(double v, string format) => v.ToString(format, CultureInfo.InvariantCulture);
    }
}
