// KKS RT Bridge, HDR output (docs/hdr/方案.md; 2026-12-12: the bridge takes HDR over itself, since without its ray tracing and unified shading HDR has no point):
// [HDR] HDR output. A window of the bridge's own over the game's, taking no input, shows each finished frame as HDR10 (native/
// HdrLayer.h); Unity's window and swap chain go on beneath it as they are. Only with the ray tracing and the unified lighting
// running, on a screen Windows drives in HDR, not in exclusive fullscreen; else the panel says why and what to do.
//
// Off (the default), one test a frame: no window, no command buffer, no event, no coroutine.
//
// The picture: the scene's light mapped for the display (CameraTonemap.shader with KKSU_HDR_MAP: the film curve's pass once more,
// into a texture of its own; tools/hdr/mapping.py has the same steps offline). The SDR picture goes its way untouched - the meter,
// the highlight protection, every later effect and every screenshot read that one. What the later effects did to it is carried
// over as a smooth factor, and where the interface was drawn the SDR picture is shown (native/HdrLayer.hlsl). The exposure is the
// SDR picture's. While FSR or DLSS upscales, the HDR picture is made at the inner size and upscaled beside the SDR one (native/Upscale.h).

using System;
using System.Collections;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal sealed class HdrOutput
    {
        private const int StateOff = 0, StateReady = 1, StateRetiring = 2, StateFailed = 4; // native HdrLayer::State
        private const int EventBeforeUi = 210, EventPresent = 211;

        private readonly ConfigEntry<bool> _on;
        private readonly ConfigEntry<float> _white, _peak, _slope, _contrast, _depth, _shade, _glare, _wide;
        private readonly ConfigEntry<bool> _sdrPicture, _calibrate, _byRegion;
        private readonly ConfigEntry<int> _picture;
        private readonly ManualLogSource _log;
        private readonly MonoBehaviour _host;
        private readonly Func<string> _bridgeMissing; // null: the ray tracing and the unified lighting run; else what does not

        private int _state;
        private bool _again;
        private IntPtr _window, _events;
        private string _told = "";
        private float _nextDisplay, _nextFigures;
        private readonly float[] _display = new float[14];
        private string _displayName = "";
        private bool _displayRead;
        private int _width, _height;
        private Rect _place;
        private CommandBuffer _beforeUi;
        private Camera _camera;
        private Coroutine _frames;

        internal HdrOutput(ConfigFile config, ManualLogSource log, MonoBehaviour host, Func<string> bridgeMissing)
        {
            _log = log;
            _host = host;
            _bridgeMissing = bridgeMissing;
            _on = config.Bind("HDR", "HDR output", false,
                "The game shown in HDR (HDR10) on a display Windows drives in HDR, by a window of the bridge's own over the game's. Needs " +
                "the ray tracing, the unified lighting and borderless or windowed mode. Off: nothing of it runs, the picture is the " +
                "game's own.");
            _white = config.Bind("HDR", "Paper white nits", 0f, new ConfigDescription(
                "With HDR output: how bright the interface and plain white are. 0: as bright as Windows shows SDR windows (its SDR " +
                "brightness slider). ITU-R BT.2408's reference white is 203.", new AcceptableValueRange<float>(0f, 500f)));
            _peak = config.Bind("HDR", "Peak nits", 0f, new ConfigDescription(
                "With HDR output: the brightest the display tells apart. 0: as the display reports it, often far too low (one reporting " +
                "455 told levels apart up to about 1200). 'Peak calibration' finds it by eye.", new AcceptableValueRange<float>(0f, 4000f)));
            _calibrate = config.Bind("HDR", "Peak calibration", false,
                "With HDR output: shows a white bar with squares in it and a slider; the peak is where the squares just vanish. Goes off by " +
                "itself once saved or cancelled.");
            _calibrate.Value = false; // never from the last session
            _contrast = config.Bind("HDR", "Midtone contrast", 1.7f, new ConfigDescription(
                "With HDR output: contrast about mid grey; the bright end stays as it is, the picture as a whole gets hardly brighter. 1 none.",
                new AcceptableValueRange<float>(1f, 2f)));
            _shade = config.Bind("HDR", "Shade given back", 0f, new ConfigDescription(
                "With HDR output: how much of the light the film curve takes from the shade is given back (its toe is made for a display " +
                "that cannot show deep shade). A factor: black stays black, nothing is lifted. 0 as the SDR picture has it, 1 all.",
                new AcceptableValueRange<float>(0f, 1f)));
            _depth = config.Bind("HDR", "Midtone contrast depth", 3f, new ConfigDescription(
                "With HDR output: how many stops below mid grey the contrast goes on; deeper shade follows in parallel.",
                new AcceptableValueRange<float>(0.5f, 4f)));
            _byRegion = config.Bind("HDR", "Midtone contrast by region in the shade", true,
                "With HDR output: in the shade the contrast works within each region - its detail keeps all of it, the region as a whole " +
                "goes back towards where the SDR picture has it, so it does not sink to black. Nothing is lifted above the SDR picture. " +
                "Off: the same curve everywhere, the shade darker.");
            _slope = config.Bind("HDR", "Highlight slope", 1.35f, new ConfigDescription(
                "With HDR output: how steeply light above a quarter of white goes on (log against log); 1.25 about as the scene has it.",
                new AcceptableValueRange<float>(1f, 1.8f)));
            _glare = config.Bind("HDR", "Glare share", 0.33f, new ConfigDescription(
                "With HDR output: how much of the SDR picture's glare is drawn: a display that really gets bright makes it in the eye.",
                new AcceptableValueRange<float>(0f, 1f)));
            _wide = config.Bind("HDR", "Wider colours", 0.5f, new ConfigDescription(
                "With HDR output: how far saturated colours go from Rec.709's primaries towards Display P3's. 0: as the SDR picture has them.",
                new AcceptableValueRange<float>(0f, 1f)));
            _sdrPicture = config.Bind("HDR", "Debug SDR picture on the layer", false,
                "Debug: the layer shows the SDR picture at the paper white, not the HDR one.");
            _picture = config.Bind("HDR", "Debug HDR picture", 0, new ConfigDescription(
                "Debug: 0 the picture, 1 a test pattern (tools/hdr/check_layer.py), 2 everything but the interface dimmed.",
                new AcceptableValueRange<int>(0, 2)));
            _on.SettingChanged += (sender, e) => _again = true; // switched off and on again: a failed layer is tried once more
        }

        /// <summary>One line for the panel: what it does, or why not and what to do.</summary>
        internal string PanelText { get; private set; } = "关";

        internal void Update(Camera camera)
        {
            if (!_on.Value && _state == StateOff)
            {
                _again = false;
                if (_calibrate.Value)
                    _calibrate.Value = false; // nothing to calibrate
                if (_told.Length > 0)
                    Tell("", "关");
                return;
            }
            string why = null;
            bool wanted = _on.Value && (why = Missing()) == null;
            Place(out int width, out int height, out Rect place);
            bool moved = _state == StateReady && (width != _width || height != _height || place != _place);
            _state = RTB_HdrTick(!wanted || moved ? 1 : 0, _again && !wanted ? 1 : 0);
            if (_state == StateFailed)
                why = "HDR 输出出错，画面已回到 SDR：" + Why() + "。把 HDR 输出关掉再打开可以重试";
            if (_state != StateReady)
                StopFrames();
            Pictures(camera);
            if (wanted && _state == StateOff && width > 0 && height > 0)
                Open(width, height, place);
            if (_state == StateReady)
            {
                Calibrating(_calibrate.Value);
                if (_calibration != null)
                    RTB_HdrParams(White, _calibration.Tried, 3, 0);
                else
                    RTB_HdrParams(White, Peak, _picture.Value, 0);
                Hook(camera);
                if (_frames == null)
                    _frames = _host.StartCoroutine(Frames());
                Figures();
                Tell(Mapping ? "on" : "sdr" + _sdrWhy, (Mapping ? "HDR10" : "HDR10（" + (_sdrWhy.Length > 0 ? _sdrWhy : "正在准备 HDR 画面") + "）") + " · 纸白 " + White.ToString("0") + " · 峰值 " + Peak.ToString("0") + (_peak.Value > 0f ? "" : "（显示器报告的，常偏低）") + " 尼特");
            }
            else if (why != null)
                Tell(why, "没有输出：" + why);
            else if (!_on.Value)
                Tell("", "关");
            if (!_on.Value)
                _again = false;
            if (_state != StateReady)
            {
                Calibrating(false);
                if (_calibrate.Value && !wanted)
                    _calibrate.Value = false; // (the line above the panel says why there is no HDR)
            }
        }

        // ---- the peak's calibration

        private HdrCalibration _calibration;

        private void Calibrating(bool on)
        {
            if (on == (_calibration != null))
                return;
            if (!on)
            {
                _calibration.End();
                _calibration = null;
                return;
            }
            _calibration = _host.gameObject.AddComponent<HdrCalibration>();
            _calibration.Begin(Peak, _display[2], nits =>
            {
                if (nits >= 0f)
                {
                    _peak.Value = nits;
                    _log.LogInfo("HDR output: the peak by calibration: " + (nits > 0f ? nits.ToString("0") + " nits" : "as the display reports it"));
                }
                _calibrate.Value = false;
            });
        }

        internal float Peak => _peak.Value > 0f ? _peak.Value : _display[2] > 0f ? _display[2] : 1000f;

        internal float White => _white.Value >= 80f ? _white.Value : _display[5] >= 80f ? Mathf.Min(_display[5], 500f) : 203f;

        // ---- the HDR picture

        private static readonly int MapId = Shader.PropertyToID("_KKSU_HdrMap"), Map2Id = Shader.PropertyToID("_KKSU_HdrMap2");
        private static readonly int HalfId = Shader.PropertyToID("_KKSU_HdrHalf"), QuarterId = Shader.PropertyToID("_KKSU_HdrQuarter");
        private const float Pivot = 0.25f; // CameraTonemap.shader's HdrPivot
        private Material _map;
        private RenderTexture _mapped, _afterCurve, _afterEffects;
        private string _sdrWhy = "";
        private int _mapWidth, _mapHeight; // the size the scene is drawn at: the screen's, or super resolution's inner one

        /// <summary>The HDR picture at super resolution's inner size, to be upscaled (SuperResolution.cs); zero: none.</summary>
        internal static IntPtr InnerPicture { get; private set; }
        private static RenderTexture _upscalerGiven;

        /// <summary>The SDR picture as super resolution is given it (SuperResolution.cs), kept an eighth of the size.</summary>
        internal static void BeforeUpscale(RenderTexture source)
        {
            if (_upscalerGiven == null)
                return;
            RenderTexture half = RenderTexture.GetTemporary(Mathf.Max(1, source.width / 2), Mathf.Max(1, source.height / 2), 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            RenderTexture quarter = RenderTexture.GetTemporary(Mathf.Max(1, source.width / 4), Mathf.Max(1, source.height / 4), 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            half.filterMode = quarter.filterMode = FilterMode.Bilinear;
            Graphics.Blit(source, half);
            Graphics.Blit(half, quarter);
            Graphics.Blit(quarter, _upscalerGiven);
            RenderTexture.ReleaseTemporary(half);
            RenderTexture.ReleaseTemporary(quarter);
        }
        private static float _cameraAt, _agxAt, _acesAt, _cameraSlope, _agxSlope;

        /// <summary>The bridge's film curve shader, once its bundle is there.</summary>
        internal Func<Shader> FilmCurveShader;
        /// <summary>Makes the camera's exposure buffer afresh (RtBridgePlugin.FillExposureBuffer, which calls Draw and AfterCurve).</summary>
        internal Action Refill;

        /// <summary>The HDR picture is being made.</summary>
        internal bool Mapping => _mapped != null;

        private void Pictures(Camera camera)
        {
            string why = _state != StateReady || camera == null ? "" : _sdrPicture.Value ? "调试：SDR 画面" : null;
            SuperResolution sr = SuperResolution.Instance;
            bool inner = sr != null && sr.Active; // as the last frame was drawn (a converged still draws at the screen's size)
            if (why == null && inner)
                why = !sr.Temporal ? "超分是“拉伸”，现在显示 SDR 画面：改成 FSR 或 DLSS" :
                      sr.Late ? "超分的“晚一帧”选项开着，HDR 画面跟不上：关掉 Super resolution a frame late" : null;
            int width = inner ? sr.RenderWidth : _width, height = inner ? sr.RenderHeight : _height;
            if (why == null && _map == null)
            {
                Shader shader = FilmCurveShader?.Invoke();
                if (shader != null)
                {
                    _map = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                    _map.EnableKeyword("KKSU_HDR_MAP");
                }
            }
            if (why == null && (_map == null || !_map.HasProperty("_KKSU_HasHdrMap")))
                why = "着色器包是旧的，没有 HDR 画面：重新安装 kks_unified.unity3d";
            _sdrWhy = why ?? "";
            if (why == null)
            {
                // (the contrast about mid grey and the wider colours come last, on the layer: RTB_HdrLook)
                _map.SetVector(MapId, new Vector4(_slope.Value, 1f, _glare.Value, 0f));
                RTB_HdrLook(_contrast.Value, _depth.Value, _byRegion.Value ? 1 : 0, _wide.Value);
                float curve = Shader.GetGlobalFloat("_KKSU_FilmCurve");
                _map.SetVector(Map2Id, new Vector4(curve > 3.5f ? CameraAt : curve < 0.5f ? AcesAt : AgxAt, _shade.Value, _depth.Value, curve > 3.5f ? _cameraSlope : _agxSlope));
            }
            if (why == null == Mapping && (!Mapping || _mapWidth == width && _mapHeight == height && _mapped.IsCreated()))
                return;
            InnerPicture = IntPtr.Zero;
            Drop(ref _mapped);
            Drop(ref _afterCurve);
            _upscalerGiven = null;
            Drop(ref _afterEffects);
            _mapWidth = width;
            _mapHeight = height;
            if (why == null)
            {
                _mapped = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "KKS RT Bridge HDR picture", filterMode = FilterMode.Point };
                _afterCurve = new RenderTexture(Mathf.Max(1, width / 8), Mathf.Max(1, height / 8), 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "KKS RT Bridge SDR after its curve" };
                _mapped.Create();
                _afterCurve.Create();
                IntPtr picture = _mapped.GetNativeTexturePtr();
                if (inner)
                {
                    _afterEffects = new RenderTexture(_afterCurve.width, _afterCurve.height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear) { name = "KKS RT Bridge SDR before its upscale" };
                    _afterEffects.Create();
                    _upscalerGiven = _afterEffects;
                    InnerPicture = picture;
                }
                RTB_HdrSources(picture, _afterCurve.GetNativeTexturePtr(), inner ? _afterEffects.GetNativeTexturePtr() : IntPtr.Zero);
            }
            else
                RTB_HdrSources(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Refill?.Invoke();
        }

        /// <summary>In the exposure buffer, before the film curve is drawn: the same input drawn as the HDR picture.</summary>
        internal void Draw(CommandBuffer buffer, int scene)
        {
            if (Mapping)
                buffer.Blit(scene, _mapped, _map, 0);
        }

        /// <summary>After the film curve: the SDR picture, an eighth of the drawn size (halves: means of 2 x 2).</summary>
        internal void AfterCurve(CommandBuffer buffer)
        {
            if (!Mapping)
                return;
            buffer.GetTemporaryRT(HalfId, Mathf.Max(1, _mapWidth / 2), Mathf.Max(1, _mapHeight / 2), 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            buffer.GetTemporaryRT(QuarterId, Mathf.Max(1, _mapWidth / 4), Mathf.Max(1, _mapHeight / 4), 0, FilterMode.Bilinear, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            buffer.Blit(BuiltinRenderTextureType.CameraTarget, HalfId);
            buffer.Blit(HalfId, QuarterId);
            buffer.Blit(QuarterId, _afterCurve);
            buffer.ReleaseTemporaryRT(HalfId);
            buffer.ReleaseTemporaryRT(QuarterId);
        }

        private static void Drop(ref RenderTexture texture)
        {
            if (texture == null)
                return;
            texture.Release();
            UnityEngine.Object.Destroy(texture);
            texture = null;
        }

        // the light the two keep-colour curves take to Pivot (CameraTonemap.shader's CameraGrey and AgxGrey)
        private static float CameraAt => _cameraAt > 0f ? _cameraAt : (_cameraAt = Solve(out _cameraSlope, v =>
        {
            float s = Mathf.Log(v / 0.18f, 2f);
            float l = (((-0.0568398f * s - 0.493951f) * s + 0.88925f) * s + 19.4416f) * s + 49.9962f;
            return Mathf.Pow((l + 16f) / 116f, 3f);
        }));

        private static float AcesAt => _acesAt > 0f ? _acesAt : (_acesAt = Solve(out _, v => v * (2.51f * v + 0.03f) / (v * (2.43f * v + 0.59f) + 0.14f)));

        private static float AgxAt => _agxAt > 0f ? _agxAt : (_agxAt = Solve(out _agxSlope, v =>
        {
            float t = (Mathf.Log(v, 2f) + 12.47393f) / (4.026069f + 12.47393f), t2 = t * t, t4 = t2 * t2;
            return Mathf.Pow(Mathf.Max(15.5f * t4 * t2 - 40.14f * t4 * t + 31.96f * t4 - 6.868f * t2 * t + 0.4298f * t2 + 0.1191f * t - 0.00232f, 0f), 2.2f);
        }));

        // the light curve takes to Pivot, and its slope at mid grey (log against log)
        private static float Solve(out float slope, Func<float, float> curve)
        {
            slope = Mathf.Log(curve(0.18f * 1.02f) / curve(0.18f * 0.98f)) / Mathf.Log(1.02f / 0.98f);
            float low = 0.1f, high = 1f;
            for (int i = 0; i < 40; i++)
            {
                float mid = 0.5f * (low + high);
                if (curve(mid) < Pivot)
                    low = mid;
                else
                    high = mid;
            }
            return low;
        }

        /// <summary>The game quits: the render thread lets go of the swap chain.</summary>
        internal void Close()
        {
            InnerPicture = IntPtr.Zero;
            Calibrating(false);
            RTB_HdrSources(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            _state = RTB_HdrTick(1, 0);
            StopFrames();
        }

        // what HDR needs and is not there, with what to do; null: all there
        private string Missing()
        {
            string bridge = _bridgeMissing();
            if (bridge != null)
                return bridge;
            if (Screen.fullScreenMode == FullScreenMode.ExclusiveFullScreen)
                return "现在是独占全屏，HDR 输出盖不上去：改用无边框全屏或窗口模式";
            if (_window == IntPtr.Zero && (_window = GameWindow()) == IntPtr.Zero)
                return "没有找到游戏窗口";
            if (Time.unscaledTime >= _nextDisplay || !_displayRead)
            {
                _nextDisplay = Time.unscaledTime + 2f; // Windows' HDR switch, the window on another screen
                var name = new char[128];
                _displayRead = RTB_HdrDisplay(_window, _display, name, name.Length) != 0;
                _displayName = new string(name).Split('\0')[0];
            }
            string screen = _displayName.Length > 0 ? "显示器 " + _displayName : "这台显示器";
            if (!_displayRead)
                return "读不到显示器的信息：把窗口移到主显示器再试";
            if (_display[0] < 0.5f)
                return _display[1] > 0.5f ? screen + " 支持 HDR，但 Windows 里没打开：设置 → 系统 → 屏幕 → 使用 HDR"
                                          : screen + " 没有报告 HDR 支持：检查显示器菜单里的 HDR 选项和连接线，再到 Windows 设置 → 系统 → 屏幕里打开 HDR";
            return null;
        }

        // the picture's size, and where Unity shows it in the window (fitted, black bars when the shapes differ)
        private void Place(out int width, out int height, out Rect place)
        {
            width = Screen.width;
            height = Screen.height;
            place = default(Rect);
            if (_window == IntPtr.Zero || !GetClientRect(_window, out Box box) || box.Right <= 0 || box.Bottom <= 0 || width <= 0 || height <= 0)
            {
                width = height = 0; // minimised
                return;
            }
            float scale = Mathf.Min(box.Right / (float)width, box.Bottom / (float)height);
            int w = Mathf.RoundToInt(width * scale), h = Mathf.RoundToInt(height * scale);
            place = new Rect((box.Right - w) / 2, (box.Bottom - h) / 2, w, h);
        }

        private void Open(int width, int height, Rect place)
        {
            RTB_HdrParams(White, Peak, _picture.Value, 0);
            int made = RTB_HdrOpen(Texture2D.whiteTexture.GetNativeTexturePtr(), _window, (int)place.x, (int)place.y, (int)place.width, (int)place.height,
                                   width, height);
            _state = RTB_HdrTick(0, 0);
            _width = width;
            _height = height;
            _place = place;
            _log.LogInfo("HDR output: " + (made != 0 ? "the layer is there" : "no layer (" + Why() + ")") + ", picture " + width + "x" + height + " at " + place +
                         ", display '" + _displayName + "' reports peak " + _display[2].ToString("0") + ", full frame " + _display[3].ToString("0") +
                         ", Windows' SDR white " + _display[5].ToString("0") + " nits; paper white " + White.ToString("0") + ", peak " + Peak.ToString("0"));
            _nextFigures = Time.unscaledTime + 10f;
            RTB_HdrFigures(out _, out _, out _, out _);
        }

        // the main camera's finished picture, before any interface
        private void Hook(Camera camera)
        {
            if (camera == _camera)
                return;
            Unhook();
            if (camera == null)
                return;
            if (_beforeUi == null)
            {
                _beforeUi = new CommandBuffer { name = "KKS RT Bridge: HDR, before the interface" };
                _beforeUi.IssuePluginEvent(Events, EventBeforeUi);
            }
            camera.AddCommandBuffer(CameraEvent.AfterEverything, _beforeUi);
            _camera = camera;
        }

        private void Unhook()
        {
            if (_camera != null && _beforeUi != null)
                _camera.RemoveCommandBuffer(CameraEvent.AfterEverything, _beforeUi);
            _camera = null;
        }

        private IntPtr Events => _events != IntPtr.Zero ? _events : (_events = RTB_HdrEventFunc());

        private IEnumerator Frames()
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                GL.IssuePluginEvent(Events, EventPresent);
            }
        }

        // (while it retires the event must still come once: it is sent here, the coroutine gone)
        private void StopFrames()
        {
            Unhook();
            if (_frames != null)
            {
                _host.StopCoroutine(_frames);
                _frames = null;
            }
            if (_state == StateRetiring)
                GL.IssuePluginEvent(Events, EventPresent);
        }

        private void Figures()
        {
            if (Time.unscaledTime < _nextFigures)
                return;
            _nextFigures = Time.unscaledTime + 10f;
            int n = RTB_HdrFigures(out double cpu, out double cpuMax, out double present, out double gpu);
            _log.LogInfo("HDR output: " + n + " frames in 10 s; render thread " + cpu.ToString("0.00") + " ms a frame (longest " + cpuMax.ToString("0.0") +
                         "), of it waiting to present " + present.ToString("0.00") + "; GPU " + gpu.ToString("0.00") + " ms");
        }

        private void Tell(string key, string panel)
        {
            PanelText = panel;
            if (key == _told)
                return;
            _told = key;
            _log.LogInfo("HDR output: " + panel);
        }

        private static string Why()
        {
            var text = new byte[256];
            int n = RTB_HdrWhy(text, text.Length);
            return n > 0 ? Encoding.UTF8.GetString(text, 0, n) : "?";
        }

        private static IntPtr GameWindow()
        {
            uint own = GetCurrentProcessId();
            IntPtr w = IntPtr.Zero;
            while ((w = FindWindowExW(IntPtr.Zero, w, "UnityWndClass", null)) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(w, out uint pid);
                if (pid == own)
                    return w;
            }
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Box
        {
            public int Left, Top, Right, Bottom;
        }

        [DllImport("user32")] private static extern bool GetClientRect(IntPtr window, out Box box);
        [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string type, string title);
        [DllImport("kernel32")] private static extern uint GetCurrentProcessId();

        private const string Dll = "KKS_RTBridgeNative";
        [DllImport(Dll)] private static extern IntPtr RTB_HdrEventFunc();
        [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern int RTB_HdrDisplay(IntPtr window, [Out] float[] numbers14, [Out, MarshalAs(UnmanagedType.LPArray)] char[] name, int capacity);
        [DllImport(Dll)] private static extern int RTB_HdrOpen(IntPtr texture, IntPtr parent, int x, int y, int cx, int cy, int width, int height);
        [DllImport(Dll)] private static extern int RTB_HdrTick(int close, int again);
        [DllImport(Dll)] private static extern void RTB_HdrLook(float contrast, float depth, int byRegion, float wide);
        [DllImport(Dll)] private static extern void RTB_HdrParams(float white, float peak, int mode, int rowsUp);
        [DllImport(Dll)] private static extern void RTB_HdrSources(IntPtr mapped, IntPtr afterCurve, IntPtr afterEffects);
        [DllImport(Dll)] private static extern int RTB_HdrWhy(byte[] buffer, int capacity);
        [DllImport(Dll, CharSet = CharSet.Unicode)] private static extern void RTB_HdrDump(string path);
        [DllImport(Dll)] private static extern int RTB_HdrFigures(out double cpu, out double cpuMax, out double present, out double gpu);

        /// <summary>The next frame's back buffer written to a file (tools/hdr/check_layer.py; the render bot calls it by reflection).</summary>
        internal static void Dump(string path) => RTB_HdrDump(path);
    }
}
