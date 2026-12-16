// KKS RT Bridge, 0.10.69: the performance probe, second round (a test of 2026-11-02 in RT2: free H 7-8 GB at 4K, the
// free-roam maps 13-21 GB with 17-22 characters, the bridge only 1.1-1.9 GB of it; the rest were unnamed 4096 / 5856 / 8192
// render textures and 30 s at 1-2 fps after entering a map that nothing recorded could explain).
//
//   TextureOrigins  who made each large texture: a postfix on every RenderTexture constructor, RenderTexture.GetTemporary and the
//                   sized Texture2D constructors records the first caller outside Unity / Harmony ("assembly:Type.Method", and
//                   the next caller in another assembly). Only textures of a million pixels and more; once per texture.
//   ProbeTimers     the bridge's own main-thread time per frame (Update, LateUpdate, the camera's onPreCull).
//   UnityRecorders  Unity's own profiler markers where the player gives them (PlayerLoop, Camera.Render, waiting for the GPU,
//                   all scripts' Update / LateUpdate, GC): whether a slow frame is the GPU, Unity, other plugins or us.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Profiling;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal static class TextureOrigins
    {
        private const long LeastPixels = 1L << 20; // 1024 x 1024: 4 MB at 32 bits, the census's own floor

        private static readonly Dictionary<int, string> Origins = new Dictionary<int, string>();
        private static Harmony _harmony;
        private static int _patched;
        internal static bool Active => _patched > 0;

        /// <summary>Patch once (plugin Awake, so the game's and other plugins' textures made later are attributed).</summary>
        internal static void Install(ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _harmony = new Harmony("kks.rtbridge.probe.origins");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var after = new HarmonyMethod(typeof(TextureOrigins).GetMethod(nameof(AfterRenderTexture), BindingFlags.Static | BindingFlags.NonPublic));
            var afterTemp = new HarmonyMethod(typeof(TextureOrigins).GetMethod(nameof(AfterTemporary), BindingFlags.Static | BindingFlags.NonPublic));
            var afterTex = new HarmonyMethod(typeof(TextureOrigins).GetMethod(nameof(AfterTexture2D), BindingFlags.Static | BindingFlags.NonPublic));
            var failed = new List<string>();
            foreach (ConstructorInfo c in typeof(RenderTexture).GetConstructors(any))
                Try(c, after, null, failed);
            foreach (MethodInfo m in typeof(RenderTexture).GetMethods(BindingFlags.Static | BindingFlags.Public))
                if (m.Name == "GetTemporary" && m.ReturnType == typeof(RenderTexture))
                    Try(m, null, afterTemp, failed);
            foreach (ConstructorInfo c in typeof(Texture2D).GetConstructors(any))
            {
                ParameterInfo[] p = c.GetParameters();
                if (p.Length >= 2 && p[0].ParameterType == typeof(int) && p[1].ParameterType == typeof(int))
                    Try(c, afterTex, null, failed);
            }
            // main-thread texture work (TextureWork): the managed entry points (the 3-argument LoadImage and the rest are native)
            HarmonyMethod Timed(string name) => new HarmonyMethod(typeof(TextureWork).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));
            MethodInfo loadImage = typeof(ImageConversion).GetMethod("LoadImage", new[] { typeof(Texture2D), typeof(byte[]) });
            MethodInfo apply = typeof(Texture2D).GetMethod("Apply", new[] { typeof(bool), typeof(bool) });
            MethodInfo readPixels = typeof(Texture2D).GetMethod("ReadPixels", new[] { typeof(Rect), typeof(int), typeof(int), typeof(bool) });
            foreach (var entry in new[] { new KeyValuePair<MethodInfo, string>(loadImage, "AfterLoadImage"), new KeyValuePair<MethodInfo, string>(apply, "AfterApply"),
                                          new KeyValuePair<MethodInfo, string>(readPixels, "AfterReadPixels") })
            {
                if (entry.Key == null)
                {
                    failed.Add(entry.Value + ": not found");
                    continue;
                }
                Try(entry.Key, null, Timed(entry.Value), failed, Timed("Before"));
            }
            log.LogInfo("Performance: texture origins and texture work recorded from " + _patched + " constructors / methods" +
                        (failed.Count > 0 ? " (not patched: " + string.Join("; ", failed.ToArray()) + ")" : ""));
        }

        private static void Try(MethodBase original, HarmonyMethod postfixInstance, HarmonyMethod postfixResult, List<string> failed, HarmonyMethod prefix = null)
        {
            try
            {
                _harmony.Patch(original, prefix: prefix, postfix: postfixInstance ?? postfixResult);
                _patched++;
            }
            catch (Exception e)
            {
                failed.Add(original.DeclaringType?.Name + "." + original.Name + "(" + original.GetParameters().Length + "): " + e.GetType().Name);
            }
        }

        private static void AfterRenderTexture(RenderTexture __instance) => Note(__instance, "");

        private static void AfterTemporary(RenderTexture __result) => Note(__result, "temp ");

        private static void AfterTexture2D(Texture2D __instance) => Note(__instance, "");

        private static void Note(Texture texture, string prefix)
        {
            try
            {
                if (texture == null || (long)texture.width * texture.height < LeastPixels)
                    return;
                int id = texture.GetInstanceID();
                if (Origins.ContainsKey(id)) // constructors chain into each other; a pooled temporary keeps its first caller
                    return;
                Origins[id] = prefix + Caller();
            }
            catch (Exception)
            {
                // never let the probe break someone's texture
            }
        }

        // the first frame outside Unity, the runtime, Harmony and the probe, and the next one from another assembly
        internal static string Caller()
        {
            var trace = new StackTrace(2, false);
            string first = null, firstAssembly = null;
            for (int i = 0; i < trace.FrameCount; i++)
            {
                MethodBase method = trace.GetFrame(i)?.GetMethod();
                if (method == null)
                    continue;
                Type type = method.DeclaringType;
                string assembly = type != null ? type.Assembly.GetName().Name : "";
                if (type == typeof(TextureOrigins) || type == typeof(TextureWork) || Skipped(assembly, type == null ? method.Name : null))
                    continue;
                string where = (assembly.Length > 0 ? assembly : "patched") + ":" + (type != null ? type.Name + "." : "") + method.Name;
                if (first == null)
                {
                    first = where;
                    firstAssembly = assembly;
                    continue;
                }
                if (assembly != firstAssembly)
                    return first + " <- " + where;
            }
            return first ?? "(unknown)";
        }

        private static bool Skipped(string assembly, string dynamicName)
        {
            if (dynamicName != null) // a Harmony replacement (no declaring type): skip Unity's own patched texture methods
                return dynamicName.IndexOf("RenderTexture", StringComparison.Ordinal) >= 0 || dynamicName.IndexOf("Texture2D", StringComparison.Ordinal) >= 0 ||
                       dynamicName.IndexOf("ImageConversion", StringComparison.Ordinal) >= 0;
            return assembly.StartsWith("UnityEngine", StringComparison.Ordinal) || assembly == "mscorlib" || assembly.StartsWith("System", StringComparison.Ordinal) ||
                   assembly == "0Harmony" || assembly.StartsWith("MonoMod", StringComparison.Ordinal) || assembly.StartsWith("HarmonyX", StringComparison.Ordinal);
        }

        /// <summary>Who made this texture, or null when it was made before the patch, natively (Unity's camera buffers) or small.</summary>
        internal static string Of(Texture texture) => texture != null && Origins.TryGetValue(texture.GetInstanceID(), out string who) ? who : null;
    }

    /// <summary>Main-thread texture work: decoding (LoadImage), uploading (Apply), reading back (ReadPixels, which waits for the
    /// GPU). Time per frame by operation; calls of 2 ms and more also by caller (this frame's, and the scene's).</summary>
    internal static class TextureWork
    {
        internal const int LoadImage = 0, Apply = 1, ReadPixels = 2, Count = 3;
        internal static readonly string[] Columns = { "cpu_loadimage_ms", "cpu_tex_apply_ms", "cpu_readpixels_ms" };
        private static readonly string[] Ops = { "LoadImage", "Apply", "ReadPixels" };
        private const double SlowMs = 2.0;
        private static readonly long[] Ticks = new long[Count];
        internal static readonly Dictionary<string, double> SlowThisFrame = new Dictionary<string, double>();
        internal static readonly Dictionary<string, double> SlowThisScene = new Dictionary<string, double>();

        // (the three never call each other: LoadImage decodes and uploads natively, ReadPixels and Apply go straight to native)
        private static void Before(out long __state)
        {
            __state = Stopwatch.GetTimestamp();
        }

        private static void AfterLoadImage(long __state) => After(LoadImage, __state);

        private static void AfterApply(long __state) => After(Apply, __state);

        private static void AfterReadPixels(long __state) => After(ReadPixels, __state);

        private static void After(int op, long started)
        {
            try
            {
                long ticks = Stopwatch.GetTimestamp() - started;
                Ticks[op] += ticks;
                double ms = ticks * 1000.0 / Stopwatch.Frequency;
                if (ms < SlowMs)
                    return;
                string key = Ops[op] + " " + TextureOrigins.Caller();
                SlowThisFrame.TryGetValue(key, out double f);
                SlowThisFrame[key] = f + ms;
                SlowThisScene.TryGetValue(key, out double s);
                SlowThisScene[key] = s + ms;
            }
            catch (Exception)
            {
            }
        }

        /// <summary>The time since the last call (about one frame), in ms, and clear it.</summary>
        internal static float Take(int op)
        {
            float ms = (float)(Ticks[op] * 1000.0 / Stopwatch.Frequency);
            Ticks[op] = 0;
            return ms;
        }

        /// <summary>The largest entries of a by-caller table, as "what 123 ms; ...".</summary>
        internal static string Top(Dictionary<string, double> table, int count)
        {
            var list = new List<KeyValuePair<string, double>>(table);
            list.Sort((a, b) => b.Value.CompareTo(a.Value));
            var parts = new List<string>();
            for (int i = 0; i < list.Count && i < count; i++)
                parts.Add(list[i].Key + " " + list[i].Value.ToString("0") + " ms");
            return string.Join("; ", parts.ToArray());
        }
    }

    /// <summary>0.10.70: the GPU time of Unity's own work, by D3D11 timestamps around parts of the main camera's frame (native
    /// RTB_GetUnityGpuMs). A slot is a pair of render events: <see cref="Begin"/> and <see cref="End"/> issued from command buffers
    /// (CommandBuffer.IssuePluginEvent with the bridge's render event function). Slots 0 - 7 are the main line's (attached here),
    /// 8 - 11 the skin line's, 12 - 15 free. A pair also counts the time the GPU queue waits between its two events.</summary>
    public sealed class UnityGpuTimers
    {
        public const int EventBase = 64, Slots = 16;
        public const int Camera = 0, Depth = 1, ShadowMap = 2, WaitAndMask = 3, Opaque = 4, Transparent = 5, ResolvePost = 6;
        public const int SkinFirst = 8;
        internal const int Recorded = 12; // slots written to the record
        internal static readonly string[] Names =
        {
            "camera", "depth", "shadowmap", "rt-wait-mask", "opaque", "transparent", "resolve-post", "main7",
            "skin0", "skin1", "skin2", "skin3"
        };

        public static int Begin(int slot) => EventBase + 2 * slot;
        public static int End(int slot) => EventBase + 2 * slot + 1;

        private readonly IntPtr _renderEvent;
        private readonly List<KeyValuePair<CameraEvent, CommandBuffer>> _cameraBuffers = new List<KeyValuePair<CameraEvent, CommandBuffer>>();
        private readonly List<KeyValuePair<LightEvent, CommandBuffer>> _lightBuffers = new List<KeyValuePair<LightEvent, CommandBuffer>>();
        private UnityEngine.Camera _camera;
        private Light _light;

        internal UnityGpuTimers(IntPtr renderEvent)
        {
            _renderEvent = renderEvent;
            // the main camera, in the order Unity's forward path runs them (each event's buffer: the ends first, then the begins)
            AddCamera(CameraEvent.BeforeDepthTexture, null, new[] { Camera, Depth });
            AddCamera(CameraEvent.AfterDepthTexture, new[] { Depth }, null);
            AddCamera(CameraEvent.BeforeForwardOpaque, null, new[] { Opaque });
            AddCamera(CameraEvent.AfterForwardOpaque, new[] { Opaque }, null);
            AddCamera(CameraEvent.BeforeForwardAlpha, null, new[] { Transparent });
            AddCamera(CameraEvent.AfterForwardAlpha, new[] { Transparent }, new[] { ResolvePost });
            AddCamera(CameraEvent.AfterEverything, new[] { ResolvePost, Camera }, null);
            // the key light: Unity's shadow map, then the screen-space mask with the bridge's composite (it waits for the trace)
            AddLight(LightEvent.BeforeShadowMap, null, new[] { ShadowMap });
            AddLight(LightEvent.AfterShadowMap, new[] { ShadowMap }, new[] { WaitAndMask });
            AddLight(LightEvent.AfterScreenspaceMask, new[] { WaitAndMask }, null);
        }

        private CommandBuffer Buffer(int[] ends, int[] begins)
        {
            var buffer = new CommandBuffer { name = "KKS RT Bridge: GPU timers" };
            if (ends != null)
                foreach (int slot in ends)
                    buffer.IssuePluginEvent(_renderEvent, End(slot));
            if (begins != null)
                foreach (int slot in begins)
                    buffer.IssuePluginEvent(_renderEvent, Begin(slot));
            return buffer;
        }

        private void AddCamera(CameraEvent when, int[] ends, int[] begins) =>
            _cameraBuffers.Add(new KeyValuePair<CameraEvent, CommandBuffer>(when, Buffer(ends, begins)));

        private void AddLight(LightEvent when, int[] ends, int[] begins) =>
            _lightBuffers.Add(new KeyValuePair<LightEvent, CommandBuffer>(when, Buffer(ends, begins)));

        /// <summary>Onto this camera (off the previous one); null takes them off.</summary>
        internal void AttachCamera(UnityEngine.Camera camera)
        {
            if (camera == _camera)
                return;
            if (_camera != null)
                foreach (var entry in _cameraBuffers)
                    _camera.RemoveCommandBuffer(entry.Key, entry.Value);
            _camera = camera;
            if (camera != null)
                foreach (var entry in _cameraBuffers)
                    camera.AddCommandBuffer(entry.Key, entry.Value);
        }

        /// <summary>Onto this light (off the previous one); null takes them off.</summary>
        internal void AttachLight(Light light)
        {
            if (light == _light)
                return;
            if (_light != null)
                foreach (var entry in _lightBuffers)
                    _light.RemoveCommandBuffer(entry.Key, entry.Value);
            _light = light;
            if (light != null)
                foreach (var entry in _lightBuffers)
                    light.AddCommandBuffer(entry.Key, entry.Value);
        }
    }

    /// <summary>The bridge's own main-thread time, per frame (read and cleared by the probe once a frame).</summary>
    internal static class ProbeTimers
    {
        internal const int Update = 0, LateUpdate = 1, PreCull = 2, Count = 3;
        internal static readonly string[] Columns = { "cpu_bridge_update_ms", "cpu_bridge_late_ms", "cpu_bridge_precull_ms" };
        private static readonly long[] Ticks = new long[Count];

        internal static long Start() => Stopwatch.GetTimestamp();

        internal static void Stop(int section, long started) => Ticks[section] += Stopwatch.GetTimestamp() - started;

        /// <summary>The time since the last call (about one frame), in ms, and clear it.</summary>
        internal static float Take(int section)
        {
            float ms = (float)(Ticks[section] * 1000.0 / Stopwatch.Frequency);
            Ticks[section] = 0;
            return ms;
        }
    }

    /// <summary>0.10.71 (probe v3): the last frame's parts of sending the scene to the bridge (RtBridgePlugin.UpdateScene): the
    /// characters in all, their CPU bakes (meshes with blend shapes) in time and count, bakes the budget postponed, calls to
    /// RTB_SetMesh made and skipped (nothing new), the room (its meshes and lights, and the scan when one ran).</summary>
    internal static class SendStats
    {
        internal static double CharactersMs, BakeMs, RoomMs;
        internal static int Bakes, BakesPostponed, SetMeshCalls, SetMeshSkipped;
        // 2026-11-11 (M1: 17 ms with twelve characters, 2.5 of it bakes): the rest of sending the characters by part - looking
        // up their renderers, the per-renderer checks, sending the renderers (bakes in), their materials, hair measuring,
        // the bone palettes - and the renderers visited
        internal static readonly string[] PartNames = { "lookup", "checks", "send", "surfaces", "hair", "palette", "setmesh" };
        internal static readonly double[] PartMs = new double[7];
        internal static int Renderers;
        internal static long VerticesSent; // the vertices handed to RTB_SetMesh this frame
        internal static double SetMeshNativeMs, SetMeshLockMs; // inside the native call, and of that waiting for the scene's lock
    }

    /// <summary>Unity's profiler markers, where this player records them (Recorder: last frame's time on the main thread).</summary>
    internal sealed class UnityRecorders
    {
        internal static readonly string[] Markers =
        {
            "PlayerLoop", "Camera.Render", "Gfx.WaitForPresentOnGfxThread", "Update.ScriptRunBehaviourUpdate",
            "PreLateUpdate.ScriptRunBehaviourLateUpdate", "Update.ScriptRunDelayedDynamicFrameRate", "GC.Collect"
        };
        internal static readonly string[] Columns =
        {
            "unity_playerloop_ms", "unity_camera_render_ms", "unity_wait_gpu_ms", "unity_scripts_update_ms",
            "unity_scripts_late_ms", "unity_coroutines_ms", "unity_gc_ms"
        };
        internal static readonly string[] Short = { "loop", "camera", "wait GPU", "scripts", "late scripts", "coroutines", "GC" };

        private readonly Recorder[] _recorders = new Recorder[Markers.Length];
        private readonly double[] _sum = new double[Markers.Length];
        internal readonly float[] Last = new float[Markers.Length];
        private int _frames, _seen, _framesWithData;
        internal bool Available { get; private set; }
        private bool _reported;

        internal UnityRecorders()
        {
            for (int i = 0; i < Markers.Length; i++)
            {
                try
                {
                    Recorder r = Recorder.Get(Markers[i]);
                    if (r != null && r.isValid)
                    {
                        r.enabled = true;
                        _recorders[i] = r;
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>Once a frame.</summary>
        internal void Frame(ManualLogSource log)
        {
            bool data = false;
            for (int i = 0; i < _recorders.Length; i++)
            {
                Recorder r = _recorders[i];
                float ms = r != null ? r.elapsedNanoseconds / 1e6f : 0f;
                Last[i] = ms;
                _sum[i] += ms;
                if (r != null && r.sampleBlockCount > 0)
                    data = true;
            }
            _frames++;
            _seen++;
            if (data)
                _framesWithData++;
            if (!_reported && _seen >= 300)
            {
                _reported = true;
                Available = _framesWithData > 0;
                var valid = new List<string>();
                for (int i = 0; i < Markers.Length; i++)
                    if (_recorders[i] != null)
                        valid.Add(Markers[i]);
                log.LogInfo("Performance: Unity profiler markers " + (Available ? "recorded" : "give no data in this player (columns left empty)") +
                            " (valid: " + (valid.Count > 0 ? string.Join(", ", valid.ToArray()) : "none") + ")");
            }
        }

        /// <summary>Each marker's mean per frame since the last call, in ms; null while unknown or unavailable.</summary>
        internal float[] Take()
        {
            float[] mean = null;
            if (_frames > 0 && (Available || !_reported))
            {
                mean = new float[Markers.Length];
                for (int i = 0; i < mean.Length; i++)
                    mean[i] = (float)(_sum[i] / _frames);
            }
            Array.Clear(_sum, 0, _sum.Length);
            _frames = 0;
            return _reported && !Available ? null : mean;
        }
    }
}
