// KKS RT Bridge, stage 2 (the skin line, 2026-11-11; docs/skin/设计提案.md: the body in the shade looked coffee-brown to
// dead grey, not real - one of its three causes, kp/notes/skin_shade_grey_2026-11-11.md). A card's skin colour is the colour it is
// drawn in: the pale cards' about 0.95 / 0.75 / 0.64 linear, taken down to a reflectance by [Skin] Skin reflectance scale (0.6,
// 2026-11-04) with its hue and chroma kept - L* 74, a* 4.9, b* 9.3, chroma about 10. Real skin of that lightness has about twice
// that chroma, and more red (实测, the rule pack's table): under a bluish shade the drawn colour went grey-violet, under a lamp
// olive. Here each character's skin is brought into the gamut real skin has: its lightness and hue kept, its chroma raised to real
// skin's at that lightness, as one gain per channel on the whole skin (the painted details - nipples, blush, tattoos - keep
// their relation to it). The drawn colour: the median of the body's (face's) main texture, where the game has composed the skin
// colour, read once per texture and skin colour. Hues outside human skin's (a blue or green fantasy skin) are left as drawn.
// Rule packs: profiles.subsurface skin.default realColour (SDK SkinColourModel). Shader: KKPSkinFrag.cginc (_KKSU_SkinGain).

