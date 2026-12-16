// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md): measurement switches for what the main camera's CPU time goes to
// with many characters once super resolution has made the frame CPU-bound (seventeen characters: the main camera 14.5 ms of the
// main thread; Unity's own profiler markers for its parts give no data in the game's release player). Each one changes one of
// Unity's quality settings and puts the game's value back when set to its default:
//   the game's cascaded shadow maps (the key light's mask is the darker of them and the ray-traced shadows in Mixed mode),
//   the per-pixel lights (each one beyond the first draws every lit renderer again, forward add),
//   realtime reflection probes (each one refreshed renders the scene six times).
// Measurements only (the pictures change); [Performance], debug layer.

using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class QualityOverrides
    {
        private readonly ConfigEntry<float> _shadowDistance;
        private readonly ConfigEntry<int> _pixelLights;
        private readonly ConfigEntry<bool> _noProbes;
        private readonly ConfigEntry<bool> _noShadows;
        private int _gameShadows = -1;
        private readonly ConfigEntry<bool> _noOutlines;
        private bool _outlinesOff;
        internal static bool OutlinesForcedOff; // OutlineLod leaves the passes alone while this is on
        private readonly ConfigEntry<bool> _noCharacters;
        private readonly ConfigEntry<bool> _noTessellation;
        private readonly System.Collections.Generic.Dictionary<Material, Shader> _untessellated = new System.Collections.Generic.Dictionary<Material, Shader>();
        private readonly System.Collections.Generic.Dictionary<Shader, Shader> _plainOf = new System.Collections.Generic.Dictionary<Shader, Shader>();
        private float _tessAt;
        private readonly System.Collections.Generic.HashSet<Renderer> _hidden = new System.Collections.Generic.HashSet<Renderer>();
        private float _hiddenAt;
        private float _outlinesAt;
        private readonly System.Collections.Generic.HashSet<Material> _outlineMaterials = new System.Collections.Generic.HashSet<Material>();
        private readonly ManualLogSource _log;
        private float _gameShadowDistance = -1f;
        private int _gamePixelLights = -1;
        private int _gameProbes = -1; // -1 not taken, 0 / 1 the game's value
        private DepthTextureMode _loggedDepth = (DepthTextureMode)(-1);

        internal QualityOverrides(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _shadowDistance = config.Bind("Performance", "Debug game shadow distance (m)", 0f, new ConfigDescription(
                "2026-11-11 (measurements): the game's shadow map distance set to this (0: the game's own). A small value leaves Unity's " +
                "cascaded shadow maps nearly empty: what they cost the main thread and the GPU.", new AcceptableValueRange<float>(0f, 500f)));
            _pixelLights = config.Bind("Performance", "Debug pixel lights", -1, new ConfigDescription(
                "2026-11-11 (measurements): Unity's per-pixel light count set to this (-1: the game's own). Each one beyond the first " +
                "draws every renderer it lights again.", new AcceptableValueRange<int>(-1, 8)));
            _noProbes = config.Bind("Performance", "Debug realtime reflection probes off", false,
                "2026-11-11 (measurements): Unity's realtime reflection probes off (each one refreshed renders the scene six times).");
            _noShadows = config.Bind("Performance", "Debug game shadows off", false,
                "2026-11-11 (measurements): Unity's shadows off altogether (no shadow maps, no screen-space shadow mask: with a " +
                "shadowed directional light Unity draws its depth pass whatever the camera asks for). With Debug main camera without " +
                "depth texture: what the depth pass costs. The ray-traced shadows are lost meanwhile (they go into that mask).");
            _noOutlines = config.Bind("Performance", "Debug character outlines off", false,
                "2026-11-11 (measurements): the characters' outline pass (the untagged pass of their materials, drawn once more per " +
                "renderer) switched off: what drawing it costs the main thread with many characters.");
            _noCharacters = config.Bind("Performance", "Debug characters not drawn by Unity", false,
                "2026-11-11 (measurements): every character renderer's forceRenderingOff (Unity culls and draws none of them; the ray " +
                "tracing keeps them): what drawing the characters costs the main thread. The characters vanish from the picture.");
            _noTessellation = config.Bind("Performance", "Debug characters without tessellation", false,
                "2026-11-11 (measurements): every character material on a tessellated shader (name with Tess) moved to the same shader " +
                "without it (the name without Tess) while on: what the tessellation stages cost the GPU with many characters.");
            // what the main camera asks for as it renders (the depth pass measurement: whether another script asks for it again)
            Camera.onPreRender += camera =>
            {
                if (camera != Camera.main || camera.depthTextureMode == _loggedDepth)
                    return;
                _loggedDepth = camera.depthTextureMode;
                _log.LogInfo("Debug quality: the main camera renders with depth texture mode " + _loggedDepth);
            };
        }

        // once a frame (Update): the switches as set
        internal void Apply()
        {
            Override(_shadowDistance.Value > 0f, ref _gameShadowDistance, QualitySettings.shadowDistance, _shadowDistance.Value,
                     v => QualitySettings.shadowDistance = v, "shadow distance");
            float lights = _pixelLights.Value;
            float gameLights = _gamePixelLights;
            Override(_pixelLights.Value >= 0, ref gameLights, QualitySettings.pixelLightCount, lights,
                     v => QualitySettings.pixelLightCount = (int)v, "pixel lights");
            _gamePixelLights = (int)gameLights;
            float probes = _gameProbes;
            Override(_noProbes.Value, ref probes, QualitySettings.realtimeReflectionProbes ? 1f : 0f, 0f,
                     v => QualitySettings.realtimeReflectionProbes = v > 0.5f, "realtime reflection probes");
            _gameProbes = (int)probes;
            float shadows = _gameShadows;
            Override(_noShadows.Value, ref shadows, (float)(int)QualitySettings.shadows, (float)(int)ShadowQuality.Disable,
                     v => QualitySettings.shadows = (ShadowQuality)(int)v, "shadows");
            _gameShadows = (int)shadows;
            Outlines();
            Characters();
            Tessellation();
        }

        private void Tessellation()
        {
            if (!_noTessellation.Value)
            {
                if (_untessellated.Count == 0)
                    return;
                foreach (var pair in _untessellated)
                    if (pair.Key != null && pair.Value != null)
                        UnifiedShading.ChangeShader(pair.Key, pair.Value); // 2026-12-12: with our own values (its class)
                _log.LogInfo("Debug quality: tessellation back on (" + _untessellated.Count + " materials)");
                _untessellated.Clear();
                return;
            }
            if (_untessellated.Count > 0 && Time.unscaledTime < _tessAt)
                return;
            _tessAt = Time.unscaledTime + 2f;
            int before = _untessellated.Count;
            foreach (ChaControl character in Object.FindObjectsOfType<ChaControl>())
                foreach (Renderer r in character.GetComponentsInChildren<Renderer>(true))
                    foreach (Material m in r.sharedMaterials)
                    {
                        if (m == null || m.shader == null || _untessellated.ContainsKey(m) || m.shader.name.IndexOf("Tess", System.StringComparison.Ordinal) < 0)
                            continue;
                        Shader original = m.shader;
                        if (!_plainOf.TryGetValue(original, out Shader plain))
                        {
                            string plainName = original.name.Replace("Tess", "");
                            plain = UnifiedShading.Current?.ByName(plainName) ?? Shader.Find(plainName);
                            // xukmi's own tessellated shaders (cards the unification leaves on them): the unified one of the same kind
                            if (plain == null && plainName.StartsWith("xukmi/", System.StringComparison.Ordinal))
                                plain = UnifiedShading.Current?.ByName("KKSUnified/" + plainName.Substring("xukmi/".Length));
                            _plainOf[original] = plain;
                            _log.LogInfo("Debug quality: '" + original.name + "' -> " + (plain != null ? "'" + plain.name + "'" : "no plain shader (left)"));
                        }
                        if (plain == null)
                            continue;
                        UnifiedShading.ChangeShader(m, plain);
                        _untessellated[m] = original;
                    }
            if (_untessellated.Count != before)
                _log.LogInfo("Debug quality: characters without tessellation (" + _untessellated.Count + " materials)");
        }

        private void Characters()
        {
            bool off = _noCharacters.Value;
            if (!off)
            {
                if (_hidden.Count == 0)
                    return;
                foreach (Renderer r in _hidden)
                    if (r != null)
                        r.forceRenderingOff = false;
                _log.LogInfo("Debug quality: characters drawn again (" + _hidden.Count + " renderers)");
                _hidden.Clear();
                return;
            }
            if (_hidden.Count > 0 && Time.unscaledTime < _hiddenAt)
                return;
            _hiddenAt = Time.unscaledTime + 2f;
            int before = _hidden.Count;
            foreach (ChaControl character in Object.FindObjectsOfType<ChaControl>())
                foreach (Renderer r in character.GetComponentsInChildren<Renderer>(true))
                    if (r != null && _hidden.Add(r))
                        r.forceRenderingOff = true;
            if (_hidden.Count != before)
                _log.LogInfo("Debug quality: characters not drawn by Unity (" + _hidden.Count + " renderers)");
        }

        // the outline pass is untagged (LightMode Always): off per material; the characters looked at again every 2 s (new ones)
        private void Outlines()
        {
            bool off = _noOutlines.Value;
            OutlinesForcedOff = off;
            if (!off && !_outlinesOff)
                return;
            if (!off)
            {
                foreach (Material m in _outlineMaterials)
                    if (m != null)
                        m.SetShaderPassEnabled("Always", true);
                _outlineMaterials.Clear();
                _outlinesOff = false;
                _log.LogInfo("Debug quality: character outlines back on");
                return;
            }
            if (_outlinesOff && Time.unscaledTime < _outlinesAt)
                return;
            _outlinesAt = Time.unscaledTime + 2f;
            int before = _outlineMaterials.Count;
            foreach (ChaControl character in Object.FindObjectsOfType<ChaControl>())
                foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
                    foreach (Material m in renderer.sharedMaterials)
                        if (m != null && _outlineMaterials.Add(m))
                            m.SetShaderPassEnabled("Always", false);
            if (!_outlinesOff || _outlineMaterials.Count != before)
                _log.LogInfo("Debug quality: character outlines off (" + _outlineMaterials.Count + " materials)");
            _outlinesOff = true;
        }

        // on: the game's value kept once, ours set when it differs; off: the game's value back once
        private void Override(bool on, ref float game, float now, float ours, System.Action<float> set, string name)
        {
            if (on)
            {
                if (game < 0f)
                {
                    game = now;
                    _log.LogInfo("Debug quality: " + name + " " + now + " -> " + ours);
                }
                if (now != ours)
                    set(ours);
            }
            else if (game >= 0f)
            {
                set(game);
                _log.LogInfo("Debug quality: " + name + " back to " + game);
                game = -1f;
            }
        }
    }
}
