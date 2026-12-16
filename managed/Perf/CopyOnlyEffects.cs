// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md: the post-processing's 3 ms and the copies done for nothing).
// [Performance] Skip image effects that only copy: an image effect on the main camera whose OnRenderImage this frame would do
// nothing but Graphics.Blit(source, destination) - one full-screen read and write, about 0.13 ms at 4K in half floats - is
// taken out of the chain for that frame's render only: switched off just before the camera renders (Camera.onPreCull) and
// back on at the frame's end (WaitForEndOfFrame), so the game and other plugins never see it off. Which effects, and when,
// from their own IL (the game's and the plugins' assemblies, read 2026-11-11):
//   GlobalFog (Standard Assets, on every map's camera): neither distanceFog nor heightFog -> Blit(source, destination);
//   SSS_buffers_viewer (Graphics Port's subsurface scattering debug viewer): no InputBuffer -> Blit(source, destination).
// Left alone: CrossFade and CameraFrameMask's MaskComponent copy every frame too (two copies each) but keep that frame for a
// later cross-fade or mask; without it a transition would show an old picture.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class CopyOnlyEffects
    {
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        // the effects switched off for this frame's render (back on at its end)
        private readonly List<Behaviour> _off = new List<Behaviour>();
        // the camera's candidates (refreshed once a second or when the camera changes): the behaviour and its rule
        private readonly List<KeyValuePair<Behaviour, Func<Behaviour, bool>>> _candidates = new List<KeyValuePair<Behaviour, Func<Behaviour, bool>>>();
        private readonly Dictionary<Type, Func<Behaviour, bool>> _rules = new Dictionary<Type, Func<Behaviour, bool>>();
        private Camera _camera;
        private float _nextScan;
        private int _skippedFrames;
        private readonly HashSet<string> _logged = new HashSet<string>();

        internal static CopyOnlyEffects Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var effects = new CopyOnlyEffects(config, log);
            Camera.onPreCull += effects.OnPreCull;
            host.StartCoroutine(effects.FrameEnds());
            return effects;
        }

        private CopyOnlyEffects(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "Skip image effects that only copy", true,
                "2026-11-11 (M1): an image effect on the camera that would only copy the picture this frame (the game's fog with both " +
                "its fogs off, Graphics Port's scattering debug viewer with nothing to show) is left out of that frame's render: one " +
                "full-screen copy less each (about 0.13 ms at 4K). Switched off just before the camera draws and back on at the frame's " +
                "end; the game never sees it off. Effects that keep the frame for a transition (the cross-fade, the frame mask) stay.");
        }

        private void OnPreCull(Camera camera)
        {
            if (!_on.Value || camera == null || camera != Camera.main)
                return;
            if (camera != _camera || Time.unscaledTime >= _nextScan)
                Scan(camera);
            foreach (KeyValuePair<Behaviour, Func<Behaviour, bool>> entry in _candidates)
            {
                Behaviour b = entry.Key;
                if (b == null || !b.enabled || _off.Contains(b))
                    continue;
                bool copyOnly;
                try
                {
                    copyOnly = entry.Value(b);
                }
                catch (Exception)
                {
                    copyOnly = false;
                }
                if (!copyOnly)
                    continue;
                b.enabled = false;
                _off.Add(b);
                if (_logged.Add(b.GetType().FullName))
                    _log.LogInfo("Image effect " + b.GetType().FullName + " on '" + camera.name + "' only copies the picture: left out of the frames it does");
            }
            if (_off.Count > 0)
                _skippedFrames++;
        }

        private IEnumerator FrameEnds()
        {
            var end = new WaitForEndOfFrame();
            while (true)
            {
                yield return end;
                for (int i = 0; i < _off.Count; i++)
                    if (_off[i] != null)
                        _off[i].enabled = true;
                _off.Clear();
            }
        }

        private void Scan(Camera camera)
        {
            _camera = camera;
            _nextScan = Time.unscaledTime + 1f;
            _candidates.Clear();
            foreach (Behaviour b in camera.GetComponents<Behaviour>())
            {
                if (b == null)
                    continue;
                Func<Behaviour, bool> rule = RuleFor(b.GetType());
                if (rule != null)
                    _candidates.Add(new KeyValuePair<Behaviour, Func<Behaviour, bool>>(b, rule));
            }
        }

        private Func<Behaviour, bool> RuleFor(Type type)
        {
            if (_rules.TryGetValue(type, out Func<Behaviour, bool> rule))
                return rule;
            rule = null;
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            if (type.Name == "GlobalFog")
            {
                FieldInfo distance = type.GetField("distanceFog", any), height = type.GetField("heightFog", any);
                if (distance != null && height != null && distance.FieldType == typeof(bool) && height.FieldType == typeof(bool))
                    rule = b => !(bool)distance.GetValue(b) && !(bool)height.GetValue(b);
            }
            else if (type.Name == "SSS_buffers_viewer")
            {
                FieldInfo input = type.GetField("InputBuffer", any);
                if (input != null && typeof(UnityEngine.Object).IsAssignableFrom(input.FieldType))
                    rule = b => (UnityEngine.Object)input.GetValue(b) == null;
            }
            _rules[type] = rule;
            return rule;
        }
    }
}
