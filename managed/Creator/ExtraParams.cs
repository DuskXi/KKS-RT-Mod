// KKS RT Bridge, 2026-11-12 (creator tools): the two material parameters the bridge did not apply until now, applied wherever a
// rule (or the material's own _KKSRT_* value) sets them - so what the creator panel changes is a rule like any other and a pack
// written from it works without the panel:
//   baseColor (glTF baseColorFactor, linear RGBA): the unified shaders' colour multiplier _KKSU_BaseTint (KKSULights.cginc,
//     every character and room shader, w 1 when set), on the albedo as drawn - Koikatsu's plain clothes have their dye baked
//     into the texture and no colour of their own (2026-11-12: writing _Color did nothing on them); the rays get it too
//     (RtBridgePlugin asks TryTint: SendMaterialColor, RoomMaterial);
//   emissiveStrength (KHR_materials_emissive_strength): a factor on the material's own glow (_EmissionIntensity on the unified
//     character shaders, else _EmissionColor's RGB: Unity Standard, RoomStandard).
// The material's own values are kept and put back when no rule sets them any more. Looked at once a second, and only while some
// rule in the rule set writes one of them (or a material still carries an applied value): otherwise this costs nothing.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;

namespace KKSRTBridge.Creator
{
    internal static class ExtraParams
    {
        private sealed class Saved
        {
            internal bool Colour;
            internal Color Tint; // linear
            internal bool Glow;
            internal bool Intensity; // the glow is _EmissionIntensity (else _EmissionColor)
            internal float OwnIntensity;
            internal Color OwnGlow;
            internal float Strength = 1f;
        }

        private static readonly int BaseTintId = Shader.PropertyToID("_KKSU_BaseTint");
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");
        private static readonly int EmissionIntensityId = Shader.PropertyToID("_EmissionIntensity");
        private static readonly Dictionary<Material, Saved> Applied = new Dictionary<Material, Saved>();
        private static readonly List<MaterialEngine.Entry> Scratch = new List<MaterialEngine.Entry>();
        private static readonly List<Material> Gone = new List<Material>();
        private static readonly Dictionary<string, int> Logged = new Dictionary<string, int>();
        private static readonly HashSet<string> Diagnosed = new HashSet<string>();
        private static object _rulesSeen;
        private static bool _wanted;
        private static float _next;
        internal static Action<Material> Resend;
        internal static int AppliedCount => Applied.Count;

        /// <summary>The colour multiplier a rule put on a material (linear), for the rays; false: none.</summary>
        internal static bool TryTint(Material m, out Color linear)
        {
            linear = Color.white;
            if (m == null || !Applied.TryGetValue(m, out Saved s) || !s.Colour)
                return false;
            linear = s.Tint;
            return true;
        }

        // only the unified shaders draw the multiplier
        internal static bool Tintable(Material m) => m != null && m.shader != null && m.shader.name.StartsWith("KKSUnified/", StringComparison.Ordinal);

        internal static bool HasGlow(Material m) => m != null && (m.HasProperty(EmissionIntensityId) || m.HasProperty(EmissionColorId));

        /// <summary>The glow factor applied to a material now (1: its own glow), -1 when it has no glow property.</summary>
        internal static float StrengthNow(Material m)
        {
            if (m != null && Applied.TryGetValue(m, out Saved s) && s.Glow)
                return s.Strength;
            return HasGlow(m) ? 1f : -1f;
        }

        private static bool Mentions(RuleSet rules)
        {
            foreach (CompiledGroup g in rules.Groups)
                foreach (CompiledRule r in g.Rules)
                    foreach (ParamWrite w in r.Writes)
                        if (w.Param == Params.BaseColor || w.Param == Params.EmissiveStrength)
                            return true;
            return false;
        }

        /// <summary>Once a second (now when force): every material the material system knows gets what the rules say.</summary>
        internal static void Tick(bool force)
        {
            MaterialEngine engine = MaterialHooks.Engine;
            if (engine == null || engine.Rules == null)
                return;
            if (!ReferenceEquals(engine.Rules, _rulesSeen))
            {
                _rulesSeen = engine.Rules;
                bool was = _wanted;
                _wanted = Mentions(engine.Rules);
                if (_wanted != was)
                    MaterialHooks.Log?.LogInfo("Creator: rules writing baseColor / emissiveStrength: " + (_wanted ? "yes" : "none now") + " (" +
                                               engine.Entries.Count + " materials known)");
                force = true;
            }
            if (!_wanted && Applied.Count == 0)
                return;
            if (!force && Time.unscaledTime < _next)
                return;
            _next = Time.unscaledTime + 1f;
            Scratch.Clear();
            Scratch.AddRange(engine.Entries.Values);
            foreach (MaterialEngine.Entry e in Scratch)
                try
                {
                    Apply(engine, e);
                }
                catch (Exception ex)
                {
                    MaterialHooks.Log?.LogWarning("Creator: baseColor / emissiveStrength not applied to '" + (e.Material != null ? e.Material.name : "?") + "': " + ex.Message);
                }
            Scratch.Clear();
            Gone.Clear();
            foreach (KeyValuePair<Material, Saved> a in Applied)
                if (a.Key == null)
                    Gone.Add(a.Key);
            foreach (Material m in Gone)
                Applied.Remove(m);
        }

