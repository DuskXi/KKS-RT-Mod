// KKS RT Bridge (2026-11-11: the studio's two uses, real-time rendering and full-quality rendering for video). [Performance] Full quality while
// recording: while frames are being recorded - Unity's fixed capture frame rate set (Time.captureFramerate / captureDeltaTime,
// what frame-by-frame recorders such as VideoExport set while they record: each frame then advances the scene by the same step
// however long it takes to render) or a recorder's MaterialSystem.RequestCapture - the frame rate does not matter, so the
// bridge renders at its best: native resolution (no super resolution), the ray tracing's Ultra level at half size, the
// indirect light's new rays every frame, no foliage / outline / small-part LOD. When recording stops every setting is put back
// as it was. The settings file is not written meanwhile (a crash while recording leaves the user's own values in it).

using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class CaptureMode
    {
        private static readonly string[][] Profile =
        {
            new[] { "Performance", "Super resolution", "Off" },
            new[] { "Performance", "Ray tracing resolution", "Half" },
            new[] { "Performance", "Indirect light: new rays every other frame", "false" },
            new[] { "Performance", "Foliage LOD", "false" },
            new[] { "Performance", "Character outlines up to (m)", "0" },
            new[] { "Performance", "Character parts smaller than (px) not drawn", "0" },
        };

        private readonly ConfigFile _config;
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        private Dictionary<ConfigDefinition, string> _saved; // non-null while the profile is applied
        private bool _saveWas;

        internal static bool Active { get; private set; }

        internal static CaptureMode Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var mode = new CaptureMode(config, log);
            host.StartCoroutine(mode.EveryFrame());
            return mode;
        }

        private CaptureMode(ConfigFile config, ManualLogSource log)
        {
            _config = config;
            _log = log;
            _on = config.Bind("Performance", "Full quality while recording", true,
                "2026-11-11: while a recorder takes frames one by one (Unity's fixed capture frame rate, as VideoExport sets it while it " +
                "records), render at the best quality, the frame rate does not matter then: native resolution, the ray tracing's " +
                "Ultra level at half size, new indirect light rays every frame, no LOD. Everything is put back when recording stops.");
        }

        private static bool Recording()
        {
            if (Time.captureFramerate > 0 || Time.captureDeltaTime > 0f)
                return true;
            try
            {
                return MaterialSystem.TryGetCapture(out RenderQuality _, out float _, out string _);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null;
                try
                {
                    bool want = _on.Value && Recording();
                    if (want && _saved == null)
                        Begin();
                    else if (!want && _saved != null)
                        End();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Full quality while recording: " + e.Message);
                }
            }
        }

        private void Begin()
        {
            _saved = new Dictionary<ConfigDefinition, string>();
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in _config)
                _saved[pair.Key] = pair.Value.GetSerializedValue();
            _saveWas = _config.SaveOnConfigSet;
            _config.SaveOnConfigSet = false;
            Ui.RtQuality.Apply(_config, Ui.RtQualityLevel.Ultra, _log);
            int set = 0;
            foreach (string[] row in Profile)
            {
                var definition = new ConfigDefinition(row[0], row[1]);
                if (!_config.ContainsKey(definition))
                    continue;
                _config[definition].SetSerializedValue(row[2]);
                set++;
            }
            Active = true;
            _log.LogInfo("Full quality while recording: on (capture frame rate " + Time.captureFramerate + "; Ultra, native resolution, " + set +
                         " more settings)");
        }

        private void End()
        {
            int restored = 0;
            foreach (KeyValuePair<ConfigDefinition, string> pair in _saved)
            {
                if (!_config.ContainsKey(pair.Key))
                    continue;
                ConfigEntryBase entry = _config[pair.Key];
                if (entry.GetSerializedValue() == pair.Value)
                    continue;
                entry.SetSerializedValue(pair.Value);
                restored++;
            }
            _saved = null;
            _config.SaveOnConfigSet = _saveWas;
            Active = false;
            _log.LogInfo("Full quality while recording: off (" + restored + " settings put back)");
        }
    }
}
