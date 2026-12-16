// KKS RT render bot, 2026-11-12: the session's super resolution (docs/bot/超分默认.md). The lines' bot runs render with DLSS
// quality by default: a 4K single character 32.5 -> about 19 ms a frame (faster experiments), and no 4K 8x MSAA target for the
// camera (1.27 GB) and the ray tracing's per-pixel buffers at the inner size (12 / 16 GB cards). run_jobs.ps1 passes
// -rtbot-upscale <Dlss | Fsr | Bilinear | Off> (Off with -Native: the game's own resolution and MSAA) and
// -rtbot-upscale-quality <Quality | Balanced | Performance | UltraPerformance>; the bridge's two settings are set for the whole
// session and put back when the bot finishes (run_jobs.ps1 also puts the config file's two lines back, should the game not end
// its own way). A script's set() of them still works and is put back to the session's value at its bye. What actually ran goes
// into every shot's log line and json, the frame times' line and ready.json.

using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private const string UpscaleSection = "Performance", UpscaleKey = "Super resolution", UpscaleQualityKey = "Super resolution quality";
        private string _sessionUpscale, _sessionUpscaleQuality; // asked by run_jobs (null: not asked, the config as it is)
        private readonly List<KeyValuePair<ConfigEntryBase, object>> _sessionHeld = new List<KeyValuePair<ConfigEntryBase, object>>();
        private bool _sessionUpscaleApplied;

        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")]
        private static extern int RTB_UpscaleStatus(out IntPtr output, out int width, out int height, out int frames);

        private void ReadUpscaleArgs(string[] args)
        {
            int at = Array.IndexOf(args, "-rtbot-upscale");
            if (at >= 0 && at + 1 < args.Length)
                _sessionUpscale = args[at + 1];
            at = Array.IndexOf(args, "-rtbot-upscale-quality");
            if (at >= 0 && at + 1 < args.Length)
                _sessionUpscaleQuality = args[at + 1];
        }

        // once the bridge is loaded (the title, or the studio's scene system): the session's mode set, the values before kept
        private void ApplySessionUpscale()
        {
            if (_sessionUpscaleApplied)
                return;
            _sessionUpscaleApplied = true;
            if (_sessionUpscale == null && _sessionUpscaleQuality == null)
            {
                Log("super resolution for the session: not asked (run_jobs.ps1 older than the bot?): " + UpscaleNote());
                return;
            }
            foreach (KeyValuePair<string, string> want in new[]
                     {
                         new KeyValuePair<string, string>(UpscaleKey, _sessionUpscale),
                         new KeyValuePair<string, string>(UpscaleQualityKey, _sessionUpscaleQuality)
                     })
            {
                if (want.Value == null)
                    continue;
                ConfigEntryBase entry = BridgeConfig(UpscaleSection, want.Key);
                if (entry == null)
                {
                    Log("super resolution for the session: the bridge (or its setting " + want.Key + ") is not there: nothing set (a vanilla run is native)");
                    return;
                }
                try
                {
                    object before = entry.BoxedValue;
                    entry.BoxedValue = TomlTypeConverter.ConvertToValue(want.Value, entry.SettingType);
                    _sessionHeld.Add(new KeyValuePair<ConfigEntryBase, object>(entry, before));
                }
                catch (Exception e)
                {
                    Log("WARNING super resolution for the session: " + want.Key + " = " + want.Value + " not taken (" + e.Message + ")");
                }
            }
            Log("super resolution for the session: " + UpscaleNote() + " (run_jobs.ps1: native by default; -Dlss / --dlss / Session(dlss=True) for DLSS quality)");
        }

        private void PutBackSessionUpscale()
        {
            for (int i = _sessionHeld.Count - 1; i >= 0; i--)
            {
                try
                {
                    _sessionHeld[i].Key.BoxedValue = _sessionHeld[i].Value;
                    Log("put back (session): " + _sessionHeld[i].Key.Definition.Key + " = " + _sessionHeld[i].Value);
                }
                catch (Exception e)
                {
                    Log("WARNING " + _sessionHeld[i].Key.Definition.Key + " not put back: " + e.Message);
                }
            }
            _sessionHeld.Clear();
        }

        // the mode as configured and as it runs: "Dlss Quality, running 2560x1440 -> 3840x2160" / "Off (native, MSAA 8x)"
        private static string UpscaleNote()
        {
            Dictionary<string, object> s = UpscaleState();
            string mode = (string)s["mode"];
            if (mode == "none")
                return "no bridge (native, MSAA " + QualitySettings.antiAliasing + "x)";
            if (mode == "Off")
                return "Off (native, MSAA " + QualitySettings.antiAliasing + "x)";
            string note = mode + " " + s["quality"];
            note += (bool)s["running"]
                ? ", running " + s["innerWidth"] + "x" + s["innerHeight"] + " -> " + s["outputWidth"] + "x" + s["outputHeight"]
                : ", NOT running (status " + s["status"] + ": the picture stretched or native; see the bridge's log)";
            return note;
        }

        // for the shots' json and ready.json
        private static Dictionary<string, object> UpscaleState()
        {
            ConfigEntryBase mode = BridgeConfig(UpscaleSection, UpscaleKey), quality = BridgeConfig(UpscaleSection, UpscaleQualityKey);
            var s = new Dictionary<string, object>
            {
                { "mode", mode != null ? mode.GetSerializedValue() : "none" }, { "quality", quality != null ? quality.GetSerializedValue() : "" },
                { "msaa", QualitySettings.antiAliasing }, { "running", false }, { "status", 0 }
            };
            if (mode == null || mode.GetSerializedValue() == "Off")
                return s;
            int status = 0, width = 0, height = 0, frames = 0;
            try
            {
                status = RTB_UpscaleStatus(out IntPtr _, out width, out height, out frames);
            }
            catch (Exception)
            {
                status = 0; // the native bridge not loaded
            }
            float ratio;
            switch (quality != null ? quality.GetSerializedValue() : "Quality")
            {
                case "Balanced": ratio = 1.7f; break;
                case "Performance": ratio = 2f; break;
                case "UltraPerformance": ratio = 3f; break;
                default: ratio = 1.5f; break;
            }
            s["status"] = status;
            // Bilinear stretches in Unity alone (no native status)
            s["running"] = status == 1 || mode.GetSerializedValue() == "Bilinear";
            s["innerWidth"] = Mathf.Max(64, Mathf.RoundToInt(Screen.width / ratio)); // SuperResolution.PreCull's rounding
            s["innerHeight"] = Mathf.Max(64, Mathf.RoundToInt(Screen.height / ratio));
            s["outputWidth"] = status == 1 ? width : Screen.width;
            s["outputHeight"] = status == 1 ? height : Screen.height;
            s["upscaledFrames"] = frames;
            return s;
        }

        // 2026-11-12: Screencap's supersampled screenshot (what its key takes: the camera rendered at size x rate, scaled down) as a
        // command, to check it under super resolution: the camera then renders into Screencap's own target (the bridge's super
        // resolution stands aside for a camera with a target: no shrunk rect, no jitter, no upscale) at the full size
        [BotCommand("screencap", Doc = "Screencap's supersampled screenshot of what the camera sees now (its Capture: rendered at size x " +
                                       "rate, scaled down to size), saved as <name>.png with <name>.json (size, rate, seconds, the super " +
                                       "resolution before and after, the exposure). Without width / height / rate: Screencap's own settings.")]
        [BotParam("name", "string", Doc = "the picture's file name in the session folder, without .png")]
        [BotParam("width", "number", Default = "Screencap's", Unit = "px", Doc = "the picture's width")]
        [BotParam("height", "number", Default = "Screencap's", Unit = "px", Doc = "the picture's height")]
        [BotParam("rate", "number", Default = "Screencap's", Doc = "the supersampling (Screencap's downscaling rate: 2 renders 2x each way)")]
        private System.Collections.IEnumerator CmdScreencap(BotCall call)
        {
            const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static |
                                                       System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            string name = call.Need("name");
            Type type = null;
            foreach (System.Reflection.Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                if ((type = a.GetType("Screencap.ScreenshotManager", false)) != null)
                    break;
            if (type == null)
                throw new InvalidOperationException("Screencap is not installed");
            object manager = type.GetProperty("Instance", any)?.GetValue(null, null) ?? throw new InvalidOperationException("Screencap is not running");
            int Setting(string property)
            {
                var entry = type.GetProperty(property, any)?.GetValue(manager, null) as ConfigEntryBase;
                return entry != null ? Convert.ToInt32(entry.BoxedValue, CultureInfo.InvariantCulture) : 0;
            }
            int width = (int)call.Num("width", Setting("ResolutionX")), height = (int)call.Num("height", Setting("ResolutionY"));
            int rate = (int)call.Num("rate", Setting("DownscalingRate"));
            if (width <= 0 || height <= 0 || rate <= 0)
                throw new ArgumentException("no size / rate (Screencap's settings: " + width + "x" + height + " x" + rate + ")");
            System.Reflection.MethodInfo capture = type.GetMethod("Capture", any, null, new[] { typeof(int), typeof(int), typeof(int), typeof(bool) }, null)
                                                   ?? throw new MissingMethodException("Screencap.ScreenshotManager.Capture(int, int, int, bool)");
            System.Collections.IEnumerator rays = WaitRayTracingReady("screencap " + name); // 2026-11-12 (BotWatchdog.cs)
            while (rays.MoveNext())
                yield return rays.Current;
            if (RayTracingWarning != null)
                call.Result["rayTracingWarning"] = RayTracingWarning;
            Dictionary<string, object> before = UpscaleState();
            float exposureBefore = Shader.GetGlobalFloat("_KKSU_CameraExposure");
            yield return new WaitForEndOfFrame();
            float start = Time.realtimeSinceStartup;
            Texture2D picture;
            try
            {
                picture = capture.Invoke(capture.IsStatic ? null : manager, new object[] { width, height, rate, false }) as Texture2D;
            }
            catch (System.Reflection.TargetInvocationException e)
            {
                throw e.InnerException ?? e;
            }
            if (picture == null)
                throw new InvalidOperationException("Screencap's Capture gave no picture");
            float seconds = Time.realtimeSinceStartup - start;
            string file = System.IO.Path.Combine(_outDir, name + ".png");
            System.IO.File.WriteAllBytes(file, picture.EncodeToPNG());
            Color32[] pixels = picture.GetPixels32();
            double sum = 0;
            for (int i = 0; i < pixels.Length; i += 7)
                sum += (pixels[i].r + pixels[i].g + pixels[i].b) / 3.0;
            float mean = (float)(sum / Math.Max(1, (pixels.Length + 6) / 7));
            int w = picture.width, h = picture.height;
            Destroy(picture);
            // the frames after the capture: the super resolution back as it ran (the bridge's buffers sized back from the capture's)
            for (int i = 0; i < 30; i++)
                yield return null;
            Dictionary<string, object> after = UpscaleState();
            var record = new Dictionary<string, object>
            {
                { "picture", name + ".png" }, { "size", new List<object> { w, h } }, { "asked", new List<object> { width, height } }, { "rate", rate },
                { "rendered", new List<object> { width * rate, height * rate } }, { "seconds", Math.Round(seconds, 2) }, { "mean", Math.Round(mean, 1) },
                { "exposureBefore", exposureBefore }, { "exposureAfter", Shader.GetGlobalFloat("_KKSU_CameraExposure") },
                { "superResolutionBefore", before }, { "superResolutionAfter", after }, { "frame", Time.frameCount }
            };
            WriteJson(System.IO.Path.Combine(_outDir, name + ".json"), record);
            Log("screencap " + name + ".png: " + w + "x" + h + " (rendered " + width * rate + "x" + height * rate + ") in " + seconds.ToString("0.00") +
                " s, mean " + mean.ToString("F1") + "; super resolution before: " + Describe(before) + ", 30 frames after: " + Describe(after));
            foreach (KeyValuePair<string, object> pair in record)
                call.Result[pair.Key] = pair.Value;
        }

        private static string Describe(Dictionary<string, object> s) =>
            (string)s["mode"] == "Off" || (string)s["mode"] == "none"
                ? "native"
                : s["mode"] + " " + s["quality"] + ((bool)s["running"] ? " running " + s["innerWidth"] + "x" + s["innerHeight"] : " not running (status " + s["status"] + ")");

        private static string UpscaleShort()
        {
            ConfigEntryBase mode = BridgeConfig(UpscaleSection, UpscaleKey), quality = BridgeConfig(UpscaleSection, UpscaleQualityKey);
            if (mode == null || mode.GetSerializedValue() == "Off")
                return "native MSAA " + QualitySettings.antiAliasing.ToString(CultureInfo.InvariantCulture) + "x";
            return mode.GetSerializedValue() + " " + (quality != null ? quality.GetSerializedValue() : "");
        }
    }
}
