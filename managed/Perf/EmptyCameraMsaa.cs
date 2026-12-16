// KKS RT Bridge, VRAM line (2026-12-11). [Performance] No MSAA for cameras that draw nothing.
//
// Found with [Performance] List cameras and their targets now (tools/vram/camera_probe.py, the line's instance, 4K, MSAA 8x): the
// game's own "Manager(Clone)/BackCamera" is enabled from the title on, depth -100 (the first camera), culling mask 0 - it draws no
// objects, it only clears - with MSAA allowed and HDR off. So every frame Unity gave it an intermediate 3840x2160 ARGB32 MSAA 8x
// target with a depth buffer (506 MB of video memory, in every scene and at the title), cleared it, resolved it and copied it to the
// screen. Multisampling a clear changes nothing: the resolve of a cleared target is the clear colour.
//
// Here: a camera that renders (enabled, on an active object) and draws nothing - culling mask 0, no command buffers, no target
// texture of its own, no image effect (OnRenderImage) on its object - has MSAA switched off, judged by those properties only (never
// by name). The value it had is kept and put back when the switch goes off, or when the camera starts drawing (its mask, buffers or
// effects change). Looked at every 2 s and on each scene load.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class EmptyCameraMsaa
    {
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        private readonly HashSet<Camera> _changed = new HashSet<Camera>();
        private readonly Dictionary<Type, bool> _hasImageEffect = new Dictionary<Type, bool>();
        private float _nextScan;
        private int _loggedCount = -1;

        internal static EmptyCameraMsaa Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var c = new EmptyCameraMsaa(config, log);
            host.StartCoroutine(c.EveryFrame());
            UnityEngine.SceneManagement.SceneManager.sceneLoaded += (scene, mode) => c._nextScan = 0f;
            return c;
        }

        private EmptyCameraMsaa(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "No MSAA for cameras that draw nothing", true,
                "2026-12-11 (VRAM line): a camera that draws no objects (culling mask 0, no command buffers, no target texture, no image " +
                "effect) gains nothing from MSAA, yet Unity gave it a screen-sized multisampled target every frame: the game's background " +
                "camera held 506 MB of video memory at 4K with MSAA 8x, at the title and in every scene. Its MSAA off; put back when this " +
                "is switched off or the camera starts drawing.");
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null;
                try
                {
                    if (!_on.Value)
                    {
                        if (_changed.Count > 0)
                            PutBackAll();
                        continue;
                    }
                    if (Time.unscaledTime < _nextScan)
                        continue;
                    _nextScan = Time.unscaledTime + 2f;
                    Step();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Empty cameras: stopped (" + e.GetType().Name + ": " + e.Message + ")");
                    PutBackAll();
                    yield break;
                }
            }
        }

        private void Step()
        {
            _changed.RemoveWhere(c => c == null);
            // a changed camera that now draws gets its MSAA back
            var back = new List<Camera>();
            foreach (Camera c in _changed)
                if (!DrawsNothing(c))
                    back.Add(c);
            foreach (Camera c in back)
            {
                c.allowMSAA = true;
                _changed.Remove(c);
            }
            foreach (Camera c in Camera.allCameras) // enabled cameras on active objects: the ones that render
                if (c != null && c.allowMSAA && DrawsNothing(c))
                {
                    c.allowMSAA = false;
                    _changed.Add(c);
                }
            if (_changed.Count != _loggedCount)
            {
                _loggedCount = _changed.Count;
                var names = new List<string>();
                foreach (Camera c in _changed)
                    names.Add("'" + c.name + "'");
                _log.LogInfo("Empty cameras: MSAA off on " + _changed.Count + " camera(s) that draw nothing" +
                             (names.Count > 0 ? " (" + string.Join(", ", names.ToArray()) + ")" : ""));
            }
        }

        private bool DrawsNothing(Camera c)
        {
            if (c.cullingMask != 0 || c.commandBufferCount > 0 || c.targetTexture != null)
                return false;
            foreach (MonoBehaviour b in c.GetComponents<MonoBehaviour>())
                if (b != null && b.enabled && HasImageEffect(b.GetType()))
                    return false;
            return true;
        }

        private bool HasImageEffect(Type t)
        {
            if (_hasImageEffect.TryGetValue(t, out bool has))
                return has;
            has = t.GetMethod("OnRenderImage", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null ||
                  t.GetMethod("OnPostRender", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) != null;
            return _hasImageEffect[t] = has;
        }

        private void PutBackAll()
        {
            foreach (Camera c in _changed)
                if (c != null)
                    c.allowMSAA = true;
            if (_changed.Count > 0)
                _log.LogInfo("Empty cameras: MSAA put back on " + _changed.Count + " camera(s)");
            _changed.Clear();
            _loggedCount = -1;
        }
    }
}
