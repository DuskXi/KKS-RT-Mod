// KKS RT Bridge, release prep: super resolution (docs/release/超分接入设计.md). 2026-11-11: super resolution replaces the
// game's 8x MSAA; FSR so AMD cards upscale too, DLSS on NVIDIA (next).
//
// Step 0 (measured): a shrunk camera rect makes Unity draw the whole frame - depth, the forward pass, every image effect - at the
// inner size, the chain's last destination the screen. So the upscale is the chain's last step: the main camera draws at the
// inner size (its rect shrunk at the start of the frame's culling, its MSAA off), its projection jittered after every other
// OnPreCull (the post-processing stack's resets it), and the last component's OnRenderImage hands the finished picture, the
// bridge's depth copy and Unity's motion vectors to the native upscaler (native/Upscale.h: FSR 3.1 on our D3D12 device), then
// draws its screen-sized output. OnPostRender gives the camera its whole rect and plain projection back before the image
// effects. While nothing upscales yet (the first frames, a missing DLL) the picture is stretched (Bilinear).

using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge
{
    internal enum UpscalerChoice
    {
        Off,
        Fsr,
        Dlss,
        Bilinear,
    }

    internal enum UpscaleQuality
    {
        Quality,
        Balanced,
        Performance,
        UltraPerformance,
    }

    internal sealed class SuperResolution
    {
        private readonly ConfigEntry<UpscalerChoice> _choice;
        private readonly ConfigEntry<UpscaleQuality> _quality;
        private readonly ConfigEntry<float> _sharpness;
        private readonly ConfigEntry<bool> _measureMotion;
        private readonly ConfigEntry<int> _jitterFlip;
        private readonly ConfigEntry<bool> _noMotion;
        private readonly ConfigEntry<float> _motionReach;
        private readonly ConfigEntry<bool> _rayMotion;
        private readonly ConfigEntry<bool> _late;
        private readonly ManualLogSource _log;
        private IntPtr _renderEvent;
        private Camera _camera;
        private UpscalePass _pass;
        private bool _msaaWas = true, _msaaHeld;
        private float _nextCheck;
        private string _logged = "";

        // this frame's state, read by the camera's component
        internal static SuperResolution Instance;
        /// <summary>2026-11-12: starts the bridge again (RtBridgePlugin.RestartRayTracing), with the reason for the log.</summary>
        internal Action<string> RestartBridge;
        private int _wantTold = -1;
        private bool _restartAsked;
        internal bool Active;
        internal int RenderWidth, RenderHeight, DisplayWidth, DisplayHeight;
        internal float JitterX, JitterY;
        internal bool Jittered;
        private int _jitterIndex;
        private Vector3 _lastPosition;
        private Quaternion _lastRotation;
        internal bool Reset = true;

        internal SuperResolution(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            Instance = this;
            _choice = config.Bind("Performance", "Super resolution", UpscalerChoice.Off,
                "2026-11-11: the main camera drawn at an inner size and upscaled to the screen, in place of the game's MSAA. Fsr: AMD FSR 3.1 " +
                "(any GPU; amd_fidelityfx_loader_dx12.dll and amd_fidelityfx_upscaler_dx12.dll beside the bridge). Dlss: NVIDIA DLSS super " +
                "resolution through Streamline (RTX GPUs; sl.interposer.dll, sl.common.dll, sl.dlss.dll and nvngx_dlss.dll beside the bridge, " +
                "picked up when the game starts). Bilinear: stretched only (for comparison). Off: the game's own resolution and MSAA. " +
                "选了却没有生效时，原因和解决办法写在设置面板每一页的顶部和日志里（缺哪个文件、驱动版本、错误码）。");
            _quality = config.Bind("Performance", "Super resolution quality", UpscaleQuality.Quality,
                "How much smaller the inner size is each way: Quality 1.5x, Balanced 1.7x, Performance 2x, UltraPerformance 3x.");
            _sharpness = config.Bind("Performance", "Super resolution sharpness", 0.2f, new ConfigDescription(
                "FSR's own sharpening after the upscale (0 none, 1 the most).", new AcceptableValueRange<float>(0f, 1f)));
            _jitterFlip = config.Bind("Performance", "Debug super resolution jitter flip", 0, new ConfigDescription(
                "2026-11-11 (measurements, bits): 1 / 2 the jitter as told to DLSS negated in y / x (each upscaler has its own convention; " +
                "the right one gives the sharpest still picture); 4 no upscale, the hand-over to the ray tracing device alone (copies " +
                "and fences: what it costs); 8 no flush of the game's commands before the hand-over; 16 no jitter (what jittering costs); 32 no hand-over at all (the picture stretched); " +
                "(2026-11-13) 64 the motion vectors read as zero (a still scene's true motion); 128 the upscaler's history dropped every frame; " +
                "256 / 512 the upscaler told the previous / next frame's jitter (is the jitter paired with its frame?); " +
                "1024 the ray tracing given the unjittered projection, as before 2026-11-13 (what that fix is worth).", new AcceptableValueRange<int>(0, 2047)));
            _rayMotion = config.Bind("Performance", "Super resolution motion from the rays", true,
                "2026-11-11: the upscaler's motion vectors worked out from the motion the ray tracing finds anyway (where each surface " +
                "was last frame), at the inner size, instead of Unity's own pass (every character drawn again: 5 ms of GPU with " +
                "seventeen). Off: Unity's motion vectors (the characters within the distance below).");
            _late = config.Bind("Performance", "Super resolution a frame late", false,
                "2026-11-11: the upscale done at the start of the next frame's ray tracing work instead of on its own: one hand-over " +
                "between the game's graphics device and the ray tracing's a frame instead of two (seventeen characters: the second " +
                "cost 9 ms - measured later: that was GetNativeTexturePtr, the hand-over costs under 1 ms; with that fixed this saves " +
                "nothing, so off). The 3D picture shows one frame later (the interface does not).");
            _motionReach = config.Bind("Performance", "Super resolution own motion within (m)", 8f, new ConfigDescription(
                "2026-11-11: characters within this distance of the camera draw their own motion vectors for the upscaler; farther ones " +
                "the camera's motion only (seventeen characters: their pass 3.4 ms of GPU; a far character is small on the screen). " +
                "0: every character.", new AcceptableValueRange<float>(0f, 100f)));
            _noMotion = config.Bind("Performance", "Debug super resolution without motion vectors", false,
                "2026-11-11 (a measurement): the upscaler without Unity's motion vectors (the camera's own motion only, moving bodies " +
                "smear): what their pass costs.");
            _measureMotion = config.Bind("Performance", "Debug super resolution motion vectors", false,
                "2026-11-11 (a measurement): every 2 s one frame of Unity's motion vectors read back and described in the log (how many " +
                "pixels move, the largest motion): with the camera still, moving characters must show motion of their own.");
            _mipBias = config.Bind("Performance", "Super resolution texture mip bias", true,
                "2026-11-12: while DLSS / FSR upscale, the unified shaders pick their textures' mips for the screen's size, not the inner " +
                "one (bias log2(inner / screen) - 1, as NVIDIA's and AMD's guides give it): the detail is there for the upscaler to " +
                "rebuild. Off: the textures as at the inner size (softer).");
            Camera.onPreRender += OnPreRender;
        }

        private float Ratio()
        {
            switch (_quality.Value)
            {
                case UpscaleQuality.Balanced: return 1.7f;
                case UpscaleQuality.Performance: return 2f;
                case UpscaleQuality.UltraPerformance: return 3f;
                default: return 1.5f;
            }
        }

        // ---- 2026-11-12 (DLSS / FSR softer than native): the textures' mip bias. At the inner size the GPU picks each
        // texture's mip for 1440p, not 4K: the detail the upscaler would rebuild is gone before it. NVIDIA's DLSS programming guide
        // and AMD's FSR documentation both give the bias log2(render width / display width) - 1 (Quality 1.5x: -1.58).
        // 2026-11-13: applied by the unified shaders themselves (KKSUMipBias.cginc: their tex2D reads tex2Dbias with
        // _KKSU_MipBias). The first way, Texture.mipMapBias on every texture with mips, did not reach the samples (the street
        // fence in the upscaler's own input: 0.700 of native's sharpness with it, 0.713 without) and is gone. The global is set
        // in PreCull for each camera: the bias for the main camera while it upscales, 0 for every other camera and render
        private static readonly int MipBiasId = Shader.PropertyToID("_KKSU_MipBias");
        private float _biasNow;
        private ConfigEntry<bool> _mipBias;

        private void MipBias(bool on)
        {
            float want = on ? Mathf.Log(1f / Ratio(), 2f) - 1f : 0f;
            if (Mathf.Abs(want - _biasNow) > 1e-4f)
                _log.LogInfo("Super resolution: texture mip bias " + want.ToString("0.00") + " (the unified shaders, _KKSU_MipBias)");
            _biasNow = want;
            if (want == 0f)
                Shader.SetGlobalFloat(MipBiasId, 0f); // off at once, whatever culls next
        }

        /// <summary>Once a frame (the plugin's Update): the component on the main camera, the backend told to the bridge.</summary>
        internal void Update()
        {
            if (Time.unscaledTime < _nextCheck)
                return;
            _nextCheck = Time.unscaledTime + 0.5f;
            // 2026-11-12: the choice itself, camera or not: the bridge loads Streamline at its start only for DLSS (about 1.1 s
            // a start otherwise). Chosen while the bridge runs without it: started again, once per choice
            int chosen = _choice.Value == UpscalerChoice.Fsr ? 1 : _choice.Value == UpscalerChoice.Dlss ? 2 : 0;
            Native.RTB_UpscaleWant(chosen);
            if (chosen != _wantTold)
            {
                _wantTold = chosen;
                _restartAsked = false;
                _unavailableTold = false;
            }
            // 2026-11-13 (a live test: Streamline gone at the fifth bridge restart, then 15 minutes of an inner-size
            // picture stretched to the screen, "the upscaler not ready"): a backend that can never run in this process is let go
            // here - the game renders natively (its own size, no jitter, no mip bias, its MSAA back), said once - and the bridge
            // is not started again for it
            // 2026-11-14 (a live test: DLSS picked in the panel, DLSS off in this build, and the whole session ran native
            // 4K with 8x MSAA - the ray tracing 25 - 44 ms against FSR's 10 - 18 - while the log said "FSR upscales instead"): DLSS
            // chosen and unable to run here means FSR at the same quality, when FSR can run; said once, and in the panel's line
            Substituted = chosen == 2 && Native.RTB_UpscaleUnavailable(2) != 0 && Native.RTB_UpscaleUnavailable(1) == 0;
            Effective = Substituted ? UpscalerChoice.Fsr : _choice.Value;
            int effective = Effective == UpscalerChoice.Fsr ? 1 : Effective == UpscalerChoice.Dlss ? 2 : 0;
            if (Substituted && !_substitutedTold)
            {
                _substitutedTold = true;
                _log.LogWarning("Super resolution: DLSS chosen, FSR " + _quality.Value + " upscales instead: " +
                                UpscaleDiagnosis.Reason(UpscalerChoice.Dlss, null));
            }
            if (!Substituted)
                _substitutedTold = false;
            Unavailable = effective != 0 && Native.RTB_UpscaleUnavailable(effective) != 0;
            if (Unavailable && !_unavailableTold)
            {
                _unavailableTold = true;
                _log.LogWarning("Super resolution: " + _choice.Value + " cannot run now: the game renders at its own resolution with its own " +
                                "anti-aliasing. " + UpscaleDiagnosis.Reason(_choice.Value, null) +
                                (_choice.Value == UpscalerChoice.Dlss ? " | FSR: " + UpscaleDiagnosis.Reason(UpscalerChoice.Fsr, null) : ""));
            }
            if (!Unavailable)
                _unavailableTold = false; // 2026-11-14: a later failure is said again
            if (chosen == 2 && !Substituted && !Unavailable && !_restartAsked && Native.RTB_GetState() == 1 && Native.RTB_DlssLoaded() == 0)
            {
                _restartAsked = true;
                RestartBridge?.Invoke("to load DLSS (chosen while the bridge ran without Streamline)");
            }
            // 2026-11-13 (the route after a hang: the bridge given up, then minutes of a stretched inner-size picture, "the
            // upscaler not ready"): the upscale runs on the bridge's device, so while the bridge has not been ready for more
            // than 2 s (stopped, restarting after a failure, given up) the game renders natively; back once it is ready
            bool ready = Native.RTB_GetState() == 1;
            if (ready)
                _bridgeDownSince = -1f;
            else if (_bridgeDownSince < 0f)
                _bridgeDownSince = Time.unscaledTime;
            bool down = !ready && Time.unscaledTime - _bridgeDownSince > 2f;
            if (down != BridgeDown && chosen != 0)
                _log.LogInfo("Super resolution: " + (down ? "the ray tracing is not running: the game renders at its own resolution until it is"
                                                          : "the ray tracing is running again: " + Effective + " back"));
            BridgeDown = down;
            Problem = ProblemText(chosen);
            Camera camera = Camera.main;
            bool want = Effective != UpscalerChoice.Off && camera != null && !Unavailable && !BridgeDown;
            if (!want || camera != _camera)
                Detach();
            Native.RTB_UpscaleConfigure(!want ? 0 : effective, Screen.width, Screen.height);
            Native.RTB_UpscaleOptions((int)_quality.Value, _jitterFlip.Value, _rayMotion.Value ? 1 : 0, _late.Value ? 1 : 0);
            MipBias(want && Temporal && _mipBias.Value); // 2026-11-12
            if (!want)
                return;
            _camera = camera;
            // the last of the camera's components (after the post-processing stack): re-added when something came after it
            Component[] all = camera.GetComponents<Component>();
            if (all.Length == 0 || all[all.Length - 1] != _pass || _pass == null)
            {
                if (_pass != null)
                    UnityEngine.Object.Destroy(_pass);
                _pass = camera.gameObject.AddComponent<UpscalePass>();
                Reset = true;
            }
            if (Temporal && !_rayMotion.Value)
                ObjectMotion();
            string state = Effective + " " + _quality.Value + (Substituted ? " (DLSS chosen)" : "") + " on '" + camera.name + "'";
            if (state != _logged)
            {
                _logged = state;
                _log.LogInfo("Super resolution: " + state);
            }
        }

        // the skinned meshes' own motion: Unity draws it only for renderers set to Object (and skinned ones with their last
        // positions); a renderer left at Camera moves without motion vectors (measured 2026-11-11: every pixel 0 in Free H)
        private float _nextMotionScan;

        // the characters near the camera draw their own motion; farther ones the camera's only (17 characters: the pass of their
        // motion vectors 3.4 ms of GPU, every body drawn again; a far one is small on the screen, a slight trail there unseen).
        // Each character's skinned meshes cached (again when their count changes: an outfit change), the distance checked twice
        // a second. Before: a FindObjectsOfType over every skinned mesh every 2 s (100 - 200 ms hitches with seventeen)
        private readonly Dictionary<ChaControl, SkinnedMeshRenderer[]> _motionMeshes = new Dictionary<ChaControl, SkinnedMeshRenderer[]>();
        private readonly Dictionary<ChaControl, bool> _motionNear = new Dictionary<ChaControl, bool>();
        private float _nextCharacterScan;

        private void ObjectMotion()
        {
            if (Time.unscaledTime < _nextMotionScan)
                return;
            _nextMotionScan = Time.unscaledTime + 0.5f;
            if (Time.unscaledTime >= _nextCharacterScan)
            {
                _nextCharacterScan = Time.unscaledTime + 3f;
                var seen = new HashSet<ChaControl>();
                foreach (ChaControl character in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                {
                    if (character == null)
                        continue;
                    seen.Add(character);
                    SkinnedMeshRenderer[] renderers = character.GetComponentsInChildren<SkinnedMeshRenderer>(true);
                    if (!_motionMeshes.TryGetValue(character, out SkinnedMeshRenderer[] known) || known.Length != renderers.Length)
                    {
                        _motionMeshes[character] = renderers;
                        _motionNear.Remove(character); // set again below
                    }
                }
                var gone = new List<ChaControl>();
                foreach (ChaControl c in _motionMeshes.Keys)
                    if (c == null || !seen.Contains(c))
                        gone.Add(c);
                foreach (ChaControl c in gone)
                {
                    _motionMeshes.Remove(c);
                    _motionNear.Remove(c);
                }
            }
            Vector3 eye = _camera != null ? _camera.transform.position : Vector3.zero;
            float reach = _motionReach.Value;
            int near = 0, far = 0;
            foreach (KeyValuePair<ChaControl, SkinnedMeshRenderer[]> entry in _motionMeshes)
            {
                if (entry.Key == null)
                    continue;
                bool isNear = reach <= 0f || (entry.Key.transform.position - eye).sqrMagnitude <= reach * reach;
                if (isNear)
                    near++;
                else
                    far++;
                if (_motionNear.TryGetValue(entry.Key, out bool was) && was == isNear)
                    continue;
                _motionNear[entry.Key] = isNear;
                foreach (SkinnedMeshRenderer r in entry.Value)
                {
                    if (r == null)
                        continue;
                    r.motionVectorGenerationMode = isNear ? MotionVectorGenerationMode.Object : MotionVectorGenerationMode.Camera;
                    r.skinnedMotionVectors = isNear;
                }
            }
            string state = near + " near, " + far + " far";
            if (state != _motionLogged)
            {
                _motionLogged = state;
                _log.LogInfo("Super resolution: characters with their own motion vectors: " + state + " (within " + reach.ToString("0.#") + " m)");
            }
        }

        private string _motionLogged = "";

        private void Detach()
        {
            if (_pass != null)
                UnityEngine.Object.Destroy(_pass);
            _pass = null;
            if (_camera != null)
            {
                _camera.rect = new Rect(0f, 0f, 1f, 1f);
                _camera.ResetProjectionMatrix();
                if (_msaaHeld)
                    _camera.allowMSAA = _msaaWas;
            }
            _msaaHeld = false;
            _camera = null;
            Active = false;
        }

        /// <summary>Called first in the bridge's own Camera.onPreCull: the inner size for this frame (before the bridge sizes its
        /// depth copy from the camera's pixels).</summary>
        internal void PreCull(Camera camera)
        {
            // 2026-11-12: only the main camera's own culling decides (before, every camera's cleared Active: one rendered while the
            // main camera drew - a plugin's Camera.Render from a render callback - left the main camera's OnRenderImage with Active
            // false, and the picture went out stretched, not upscaled)
            Shader.SetGlobalFloat(MipBiasId, 0f); // 2026-11-13: no bias unless the main camera upscales this render (below)
            if (camera == null || camera != _camera)
                return;
            Active = false;
            if (_pass == null || camera.targetTexture != null)
                return;
            DisplayWidth = Screen.width;
            DisplayHeight = Screen.height;
            float ratio = Ratio();
            RenderWidth = Mathf.Max(64, Mathf.RoundToInt(DisplayWidth / ratio));
            RenderHeight = Mathf.Max(64, Mathf.RoundToInt(DisplayHeight / ratio));
            camera.rect = new Rect(0f, 0f, RenderWidth / (float)DisplayWidth, RenderHeight / (float)DisplayHeight);
            if (!_msaaHeld)
            {
                _msaaWas = camera.allowMSAA;
                _msaaHeld = true;
            }
            camera.allowMSAA = false;
            if (Temporal && !_noMotion.Value && !_rayMotion.Value)
                camera.depthTextureMode |= DepthTextureMode.Depth | DepthTextureMode.MotionVectors;
            else if (Temporal)
                camera.depthTextureMode &= ~DepthTextureMode.MotionVectors; // the rays' motion (or none): Unity draws none
            // a cut (the camera jumped): the upscaler's history starts again
            if ((camera.transform.position - _lastPosition).sqrMagnitude > 1f || Quaternion.Angle(camera.transform.rotation, _lastRotation) > 30f)
                Reset = true;
            _lastPosition = camera.transform.position;
            _lastRotation = camera.transform.rotation;
            Active = true;
            if (Temporal)
                Shader.SetGlobalFloat(MipBiasId, _biasNow); // 2026-11-13: KKSUMipBias.cginc
            // 2026-11-13: this frame's jitter chosen here, before the bridge's own pre-cull commits the camera to the ray tracing
            // (RayProjection), and put into the projection in OnPreRender
            _jitterNext = false;
            if (Temporal && (_jitterFlip.Value & 16) == 0)
            {
                _jitterPhases = Mathf.Max(1, Mathf.CeilToInt(8f * ratio * ratio));
                _jitterNow = _jitterIndex++ % _jitterPhases;
                JitterX = Halton(_jitterNow + 1, 2) - 0.5f;
                JitterY = Halton(_jitterNow + 1, 3) - 0.5f;
                _jitterNext = true;
            }
        }

        private bool _jitterNext;
        private int _jitterNow, _jitterPhases = 1;

        /// <summary>2026-11-13: the projection the ray tracing reconstructs the depth with: this frame's jittered one (the depth is
        /// drawn jittered; before, the rays started half a pixel off it), and the jitter in screen UV (y up) for the rays' motion
        /// vectors to take back out. Unjittered and 0 when the main camera does not upscale this frame.
        /// Not callable just anywhere: it multiplies THIS frame's jitter onto what it is given, so pass the UNJITTERED projection
        /// and call it after this frame's PreCull and before OnPreRender. Between OnPreRender and OnPostRender the camera's
        /// projection already carries the jitter (it would be applied twice); before PreCull the jitter is last frame's.</summary>
        internal Matrix4x4 RayProjection(Camera camera, Matrix4x4 projection, out float uvX, out float uvY)
        {
            uvX = uvY = 0f;
            // (bit 1024, a measurement: the rays keep the unjittered projection, half a pixel off the depth they read)
            if (camera != _camera || !Active || !_jitterNext || (_jitterFlip.Value & 1024) != 0)
                return projection;
            uvX = JitterX / RenderWidth;
            uvY = JitterY / RenderHeight;
            return JitterMatrix() * projection;
        }

        private Matrix4x4 JitterMatrix() => Matrix4x4.Translate(new Vector3(2f * JitterX / RenderWidth, 2f * JitterY / RenderHeight, 0f));

        /// <summary>The jitter told to the upscaler: this frame's, or (2026-11-13, measurements: is the jitter paired with the
        /// right frame?) bit 256 the previous frame's, bit 512 the next one's.</summary>
        internal Vector2 ToldJitter()
        {
            int bits = _jitterFlip.Value;
            if ((bits & (256 | 512)) == 0 || !Jittered)
                return new Vector2(JitterX, JitterY);
            int index = (_jitterNow + ((bits & 256) != 0 ? _jitterPhases - 1 : 1)) % _jitterPhases;
            return new Vector2(Halton(index + 1, 2) - 0.5f, Halton(index + 1, 3) - 0.5f);
        }

        // after every OnPreCull (the post-processing stack resets the projection in its own): this frame's sub-pixel jitter
        private void OnPreRender(Camera camera)
        {
            if (camera != _camera)
                return; // 2026-11-12: another camera leaves the main camera's jitter as it is (see PreCull)
            Jittered = false;
            if (!Active || !Temporal)
                return;
            if ((_jitterFlip.Value & 16) != 0)
            {
                // a measurement (bit 16): no jitter at all; the constants still kept
                KeepCamera(camera, camera.projectionMatrix);
                JitterX = JitterY = 0f;
                return;
            }
            if (!_jitterNext)
                return; // 2026-11-13: chosen in PreCull (not reached this frame: nothing to jitter)
            Matrix4x4 projection = camera.projectionMatrix;
            KeepCamera(camera, projection);
            camera.nonJitteredProjectionMatrix = projection;
            camera.projectionMatrix = JitterMatrix() * projection;
            camera.useJitteredProjectionMatrixForTransparentRendering = true;
            Jittered = true;
        }

        // DLSS's constants (Streamline: row major, no jitter): this frame's view and projection as the GPU takes them, last frame's
        internal readonly float[] CameraValues = new float[77];
        private Matrix4x4 _lastViewProjection;
        private bool _hasLast;

        private void KeepCamera(Camera camera, Matrix4x4 projection)
        {
            Matrix4x4 gpu = GL.GetGPUProjectionMatrix(projection, true);
            Matrix4x4 viewProjection = gpu * camera.worldToCameraMatrix;
            Matrix4x4 last = _hasLast && !Reset ? _lastViewProjection : viewProjection;
            Put(0, gpu);
            Put(1, gpu.inverse);
            Put(2, last * viewProjection.inverse);
            Put(3, viewProjection * last.inverse);
            Transform t = camera.transform;
            Vector3[] vectors = { t.position, t.up, t.right, t.forward };
            for (int i = 0; i < 4; i++)
            {
                CameraValues[64 + i * 3] = vectors[i].x;
                CameraValues[64 + i * 3 + 1] = vectors[i].y;
                CameraValues[64 + i * 3 + 2] = vectors[i].z;
            }
            CameraValues[76] = camera.aspect;
            _lastViewProjection = viewProjection;
            _hasLast = true;
        }

        // a column-vector matrix (Unity's) as Streamline's row-major row-vector one: its transpose, row by row
        private void Put(int k, Matrix4x4 m)
        {
            for (int r = 0; r < 4; r++)
                for (int c = 0; c < 4; c++)
                    CameraValues[k * 16 + r * 4 + c] = m[c, r];
        }

        internal bool Temporal => (Effective == UpscalerChoice.Fsr || Effective == UpscalerChoice.Dlss) && !Unavailable && !BridgeDown;

        /// <summary>2026-11-14: what upscales: the choice, or FSR at the same quality when DLSS is chosen and cannot run here.</summary>
        internal UpscalerChoice Effective = UpscalerChoice.Off;
        /// <summary>2026-11-14: DLSS chosen, FSR upscaling in its place.</summary>
        internal bool Substituted;
        private bool _substitutedTold;

        /// <summary>2026-12-12: why the chosen upscaler does not run and what to do (the panel's card, the web page); null: it runs, or
        /// nothing is chosen. Worked out twice a second with the rest of the state.</summary>
        internal string Problem;

        private string ProblemText(int chosen)
        {
            if (chosen == 0)
                return null;
            if (Substituted) // DLSS's own reason (a missing file, the card, the driver ...), and what upscales meanwhile
                return "DLSS 不可用，正在用 FSR（" + QualityName + "档）代替。原因：" + UpscaleDiagnosis.Reason(UpscalerChoice.Dlss, null);
            if (Unavailable)
            {
                string first = UpscaleDiagnosis.Reason(_choice.Value, "原生分辨率");
                return _choice.Value == UpscalerChoice.Dlss ? first + "\nFSR 也顶不上：" + UpscaleDiagnosis.Reason(UpscalerChoice.Fsr, null) : first;
            }
            if (BridgeDown)
                return "超分要用光追的设备，光追现在没有运行，所以画面是原生分辨率。光追启动后会自动恢复；一直不恢复就点上面的“重启光追”";
            return null;
        }

        private string QualityName => _quality.Value == UpscaleQuality.Quality ? "质量" : _quality.Value == UpscaleQuality.Balanced ? "平衡" :
                                      _quality.Value == UpscaleQuality.Performance ? "性能" : "极致性能";

        /// <summary>2026-11-14: the panel's words for what upscales now (what was chosen, what runs, why).</summary>
        internal string PanelText()
        {
            string q = QualityName;
            if (_choice.Value == UpscalerChoice.Off)
                return "原生分辨率";
            if (Unavailable || BridgeDown)
                return "原生分辨率（" + (BridgeDown ? "光追没在运行" : _choice.Value.ToString().ToUpperInvariant() + " 用不了，原因见下") + "）";
            if (Substituted)
                return "FSR " + q + "（DLSS 不可用，正在用 FSR 代替，原因见下）";
            return (_choice.Value == UpscalerChoice.Dlss ? "DLSS " : _choice.Value == UpscalerChoice.Fsr ? "FSR " : "拉伸 ") + q;
        }

        /// <summary>2026-11-13: the chosen backend can never run in this process (RTB_UpscaleUnavailable): native rendering.</summary>
        internal bool Unavailable;
        /// <summary>2026-11-13: the bridge not ready for over 2 s: native rendering until it is (the upscale needs its device).</summary>
        internal bool BridgeDown;
        private float _bridgeDownSince = -1f;
        private bool _unavailableTold;

        private static float Halton(int index, int radix)
        {
            float result = 0f, fraction = 1f / radix;
            while (index > 0)
            {
                result += (index % radix) * fraction;
                index /= radix;
                fraction /= radix;
            }
            return result;
        }

        internal UpscalerChoice Choice => Effective; // 2026-11-14: what upscales (FSR when DLSS is chosen and off: Substituted)
        internal UpscaleQuality Quality => _quality.Value; // 2026-11-12: the perf CSV's upscale column
        internal float Sharpness => _sharpness.Value;
        internal bool MeasureMotion => _measureMotion.Value;
        internal bool RayMotion => _rayMotion.Value;
        internal int DebugBits => _jitterFlip.Value;
        internal bool Late => _late.Value;
        internal IntPtr RenderEvent => _renderEvent != IntPtr.Zero ? _renderEvent : (_renderEvent = Native.RTB_GetRenderEventFunc());
        internal ManualLogSource Log => _log;
    }

    /// <summary>On the main camera, last of its components: the whole rect and plain projection back before the image effects
    /// (OnPostRender), the upscale as the chain's last step (OnRenderImage).</summary>
    internal sealed class UpscalePass : MonoBehaviour
    {
        private Camera _camera;
        private Texture2D _output;
        private IntPtr _outputPtr;
        private int _slot;
        // 2026-11-11: our own copies of the inputs, their native pointers taken once. Texture.GetNativeTexturePtr() makes the main
        // thread wait for the render thread (Unity's documentation), and the picture's temporary texture is another one each frame:
        // called every frame it cost seventeen characters 5-9 ms (not the hand-over between the devices, as first thought)
        private RenderTexture _colorIn, _motionIn;
        private IntPtr _colorInPtr, _motionInPtr;
        private static readonly int MotionVectorsId = Shader.PropertyToID("_CameraMotionVectorsTexture");

        private void OnPostRender()
        {
            if (_camera == null)
                _camera = GetComponent<Camera>();
            SuperResolution sr = SuperResolution.Instance;
            if (sr == null || !sr.Active)
                return;
            _camera.rect = new Rect(0f, 0f, 1f, 1f);
            if (sr.Jittered)
                _camera.ResetProjectionMatrix();
        }

        // 2026-11-12 (DLSS / FSR softer than native): what each frame's picture went out as, logged every 10 s - an
        // upscaled frame, or stretched and why (a stretched picture looks right, only soft)
        private int _upscaled, _stretchedInactive, _stretchedStatus, _stretchedOther, _resets;
        private float _nextCount;

        private void Count(SuperResolution sr)
        {
            if (Time.unscaledTime < _nextCount)
                return;
            if (_nextCount > 0f && sr != null)
                sr.Log.LogInfo("Super resolution: the last 10 s " + _upscaled + " frames upscaled, stretched " + _stretchedInactive +
                               " (not active for the main camera), " + _stretchedStatus + " (the upscaler not ready), " + _stretchedOther +
                               " (other); history reset " + _resets + "x");
            _nextCount = Time.unscaledTime + 10f;
            _upscaled = _stretchedInactive = _stretchedStatus = _stretchedOther = _resets = 0;
        }

        private void OnRenderImage(RenderTexture source, RenderTexture destination)
        {
            SuperResolution sr = SuperResolution.Instance;
            Count(sr);
            if (sr == null || !sr.Active || !sr.Temporal || source == null || (sr.DebugBits & 32) != 0)
            {
                // (bit 32, a measurement: no hand-over to the ray tracing device at all, the picture stretched)
                if (sr != null && !sr.Active)
                    _stretchedInactive++;
                else
                    _stretchedOther++;
                Graphics.Blit(source, destination);
                return;
            }
            Texture motion = sr.RayMotion ? null : Shader.GetGlobalTexture(MotionVectorsId);
            if (sr.MeasureMotion && Time.unscaledTime >= _nextMeasure && motion is RenderTexture mvTexture)
            {
                _nextMeasure = Time.unscaledTime + 2f;
                MeasureMotion(mvTexture, sr);
            }
            _slot = (_slot + 1) % 4;
            if (sr.Choice == UpscalerChoice.Dlss)
                Native.RTB_UpscaleCamera(_slot, sr.CameraValues, sr.CameraValues.Length);
            IntPtr colorPtr = Persistent(source, ref _colorIn, ref _colorInPtr);
            IntPtr motionPtr = motion != null ? Persistent(motion, ref _motionIn, ref _motionInPtr) : IntPtr.Zero;
            Vector2 told = sr.ToldJitter(); // 2026-11-13: this frame's jitter (bits 256 / 512: a neighbour's, a measurement)
            Native.RTB_UpscaleFrame(_slot, colorPtr, motionPtr,
                                    told.x, told.y, -sr.RenderWidth, -sr.RenderHeight, _camera.nearClipPlane, _camera.farClipPlane,
                                    _camera.fieldOfView * Mathf.Deg2Rad, Time.unscaledDeltaTime * 1000f, sr.Sharpness, sr.RenderWidth,
                                    sr.RenderHeight, sr.Reset ? 1 : 0);
            if (HdrOutput.InnerPicture != IntPtr.Zero) // 2026-12-12: the HDR output's picture upscaled beside this one (docs/hdr)
            {
                HdrOutput.BeforeUpscale(source);
                Native.RTB_UpscaleHdrPicture(_slot, HdrOutput.InnerPicture);
            }
            if (sr.Reset)
                _resets++;
            sr.Reset = false;
            GL.IssuePluginEvent(sr.RenderEvent, 200 + _slot);
            int status = Native.RTB_UpscaleStatus(out IntPtr output, out int width, out int height, out int frames);
            if (status != 1 || output == IntPtr.Zero)
            {
                _stretchedStatus++;
                // nothing upscaled yet (the first frames) or the backend cannot run: the picture stretched
                Graphics.Blit(source, destination);
                return;
            }
            if (_output == null || output != _outputPtr || _output.width != width || _output.height != height)
            {
                if (_output != null)
                    Destroy(_output);
                _output = Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBAHalf, false, true, output);
                _output.name = "KKS RT Bridge upscaled";
                _outputPtr = output;
            }
            _upscaled++;
            Graphics.Blit(_output, destination);
        }

        private float _nextMeasure;

        // one frame of Unity's motion vectors read back (a measurement: [Performance] Debug super resolution motion vectors)
        private static void MeasureMotion(RenderTexture mv, SuperResolution sr)
        {
            int w = Mathf.Min(mv.width, sr.RenderWidth), h = Mathf.Min(mv.height, sr.RenderHeight);
            // through a four-channel float copy: ReadPixels from an RGHalf target read nothing (zeros) on D3D11
            RenderTexture copy = RenderTexture.GetTemporary(mv.width, mv.height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
            Graphics.Blit(mv, copy);
            var read = new Texture2D(w, h, TextureFormat.RGBAFloat, false, true);
            RenderTexture before = RenderTexture.active;
            RenderTexture.active = copy;
            read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
            RenderTexture.active = before;
            RenderTexture.ReleaseTemporary(copy);
            Color[] pixels = read.GetPixels();
            Destroy(read);
            int moving = 0;
            float largest = 0f;
            double sum = 0;
            foreach (Color c in pixels)
            {
                float m = Mathf.Sqrt(c.r * c.r + c.g * c.g) * w; // in pixels (the vectors are in UV)
                if (m > 0.05f)
                    moving++;
                largest = Mathf.Max(largest, m);
                sum += m;
            }
            sr.Log.LogInfo("Super resolution: motion vectors " + mv.width + "x" + mv.height + " " + mv.format + ": " + moving + " of " + pixels.Length +
                           " pixels move over 0.05 px (" + (100.0 * moving / Mathf.Max(1, pixels.Length)).ToString("0.0") + " %), largest " +
                           largest.ToString("0.00") + " px, mean " + (sum / Mathf.Max(1, pixels.Length)).ToString("0.000") + " px");
        }

        // the texture copied into our own of the same kind (made, and its pointer taken, only when the size or format changes)
        private static IntPtr Persistent(Texture source, ref RenderTexture copy, ref IntPtr pointer)
        {
            var rt = source as RenderTexture;
            if (rt == null)
                return IntPtr.Zero;
            if (copy == null || !copy.IsCreated() || copy.width != rt.width || copy.height != rt.height || copy.format != rt.format ||
                copy.sRGB != rt.sRGB)
            {
                if (copy != null)
                {
                    copy.Release();
                    Destroy(copy);
                }
                RenderTextureDescriptor d = rt.descriptor;
                d.depthBufferBits = 0;
                d.msaaSamples = 1;
                d.useMipMap = false;
                d.autoGenerateMips = false;
                d.enableRandomWrite = false;
                copy = new RenderTexture(d) { name = "KKS RT Bridge upscaler input" };
                copy.Create();
                pointer = copy.GetNativeTexturePtr();
            }
            Graphics.CopyTexture(rt, 0, 0, copy, 0, 0);
            return pointer;
        }

        private void OnDestroy()
        {
            if (_output != null)
                Destroy(_output);
            foreach (RenderTexture copy in new[] { _colorIn, _motionIn })
                if (copy != null)
                {
                    copy.Release();
                    Destroy(copy);
                }
        }
    }
}
