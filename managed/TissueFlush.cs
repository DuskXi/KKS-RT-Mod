// KKS RT Bridge, stage 2 (the skin line, 2026-11-11; docs/skin/黏膜.md 9; taken from the skin line's list of what is
// left: 黏膜充血). Hyperemia: arousal congests the genital mucosa (the labia minora, the vestibule) and the lips with blood - more
// of it, and more oxygenated as it flows faster (the labia's surface oxygen rises with arousal, 实测) - and they turn from pink to
// a deeper, fuller red.
//   - how aroused: the game's own measure in an H scene (HFlag.gaugeFemale, 0..100) for the females in it; 0 elsewhere
//   - how congested: follows that with the tissue's own time constants (first order: rise while arousal climbs, fall once it
//     drops, as after a climax or when the scene ends)
//   - the colour: the tissue's drawn colour is taken as at rest and scaled, per channel, by the ratio of its diffuse reflectance
//     with the blood it has now to that at rest: Jensen, Marschner, Levoy, Hanrahan 2001's dipole (total diffuse reflectance
//     of a semi-infinite medium), its absorption haemoglobin's (molar extinction at 650 / 550 / 450 nm, 实测) times the blood's
//     volume fraction and saturation, over the tissue's reduced scattering. The rule packs give both (profiles.subsurface
//     skin.lips and skin.mucosa: scattering, blood); a tissue without them does not change
// The mouth's mucosa takes no part (the face's renderer gets the lips' factor only); the shader: KKSUSkin.cginc KKSU_TissueFlush.
// 2026-11-12 (docs/skin/私处与乳房.md; [Skin] Breast and vulva arousal response): the areolae and nipples congest too (the areola
// swells as arousal climbs, 转引), by the same dipole over the skin's scattering (rule packs: skin.areola), and the body's renderer
// gets her congestion itself (_KKSU_Intimate: the areola's smooth muscle, the vulva's wet edge). [Skin] Arousal override sets the
// arousal by hand, at once (the render bot cannot move the game's gauge).