        private static void Apply(MaterialEngine engine, MaterialEngine.Entry e)
        {
            Material m = e.Material;
            if (m == null)
                return;
            Applied.TryGetValue(m, out Saved s);
            if (!_wanted && s == null)
                return;
            ResolvedMaterial r = engine.Resolve(e);
            Contribution colour = r.Winner(Params.BaseColor), glow = r.Winner(Params.EmissiveStrength);
            bool wantColour = colour != null && colour.Layer >= Layer.Default && colour.Value != null && colour.Value.Numbers != null &&
                              colour.Value.Numbers.Length >= 3 && Tintable(m);
            bool wantGlow = glow != null && glow.Layer >= Layer.Default && glow.Value != null && HasGlow(m);
            // a material a creator rule matched: why its colour is or is not written (once per material and rule set)
            if (r.Hits.Exists(h => h.PackId == CreatorEdits.PackId) && Diagnosed.Add(m.GetInstanceID() + "|" + _rulesSeen.GetHashCode()))
                MaterialHooks.Log?.LogInfo("Creator: '" + m.name + "' #" + m.GetInstanceID() + " matched a creator rule: baseColor winner " +
                                           (colour == null ? "none (contributions: " + string.Join(",", new List<string>(r.Contributions.Keys).ToArray()) + ")"
                                                           : "layer " + colour.Layer + " rule " + colour.RuleId + " value " + (colour.Value != null ? colour.Value.ToString() : "null")) +
                                           ", shader " + (m.shader != null ? m.shader.name : "-") + " -> " + (wantColour ? "written" : "not written (not a unified shader)"));
            if (!wantColour && !wantGlow && s == null)
                return;
            if (s == null)
                Applied[m] = s = new Saved();
            bool changed = false;
            if (wantColour)
            {
                double[] v = colour.Value.Numbers;
                var linear = new Color((float)v[0], (float)v[1], (float)v[2], 1f);
                // SetVector: the shader gets the numbers as they are (linear), no colour space conversion
                var want = new Vector4(linear.r, linear.g, linear.b, 1f);
                Vector4 now = m.GetVector(BaseTintId);
                if (!s.Colour || (now - want).sqrMagnitude > 1e-8f)
                {
                    m.SetVector(BaseTintId, want);
                    changed = true;
                    string key = m.GetInstanceID() + "|" + want;
                    int n = Logged.TryGetValue(key, out int k) ? k + 1 : 1;
                    Logged[key] = n;
                    if (n <= 3)
                        MaterialHooks.Log?.LogInfo("Creator: baseColor -> '" + m.name + "' #" + m.GetInstanceID() + " _KKSU_BaseTint " + want +
                                                   (n > 1 ? " (written back by something else, " + n + ". time)" : ""));
                }
                s.Colour = true;
                s.Tint = linear;
            }
            else if (s.Colour)
            {
                m.SetVector(BaseTintId, Vector4.zero); // w 0: no multiplier
                s.Colour = false;
                changed = true;
            }
            if (wantGlow)
            {
                if (!s.Glow)
                {
                    s.Glow = true;
                    s.Intensity = m.HasProperty(EmissionIntensityId);
                    if (s.Intensity)
                        s.OwnIntensity = m.GetFloat(EmissionIntensityId);
                    else
                        s.OwnGlow = m.GetColor(EmissionColorId);
                }
                s.Strength = (float)Math.Max(0.0, glow.Value.X);
                if (s.Intensity)
                {
                    float want = s.OwnIntensity * s.Strength;
                    if (Mathf.Abs(m.GetFloat(EmissionIntensityId) - want) > 1e-5f)
                    {
                        m.SetFloat(EmissionIntensityId, want);
                        changed = true;
                    }
                }
                else
                {
                    Color want = new Color(s.OwnGlow.r * s.Strength, s.OwnGlow.g * s.Strength, s.OwnGlow.b * s.Strength, s.OwnGlow.a);
                    if (!Same(m.GetColor(EmissionColorId), want))
                    {
                        m.SetColor(EmissionColorId, want);
                        changed = true;
                    }
                }
            }
            else if (s.Glow)
            {
                if (s.Intensity)
                    m.SetFloat(EmissionIntensityId, s.OwnIntensity);
                else
                    m.SetColor(EmissionColorId, s.OwnGlow);
                s.Glow = false;
                s.Strength = 1f;
                changed = true;
            }
            if (!s.Colour && !s.Glow)
                Applied.Remove(m);
            if (changed)
                Resend?.Invoke(m);
        }

        private static bool Same(Color a, Color b) =>
            Mathf.Abs(a.r - b.r) < 1e-4f && Mathf.Abs(a.g - b.g) < 1e-4f && Mathf.Abs(a.b - b.b) < 1e-4f && Mathf.Abs(a.a - b.a) < 1e-4f;
    }
}
