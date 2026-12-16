// KKS RT render bot, 2026-11-13 (with DLSS / FSR on, near and far looked as if a depth of field were forced on): the main
// camera's image effects for experiments. camera_effects lists what draws on the camera's picture - its components with an
// OnRenderImage (the game's Standard Assets effects, other plugins') and the post-processing stack's effects in the volumes that
// reach it - with their on / off state and their numeric settings; camera_effect turns one kind on or off (by its type, a test
// tool) until the script says bye.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        // what camera_effect changed, per script: put back at its bye
        private readonly Dictionary<string, List<KeyValuePair<Action, string>>> _effectsHeld = new Dictionary<string, List<KeyValuePair<Action, string>>>();

        private static Camera EffectsCamera() => Camera.main;

        // 2026-11-13: the bot keeps depth of field off while it drives the camera (0.6.2: the renders judge the lighting, and
        // the game's own volume focuses on the player, so a far view came out blurred). A script that switches a depth-of-field
        // component on with camera_effect means it: this says so, and RtBot's LateUpdate and NoDepthOfField stand back
        private bool _allowDof;
        internal bool AllowDepthOfField => _allowDof;

        // the post-processing stack's effect settings in every volume (UnityEngine.Rendering.PostProcessing, by reflection)
        private static IEnumerable<KeyValuePair<string, object>> StackSettings()
        {
            foreach (MonoBehaviour v in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (v == null || v.GetType().FullName != "UnityEngine.Rendering.PostProcessing.PostProcessVolume" || !v.gameObject.scene.IsValid())
                    continue;
                object profile = v.GetType().GetField("sharedProfile", AnyInstance)?.GetValue(v) ?? v.GetType().GetField("profile", AnyInstance)?.GetValue(v);
                if (profile == null)
                    continue;
                if (!(profile.GetType().GetField("settings", AnyInstance)?.GetValue(profile) is IList settings))
                    continue;
                foreach (object s in settings)
                    if (s != null)
                        yield return new KeyValuePair<string, object>(v.name + (v.enabled ? "" : " (volume off)"), s);
            }
        }

        private static Dictionary<string, object> Numbers(object o)
        {
            var d = new Dictionary<string, object>();
            for (Type t = o.GetType(); t != null && t != typeof(MonoBehaviour) && t != typeof(ScriptableObject) && t != typeof(object); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(AnyInstance | BindingFlags.DeclaredOnly))
                {
                    object v;
                    try { v = f.GetValue(o); } catch (Exception) { continue; }
                    if (v is float || v is int || v is bool || v is Enum)
                        d[f.Name] = v is Enum ? (object)v.ToString() : v;
                    else if (v != null && v.GetType().GetField("value", AnyInstance) is FieldInfo inner && v.GetType().GetField("overrideState", AnyInstance) != null)
                    {
                        object iv = inner.GetValue(v); // a post-processing parameter: its value and whether the profile overrides it
                        if (iv is float || iv is int || iv is bool || iv is Enum)
                            d[f.Name] = iv is Enum ? (object)iv.ToString() : iv;
                    }
                }
            return d;
        }

        [BotCommand("camera_effects", Doc = "What draws on the main camera's picture: its components with an OnRenderImage (enabled or not, their " +
                                            "numeric settings) and the post-processing stack's effects in the volumes (active or not). Result: " +
                                            "camera, rect, components [{type, enabled, settings}], stack [{volume, type, active, settings}].")]
        private IEnumerator CmdCameraEffects(BotCall call)
        {
            Camera camera = EffectsCamera() ?? throw new InvalidOperationException("no main camera");
            var components = new List<object>();
            foreach (MonoBehaviour b in camera.GetComponents<MonoBehaviour>())
            {
                if (b == null || b.GetType().GetMethod("OnRenderImage", AnyInstance) == null)
                    continue;
                components.Add(new Dictionary<string, object> { { "type", b.GetType().FullName }, { "enabled", b.enabled }, { "settings", Numbers(b) } });
            }
            var stack = new List<object>();
            foreach (KeyValuePair<string, object> s in StackSettings())
            {
                bool active = s.Value.GetType().GetField("active", AnyInstance)?.GetValue(s.Value) is bool a && a;
                stack.Add(new Dictionary<string, object> { { "volume", s.Key }, { "type", s.Value.GetType().FullName }, { "active", active }, { "settings", Numbers(s.Value) } });
            }
            call.Result["camera"] = camera.name;
            call.Result["rect"] = camera.rect.ToString();
            call.Result["components"] = components;
            call.Result["stack"] = stack;
            Log("camera_effects on '" + camera.name + "': " + string.Join(", ", components.Cast<Dictionary<string, object>>().Select(c => c["type"] + (((bool)c["enabled"]) ? "" : " (off)")).ToArray()) +
                "; stack " + string.Join(", ", stack.Cast<Dictionary<string, object>>().Where(c => (bool)c["active"]).Select(c => c["type"]).ToArray()));
            yield break;
        }

        // 2026-12-12 (the skin line): what another plugin does when it gives a material the card's own shader back (Material Editor's
        // reload): the body's skin is taken from the bridge's shader for a while, to see whether it is skin again once taken back
        [BotCommand("body_shader", Caps = "config", Doc = "A TEST TOOL: every woman's body material put on this shader, as another plugin would, then " +
                                                         "left for seconds. Result: each material's shader and skin class before, right after and at the end.")]
        [BotParam("shader", "string", Doc = "the shader's full name, e.g. Koikano/main_skin")]
        [BotParam("seconds", "float", Doc = "how long to wait for the bridge (default 4)")]
        private IEnumerator CmdBodyShader(BotCall call)
        {
            string name = call.Need("shader");
            Shader shader = Resources.FindObjectsOfTypeAll<Shader>().FirstOrDefault(s => s != null && s.name == name) ?? Shader.Find(name) ??
                            throw new ArgumentException("no shader '" + name + "' loaded");
            int classId = Shader.PropertyToID("_KKSU_Class");
            Func<Material, string> state = m => m.shader.name + " class " + (m.HasProperty(classId) ? m.GetFloat(classId).ToString("0") : "none");
            var materials = new List<Material>();
            foreach (ChaControl c in FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.rendBody != null))
                materials.AddRange(c.rendBody.sharedMaterials.Where(m => m != null && m.shader != null && m.shader.name.StartsWith("KKSUnified/Skin", StringComparison.Ordinal)));
            List<string> before = materials.Select(state).ToList();
            foreach (Material m in materials)
                m.shader = shader;
            List<string> given = materials.Select(state).ToList();
            yield return new WaitForSecondsRealtime((float)call.Num("seconds", 4));
            call.Result["before"] = before.Cast<object>().ToList();
            call.Result["given"] = given.Cast<object>().ToList();
            call.Result["after"] = materials.Select(m => (object)(m == null ? "gone" : state(m))).ToList();
            Log("body_shader '" + name + "' on " + materials.Count + " materials: " + string.Join("; ", call.Result["after"] is List<object> l ? l.Select(o => o.ToString()).ToArray() : new string[0]));
        }

        [BotCommand("camera_effect", Caps = "config", Doc = "A TEST TOOL: every main-camera component of this type (its full type name, as " +
                                                           "camera_effects lists it) enabled or not, and every post-processing effect of this type " +
                                                           "in the volumes active or not, until the script says bye. Result: how many of each.")]
        [BotParam("type", "string", Doc = "the full type name, e.g. UnityStandardAssets.ImageEffects.DepthOfField")]
        [BotParam("enabled", "bool", Doc = "on (true) or off (false)")]
        private IEnumerator CmdCameraEffect(BotCall call)
        {
            string type = call.Need("type");
            bool on = call.Flag("enabled", false);
            Camera camera = EffectsCamera() ?? throw new InvalidOperationException("no main camera");
            if (!_effectsHeld.TryGetValue(call.Client, out List<KeyValuePair<Action, string>> held))
                _effectsHeld[call.Client] = held = new List<KeyValuePair<Action, string>>();
            int components = 0, stack = 0;
            foreach (MonoBehaviour b in camera.GetComponents<MonoBehaviour>())
            {
                if (b == null || b.GetType().FullName != type)
                    continue;
                bool was = b.enabled;
                MonoBehaviour target = b;
                held.Add(new KeyValuePair<Action, string>(() => { if (target != null) target.enabled = was; }, type + " on '" + camera.name + "' enabled = " + was));
                b.enabled = on;
                components++;
            }
            foreach (KeyValuePair<string, object> s in StackSettings())
            {
                if (s.Value.GetType().FullName != type)
                    continue;
                FieldInfo active = s.Value.GetType().GetField("active", AnyInstance);
                if (active == null)
                    continue;
                object was = active.GetValue(s.Value), target = s.Value;
                held.Add(new KeyValuePair<Action, string>(() => active.SetValue(target, was), type + " in " + s.Key + " active = " + was));
                active.SetValue(s.Value, on);
                stack++;
            }
            if (type.IndexOf("DepthOfField", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                _allowDof = on;
                call.Result["depthOfFieldHeldOff"] = !on;
                Log("camera_effect: the bot " + (on ? "no longer forces depth of field off" : "forces depth of field off again"));
            }
            call.Result["components"] = components;
            call.Result["stack"] = stack;
            Log("camera_effect " + type + " " + (on ? "on" : "off") + ": " + components + " camera components, " + stack + " post-processing effects");
            yield break;
        }

        // ---- 2026-11-13 (DLSS's edges flicker in motion - wind, fast characters, the camera): a steady
        // camera move for the upscalers' motion checks. The pinned pose (the last shots') turns or orbits at a fixed rate in game
        // time, applied where the pin is (every camera's pre-cull), for the seconds asked; then it stays where it got to
        private bool _panning;
        private float _panStart, _panSeconds, _panRate, _panDistance;
        private Vector3 _panBasePosition;
        private Quaternion _panBaseRotation;

        [BotCommand("camera_pan", Doc = "Moves the camera the last shots left (pinned) at a steady rate for some seconds of game time, in " +
                                        "the background (returns at once: start a burst next): turned about the vertical where it stands " +
                                        "(distance 0) or orbited about the point that far ahead. For the upscalers' motion checks.")]
        [BotParam("rate", "number", Default = "20", Unit = "deg/s", Doc = "the turn's speed (negative: the other way)")]
        [BotParam("seconds", "number", Default = "3", Unit = "s", Doc = "how long (game time)")]
        [BotParam("distance", "number", Default = "0", Unit = "m", Doc = "0 turns in place; more orbits about the point this far ahead")]
        private IEnumerator CmdCameraPan(BotCall call)
        {
            if (_pinned == null)
                throw new InvalidOperationException("no pinned camera: shots first");
            _panBasePosition = _pinPosition;
            _panBaseRotation = _pinRotation;
            _panRate = (float)call.Num("rate", 20);
            _panSeconds = Mathf.Max(0f, (float)call.Num("seconds", 3));
            _panDistance = Mathf.Max(0f, (float)call.Num("distance", 0));
            _panStart = Time.time;
            _panning = true;
            call.Result["frame"] = Time.frameCount;
            call.Result["gameTime"] = Time.time;
            Log("camera_pan " + _panRate.ToString("0.#") + " deg/s for " + _panSeconds.ToString("0.#") + " s" +
                (_panDistance > 0f ? " about the point " + _panDistance.ToString("0.##") + " m ahead" : " in place"));
            yield break;
        }

        // 2026-11-13: a running pan ended where it got to (shots place their own camera; a script's bye leaves none running)
        private void StopPan(string why)
        {
            if (!_panning)
                return;
            _panning = false;
            Log("camera_pan stopped by " + why + " at frame " + Time.frameCount);
        }

        // in PinCamera (Camera.onPreCull): this frame's pose of the pan
        private void PanStep()
        {
            if (!_panning)
                return;
            float t = Mathf.Min(Time.time - _panStart, _panSeconds);
            Quaternion turn = Quaternion.AngleAxis(_panRate * t, Vector3.up);
            Vector3 pivot = _panBasePosition + _panBaseRotation * Vector3.forward * _panDistance;
            _pinRotation = turn * _panBaseRotation;
            _pinPosition = pivot + turn * (_panBasePosition - pivot);
            if (Time.time - _panStart >= _panSeconds)
            {
                _panning = false;
                Log("camera_pan done at frame " + Time.frameCount);
            }
        }

        // PutBack's part for camera_effect
        private void PutBackEffects(string client)
        {
            if (!_effectsHeld.TryGetValue(client, out List<KeyValuePair<Action, string>> held))
                return;
            for (int i = held.Count - 1; i >= 0; i--)
            {
                try
                {
                    held[i].Key();
                    Log("put back: " + held[i].Value);
                }
                catch (Exception e)
                {
                    Log("WARNING not put back: " + held[i].Value + " (" + e.Message + ")");
                }
            }
            _effectsHeld.Remove(client);
            _allowDof = false; // 2026-11-13: the bot keeps depth of field off again once the script is gone
        }
    }
}