using System;
using System.Collections.Generic;
using System.Reflection;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class TissueFlush
    {
        internal static bool On = true; // [Skin] Mucosa flush with arousal (SkinScattering.cs)
        internal static bool IntimateOn = true; // [Skin] Breast and vulva arousal response
        internal static float Override = -1f; // [Skin] Arousal override: 0..1 her arousal by hand, at once; below 0 the game's
        internal static float Pigment = 0f; // [Skin] Labia pigmentation: 0..1 (the shader: 0.1 x it more melanosomes beyond the measured median)

        // whole blood's absorption per millimetre at 150 g/L haemoglobin: molar extinction (cm-1 / M, tabulated, 实测) x ln 10 x
        // 150 g/L / 64 500 g/mol, per cm, / 10
        private static readonly double[] OxyExtinction = { 368.0, 43016.0, 62816.0 };      // HbO2 at 650 / 550 / 450 nm
        private static readonly double[] DeoxyExtinction = { 3750.12, 53236.0, 103292.0 }; // Hb
        private const double PerMm = 2.302585 * 150.0 / 64500.0 / 10.0;

        private static readonly int LipsId = Shader.PropertyToID("_KKSU_LipsFlush");
        private static readonly int MucosaId = Shader.PropertyToID("_KKSU_MucosaFlush");
        private static readonly int AreolaId = Shader.PropertyToID("_KKSU_AreolaFlush");
        private static readonly int IntimateId = Shader.PropertyToID("_KKSU_Intimate");

        private sealed class Tissue
        {
            public string Name;
            public double[] Scattering; // reduced, per mm
            public double A; // the dipole's boundary term (1 + Fdr) / (1 - Fdr)
            public double Volume, Saturation, ArousedVolume, ArousedSaturation, Rise, Fall;
            public double[] Rest; // its diffuse reflectance at rest
        }

        private static Tissue _lips, _mucosa, _areola;
        private static string _rulesKey;

        private sealed class State
        {
            public float Congestion; // 0 at rest .. 1 at full arousal's
            public int Frame = -1;
            public bool Logged;
        }

        private static readonly Dictionary<int, State> _states = new Dictionary<int, State>();

        // the H scene, looked for at most once a second
        private static HSceneProc _h;
        private static float _hLookedAt = -10f;
        // 2026-11-13 (the skin line's studio check on the merged build, cs0006226: 33 characters, frames of seconds - the
        // look-up below once a second ran every frame then, FindObjectOfType over 2309 props, 260 - 370 ms of the skin's step):
        // also at most once in 120 frames, and never in the studio (it has no H scene)
        private static int _hLookedFrame = -1000;
        private static readonly bool InStudio = string.Equals(BepInEx.Paths.ProcessName, "CharaStudio", StringComparison.OrdinalIgnoreCase);
        private static FieldInfo _females;

        // per renderer, beside the skin's maps (SkinBodyMask.cs): the face's lips, the body's mucosa as this character's blood is now
        internal static void Apply(MaterialPropertyBlock block, ChaControl character, bool face, BepInEx.Logging.ManualLogSource log)
        {
            Vector4 lips = Vector4.zero, mucosa = Vector4.zero, areola = Vector4.zero; // w 0: no change
            Vector4 intimate = Vector4.zero; // x her congestion (0..1), y 1 on ([Skin] Breast and vulva arousal response), z the labia's pigment
            if ((On || IntimateOn) && character != null && character.sex == 1)
            {
                Load(log);
                float c = Congestion(character);
                if (On && face && _lips != null)
                    lips = Ratio(_lips, c);
                if (On && !face && _mucosa != null)
                    mucosa = Ratio(_mucosa, c);
                if (IntimateOn && !face)
                {
                    if (_areola != null)
                        areola = Ratio(_areola, c);
                    intimate = new Vector4(c, 1f, Mathf.Clamp01(Pigment), 0f);
                }
                State state = _states[character.GetInstanceID()];
                if (!state.Logged && c >= 0.5f && log != null)
                {
                    state.Logged = true;
                    Vector4 m = _mucosa != null ? Ratio(_mucosa, c) : Vector4.one;
                    Vector4 a = _areola != null ? Ratio(_areola, c) : Vector4.one;
                    log.LogInfo("Skin: hyperemia of " + character.name + " past half (arousal " + Arousal(character).ToString("0.00") +
                                "): mucosa colour x " + m.x.ToString("0.00") + " / " + m.y.ToString("0.00") + " / " + m.z.ToString("0.00") +
                                ", areolae x " + a.x.ToString("0.00") + " / " + a.y.ToString("0.00") + " / " + a.z.ToString("0.00"));
                }
            }
            block.SetVector(LipsId, lips);
            block.SetVector(MucosaId, mucosa);
            block.SetVector(AreolaId, areola);
            block.SetVector(IntimateId, intimate);
        }

        // 2026-11-12: a tissue's slab optics for the bridge's light through thin skin (RtShaders.hlsl SkinTransmissionRayGen): its
        // reduced scattering from the rule pack (measured), its absorption its blood's at rest (volume x haemoglobin's extinction at
        // its saturation, 650 / 550 / 450 nm - no melanin in mucosa, the rest of the tissue next to nothing beside the blood); z0 =
        // 1 / sigma_t', zb = 2 A / (3 sigma_t'), the diffuse mean free path 1 / sqrt(3 sigma_a sigma_t'), as SkinScattering does
        // skin's. false: the rule packs give no blood or scattering for it
        internal static bool SlabOptics(string name, BepInEx.Logging.ManualLogSource log, out Vector3 mfp, out Vector3 z0, out Vector3 zb)
        {
            mfp = z0 = zb = Vector3.zero;
            Tissue t = TissueOf(name, null);
            if (t == null)
                return false;
            var m = new float[3];
            var d = new float[3];
            var b = new float[3];
            for (int ch = 0; ch < 3; ch++)
            {
                double absorption = Math.Max(t.Volume * (t.Saturation * OxyExtinction[ch] + (1.0 - t.Saturation) * DeoxyExtinction[ch]) * PerMm, 1e-5);
                double sigmaT = absorption + Math.Max(t.Scattering[ch], 0.0);
                m[ch] = (float)(1.0 / Math.Sqrt(3.0 * absorption * sigmaT));
                d[ch] = (float)(1.0 / sigmaT);
                b[ch] = (float)(2.0 * t.A / (3.0 * sigmaT));
            }
            mfp = new Vector3(m[0], m[1], m[2]);
            z0 = new Vector3(d[0], d[1], d[2]);
            zb = new Vector3(b[0], b[1], b[2]);
            log?.LogInfo("Skin: light through thin " + name + ": mean free path " + m[0].ToString("0.00") + " / " + m[1].ToString("0.00") + " / " +
                         m[2].ToString("0.00") + " mm, z0 " + d[0].ToString("0.00") + " / " + d[1].ToString("0.00") + " / " + d[2].ToString("0.00") +
                         " mm, zb " + b[0].ToString("0.00") + " / " + b[1].ToString("0.00") + " / " + b[2].ToString("0.00") + " mm");
            return true;
        }

        // 2026-11-12 (the face a hollow plastic shell, no flesh; no blood colour on the cheeks or ears): the
        // skin's flush by region - skinRegions' blood, the dermis's blood there against skin.default's (the scale map's G,
        // SkinBodyMask.cs). Its colour by the same dipole as the mucosa's hyperemia: per channel log2 of the skin's diffuse
        // reflectance with twice its blood over that at its own (skin.default: blood, scattering, ior), which the shader raises to
        // the region's log2 (KKSU_SkinBloodColour): within 1 % of the dipole from half to one and a half times the blood. Zero
        // (no change) where the rule packs give skin.default no blood
        internal static Vector3 SkinBloodPerDoubling(BepInEx.Logging.ManualLogSource log)
        {
            string key = MaterialHooks.Engine != null ? MaterialHooks.Engine.CacheKey : "";
            if (key == _skinBloodKey)
                return _skinBlood;
            _skinBloodKey = key;
            _skinBlood = Vector3.zero;
            SubsurfaceProfileModel model = null;
            if (MaterialHooks.Engine?.Rules == null || !MaterialHooks.Engine.Rules.Subsurface.TryGetValue("skin.default", out model) || model == null ||
                model.Blood?.Volume == null || model.Blood.Saturation == null || model.Scattering == null || model.Scattering.Count < 3)
            {
                log?.LogInfo("Skin: blood by region: skin.default has no blood or scattering in the rule packs: no flush by region");
                return _skinBlood;
            }
            double n = model.Ior ?? 1.4;
            double fdr = -1.440 / (n * n) + 0.710 / n + 0.668 + 0.0636 * n;
            var t = new Tissue
            {
                Name = "skin.default",
                Scattering = new[] { model.Scattering[0], model.Scattering[1], model.Scattering[2] },
                A = (1.0 + fdr) / (1.0 - fdr),
            };
            double volume = model.Blood.Volume.Value, saturation = model.Blood.Saturation.Value;
            var r = new float[3];
            for (int ch = 0; ch < 3; ch++)
                r[ch] = (float)(Math.Log(Reflectance(t, ch, 2.0 * volume, saturation) / Math.Max(Reflectance(t, ch, volume, saturation), 1e-9)) /
                                Math.Log(2.0));
            _skinBlood = new Vector3(r[0], r[1], r[2]);
            log?.LogInfo("Skin: blood by region: skin.default blood " + (volume * 100).ToString("0.0") + " % at " + (saturation * 100).ToString("0") +
                         " %: twice the blood its colour x " + Mathf.Pow(2f, r[0]).ToString("0.00") + " / " + Mathf.Pow(2f, r[1]).ToString("0.00") +
                         " / " + Mathf.Pow(2f, r[2]).ToString("0.00"));
            return _skinBlood;
        }

        private static Vector3 _skinBlood;
        private static string _skinBloodKey;

        // the tissues from the rule packs, again when they change
        private static void Load(BepInEx.Logging.ManualLogSource log)
        {
            string key = MaterialHooks.Engine != null ? MaterialHooks.Engine.CacheKey : "";
            if (key == _rulesKey)
                return;
            _rulesKey = key;
            _lips = TissueOf("skin.lips", log);
            _mucosa = TissueOf("skin.mucosa", log);
            _areola = TissueOf("skin.areola", log);
        }

        private static Tissue TissueOf(string name, BepInEx.Logging.ManualLogSource log)
        {
            SubsurfaceProfileModel model = null;
            if (MaterialHooks.Engine?.Rules == null || !MaterialHooks.Engine.Rules.Subsurface.TryGetValue(name, out model) || model == null)
                return null;
            TissueBloodModel b = model.Blood;
            if (b == null || model.Scattering == null || model.Scattering.Count < 3 || b.Volume == null || b.Saturation == null ||
                b.ArousedVolume == null || b.ArousedSaturation == null)
            {
                log?.LogInfo("Skin: hyperemia: " + name + " has no blood or scattering in the rule packs: its colour stays");
                return null;
            }
            double n = model.Ior ?? 1.4;
            double fdr = -1.440 / (n * n) + 0.710 / n + 0.668 + 0.0636 * n;
            var t = new Tissue
            {
                Name = name,
                Scattering = new[] { model.Scattering[0], model.Scattering[1], model.Scattering[2] },
                A = (1.0 + fdr) / (1.0 - fdr),
                Volume = b.Volume.Value, Saturation = b.Saturation.Value,
                ArousedVolume = b.ArousedVolume.Value, ArousedSaturation = b.ArousedSaturation.Value,
                Rise = b.Rise ?? 0.0, Fall = b.Fall ?? 0.0,
            };
            t.Rest = new double[3];
            for (int ch = 0; ch < 3; ch++)
                t.Rest[ch] = Reflectance(t, ch, t.Volume, t.Saturation);
            Vector4 full = Ratio(t, 1f);
            log?.LogInfo("Skin: hyperemia: " + name + " blood " + (t.Volume * 100).ToString("0.0") + " % at " + (t.Saturation * 100).ToString("0") +
                         " % -> " + (t.ArousedVolume * 100).ToString("0.0") + " % at " + (t.ArousedSaturation * 100).ToString("0") +
                         " %, rise " + t.Rise + " s, fall " + t.Fall + " s: at full arousal its colour x " + full.x.ToString("0.00") + " / " +
                         full.y.ToString("0.00") + " / " + full.z.ToString("0.00"));
            return t;
        }

        // Jensen et al. 2001: total diffuse reflectance of a semi-infinite medium of reduced albedo a' (dipole, boundary term A)
        private static double Reflectance(Tissue t, int ch, double volume, double saturation)
        {
            double absorption = volume * (saturation * OxyExtinction[ch] + (1.0 - saturation) * DeoxyExtinction[ch]) * PerMm;
            double scattering = t.Scattering[ch];
            double albedo = scattering / Math.Max(absorption + scattering, 1e-9);
            double s = Math.Sqrt(3.0 * Math.Max(1.0 - albedo, 0.0));
            return 0.5 * albedo * (1.0 + Math.Exp(-4.0 / 3.0 * t.A * s)) * Math.Exp(-s);
        }

        private static Vector4 Ratio(Tissue t, float congestion)
        {
            double c = Mathf.Clamp01(congestion);
            double volume = t.Volume + (t.ArousedVolume - t.Volume) * c, saturation = t.Saturation + (t.ArousedSaturation - t.Saturation) * c;
            var r = new float[3];
            for (int ch = 0; ch < 3; ch++)
                r[ch] = (float)(Reflectance(t, ch, volume, saturation) / Math.Max(t.Rest[ch], 1e-9));
            return new Vector4(r[0], r[1], r[2], 1f);
        }

        // her congestion now, once a frame: towards her arousal, at the mucosa's time constants (the lips follow the same)
        private static float Congestion(ChaControl character)
        {
            int id = character.GetInstanceID();
            if (!_states.TryGetValue(id, out State state))
                _states[id] = state = new State();
            if (state.Frame == Time.frameCount)
                return state.Congestion;
            state.Frame = Time.frameCount;
            float target = Arousal(character);
            if (target <= 0.01f)
                state.Logged = false;
            if (Override >= 0f) // set by hand: at once
                return state.Congestion = target;
            Tissue t = _mucosa ?? _lips;
            double tau = t == null ? 0.0 : target > state.Congestion ? t.Rise : t.Fall;
            float dt = Mathf.Clamp(Time.deltaTime, 0f, 0.5f); // a long frame (a load) does not jump it
            state.Congestion = tau > 1e-3 ? Mathf.Lerp(state.Congestion, target, 1f - Mathf.Exp(-dt / (float)tau)) : target;
            return state.Congestion;
        }

        // her arousal, 0..1: the H scene's gauge for the females in it
        private static float Arousal(ChaControl character)
        {
            if (Override >= 0f)
                return Mathf.Clamp01(Override);
            try
            {
                if (_h == null && !InStudio && Time.unscaledTime - _hLookedAt > 1f && Time.frameCount - _hLookedFrame >= 120)
                {
                    _hLookedAt = Time.unscaledTime;
                    _hLookedFrame = Time.frameCount;
                    _h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
                }
                if (_h == null || _h.flags == null)
                    return 0f;
                if (_females == null)
                    _females = typeof(HSceneProc).GetField("lstFemale", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                var females = _females?.GetValue(_h) as List<ChaControl>;
                if (females == null || !females.Contains(character))
                    return 0f;
                return Mathf.Clamp01(_h.flags.gaugeFemale / 100f);
            }
            catch (Exception)
            {
                return 0f;
            }
        }
    }
}