using System;
using System.Collections.Generic;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal static class SkinColour
    {
        internal static bool On = true; // [Skin] Skin colour as real skin (SkinScattering.cs)
        // 2026-12-15 (an option, off by default; a pale card went tan with the whole step): how far the anime skin goes
        // towards real skin's colour while On ([Skin] Skin colour as real skin amount): the a*/b* step scaled, 1 the whole of it
        internal static bool EastAsian; // 2026-12-15: [Skin] Skin colour as real skin gamut (the anime style): East Asian skin's table
        internal static float RealAmount = 1f;
        // 2026-12-15 (a mapping curve by the skin's colour - the extreme ones need it, others do not): the step's soft
        // limit in CIELAB a*/b* units ([Skin] Skin colour as real skin largest step; 0: none). Measured on twelve cards: skin
        // already in real skin's gamut moves 0 - 1, near-white cards (L* 90 - 93, C* 4 - 8) 11 - 15 to real skin's C* 19 - which
        // no real skin has at that lightness, and a pale card came out tan. step' = cap tanh(step / cap): small steps whole,
        // large ones levelling off at the cap
        internal static float RealStepCap = 6f;
        internal static float Reflectance = 0.6f; // [Skin] Skin reflectance scale (SkinScattering.cs): the drawn colour to a reflectance
        // anime-plus (2026-11-11: three looks after reference pictures): a look's chroma and hue for the drawn skin colour,
        // a choice of style, not real skin's data ([Skin] Skin colour saturation / Skin colour hue shift; 1 and 0: as drawn)
        internal static float Saturation = 1f, HueShift = 0f;
        // 2026-12-12 (seen 2026-11-13: the face always looks darker than the body): [Skin] Face drawn as light as
        // the body - the face's drawn colour raised to the body's lightness where both are the same skin tone (FaceAlbedo)
        internal static bool FaceMatch = true;
        internal const float FaceMatchCap = 1.15f; // at most 15 % (the cards measured: the face 10 - 13 % darker than the body)
        private const float FaceMatchHue = 15f; // degrees of CIELAB hue between the face's and the body's median: the same skin tone
        private static readonly int AlbedoId = Shader.PropertyToID("_KKSU_SkinAlbedo");

        internal static readonly int GainId = Shader.PropertyToID("_KKSU_SkinGain");
        private static readonly int LocalId = Shader.PropertyToID("_KKSU_SkinLocal"), LocalOnId = Shader.PropertyToID("_KKSU_SkinLocalOn");
        internal static float DrawnContrast = 1f; // [Skin] Drawn detail contrast (SkinScattering.cs), the anime style only
        private static readonly int RealisticId = Shader.PropertyToID("_KKSU_Realistic"); // the realistic style ([Unified lighting] Realistic characters)
        private const int Size = 64;

        private sealed class Measured
        {
            public string Key;
            public Vector3 Drawn; // linear, as the texture holds it
            public Vector4 Gain; // w 1: set
            public Texture2D Local; // 2026-12-14: the skin's colour around each place, 16 x 16 over the atlas, linear (the drawn detail contrast)
            public string Note2; // 2026-12-15: which texels the anime style's change was measured on
            public Vector2 OffsetAb; // 2026-11-11: the change as one a*/b* offset in CIELAB for every texel (the shader)
            public Vector2 DrawnAb, TargetAb; // 2026-12-15: the drawn a*/b* and the target's before the look's saturation and hue
            public bool Look; // set with them (the anime style)
            public bool Changes;
            public string Note;
        }

        private static readonly Dictionary<int, Measured> _byTexture = new Dictionary<int, Measured>();
        private static SkinColourModel _model;
        // 2026-12-14 (the photoreal style is frozen, the realistic one locked at v1): the realistic styles keep the
        // table and the drawn hue they had before 2026-12-13 (lightnessRealistic / chromaRealistic, no hueSkin) unless
        // [Skin] Realistic styles take the newer skin colour is on
        internal static bool RealisticKept = true;
        private static string _rulesKey;
        private static readonly HashSet<string> _logged = new HashSet<string>();

        // per renderer, with the skin's maps (SkinBodyMask.cs): the gain that brings this character's skin into real skin's gamut
        internal static void Apply(MaterialPropertyBlock block, ChaControl character, Material material, bool face, ManualLogSource log)
        {
            Vector4 gain = Vector4.zero; // w 0: as drawn
            Measured local = null;
            // the realistic style: real skin's gamut (2026-11-11: real skin data waits for the realistic shader); anime-plus:
            // the look's own saturation and hue, as drawn while they are 1 and 0
            bool realistic = Shader.GetGlobalFloat(RealisticId) > 0.5f;
            bool styled = !realistic && (On || Mathf.Abs(Saturation - 1f) > 1e-3f || Mathf.Abs(HueShift) > 0.05f);
            // 2026-11-11: the change as one a*/b* offset in CIELAB for every texel, the lightness kept (KKSUSkin.cginc
            // KKSU_SkinColourChange): the skin's median taken to the look's (anime-plus: its chroma x saturation, its hue turned) or to
            // real skin's (the realistic style), and every texel moved by the same step, so the drawn differences keep their size
            // (dE preserved). Before: one offset per unit of each texel's luminance in linear RGB, which turned the texture's lightness
            // steps into hue steps - a card's faint drawn tan line came out a hard red edge across the thighs
            if (styled || (realistic && On))
            {
                Measured median = local = MeasureCached(character, material, face, log, realistic);
                if (median != null && median.Changes)
                {
                    // the anime style's step towards real skin by its amount (the realistic styles: all of it, as before)
                    float amount = !realistic && On ? Mathf.Clamp01(RealAmount) : 1f;
                    if (!realistic && On && RealStepCap > 0.01f)
                    {
                        float step = median.OffsetAb.magnitude;
                        if (step > 1e-3f)
                            amount *= RealStepCap * (float)Math.Tanh(step / RealStepCap) / step;
                    }
                    gain = new Vector4(1f, median.OffsetAb.x * amount, median.OffsetAb.y * amount, 1f);
                    // 2026-12-15: the limit is for the step to real skin, not for the look the user sets on top of it. With both in
                    // one step a pale card's step sat at the limit already and [Skin] Skin colour saturation 1.4 changed nothing
                    // (C* 12.6 -> 12.7 in the albedo view, 20261215_142209). So: the limited step to real skin first, the look's
                    // saturation and hue on what it arrives at. At 1 and 0 the same as before
                    if (!realistic && On && median.Look && (Mathf.Abs(Saturation - 1f) > 1e-3f || Mathf.Abs(HueShift) > 0.05f))
                    {
                        Vector2 real = median.TargetAb - median.DrawnAb;
                        float realAmount = Mathf.Clamp01(RealAmount), realStep = real.magnitude;
                        if (RealStepCap > 0.01f && realStep > 1e-3f)
                            realAmount *= RealStepCap * (float)Math.Tanh(realStep / RealStepCap) / realStep;
                        Vector2 arrived = median.DrawnAb + real * realAmount;
                        float c = Saturated(arrived.magnitude), h = Mathf.Atan2(arrived.y, arrived.x) + HueShift * Mathf.Deg2Rad;
                        gain = new Vector4(1f, c * Mathf.Cos(h) - median.DrawnAb.x, c * Mathf.Sin(h) - median.DrawnAb.y, 1f);
                        if (log != null && character != null && _logged.Add("look|" + SkinKey(character) + (face ? "|face|" : "|body|") + Saturation.ToString("0.00") + "|" + HueShift.ToString("0")))
                            log.LogInfo("Skin: colour of " + character.name + " (" + (face ? "face" : "body") + "), the look on real skin: drawn C* " + median.DrawnAb.magnitude.ToString("0.0") +
                                        ", real skin's " + median.TargetAb.magnitude.ToString("0.0") + ", arrived at " + arrived.magnitude.ToString("0.0") + ", x " + Saturation.ToString("0.00") + " -> C* " + c.ToString("0.0"));
                    }
                }
                // 2026-12-15: what the anime style's step to real skin is for this card, once (to see which cards it moves and how far)
                if (!realistic && On && median != null && median.Note != null && log != null && character != null &&
                    _logged.Add("anime|" + SkinKey(character) + (face ? "|face" : "|body")))
                    log.LogInfo("Skin: colour of " + character.name + " (" + (face ? "face" : "body") + ", anime as real skin): " + median.Note +
                                "; a*/b* step " + median.OffsetAb.x.ToString("0.0") + " / " + median.OffsetAb.y.ToString("0.0") + "; " + median.Note2);
            }
            block.SetVector(GainId, gain);
            // 2026-12-14: the drawn detail contrast's local colour (KKSUSkin.cginc KKSU_SkinDrawnDetail), the anime style
            if (!realistic && DrawnContrast > 1.001f && local == null)
                local = MeasureCached(character, material, face, log, false);
            bool localOn = !realistic && DrawnContrast > 1.001f && local != null && local.Local != null;
            if (localOn)
                block.SetTexture(LocalId, local.Local);
            block.SetVector(LocalOnId, new Vector4(localOn ? DrawnContrast : 1f, 0f, 0f, 0f));
            // 2026-12-12: the face's reflectance scale (KKPSkinFrag.cginc _KKSU_SkinAlbedo x) on its own renderer, the body's ratio in it
            if (face)
                block.SetVector(AlbedoId, new Vector4(FaceAlbedo(character, material, realistic, log), 0f, 0f, 0f));
            if (!(realistic && On && log != null && character != null && material != null))
                return;
            // the measured median, logged as before (what the card draws, against real skin's gamut)
            if (character != null && material != null && material.HasProperty("_MainTex"))
            {
                LoadRules();
                Texture texture = material.GetTexture("_MainTex");
                if ((_model != null || !realistic) && texture != null)
                {
                    string key = SkinKey(character) + "|" + Reflectance.ToString("0.000") + "|" + _rulesKey + "|" +
                                 (realistic ? (RealisticKept ? "real kept" : "real") : (On ? (EastAsian ? "real+ea" : "real+") : "") + "look " + Saturation.ToString("0.000") + " " + HueShift.ToString("0.0"));
                    int id = texture.GetInstanceID();
                    if (!_byTexture.TryGetValue(id, out Measured m) || m.Key != key)
                    {
                        Texture2D before = m != null ? m.Local : null;
                        m = Measure(texture, key, realistic);
                        if (m != null && before != null)
                            UnityEngine.Object.Destroy(before);
                        if (m == null)
                            return; // its read-back not arrived yet
                        _byTexture[id] = m;
                        if (log != null && m.Note != null && _logged.Add(id + key))
                            log.LogInfo("Skin: colour of " + character.name + " (" + (face ? "face" : "body") + ", " + texture.name + "): " + m.Note);
                    }
                }
            }
        }

        // 2026-11-12 (the intimate line, docs/skin/私处与乳房.md 2.19): the skin's drawn colour, the median of the body's (face's) main
        // texture as Measure takes it (linear; zero where it cannot be read) - what the measured colours of the vulva's mucosa and
        // labia minora are relative to (KKSUSkin.cginc KKSU_TissueFlush), not the colour a card paints there
        internal static Vector3 DrawnOf(ChaControl character, Material material, bool face, ManualLogSource log)
        {
            Measured m = MeasureCached(character, material, face, log, false);
            return m != null ? m.Drawn : Vector3.zero;
        }

        // 2026-12-12 (after the skin line's fb1 / fb2: the face against the upper chest in one picture 0.85 at night,
        // the original game's 1.14, and in the drawn colours alone 0.87 - 0.90 - the light on both the same within a few percent):
        // a card's face texture is drawn darker than its body for the game's face shading, which lights the face more than the
        // body; under one light for all (the anime-plus style) the drawn difference shows as a darker face. This is the mapping of
        // the drawn colour to a reflectance, not light: the face's reflectance scale times the body's drawn median lightness over
        // the face's - only where the two medians are the same skin tone (CIELAB hue within FaceMatchHue degrees, or both nearly
        // without chroma), only raised, at most FaceMatchCap; a face drawn another tone (make-up, a tan line's face, a fantasy
        // skin) or a texture that cannot be read keeps its own. Logged once per character and ratio. The realistic style: as drawn
        private static readonly HashSet<string> _faceLogged = new HashSet<string>();

        private static float FaceAlbedo(ChaControl character, Material faceMaterial, bool realistic, ManualLogSource log)
        {
            Vector4 global = Shader.GetGlobalVector(AlbedoId);
            float scale = global.x > 0f ? global.x : 1f;
            if (realistic || !FaceMatch || character == null || faceMaterial == null)
                return scale;
            Material bodyMaterial = SkinBodyMask.SkinMaterialOf(character, character.rendBody, false);
            Measured f = MeasureCached(character, faceMaterial, true, log, false);
            Measured b = bodyMaterial != null ? MeasureCached(character, bodyMaterial, false, log, false) : null;
            if (f == null || b == null)
                return scale; // a read-back not arrived yet
            string reason = null;
            float yFace = Luminance(f.Drawn), yBody = Luminance(b.Drawn), gain = 1f;
            if (yFace <= 1e-4f || yBody <= 1e-4f)
                reason = "a texture could not be read";
            else
            {
                Vector3 lf = Lab(f.Drawn), lb = Lab(b.Drawn);
                float cf = Mathf.Sqrt(lf.y * lf.y + lf.z * lf.z), cb = Mathf.Sqrt(lb.y * lb.y + lb.z * lb.z);
                float dh = Mathf.Abs(Mathf.DeltaAngle(Mathf.Atan2(lf.z, lf.y) * Mathf.Rad2Deg, Mathf.Atan2(lb.z, lb.y) * Mathf.Rad2Deg));
                if (dh > FaceMatchHue && Mathf.Max(cf, cb) >= 6f)
                    reason = "not the same skin tone (hue " + dh.ToString("0") + " degrees apart)";
                else
                    gain = Mathf.Clamp(yBody / yFace, 1f, FaceMatchCap);
            }
            if (log != null)
            {
                string key = character.GetInstanceID() + "|" + yFace.ToString("0.000") + "|" + yBody.ToString("0.000");
                if (_faceLogged.Add(key))
                    log.LogInfo("Skin: face drawn as light as the body (" + (character.fileParam != null ? character.fileParam.fullname : character.name) + "): drawn lightness face " + yFace.ToString("0.000") +
                                ", body " + yBody.ToString("0.000") + ", ratio " + (yFace > 1e-4f ? (yBody / yFace).ToString("0.000") : "-") +
                                (reason != null ? ": " + reason + ", as drawn" : " -> face x " + gain.ToString("0.000") +
                                (gain >= FaceMatchCap - 1e-4f ? " (the cap)" : "")));
            }
            return scale * gain;
        }

        // the texture's measured median (cached per texture and its settings), null where it cannot be read
        private static Measured MeasureCached(ChaControl character, Material material, bool face, ManualLogSource log, bool realistic)
        {
            if (character == null || material == null || !material.HasProperty("_MainTex"))
                return null;
            Texture texture = material.GetTexture("_MainTex");
            if (texture == null)
                return null;
            LoadRules();
            if (realistic && _model == null)
                return null; // no real skin gamut in the rule packs
            string key = SkinKey(character) + "|" + Reflectance.ToString("0.000") + "|" + _rulesKey + "|" +
                         (realistic ? (RealisticKept ? "real kept" : "real") : (On ? (EastAsian ? "real+ea" : "real+") : "") + "look " + Saturation.ToString("0.000") + " " + HueShift.ToString("0.0"));
            int id = texture.GetInstanceID();
            if (!_byTexture.TryGetValue(id, out Measured m) || m.Key != key)
            {
                Texture2D before = m != null ? m.Local : null;
                m = Measure(texture, key, realistic);
                if (m != null && before != null)
                    UnityEngine.Object.Destroy(before);
                if (m == null)
                    return null; // its read-back not arrived yet: as drawn this frame
                _byTexture[id] = m;
                if (log != null && m.Note != null && _logged.Add(id + key))
                    log.LogInfo("Skin: colour of " + character.name + " (" + (face ? "face" : "body") + ", " + texture.name + "): " + m.Note);
            }
            return m;
        }

        private static readonly int GamutLId = Shader.PropertyToID("_KKSU_SkinGamutL"), GamutCId = Shader.PropertyToID("_KKSU_SkinGamutC"),
                                    GamutHId = Shader.PropertyToID("_KKSU_SkinGamutH");

        // the rule packs' real skin gamut as the shader takes it: four lightness points (fewer: the last repeated)
        private static void SetGamut(SkinColourModel m)
        {
            float L(int i) => (float)m.Lightness[Math.Min(i, m.Lightness.Count - 1)];
            float C(int i) => (float)m.Chroma[Math.Min(i, m.Chroma.Count - 1)];
            Shader.SetGlobalVector(GamutLId, new Vector4(L(0), L(1), L(2), L(3)));
            Shader.SetGlobalVector(GamutCId, new Vector4(C(0), C(1), C(2), C(3)));
            Shader.SetGlobalVector(GamutHId, new Vector4((float)m.Hue[0], (float)m.Hue[1], (float)(m.Fade ?? 15.0), (float)(m.Strength ?? 1.0)));
        }

        // the card's skin colour settings: the texture is composed again from them (the maker), and measured again then
        private static string SkinKey(ChaControl character)
        {
            try
            {
                ChaFileBody b = character.fileBody;
                return b.skinMainColor + "|" + b.skinSubColor + "|" + b.detailId + "|" + b.detailPower;
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static void LoadRules()
        {
            string key = MaterialHooks.Engine != null ? MaterialHooks.Engine.CacheKey : "";
            if (key == _rulesKey)
                return;
            _rulesKey = key;
            _model = null;
            if (MaterialHooks.Engine?.Rules != null && MaterialHooks.Engine.Rules.Subsurface.TryGetValue("skin.default", out SubsurfaceProfileModel p) &&
                p?.RealColour != null)
            {
                SkinColourModel m = p.RealColour;
                if (m.Lightness != null && m.Chroma != null && m.Lightness.Count >= 2 && m.Lightness.Count == m.Chroma.Count &&
                    m.Hue != null && m.Hue.Count >= 2)
                    _model = m;
            }
        }

        // the median (by luminance) of the texture's skin-like texels, linear; its gain
        private static Measured Measure(Texture texture, string key, bool realistic)
        {
            Color32[] px = ReadAsync(texture, key, out bool pending);
            if (pending)
                return null;
            var m = new Measured { Key = key, Gain = Vector4.zero };
            if (px == null)
            {
                m.Note = "the texture could not be read: as drawn";
                return m;
            }
            var texels = new List<Vector3>(px.Length);
            foreach (Color32 c in px)
            {
                // sRGB as stored (the temporary target is sRGB), to linear once
                var v = new Vector3(Mathf.GammaToLinearSpace(c.r / 255f), Mathf.GammaToLinearSpace(c.g / 255f), Mathf.GammaToLinearSpace(c.b / 255f));
                float y = Luminance(v);
                if (y > 0.05f && y < 0.98f) // not the unused black of the atlas, not blown white
                    texels.Add(v);
            }
            if (texels.Count < 64)
            {
                m.Note = "too few skin texels: as drawn";
                return m;
            }
            texels.Sort((a, b) => Luminance(a).CompareTo(Luminance(b)));
            Vector3 drawn = texels[texels.Count / 2];
            m.Drawn = drawn;
            // 2026-12-14: the skin's colour around each place, for the drawn detail contrast: the mean of the skin texels (within
            // 0.15 of the median a channel: not the atlas's padding, not lips or eye shadow) in each of 16 x 16 cells and the
            // eight round it; a cell with none: the median. One colour for the whole skin was tried first: a face's broad painted
            // gradients stood off it and the whole face went pale against its body (the inn's portraits)
            if (px.Length == Size * Size)
            {
                const int N = 16, per = Size / N;
                var sum = new Vector4[N * N];
                for (int y = 0; y < Size; y++)
                    for (int x = 0; x < Size; x++)
                    {
                        Color32 c = px[y * Size + x];
                        var v = new Vector3(Mathf.GammaToLinearSpace(c.r / 255f), Mathf.GammaToLinearSpace(c.g / 255f), Mathf.GammaToLinearSpace(c.b / 255f));
                        if (Mathf.Abs(v.x - drawn.x) > 0.15f || Mathf.Abs(v.y - drawn.y) > 0.15f || Mathf.Abs(v.z - drawn.z) > 0.15f)
                            continue;
                        sum[(y / per) * N + x / per] += new Vector4(v.x, v.y, v.z, 1f);
                    }
                var cells = new Color[N * N];
                for (int y = 0; y < N; y++)
                    for (int x = 0; x < N; x++)
                    {
                        Vector4 s = Vector4.zero;
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                                if (x + dx >= 0 && x + dx < N && y + dy >= 0 && y + dy < N)
                                    s += sum[(y + dy) * N + x + dx];
                        cells[y * N + x] = s.w >= 4f ? new Color(s.x / s.w, s.y / s.w, s.z / s.w, 1f) : new Color(drawn.x, drawn.y, drawn.z, 1f);
                    }
                m.Local = new Texture2D(N, N, TextureFormat.RGBAHalf, false, true) { name = "KKSU skin local colour", wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Point };
                m.Local.SetPixels(cells);
                m.Local.Apply(false, true);
            }
            Vector3 base0 = drawn * Reflectance;
            Vector3 lab = Lab(base0);
            float chroma = Mathf.Sqrt(lab.y * lab.y + lab.z * lab.z);
            float hue = Mathf.Atan2(lab.z, lab.y) * Mathf.Rad2Deg;
            if (!realistic)
            {
                // 2026-12-13 (anime-plus skin read as a plaster cast, grey-green in the shade; measured: a pale card's drawn skin has
                // C* 6 - the game showed it through its toon shade colour and its grading, which the bridge does not run - and the
                // look's saturation times 6 is nothing): with [Skin] Skin colour as real skin the look starts from real skin's chroma
                // and body-site hue at the drawn lightness (the realistic style's own step), then takes its saturation and hue turn
                // 2026-12-15 (the measurement goes round the areolae and the genitals - their colour is another, counted in
                // they shift the whole skin's statistic; they follow the whole skin's change by their relative colour): the skin's
                // colour for the change is the median, channel by channel, with the outliers taken out (at bottom this is
                // removing outliers) - texels further from the median than 3 times the median absolute deviation in any channel
                // (the texture's own spread; at least 0.03, at most 0.15): areolae, genital paint, lips, blush, tan lines and
                // tattoos fall out by their colour, wherever a body mod's layout puts them. Not one texel of the median luminance
                // as before. The change stays one step for every texel
                {
                    var r = new List<float>(texels.Count); var gs = new List<float>(texels.Count); var bl = new List<float>(texels.Count);
                    foreach (Vector3 v in texels)
                    {
                        r.Add(Mathf.Abs(v.x - drawn.x)); gs.Add(Mathf.Abs(v.y - drawn.y)); bl.Add(Mathf.Abs(v.z - drawn.z));
                    }
                    r.Sort(); gs.Sort(); bl.Sort();
                    float tr = Mathf.Clamp(3f * r[r.Count / 2], 0.03f, 0.15f), tg = Mathf.Clamp(3f * gs[gs.Count / 2], 0.03f, 0.15f),
                          tb = Mathf.Clamp(3f * bl[bl.Count / 2], 0.03f, 0.15f);
                    r.Clear(); gs.Clear(); bl.Clear();
                    foreach (Vector3 v in texels)
                        if (Mathf.Abs(v.x - drawn.x) <= tr && Mathf.Abs(v.y - drawn.y) <= tg && Mathf.Abs(v.z - drawn.z) <= tb)
                        {
                            r.Add(v.x); gs.Add(v.y); bl.Add(v.z);
                        }
                    if (r.Count >= 64)
                    {
                        r.Sort(); gs.Sort(); bl.Sort();
                        var skin = new Vector3(r[r.Count / 2], gs[gs.Count / 2], bl[bl.Count / 2]);
                        m.Note2 = "skin texels " + r.Count + " of " + texels.Count + " (outliers past " + tr.ToString("0.00") + " / " + tg.ToString("0.00") + " / " + tb.ToString("0.00") + " left out), their median " + Fmt(skin);
                        base0 = skin * Reflectance;
                        lab = Lab(base0);
                        chroma = Mathf.Sqrt(lab.y * lab.y + lab.z * lab.z);
                        hue = Mathf.Atan2(lab.z, lab.y) * Mathf.Rad2Deg;
                    }
                }
                float drawnChroma = chroma, drawnHue0 = hue;
                bool real = On && _model != null && RealTarget(lab.x, ref chroma, ref hue);
                Measured styled = Styled(m, drawn, base0, lab, chroma, hue);
                if (real)
                    styled.Note += " (from real skin's C* " + chroma.ToString("0.0") + " h " + hue.ToString("0") + "; drawn C* " +
                                   drawnChroma.ToString("0.0") + " h " + drawnHue0.ToString("0") + ")";
                return styled;
            }
            bool kept = RealisticKept && _model.LightnessRealistic != null && _model.ChromaRealistic != null &&
                        _model.LightnessRealistic.Count >= 2 && _model.LightnessRealistic.Count == _model.ChromaRealistic.Count;
            float target = kept ? Interpolate(_model.LightnessRealistic, _model.ChromaRealistic, lab.x) : Interpolate(_model.Lightness, _model.Chroma, lab.x);
            float hueFrom = (float)_model.Hue[0], hueTo = (float)_model.Hue[1], fade = (float)(_model.Fade ?? 15.0);
            float outside = hue < hueFrom ? hueFrom - hue : hue > hueTo ? hue - hueTo : 0f;
            float human = fade > 0f ? Mathf.Clamp01(1f - outside / fade) : (outside > 0f ? 0f : 1f);
            // a drawn skin of hardly any chroma (C* under 6: its hue means nothing, a white drawn skin) is skin all the same, its hue
            // taken to real skin's nearest, fading to the hue rule by C* 12 (the realistic style, 2026-11-11)
            float pale = Mathf.Clamp01((12f - chroma) / 6f);
            human = Mathf.Max(human, pale);
            hue = Mathf.Lerp(hue, Mathf.Clamp(hue, hueFrom, hueTo), pale);
            float strength = (float)(_model.Strength ?? 1.0);
            // 2026-12-13 (a corpse's skin in some lights): a drawn human hue is brought into the range people's body sites have
            // (the cards' faces lie at 69 degrees, yellow: measured faces 47 - 58), as far as it counts as human
            float drawnHue = hue;
            if (!kept && _model.HueSkin != null && _model.HueSkin.Count >= 2)
                hue = Mathf.Lerp(hue, Mathf.Clamp(hue, (float)_model.HueSkin[0], (float)_model.HueSkin[1]), human * strength);
            float raised = chroma < target ? chroma + (target - chroma) * human * strength : chroma;
            if (raised <= chroma + 0.05f && Mathf.Abs(hue - drawnHue) < 0.5f)
            {
                m.Gain = Vector4.zero;
                m.Note = "drawn " + Fmt(drawn) + ", as a reflectance L* " + lab.x.ToString("0.0") + " C* " + chroma.ToString("0.0") + " h " +
                         hue.ToString("0") + ": already as real skin (or not a human hue): as drawn";
                return m;
            }
            float h = hue * Mathf.Deg2Rad;
            Vector3 targetLab = new Vector3(lab.x, raised * Mathf.Cos(h), raised * Mathf.Sin(h));
            m.OffsetAb = new Vector2(targetLab.y - lab.y, targetLab.z - lab.z);
            m.Changes = true;
            Vector3 rgb = FromLab(targetLab);
            Vector3 g = Offset(rgb, base0);
            m.Gain = new Vector4(g.x, g.y, g.z, 1f);
            m.Note = "drawn " + Fmt(drawn) + ", as a reflectance L* " + lab.x.ToString("0.0") + " a* " + lab.y.ToString("0.0") + " b* " +
                     lab.z.ToString("0.0") + " (C* " + chroma.ToString("0.0") + ", h " + drawnHue.ToString("0") + ") -> C* " + raised.ToString("0.0") +
                     ", h " + hue.ToString("0") +
                     " (real skin " + target.ToString("0.0") + " at that lightness" + (human < 1f ? ", hue weight " + human.ToString("0.00") : "") +
                     "): offset " + g.x.ToString("0.000") + " / " + g.y.ToString("0.000") + " / " + g.z.ToString("0.000");
            return m;
        }

        // real skin's chroma at this lightness and its body-site hue range, as far as the drawn hue counts as human (the realistic
        // style's rule, Measure below it); false: nothing to change
        private static bool RealTarget(float lightness, ref float chroma, ref float hue)
        {
            bool east = EastAsian && _model.LightnessEastAsian != null && _model.ChromaEastAsian != null &&
                        _model.LightnessEastAsian.Count >= 2 && _model.LightnessEastAsian.Count == _model.ChromaEastAsian.Count;
            float target = east ? Interpolate(_model.LightnessEastAsian, _model.ChromaEastAsian, lightness) : Interpolate(_model.Lightness, _model.Chroma, lightness);
            List<double> hueSkin = east && _model.HueSkinEastAsian != null && _model.HueSkinEastAsian.Count >= 2 ? _model.HueSkinEastAsian : _model.HueSkin;
            float hueFrom = (float)_model.Hue[0], hueTo = (float)_model.Hue[1], fade = (float)(_model.Fade ?? 15.0);
            float outside = hue < hueFrom ? hueFrom - hue : hue > hueTo ? hue - hueTo : 0f;
            float human = fade > 0f ? Mathf.Clamp01(1f - outside / fade) : (outside > 0f ? 0f : 1f);
            float pale = Mathf.Clamp01((12f - chroma) / 6f);
            human = Mathf.Max(human, pale);
            float h = Mathf.Lerp(hue, Mathf.Clamp(hue, hueFrom, hueTo), pale);
            float strength = (float)(_model.Strength ?? 1.0);
            if (hueSkin != null && hueSkin.Count >= 2)
                h = Mathf.Lerp(h, Mathf.Clamp(h, (float)hueSkin[0], (float)hueSkin[1]), human * strength);
            float raised = chroma < target ? chroma + (target - chroma) * human * strength : chroma;
            if (raised <= chroma + 0.05f && Mathf.Abs(h - hue) < 0.5f)
                return false;
            chroma = raised;
            hue = h;
            return true;
        }

        // 2026-12-15: [Skin] Skin colour saturation above 1 raises a skin's chroma no further than the most chromatic real skin
        // of the rule pack (realColour.chroma's largest, 20.2), and a skin already past that keeps its chroma. A small safeguard:
        // of the cards looked at (the log's "the look on real skin" line, 20261215_161705) 1.4 took one from C* 17.2 to 24.1
        // without it and to 20.2 with it; a pale card (13.5 -> 18.9) and a dark one (14.6 -> 20.2) stay below it either way.
        // At 1 and below, and without a rule pack: times the chroma, as before
        private static float Saturated(float chroma)
        {
            float most = 0f;
            if (Saturation > 1f && _model != null && _model.Chroma != null)
                foreach (double c in _model.Chroma)
                    most = Mathf.Max(most, (float)c);
            return most > 0f ? Mathf.Min(chroma * Saturation, Mathf.Max(chroma, most)) : chroma * Saturation;
        }

        // anime-plus: the look's chroma (x Saturation) and hue (+ HueShift degrees) at the drawn lightness
        private static Measured Styled(Measured m, Vector3 drawn, Vector3 base0, Vector3 lab, float chroma, float hue)
        {
            float c = Saturated(chroma), h = (hue + HueShift) * Mathf.Deg2Rad;
            m.OffsetAb = new Vector2(c * Mathf.Cos(h) - lab.y, c * Mathf.Sin(h) - lab.z);
            m.DrawnAb = new Vector2(lab.y, lab.z);
            m.TargetAb = new Vector2(chroma * Mathf.Cos(hue * Mathf.Deg2Rad), chroma * Mathf.Sin(hue * Mathf.Deg2Rad));
            m.Look = true;
            m.Changes = true;
            Vector3 rgb = FromLab(new Vector3(lab.x, c * Mathf.Cos(h), c * Mathf.Sin(h)));
            Vector3 g = Offset(rgb, base0);
            m.Gain = new Vector4(g.x, g.y, g.z, 1f);
            m.Note = "drawn " + Fmt(drawn) + ", L* " + lab.x.ToString("0.0") + " C* " + chroma.ToString("0.0") + " h " + hue.ToString("0") +
                     " -> the look's C* " + c.ToString("0.0") + " h " + (hue + HueShift).ToString("0") + ": offset " + g.x.ToString("0.000") + " / " +
                     g.y.ToString("0.000") + " / " + g.z.ToString("0.000");
            return m;
        }

        // the change as an offset per unit of the pixel's luminance (the shader adds luminance x this), not a gain: a gain scales
        // the drawn differences too - a card's tan lines, at saturation 2 twice as stark (seen: the bikini's lines through the
        // skin); an offset moves every texel of the skin alike, the drawn contrasts as drawn
        private static Vector3 Offset(Vector3 target, Vector3 base0)
        {
            float y = Mathf.Max(Luminance(base0), 1e-4f);
            return new Vector3(Mathf.Clamp((target.x - base0.x) / y, -1f, 1f), Mathf.Clamp((target.y - base0.y) / y, -1f, 1f),
                               Mathf.Clamp((target.z - base0.z) / y, -1f, 1f));
        }

        private static string Fmt(Vector3 v) => v.x.ToString("0.000") + "/" + v.y.ToString("0.000") + "/" + v.z.ToString("0.000");

        private static float Luminance(Vector3 v) => 0.2126f * v.x + 0.7152f * v.y + 0.0722f * v.z;

        private static float Interpolate(List<double> xs, List<double> ys, float x)
        {
            if (x <= xs[0])
                return (float)ys[0];
            for (int i = 1; i < xs.Count; i++)
                if (x <= xs[i])
                    return Mathf.Lerp((float)ys[i - 1], (float)ys[i], (float)((x - xs[i - 1]) / Math.Max(xs[i] - xs[i - 1], 1e-6)));
            return (float)ys[ys.Count - 1];
        }

        // linear sRGB (D65) <-> CIELAB (D65)
        private static Vector3 Lab(Vector3 c)
        {
            float x = (0.4124f * c.x + 0.3576f * c.y + 0.1805f * c.z) / 0.95047f;
            float y = 0.2126f * c.x + 0.7152f * c.y + 0.0722f * c.z;
            float z = (0.0193f * c.x + 0.1192f * c.y + 0.9505f * c.z) / 1.08883f;
            float fx = F(x), fy = F(y), fz = F(z);
            return new Vector3(116f * fy - 16f, 500f * (fx - fy), 200f * (fy - fz));
        }

        private static float F(float t) => t > 0.008856f ? Mathf.Pow(t, 1f / 3f) : 7.787f * t + 16f / 116f;

        private static float FInv(float f) => f * f * f > 0.008856f ? f * f * f : (f - 16f / 116f) / 7.787f;

        private static Vector3 FromLab(Vector3 lab)
        {
            float fy = (lab.x + 16f) / 116f, fx = fy + lab.y / 500f, fz = fy - lab.z / 200f;
            float x = FInv(fx) * 0.95047f, y = FInv(fy), z = FInv(fz) * 1.08883f;
            return new Vector3(3.2406f * x - 1.5372f * y - 0.4986f * z, -0.9689f * x + 1.8758f * y + 0.0415f * z, 0.0557f * x - 0.2040f * y + 1.0570f * z);
        }

        // 2026-11-18 (WP9 9E item 2, the conditions: async read-back, the settled picture the same, no visible jump):
        // the same Size x Size sRGB copy read back asynchronously (AsyncGPUReadback: the main thread no longer waits for the GPU
        // to finish everything queued before; 48 such waits in a 17-character load). Apply runs every frame: until the texels
        // arrive (a few frames, inside the load) the skin is drawn as the card draws it, then measured as before. Pending counts
        // in BotStats readbacksPending (a settle waits for 0). KKSR_SYNC_READBACK=1: the old waiting read; KKSR_VERIFY=1: both,
        // the texels compared as a set (row order is not used: the median is by luminance)
        // 2026-11-18 (the jump check): the game keeps the waiting read; asynchronous only with KKSR_ASYNC_READBACK=1
        // (the standalone renderer's instances)
        private static readonly bool SyncReadback = Environment.GetEnvironmentVariable("KKSR_ASYNC_READBACK") != "1" ||
                                                    Environment.GetEnvironmentVariable("KKSR_SYNC_READBACK") == "1";
        private static readonly bool VerifyReadback = Environment.GetEnvironmentVariable("KKSR_VERIFY") == "1";
        private static readonly Dictionary<int, string> _asked = new Dictionary<int, string>();
        private static readonly Dictionary<int, KeyValuePair<string, Color32[]>> _arrived = new Dictionary<int, KeyValuePair<string, Color32[]>>();
        internal static int Pending => _asked.Count;
        internal static int Verified, Differ;

        private static Color32[] ReadAsync(Texture texture, string key, out bool pending)
        {
            pending = false;
            if (SyncReadback || !SystemInfo.supportsAsyncGPUReadback)
                return Read(texture);
            int id = texture.GetInstanceID();
            if (_arrived.TryGetValue(id, out KeyValuePair<string, Color32[]> got) && got.Key == key)
            {
                _arrived.Remove(id);
                return got.Value;
            }
            if (_asked.TryGetValue(id, out string askedKey) && askedKey == key)
            {
                pending = true;
                return null;
            }
            RenderTexture rt;
            try
            {
                rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(texture, rt);
            }
            catch (Exception)
            {
                return null;
            }
            Color32[] check = VerifyReadback ? Read(texture) : null;
            _asked[id] = key;
            try
            {
                AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, request =>
                {
                    if (_asked.TryGetValue(id, out string k) && k == key)
                        _asked.Remove(id);
                    Color32[] px = request.hasError ? null : request.GetData<Color32>().ToArray();
                    if (check != null)
                    {
                        if (SameSet(px, check))
                            Verified++;
                        else
                        {
                            Differ++;
                            Debug.LogWarning("KKS RT Bridge: VERIFY skin colour of texture " + id + ": the read-back's texels differ from the waiting read's");
                        }
                    }
                    _arrived[id] = new KeyValuePair<string, Color32[]>(key, px);
                });
            }
            catch (Exception)
            {
                _asked.Remove(id);
                RenderTexture.ReleaseTemporary(rt);
                return Read(texture);
            }
            RenderTexture.ReleaseTemporary(rt); // the read-back was queued with its copy
            pending = true;
            return null;
        }

        private static bool SameSet(Color32[] a, Color32[] b)
        {
            if (a == null || b == null || a.Length != b.Length)
                return a == null && b == null;
            int[] x = new int[a.Length], y = new int[b.Length];
            for (int i = 0; i < a.Length; i++)
            {
                x[i] = a[i].r | (a[i].g << 8) | (a[i].b << 16) | (a[i].a << 24);
                y[i] = b[i].r | (b[i].g << 8) | (b[i].b << 16) | (b[i].a << 24);
            }
            Array.Sort(x);
            Array.Sort(y);
            for (int i = 0; i < x.Length; i++)
                if (x[i] != y[i])
                    return false;
            return true;
        }

        // the texture at Size x Size into an sRGB target (stored encoded whatever the source's format), read back
        private static Color32[] Read(Texture texture)
        {
            try
            {
                RenderTexture rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(Size, Size, TextureFormat.RGBA32, false, false);
                copy.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                copy.Apply(false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                Color32[] px = copy.GetPixels32();
                UnityEngine.Object.Destroy(copy);
                return px;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
