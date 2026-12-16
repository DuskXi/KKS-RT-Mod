// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md). [Performance] Character outlines up to (m): characters farther
// from the camera than this draw no outline. The outline is a pass of its own on every character material (an inverted hull
// drawn once more per renderer): seventeen characters, 1215 materials, it cost 2.5 ms a frame (the main thread 2.3 ms drawing it,
// the GPU 2.1 ms). At group distances it is a pixel or two wide at 4K (2026-11-11: no outline in the distance).
// Only a pass named "Outline" (Material.FindPass) is switched; a material shared by a near character keeps it. The distance is
// to the character's middle, scaled to a 60 degree vertical view (a long lens brings a character near: it keeps its outline),
// with half a metre each way so a character on the edge does not flicker.

using System;
using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class OutlineLod
    {
        private sealed class Entry
        {
            internal readonly List<Material> Materials = new List<Material>();
            internal bool Far;
        }

        private readonly ConfigEntry<float> _distance;
        private readonly ManualLogSource _log;
        private readonly Dictionary<ChaControl, Entry> _characters = new Dictionary<ChaControl, Entry>();
        private readonly Dictionary<Material, bool> _state = new Dictionary<Material, bool>(); // what each material was set to
        private readonly HashSet<Material> _near = new HashSet<Material>();
        private readonly List<Material> _scratch = new List<Material>();
        private readonly List<ChaControl> _gone = new List<ChaControl>();
        private float _scanAt;
        private int _loggedFar = -1;
        private bool _forced;

        internal static OutlineLod Install(ConfigFile config, ManualLogSource log, MonoBehaviour host)
        {
            var lod = new OutlineLod(config, log);
            host.StartCoroutine(lod.EveryFrame());
            return lod;
        }

        private OutlineLod(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _distance = config.Bind("Performance", "Character outlines up to (m)", 8f, new ConfigDescription(
                "2026-11-11 (M1): characters farther from the camera than this draw no outline (a pixel or two wide there at 4K; the " +
                "outline pass is drawn once more for every character material: seventeen characters 2.5 ms a frame). Measured at a " +
                "60 degree view (zoomed in, a far character counts as near). 0: every character keeps its outline.",
                new AcceptableValueRange<float>(0f, 100f)));
        }

        private IEnumerator EveryFrame()
        {
            while (true)
            {
                yield return null; // after Update (characters moved, outfits changed), before the cameras render
                try
                {
                    Step();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Character outlines: " + e.Message);
                    RestoreAll();
                    _scanAt = Time.unscaledTime + 5f;
                }
            }
        }

        private void Step()
        {
            // the measurement switch owns the passes while it is on; afterwards everything is set again from here
            if (QualityOverrides.OutlinesForcedOff)
            {
                _forced = true;
                return;
            }
            if (_forced)
            {
                _forced = false;
                _state.Clear();
                _scanAt = 0f;
            }
            float limit = _distance.Value;
            if (limit <= 0f)
            {
                RestoreAll();
                return;
            }
            Camera camera = Camera.main;
            if (camera == null)
                return;
            if (Time.unscaledTime >= _scanAt)
            {
                _scanAt = Time.unscaledTime + 2f;
                Scan();
            }
            float scale = camera.orthographic ? 1f : Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad) / Mathf.Tan(30f * Mathf.Deg2Rad);
            Vector3 eye = camera.transform.position;
            int far = 0;
            _near.Clear();
            foreach (var pair in _characters)
            {
                if (pair.Key == null)
                    continue;
                Transform root = pair.Key.transform;
                float distance = Vector3.Distance(eye, root.position + root.up * 0.9f) * scale;
                Entry entry = pair.Value;
                entry.Far = entry.Far ? distance > limit - 0.5f : distance > limit + 0.5f;
                if (entry.Far)
                    far++;
                else
                    foreach (Material m in entry.Materials)
                        _near.Add(m);
            }
            foreach (var pair in _characters)
                foreach (Material m in pair.Value.Materials)
                    Set(m, _near.Contains(m));
            if (far != _loggedFar)
            {
                _loggedFar = far;
                _log.LogInfo("Character outlines: " + far + " of " + _characters.Count + " characters beyond " + limit.ToString("0.#") + " m draw none");
            }
        }

        // the characters and their materials with an outline pass (outfits and accessories change: every 2 s)
        private void Scan()
        {
            var seen = new HashSet<ChaControl>();
            foreach (ChaControl character in UnityEngine.Object.FindObjectsOfType<ChaControl>())
            {
                seen.Add(character);
                if (!_characters.TryGetValue(character, out Entry entry))
                    _characters[character] = entry = new Entry();
                entry.Materials.Clear();
                foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.GetSharedMaterials(_scratch);
                    foreach (Material m in _scratch)
                        if (m != null && Eligible(m) && !entry.Materials.Contains(m))
                            entry.Materials.Add(m);
                }
            }
            _gone.Clear();
            foreach (ChaControl character in _characters.Keys)
                if (character == null || !seen.Contains(character))
                    _gone.Add(character);
            foreach (ChaControl character in _gone)
                _characters.Remove(character);
            // materials no longer on any character: given back as they were
            var live = new HashSet<Material>();
            foreach (Entry entry in _characters.Values)
                foreach (Material m in entry.Materials)
                    live.Add(m);
            var dropped = new List<Material>();
            foreach (Material m in _state.Keys)
                if (!live.Contains(m))
                    dropped.Add(m);
            foreach (Material m in dropped)
            {
                if (m != null && !_state[m])
                    m.SetShaderPassEnabled("Always", true);
                _state.Remove(m);
            }
        }

        // switching LightMode Always switches every untagged pass of the material: only shaders whose passes other than the
        // outline are all known tagged ones (ours and the game's character shaders), decided once per shader
        private static readonly HashSet<string> Tagged = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "FORWARD", "SHADOWCASTER", "MOTIONVECTORS", "MOTIONVECTORSCUT", "KKSUSKINIRRADIANCE", "META", "FORWARDADD", "FORWARD_DELTA", "DEFERRED"
        };
        private readonly Dictionary<Shader, bool> _eligible = new Dictionary<Shader, bool>();

        private bool Eligible(Material m)
        {
            Shader shader = m.shader;
            if (shader == null)
                return false;
            if (_eligible.TryGetValue(shader, out bool known))
                return known;
            int outline = m.FindPass("OUTLINE");
            if (outline < 0)
                outline = m.FindPass("Outline");
            bool ok = outline >= 0;
            for (int i = 0; ok && i < m.passCount; i++)
                if (i != outline && !Tagged.Contains(m.GetPassName(i) ?? ""))
                    ok = false;
            _eligible[shader] = ok;
            // every character shader once: its passes, and whether its outline is switched
            var names = new System.Text.StringBuilder();
            for (int i = 0; i < m.passCount; i++)
                names.Append(i == 0 ? "" : ", ").Append('"').Append(m.GetPassName(i)).Append('"');
            _log.LogInfo("Character outlines: '" + shader.name + "' passes [" + names + "]: " +
                         (ok ? "outline switched" : outline >= 0 ? "left alone (a pass other than the outline is not a known tagged one)" : "no pass named Outline"));
            return ok;
        }

        // the outline pass is untagged (LightMode Always): switched by that tag, only on materials that have the pass
        private void Set(Material m, bool on)
        {
            if (m == null)
                return;
            if (_state.TryGetValue(m, out bool now) && now == on)
                return;
            m.SetShaderPassEnabled("Always", on);
            _state[m] = on;
        }

        private void RestoreAll()
        {
            foreach (var pair in _state)
                if (pair.Key != null && !pair.Value)
                    pair.Key.SetShaderPassEnabled("Always", true);
            _state.Clear();
            if (_loggedFar != 0 && _characters.Count > 0)
                _loggedFar = -1;
        }
    }
}
