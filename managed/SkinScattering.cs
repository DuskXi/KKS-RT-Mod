// KKS RT Bridge, stage 2 (the skin line): the characters' skin scatters light under its surface (docs/skin/设计提案.md).
//
// Milestone 1, screen space. Each frame, before the opaque objects, a command buffer on the main camera
//   1. draws the skin (every character's face and body, the submeshes on our SkinPlus shaders) with the shaders'
//      KKSUSKINIRRADIANCE pass into a full-size half-float buffer: the skin's diffuse irradiance from the lights (Lambert x
//      ray-traced visibility) without the albedo, exposed, and its view depth in alpha (KKPSkinIrradiance.cginc). The light
//      around (the ray-traced indirect light) is left as the skin's pass takes it: spread, its noise turned to coloured specks;
//   2. spreads it with KKSUnified/SkinDiffusion (the Christensen-Burley profile, x then y, fixed taps: no noise);
//   3. leaves the result as the global _KKSU_SkinIrradiance, which the Forward pass takes as the skin's diffuse light
//      (KKSU_ShadePhysical, KKSUSkin.cginc).
// The profile comes from the rule packs (profiles.subsurface "skin.default": mean free path and albedo per channel), turned
// into Burley's shape distance d = l / s(A), s(A) = 1.9 - A + 3.5 (A - 0.8)^2 (Christensen & Burley 2015, diffuse surface
// transmission). Off, or with no skin drawn: the skin is shaded as before (KKSU_SkinScattered finds nothing).
using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal sealed class SkinScattering
    {
        internal const string Section = "Skin";
        private const string ShaderPrefix = "KKSUnified/SkinPlus";
        private const string PassName = "KKSUSKINIRRADIANCE";

        internal readonly ConfigEntry<bool> On;
        internal readonly ConfigEntry<float> Scale;
        internal readonly ConfigEntry<bool> TwoLobeSpecular;
        internal readonly ConfigEntry<bool> SpecularAntialiasing;
        internal readonly ConfigEntry<bool> LampSizeHighlights; // 2026-12-13: KKSUnified.cginc _KKSU_LightSize (RtBridgePlugin)
        internal readonly ConfigEntry<bool> AreolaEnhancement; // 2026-11-10: the release's one switch over the four below
        internal readonly ConfigEntry<bool> NippleRelief;
        internal readonly ConfigEntry<bool> NippleReliefBaked;
        internal readonly ConfigEntry<bool> PubicHairStrands; // 2026-11-04: PubicHair.cs
        internal readonly ConfigEntry<bool> MucosaFlush; // 2026-11-11: TissueFlush.cs
        internal readonly ConfigEntry<bool> IntimateResponse; // 2026-11-12: TissueFlush.cs (the areolae; the vulva's wet edge)
        internal readonly ConfigEntry<float> ArousalOverride; // 2026-11-12: TissueFlush.cs
        internal readonly ConfigEntry<float> LabiaPigment; // 2026-11-12: TissueFlush.cs, KKSUSkin.cginc KKSU_TissueFlush
        internal readonly ConfigEntry<bool> LipLines; // 2026-11-11: KKSUSkin.cginc KKSU_LipLines
        internal readonly ConfigEntry<bool> RealSkinColour; // 2026-11-11: SkinColour.cs
        internal readonly ConfigEntry<float> RealSkinStepCap; // 2026-12-15: the step's soft limit (SkinColour.RealStepCap)
        internal readonly ConfigEntry<string> RealSkinGamut; // 2026-12-15: which people's skin the target is (SkinColour.EastAsian)
        internal readonly ConfigEntry<float> RealSkinAmount; // 2026-12-15: how far towards real skin's colour, the anime style
        internal readonly ConfigEntry<float> SkinSaturation, SkinHueShift, FilmSmoothnessSetting; // 2026-11-11: anime-plus looks
        internal readonly ConfigEntry<bool> FaceMatchesBody; // 2026-12-12: the face's drawn colour matched to the body's (SkinColour.cs)
        private readonly ConfigEntry<bool> _eyesAsFace; // 2026-12-12: KKSUnified.cginc _KKSU_EyesAsFace
        private static readonly int EyesAsFaceId = Shader.PropertyToID("_KKSU_EyesAsFace");
        private readonly ConfigEntry<float> _faceLightEven; // 2026-12-12: KKSUnified.cginc KKSU_FaceLightEven
        private static readonly int FaceLightEvenId = Shader.PropertyToID("_KKSU_FaceLightEven");
        internal readonly ConfigEntry<bool> SweatLevelsNormals; // 2026-12-12: sweat-wet skin's highlight on the millimetre's normal
        internal readonly ConfigEntry<float> StylisedGloss; // 2026-12-16: anime, optional: the skin's highlights stronger than real (_KKSU_SkinGlossLevel.z)
        private static readonly int GlossLevelId = Shader.PropertyToID("_KKSU_SkinGlossLevel");
        // the skin smoothness the levelling starts from, full 0.05 above: the cards' own gloss reaches 0.58, sweat-wet skin measured
        // 0.62 (sw9, skin debug view 10)
        private const float SweatLevelFrom = 0.58f;
        internal readonly ConfigEntry<float> DrawnContrast; // 2026-12-14: anime, the drawn details' contrast as the game's shading showed them
        internal readonly ConfigEntry<float> DrawnShade; // 2026-11-11: anime-plus, the card's drawn shade colour in the shade
        internal readonly ConfigEntry<float> DeepTissue; // 2026-11-11: the deep tissue's share of the diffusion
        internal readonly ConfigEntry<float> HighlightHaze, HighlightHazeWidth; // 2026-11-11: the horny layer's broad lobe
        private static readonly int SkinHazeId = Shader.PropertyToID("_KKSU_SkinHaze");
        internal readonly ConfigEntry<bool> CreaseBounce; // 2026-11-11: KKSUSkin.cginc KKSU_SkinMultiBounce
        internal readonly ConfigEntry<bool> RealisticNewColour, PhotorealNewCrease; // 2026-12-14: what the frozen styles do not take by default
        internal readonly ConfigEntry<bool> CreaseSquaredSeries; // 2026-11-14: KKSU_SkinCreaseSeries's form (debug; r5 chose the full one)
        internal readonly ConfigEntry<bool> BloodByRegion; // 2026-11-12: KKSUSkin.cginc KKSU_SkinBloodColour
        private static readonly int BloodId = Shader.PropertyToID("_KKSU_SkinBlood");
        // 2026-11-11 the realistic style's skin: the values it takes, as effective values over the user's
        // settings - never written back, so anime-plus finds the user's settings as they were. In force while _KKSU_Realistic is
        // set (RtBridgePlugin: unified lighting with physical characters, and the realistic style or [Unified lighting]
        // Realistic characters). Everything on that is physical; the skin's measured or estimated values where a setting is a
        // number (Scattering distance scale 1: the measured profile; Pore detail 1: the measured pores; Vein strength 1: a typical
        // adult; Skin surface film smoothness 0.68, Deep tissue scattering 1, Skin highlight haze 0.15 x2: the estimates); no
        // tessellation (the rays' mesh is flat). Looks (saturation, hue, drawn shade colour) are anime-plus's only already
        private static readonly int RealisticFlagId = Shader.PropertyToID("_KKSU_Realistic");
        private static readonly int PhotorealFlagId = Shader.PropertyToID("_KKSU_Photoreal"); // 2026-11-17: the crease series in photoreal
        private bool _realistic, _photoreal; // the realistic program (both realistic styles); 2026-11-17: and which of them
        private bool OnEff => _realistic || On.Value;
        private float ScaleEff => Look.Scale.Value;
        private bool TwoLobeEff => _realistic || TwoLobeSpecular.Value;
        private bool SpecAAEff => _realistic || SpecularAntialiasing.Value;
        private bool SmoothReflectionEff => _realistic || SkinSmoothReflection.Value;
        private bool GatherEff => _realistic || GatherRoughReflection.Value;
        private bool TransmissionEff => _realistic || Transmission.Value;
        private bool ScatterAroundEff => _realistic || ScatterAround.Value;
        private float PoresEff => Look.Pores.Value;
        private bool VeinsEff => Look.Veins.Value;
        private float VeinStrengthEff => Look.VeinStrength.Value;
        private float FuzzEff => Look.Fuzz.Value;
        private float ReflectanceEff => Mathf.Clamp(Look.Reflectance.Value, 0.3f, 1f);
        private bool RealColourEff => _realistic || RealSkinColour.Value;
        private float FilmSmoothnessEff => Look.FilmSmoothness.Value;
        // the sebum film's coverage too (0.3: the estimate; the realistic skin read plastic - look 1's film over all of the
        // skin, 1, stayed under the realistic smoothness: one even semi-gloss sheet)
        private float SurfaceFilmEff => Look.Film.Value;
        private float DeepEff => Look.Deep.Value;
        private float HazeEff => Look.Haze.Value;
        private float HazeWidthEff => Look.HazeWidth.Value;

        // 2026-12-12 (docs/skin/按风格分开的皮肤参数.md): the skin's look, one set a style.
        // The anime styles' is [Skin] as ever; [Skin Realistic] and [Skin Photoreal] hold the realistic program's, which were the
        // constants above until now (their defaults: the picture as it was). What is the rendering's correctness (the switches
        // above) stays on there; what is the character's own (oil, constitution, tan, lips) is one for all
        private sealed class StyleLook
        {
            internal ConfigEntry<float> Reflectance, Scale, Deep, Film, FilmSmoothness, Haze, HazeWidth, Pores, VeinStrength, Fuzz;
            internal ConfigEntry<bool> Veins;

            internal ConfigEntryBase[] All => new ConfigEntryBase[] { Reflectance, Scale, Deep, Film, FilmSmoothness, Haze, HazeWidth, Pores, Veins, VeinStrength, Fuzz };
        }

        private readonly StyleLook _animeLook, _realisticLook, _photorealLook;
        private StyleLook Look => !_realistic ? _animeLook : _photoreal ? _photorealLook : _realisticLook;
        private readonly ConfigEntry<int> _settingsVersion;

        private static StyleLook BindLook(ConfigFile config, string section, string style, float reflectance, string reflectanceNote)
        {
            string of = " (" + style + ", 2026-12-12: its own value, apart from the other styles'; as [Skin] has it for the anime styles.) ";
            return new StyleLook
            {
                Reflectance = config.Bind(section, "Skin reflectance scale", reflectance, new ConfigDescription("How much of the card's drawn skin colour the skin reflects." + of +
                    reflectanceNote + " 1: as drawn.", new AcceptableValueRange<float>(0.3f, 1f))),
                Scale = config.Bind(section, "Scattering distance scale", 1f, new ConfigDescription("How far light spreads under the skin." + of +
                    "1: the measured distances.", new AcceptableValueRange<float>(0f, 3f))),
                Deep = config.Bind(section, "Deep tissue scattering", 1f, new ConfigDescription("The share of the light that comes back from the tissue under the skin." + of +
                    "1: the estimate.", new AcceptableValueRange<float>(0f, 4f))),
                Film = config.Bind(section, "Skin surface film", 0.3f, new ConfigDescription("How much of the skin its sebum film covers." + of +
                    "0: none; 0.3: the estimate.", new AcceptableValueRange<float>(0f, 1f))),
                FilmSmoothness = config.Bind(section, "Skin surface film smoothness", 0.68f, new ConfigDescription("The film's smoothness." + of +
                    "0.68: a natural thin film.", new AcceptableValueRange<float>(0.4f, 0.95f))),
                Haze = config.Bind(section, "Skin highlight haze", 0.15f, new ConfigDescription("The broad sheen round the skin's highlight." + of +
                    "0.15: the estimate.", new AcceptableValueRange<float>(0f, 0.7f))),
                HazeWidth = config.Bind(section, "Skin highlight haze width", 2f, new ConfigDescription("That sheen's width, in the highlight's own." + of,
                    new AcceptableValueRange<float>(1.5f, 4f))),
                Pores = config.Bind(section, "Pore detail", 1f, new ConfigDescription("The pores, seen from very near only." + of + "1: the measured pores.",
                    new AcceptableValueRange<float>(0f, 1f))),
                Veins = config.Bind(section, "Visible veins", true, "The veins under the skin (hands, forearms, feet)." + of),
                VeinStrength = config.Bind(section, "Vein strength", 1f, new ConfigDescription("How marked the veins are." + of + "1: a typical adult.",
                    new AcceptableValueRange<float>(0f, 2f))),
                Fuzz = config.Bind(section, "Peach fuzz", 0.3f, new ConfigDescription("The fine hairs' pale rim." + of, new AcceptableValueRange<float>(0f, 1f))),
            };
        }

        // once per config file: BepInEx keeps the values a file already holds, so a changed default never reaches it. The anime skin's
        // colour (2026-12-12) goes to the new defaults only where all four are still the old ones: a look the user set stays. And
        // what the realistic program shared with [Skin] until now (reflectance, fuzz) is carried over where the user had changed it
        private void UpgradeSettings()
        {
            if (_settingsVersion.Value >= 8)
                return;
            if (_settingsVersion.Value == 7)
            {
                // 8 (2026-12-15): the anime skin in real skin's gamut by default, now that the step is limited
                // (Skin colour as real skin largest step 6: near-white cards come out a pale peach, none tan) - five lightings compared.
                // A file holds the false that was the default since step 6
                if (!RealSkinColour.Value)
                    RealSkinColour.Value = true;
                _log.LogInfo("Skin: settings by style: the anime skin's colour as real skin on by default (largest step " +
                             RealSkinStepCap.Value.ToString("0.#") + ")");
                _settingsVersion.Value = 8;
                return;
            }
            if (_settingsVersion.Value >= 7)
                return;
            if (_settingsVersion.Value < 1)
            {
                if (!Mathf.Approximately(Fuzz.Value, 0.3f))
                    _realisticLook.Fuzz.Value = _photorealLook.Fuzz.Value = Fuzz.Value;
                bool asBefore = Mathf.Approximately(SkinReflectance.Value, 0.6f) && Mathf.Approximately(DrawnShade.Value, 0f) &&
                                Mathf.Approximately(SkinHueShift.Value, 0f) && Mathf.Approximately(SkinSaturation.Value, 1f);
                if (asBefore)
                    foreach (ConfigEntryBase entry in new ConfigEntryBase[] { SkinReflectance, DrawnShade, SkinHueShift, SkinSaturation })
                        entry.BoxedValue = entry.DefaultValue;
                else if (!Mathf.Approximately(SkinReflectance.Value, 0.6f) && !Mathf.Approximately(SkinReflectance.Value, (float)SkinReflectance.DefaultValue))
                    _realisticLook.Reflectance.Value = _photorealLook.Reflectance.Value = SkinReflectance.Value;
                _settingsVersion.Value = 1;
                _log.LogInfo("Skin: settings by style: the anime skin's colour " + (asBefore ? "to its new defaults" : "left as it was set") +
                             "; the realistic style and photoreal have their own ([Skin Realistic], [Skin Photoreal])");
            }
            // 3: the anime skin's colour of the first version (drawn shade 1, hue -12, saturation 1.5) was tuned on a film curve the user does
            // not run (AgX; theirs is Neutral): in the sunlit street a pink face and a dark skin went orange. Where a file holds
            // exactly those, the values seen under the user's own settings
            if (_settingsVersion.Value == 1 || _settingsVersion.Value == 2)
            {
                if (Mathf.Approximately(SkinReflectance.Value, 0.9f) && Mathf.Approximately(DrawnShade.Value, 1f) &&
                    Mathf.Approximately(SkinHueShift.Value, -12f) && Mathf.Approximately(SkinSaturation.Value, 1.5f))
                {
                    foreach (ConfigEntryBase entry in new ConfigEntryBase[] { DrawnShade, SkinHueShift, SkinSaturation })
                        entry.BoxedValue = entry.DefaultValue;
                    _log.LogInfo("Skin: settings by style: the anime skin's colour of 12-12's first version to the one seen under the user's settings");
                }
            }
            // 2: photoreal's reflectance 0.6 -> 0.5 (2026-12-12), where it is still the first version's default
            if (_settingsVersion.Value < 2)
            {
                bool asBefore = Mathf.Approximately(_photorealLook.Reflectance.Value, 0.6f);
                if (asBefore)
                    _photorealLook.Reflectance.Value = (float)_photorealLook.Reflectance.DefaultValue;
                _settingsVersion.Value = 2; // 3 below
                _log.LogInfo("Skin: settings by style: photoreal's reflectance " + (asBefore ? "0.6 to its new default " : "left at ") +
                             _photorealLook.Reflectance.Value.ToString("0.##"));
            }
            // 4: photoreal's reflectance back to 0.6 (2026-12-12 late: 0.5 was further from the
            // game's own picture in all six frames of the skin line's comparison), where a file holds the 0.5 that was the default
            if (Mathf.Approximately(_photorealLook.Reflectance.Value, 0.5f))
            {
                _photorealLook.Reflectance.Value = (float)_photorealLook.Reflectance.DefaultValue;
                _log.LogInfo("Skin: settings by style: photoreal's reflectance 0.5 to its default 0.6 (the trial of 2026-12-12)");
            }
            // 5 (2026-12-14): the anime skin's film from smoothness 0.68 (alpha 0.10, an estimate) to 0.55 (alpha 0.20): the
            // narrowest lobes measured on faces are about that (Weyrich et al. 2006, the oiliest regions), and on a mesh without
            // fine relief the sharper lobe drew thin bright streaks along the collarbones and the sternum under one hard light -
            // an oiled plastic (the skin line's frames f15/f16: at 0.55 a broad sheen, no change seen in a soft-lit room)
            if (Mathf.Approximately(FilmSmoothnessSetting.Value, 0.68f))
            {
                FilmSmoothnessSetting.Value = (float)FilmSmoothnessSetting.DefaultValue;
                _log.LogInfo("Skin: settings by style: the anime skin's film smoothness 0.68 to its new default 0.55");
            }
            // 6 (2026-12-14: no mapping holds for every card, so the remap is a switch, off by default):
            // the anime skin keeps its card's colour. The remap to real skin's gamut off, and the look's saturation and hue back to
            // 1 and 0 - each only where the file still holds the default it had been given (true; 1.2; -15): a value the user set stays
            if (RealSkinColour.Value)
                RealSkinColour.Value = false;
            if (Mathf.Approximately(SkinSaturation.Value, 1.2f))
                SkinSaturation.Value = 1f;
            if (Mathf.Approximately(SkinHueShift.Value, -15f))
                SkinHueShift.Value = 0f;
            _log.LogInfo("Skin: settings by style: the anime skin keeps its card's colour (Skin colour as real skin off; saturation " +
                         SkinSaturation.Value.ToString("0.##") + ", hue shift " + SkinHueShift.Value.ToString("0.#") + ")");
            // 7 (2026-12-14): the skin's shade takes the card's drawn shade colour, where the file holds the 0
            // that was the default
            if (Mathf.Approximately(DrawnShade.Value, 0f))
            {
                DrawnShade.Value = 1f;
                _log.LogInfo("Skin: settings by style: the anime skin's shade takes the card's drawn shade colour (0 to its new default 1)");
            }
            // 8 (2026-12-15): the anime skin in real skin's gamut by default, now that the step is limited
            // (Skin colour as real skin largest step 6: near-white cards come out a pale peach, none tan) - five lightings compared.
            // A file holds the false that was the default since step 6
            if (!RealSkinColour.Value)
                RealSkinColour.Value = true;
            _log.LogInfo("Skin: settings by style: the anime skin's colour as real skin on by default (largest step " +
                         RealSkinStepCap.Value.ToString("0.#") + ")");
            _settingsVersion.Value = 8;
        }
        private bool BounceEff => _realistic || CreaseBounce.Value;
        private bool TessEff => !_realistic && RoundSilhouettes.Value;
        internal readonly ConfigEntry<float> RoundSilhouettesRound; // 2026-12-16
        // The creator's look: the settings that are taste, gathered in one place of the panel, with presets to start from. A preset
        // writes those settings; the measured ones (scattering distances, reflectance data) are not among them
        internal const string LookSection = "Skin look";
        internal static readonly string[] LookPresets = { "Default", "Oiled" };
        private static readonly string[] LookPresetLabels = { "默认", "油亮" };
        internal readonly ConfigEntry<string> LookPreset;
        internal readonly ConfigEntry<bool> RoundSilhouettes; // 2026-11-11: UnifiedShading.RetargetBodyTessellation
        internal readonly ConfigEntry<float> AppliedOil; // 2026-11-11: KKPNormals.cginc KKSU_AppliedOil
        internal readonly ConfigEntry<float> TanTransition; // 2026-11-11: TanSoftening.cs
        private static readonly int SkinOilId = Shader.PropertyToID("_KKSU_SkinOil");
        internal readonly ConfigEntry<float> RoundSilhouettesMax;
        private static readonly int SkinBounceId = Shader.PropertyToID("_KKSU_SkinBounce");
        private static readonly int SkinShadeId = Shader.PropertyToID("_KKSU_SkinShade");
        internal readonly ConfigEntry<bool> NipplePaintedLight;
        internal readonly ConfigEntry<bool> AreolaTexture;
        internal readonly ConfigEntry<bool> ObiFluidLighting;
        internal readonly ConfigEntry<bool> SkinSmoothReflection;
        internal readonly ConfigEntry<bool> LiquidLayer;
        internal readonly ConfigEntry<bool> LiquidInterfaces;
        internal readonly ConfigEntry<float> SkinReflectance;
        private static readonly int SkinAlbedoId = Shader.PropertyToID("_KKSU_SkinAlbedo");
        internal readonly ConfigEntry<bool> SweatDropsWater;
        internal readonly ConfigEntry<bool> Transmission;
        internal readonly ConfigEntry<bool> TracedScatter;       // 2026-12-13: the subsurface scattering traced (SkinScatterRayGen)
        internal readonly ConfigEntry<float> TracedScatterFilter; // the screen-space spread left over it, as a share of the profile's width
        internal readonly ConfigEntry<float> Fuzz;
        internal readonly ConfigEntry<float> SurfaceFilm;
        internal readonly ConfigEntry<bool> GatherRoughReflection;
        internal readonly ConfigEntry<bool> ScatterAround;
        internal readonly ConfigEntry<float> Pores;
        internal readonly ConfigEntry<bool> Veins;
        internal readonly ConfigEntry<float> VeinStrength;
        internal readonly ConfigEntry<float>[] VeinGroupStrength; // SkinBodyMask.VeinGroups: hands, arms, torso and breasts, legs and feet, neck and face
        private static readonly string[] VeinGroupLabels = { "  手背、手指", "  手臂", "  躯干和乳房", "  腿和脚", "  颈和脸" };
        internal readonly ConfigEntry<float> Constitution;
        internal readonly ConfigEntry<int> DebugView;
        // video memory (docs/skin/显存.md, docs/显存与性能方案.md): the size the scattering pre-pass draws at
        internal enum PrepassSize { Auto, Full, Half, Off }
        internal readonly ConfigEntry<PrepassSize> PrepassResolution;
        private static readonly int LookId = Shader.PropertyToID("_KKSU_SkinLook");
        private static readonly int SpecAAId = Shader.PropertyToID("_KKSU_SkinSpecAA");
        private static readonly int LiquidId = Shader.PropertyToID("_KKSU_SkinLiquid");
        private static readonly int AreolaId = Shader.PropertyToID("_KKSU_SkinAreola");
        private static readonly int FilmSkinId = Shader.PropertyToID("_KKSU_SkinFilmSkin");
        // the skin's own oily film (KKSUSkin.cginc KKSU_SkinOilFilm): its smoothness (alpha 0.10) and F0 (sebum, n about 1.47); estimates
        private const float FilmSmoothness = 0.68f, FilmF0 = 0.036f;
        private Shader _obiShader; // KKSUnified/ObiFluid
        private static readonly int VeinId = Shader.PropertyToID("_KKSU_SkinVein");
        // 静脉的标定（东亚年轻女性的人体实测：日本，以女性为主，约 21 岁、BMI 约 21，超声）：
        // 头静脉深 1.54 mm、贵要 1.61、肘正中 1.91；能否看见几乎只由深度决定（AUC 0.90），深于约 1.89 mm 就看不见。
        // 光要下到静脉再回到表面：扣除按往返 e^(-2 深度 / δ)，δ = 皮肤配置的扩散长度 x 0.5（红约 1.8 mm，真皮的散射比
        // skin1 的系数强）；着色器里写作 e^(-深度 / (扩散长度 x 0.25))。0.6：手背（约 0.8 mm）红光少反射约 25 %，
        // 前臂头静脉约 8 %，肘正中约 5 %（刚好在可见边缘），小腿大隐静脉（约 2.5 mm）看不见
        private const float VeinContrast = 0.6f, VeinReachScale = 0.25f;
        private static readonly int VeinReachId = Shader.PropertyToID("_KKSU_SkinVeinReach");

        // milestone 2: the light through thin skin, ray traced by the bridge (SkinTransmissionRayGen, RtShaders.hlsl) at half size
        private Texture2D _transTexture;
        private IntPtr _transView;
        private static readonly int TransId = Shader.PropertyToID("_KKSU_RTSkinTrans");
        private static readonly int TransSizeId = Shader.PropertyToID("_KKSU_RTSkinTransSize");
        private Texture2D _scatterTexture; // 2026-12-13: the traced subsurface scattering's half-size texture
        private IntPtr _scatterView;
        private bool _scatterOn;
        private static readonly int ScatterId = Shader.PropertyToID("_KKSU_RTSkinScatter");
        private static readonly int ScatterSizeId = Shader.PropertyToID("_KKSU_RTSkinScatterSize");

        private readonly ManualLogSource _log;
        private readonly SkinBodyMask _bodyMask; // the palms and soles
        private CommandBuffer _buffer;
        private Camera _camera;
        private Material _diffusion;
        private bool _diffusionTried;
        private readonly List<Material> _materials = new List<Material>();
        private int _lastDraws = -1;
        private string _profileKey = "";
        private Vector4 _profile;
        // the lips' vermilion and mucosa (skin.lips, skin.mucosa; skin's own where a pack has none): SkinDiffusion mixes them
        // per pixel by the pre-pass's tissue target (docs/skin/黏膜.md)
        private Vector4 _profileLips, _profileMucosa;
        // 2026-11-11: the deep tissue's component of the profile (rule packs skin.default deep): xyz Burley d (mm), w 1 given; its weights
        private Vector4 _deep;
        private Vector3 _deepWeight;
        private static readonly int DeepId = Shader.PropertyToID("_KKSU_SkinDeep"), DeepWeightId = Shader.PropertyToID("_KKSU_SkinDeepWeight");
        private Vector3 _meanFreePath; // the profile's diffuse mean free path per channel (mm): the light through thin skin
        private Vector3 _slabZ0, _slabZb; // its slab diffusion's depths per channel (mm): the first scattering, the extrapolated boundary
        // Jensen et al. 2001 skin1's reduced scattering albedo sigma_s' / sigma_t' per channel (when a profile has no measured coefficients)
        private static readonly double[] SkinOneAlbedo = { 0.74 / 0.772, 0.88 / 1.05, 1.01 / 1.49 };

        private static readonly int RawId = Shader.PropertyToID("_KKSU_SkinIrradianceRaw");
        private static readonly int SpreadXId = Shader.PropertyToID("_KKSU_SkinIrradianceX");
        private static readonly int IrradianceId = Shader.PropertyToID("_KKSU_SkinIrradiance");
        // the light around (the pre-pass's second target), spread with one kernel (SkinDiffusion passes 2, 3)
        private static readonly int AroundRawId = Shader.PropertyToID("_KKSU_SkinAroundRaw");
        private static readonly int AroundXId = Shader.PropertyToID("_KKSU_SkinAroundX");
        private static readonly int AroundSmallId = Shader.PropertyToID("_KKSU_SkinAroundSmall"); // a quarter of the size (pass 2)
        private static readonly int AroundId = Shader.PropertyToID("_KKSU_SkinAround");
        private static readonly int SSSId = Shader.PropertyToID("_KKSU_SkinSSS");
        private static readonly int ProfileId = Shader.PropertyToID("_KKSU_SkinProfile");
        private static readonly int ProfileLipsId = Shader.PropertyToID("_KKSU_SkinProfileLips");
        private static readonly int ProfileMucosaId = Shader.PropertyToID("_KKSU_SkinProfileMucosa");
        // the tissue at each pixel (the pre-pass's third target: r the lips' vermilion, g mucosa), 2 bytes a pixel
        private static readonly int TissueId = Shader.PropertyToID("_KKSU_SkinTissue");
        private static readonly int TissueOnId = Shader.PropertyToID("_KKSU_SkinTissueOn");
        private RenderTextureFormat _tissueFormat = (RenderTextureFormat)(-1);
        private static readonly int ProjId = Shader.PropertyToID("_KKSU_SkinProj");

        // skin.default as the default rule pack defines it (used until the rule set is there)
        private static readonly double[] DefaultRadius = { 3.67, 1.37, 0.68 };
        private static readonly double[] DefaultAlbedo = { 0.85, 0.55, 0.45 };

        internal SkinScattering(ManualLogSource log, ConfigFile config)
        {
            _log = log;
            _bodyMask = new SkinBodyMask(log);
#if !KKSRT_NO_LIQUID
            BodyFluids.Init(config, log); // the H scene's semen by the liquid simulation (docs/skin/体液.md; off by default)
            HLiquids.Init(config, log); // the H scene's other liquids, found and logged (and played on demand for the render bot)
            SceneExport.Init(config, log); // the scene as it stands, for the liquid line's offline simulation (the render bot sets it)
#endif
            On = config.Bind(Section, "Subsurface scattering", true,
                "Stage 2: the light that goes into the skin comes out again a few millimetres away, red furthest (Christensen-Burley " +
                "diffusion, the rule packs' subsurface profile skin.default): soft terminators and shadow edges with a narrow red " +
                "fringe, normal-map detail softened as on real skin. Screen space, before the opaque objects: the skin's light drawn " +
                "once more, spread, then taken by the skin's own pass. Off: the skin's old stand-ins (a coloured wrap, a reddened " +
                "shadow edge).");
            Scale = config.Bind(Section, "Scattering distance scale", 1f, new ConfigDescription(
                "How far the light travels under the skin, against the profile's measured distances (1 = as measured).",
                new AcceptableValueRange<float>(0f, 3f)));
            TwoLobeSpecular = config.Bind(Section, "Two-lobe specular", true,
                "Stage 2: the skin's highlight from two lobes, the oil film's sharp one and the horny layer's broad one (0.85 / 0.15), " +
                "with skin's own reflectance (F0 0.028, index of refraction 1.4), and per place on the skin from Koikatsu's own masks: " +
                "nails a hard polished plate (smoothness 0.75, F0 0.04), lips moist (0.62), areolae 0.5, liquid on the skin a wet film " +
                "(0.9, F0 0.02), the face as measured faces (cheeks 0.40, the oilier T-zone 0.47). Off: one GGX lobe, F0 0.04, the " +
                "skin's one smoothness everywhere.");
            LampSizeHighlights = config.Bind(Section, "Highlights by the lamps size", true,
                "2026-12-13 (oiled skin read as a changed reflectance, cheap, not as a film of oil): a lamp's highlight on the skin " +
                "and on the oil, sweat or saliva over it widened by the lamp's own size (the radius its shadow rays take, 6 - 15 cm), the " +
                "energy kept: a broad soft patch, as a lamp shade's image is, not a pinpoint. Off: lamps as points, as before. For comparisons.");
            SpecularAntialiasing = config.Bind(Section, "Specular antialiasing", true,
                "Stage 2: the skin's highlight widened by how much its normal (normal maps, pores, liquid) changes within a pixel " +
                "(geometric specular antialiasing, Kaplanyan et al. 2016): detail finer than a pixel becomes a slightly broader " +
                "highlight instead of a sparkling grain near to (2026-11-02). Off: the lobe as the smoothness gives it.");
            AreolaEnhancement = config.Bind(Section, "Areola enhancement", true,
                "The nipple and areola as skin with relief (2026-11-10, the release's one switch): the relief the nipple texture paints " +
                "shaded as real relief, the light painted into it taken out, the areola's own fine folds (the four settings below, each " +
                "still its own part). Off: none of them, and the CPU neither measures nor bakes the nipple types; the texture as the " +
                "game paints it.");
            NippleRelief = config.Bind(Section, "Nipple relief", true,
                "Stage 2: the relief each nipple type only paints into its texture (the areola's tubercles, the nipple's folds and " +
                "creases) read back from the painted light and shade as real relief for the scene's light: a normal and the creases' " +
                "occlusion, 1.5 mm for the darkest paint (2026-11-02). The game's own sliders keep the nipple's swell and size in the " +
                "mesh. Off: flat.");
            LiquidLayer = config.Bind(Section, "Liquid as a layer", true,
                "Stage 2: the game's liquid on the skin (semen and the like) as a layer with a body: its colour a scattering slab as " +
                "thick as the liquid mask says over the skin (Kubelka-Munk with semen's estimated optics: a thin film all but clear, " +
                "a thick bead whiter), its " +
                "surface rising over the skin with the bead's edges sloping for the highlight (2026-11-02). Off: 0.7 of a flat grey " +
                "white over the skin.");
            SkinReflectance = config.Bind(Section, "Skin reflectance scale", 0.9f, new ConfigDescription(
                "The anime styles (2026-12-12: 0.9 - at 0.6, meant for real skin, their pale skin read as grey porcelain; the realistic style and photoreal have their own, 0.6). Stage 2 (2026-11-04, 0.6 chosen against the reference pictures): the card's skin colour is the colour it is drawn in, not a reflectance; a pale card's " +
                "is about 0.95 / 0.75 / 0.64, where fair human skin reflects about 0.55 - 0.65 / 0.40 - 0.50 / 0.30 - 0.40 (measured). This " +
                "scales it down to a real reflectance, its hue kept (the eye adaptation keeps the picture's brightness): 0.6 for a pale " +
                "card (the default). Anything white on the skin (semen, a white film) then shows against it as it does in life. 1: as drawn.",
                new AcceptableValueRange<float>(0.3f, 1f)));
            LiquidInterfaces = config.Bind(Section, "Liquid layer with its surfaces", true,
                "Stage 2: the skin under a liquid by optics (2026-11-03): seen from inside the liquid the skin's own surface all but " +
                "vanishes (its index 1.40 against the liquid's 1.34: the skin lighter), and the liquid's surface to the air turns half " +
                "of the light coming up back in (Saunderson's correction of the layer). A clear film leaves the skin's colour; thick " +
                "semen keeps it, saturated, under its veil. Off: the layer over the skin's colour as seen in air, no surfaces (grey-white).");
            SweatDropsWater = config.Bind(Section, "SkinEffects liquids as liquid", true,
                "Stage 2: the SkinEffects mod's liquids (painted into the skin's texture: sweat drops, tears, saliva, drool, love juice, " +
                "semen) as liquid: the paint taken back out, the skin under it showing; the clear ones water beads up to 0.8 mm with a " +
                "water surface, their trails a wet film; semen a milky layer up to 1 mm as the game's own liquid (2026-11-02). Off: " +
                "as SkinEffects paints them. No SkinEffects: nothing.");
            SkinSmoothReflection = config.Bind(Section, "Reflections with skin smoothness", true,
                "Stage 2: the bridge's reflection rays on a character's skin traced with the smoothness the skin shades its highlights " +
                "with - the mucosa's 0.85, the lips', a sweaty or wet film's - handed over per pixel by the skin's pre-pass (never " +
                "below the material's), and read back with that lobe (2026-11-02). Off: the material's one smoothness (0.45): every " +
                "reflection on the skin as blurred as dry skin's. Needs the subsurface scattering on (its pre-pass draws it).");
            ObiFluidLighting = config.Bind(Section, "Obi fluid with bridge lighting", true,
                "Stage 2: the H scene's semen (Obi Fluid, drawn by the camera's ObiFluidRenderer) shaded by the bridge as a milky layer: " +
                "lit by the light the skin under it gets (the ray-traced lights and the light around), its colour a scattering slab as " +
                "thick as Obi's (Kubelka-Munk), a water-smooth surface with the lights' highlights (2026-11-02). Off: Obi's own shader " +
                "(lit by the sky's reflection: a flat blue-grey).");
            AreolaTexture = config.Bind(Section, "Areola skin texture", true,
                "Stage 2: the areola's own skin, which no nipple texture paints, as anatomy has it: over the areola's smooth muscle " +
                "fine folds - creases along the radius, finer rings round the nipple, about a millimetre apart, under a tenth of a " +
                "millimetre deep at rest - and the fine bumps of its glands, between the nipple and the areola's rim; for the " +
                "highlight and the light, faded with distance (2026-11-02). Off: smooth.");
            NippleReliefBaked = config.Bind(Section, "Nipple relief baked", true,
                "Stage 2: the nipple relief worked out once per nipple type on the CPU, with what is light in the paint taken out: the " +
                "glints (the game's own types' gloss mask, the mods' white and yellow ones), the areola's painted rim, the painter's light " +
                "on the nipple (one side lit, one shaded) - none of them relief (2026-11-03, from all 241 types of the user's game). " +
                "Off: the per-pixel reading (dark = down) as before.");
            // the render bot's numbers beside each picture (BotStats, bot 0.7.0): the skin's, by name with their units
            BotStats.Providers.Add(() =>
            {
                var numbers = PubicHair.Stats();
                // 2026-11-18 (read-only): work still to come off the main thread (the standalone renderer's
                // settle waits for all of them to be 0)
                numbers["skinMaskJobs"] = SkinBodyMask.JobsInFlight;
                numbers["skinMaskWanted"] = SkinBodyMask.MapsWanted;
                numbers["skinNippleBaking"] = NippleReliefBake.Pending;
                numbers["skinDebugView"] = DebugView.Value;
                numbers["skinLiquidLayer"] = LiquidLayer.Value;
                numbers["skinLiquidInterfaces"] = LiquidInterfaces.Value;
                numbers["skinNippleReliefBaked"] = NippleReliefBaked.Value;
                return numbers;
            });
            PubicHairStrands = config.Bind(Section, "Pubic hair strands", true,
                "Stage 2: the pubic hair as hair with volume (2026-11-04): strands grown from the pubic hair type's own painting over the " +
                "body (where it paints, which way its strokes run, how long they are: a shaved type's stubble, a natural type's curls), " +
                "at the measured thickness, density, length, angle and curl, skinned with the body, lit as hair fibres; hidden under " +
                "clothes as the game hides the skin. The painted hair then stays off the skin. Off: painted, as the game has it.");
            MucosaFlush = config.Bind(Section, "Mucosa flush with arousal", true,
                "Stage 2: hyperemia (2026-11-11) - in an H scene her arousal (the game's gauge) congests the genital mucosa and the lips " +
                "with blood, more of it and flowing faster: they turn from pink to a deeper red, and fade back after a climax or when the " +
                "scene ends, at the tissue's own pace. The colour follows the blood through the tissue's diffuse reflectance (the rule " +
                "packs' profiles.subsurface skin.mucosa / skin.lips: blood). Off: their colour as drawn.");
            IntimateResponse = config.Bind(Section, "Breast and vulva arousal response", true,
                "Stage 2 (2026-11-12, docs/skin/私处与乳房.md): the breasts' and the vulva's own response to arousal, beside the " +
                "mucosa's flush: the areolae congest with blood and deepen in colour (rule packs: skin.areola blood), their smooth " +
                "muscle draws the areola's fine folds deeper; the vulva's mucus film reaches past the mucosa onto the edge of the " +
                "labia, further as she is aroused (lubrication). Off: as before.");
            LabiaPigment = config.Bind(Section, "Labia pigmentation", 0f, new ConfigDescription(
                "Stage 2 (2026-11-12, docs/skin/私处与乳房.md 2.8 / 2.14; with [Skin] Breast and vulva arousal response): the melanin " +
                "of the vulva's cleft skin (the labia minora, the labia majora's inner faces) beyond the measured median, from woman to " +
                "woman pink to deep brown: 0 the measured colour as it is, 1 a tenth more of the epidermis in melanin (browner); the " +
                "skin around the vulva a little with it. By melanin's measured absorption spectrum.", new AcceptableValueRange<float>(0f, 1f)));
            ArousalOverride = config.Bind(Section, "Arousal override", -1f, new ConfigDescription(
                "Stage 2 (2026-11-12): her arousal for the tissues' response (the mucosa's and areolae's flush, the vulva's wet edge) " +
                "set by hand, 0 at rest to 1 full, for every female character and at once (no rise or fall). -1: the game's own (the " +
                "H scene's gauge).", new AcceptableValueRange<float>(-1f, 1f)));
            RealSkinStepCap = config.Bind(Section, "Skin colour as real skin largest step", 6f, new ConfigDescription(
                "The anime style, with Skin colour as real skin on: the mapping curve. A card whose skin is already a real skin's colour " +
                "is not moved; one a little off is moved all the way; a near-white one is moved at most about this far (CIELAB a*/b* " +
                "units, levelling off: step' = cap x tanh(step / cap)), so a pale card stays pale instead of turning tan. 0: no limit " +
                "(as before 2026-12-15).", new AcceptableValueRange<float>(0f, 30f)));
            RealSkinGamut = config.Bind(Section, "Skin colour as real skin gamut", "General", new ConfigDescription(
                "The anime style, with Skin colour as real skin on: whose skin the target is. General: the table the realistic styles " +
                "use (measured mostly on European women: paler in chroma, hue 50 - 60 degrees, pinker). East Asian: measured Chinese, " +
                "Korean and Japanese skin - more chroma at the same lightness (about +2 to +4), hue 60 - 68 degrees, a warmer yellow.",
                new AcceptableValueList<string>("General", "East Asian")));
            RealSkinAmount = config.Bind(Section, "Skin colour as real skin amount", 1f, new ConfigDescription(
                "The anime style, with Skin colour as real skin on: how far the card's skin colour goes towards real skin's (0 the card's " +
                "own, 1 all the way). A pale card can turn tan with the whole step; part of it keeps more of the author's colour.",
                new AcceptableValueRange<float>(0f, 1f)));
            RealSkinColour = config.Bind(Section, "Skin colour as real skin", true,
                "The anime style (the realistic styles always work in real skin's gamut). REPLACES THE CARD'S SKIN COLOUR: the " +
                "drawn skin colour is brought into the gamut real skin has (measured): its lightness kept, its chroma raised to real " +
                "skin's at that lightness, its hue turned to real skin's, one change on the whole skin (painted details keep their " +
                "relation to it); a fantasy hue (blue, green) stays as drawn. On by default since 2026-12-15, with the step " +
                "limited (Skin colour as real skin largest step): a near-white card comes out a pale peach, not tan. Off: the skin has " +
                "the colour its card gives it - lightness, hue and saturation the author's. On, Skin colour saturation and Skin colour hue shift work from real " +
                "skin's colour, not from the drawn one.");
            SkinSaturation = config.Bind(Section, "Skin colour saturation", 1f, new ConfigDescription(
                "Anime-plus (2026-11-11): the skin colour's chroma times this (CIELAB, its lightness kept; one gain per channel on " +
                "the whole skin, details keep their relation). A choice of look, not real skin's data. With Skin colour as real skin " +
                "on (2026-12-13) it multiplies real skin's chroma at the card's lightness, else the drawn one. The realistic styles " +
                "take real skin's gamut alone. 1: unchanged, the card's (the default since 2026-12-14; 1.2 before).", new AcceptableValueRange<float>(0.5f, 3f)));
            SkinHueShift = config.Bind(Section, "Skin colour hue shift", 0f, new ConfigDescription(
                "Anime-plus (2026-11-11): the skin colour's hue turned by this many degrees (CIELAB h; negative towards pink, " +
                "positive towards peach and yellow); from real skin's hue with Skin colour as real skin on, else from the drawn one. " +
                "0: unchanged, the card's (the default since 2026-12-14; -15 before).", new AcceptableValueRange<float>(-80f, 40f)));
            FaceMatchesBody = config.Bind(Section, "Face drawn as light as the body", true,
                "Anime-plus (2026-12-12; the face always looked darker than the body, as if it took the light differently): " +
                "a card's face texture is often drawn darker than its body (10 - 13 % on the cards measured), for the game's own face " +
                "shading, which lights the face more; under one light for all the difference shows. On: where the face's and the " +
                "body's drawn skin are the same skin tone (their median colours' hues close), the face's colour is raised to the " +
                "body's lightness - never lowered, at most 15 %. The light is not changed. Each character's ratio is logged. The " +
                "realistic style ignores it.");
            _faceLightEven = config.Bind(Section, "Anime face light colour even", 0f, new ConfigDescription(
                "The anime styles (2026-12-12): the light around on a face keeps its brightness, its colour is evened out over 5 cm. In a sunlit " +
                "street the ground's yellow light on the chin and the sky's blue on the nose stand as patches on an anime face. 0 (the default): " +
                "the light as it comes in; 1: even. The realistic style and photoreal ignore it.", new AcceptableValueRange<float>(0f, 1f)));
            _eyesAsFace = config.Bind(Section, "Eyes lit as the face", true,
                "2026-12-12: the eye whites, irises, eyelines and brows reflect on the skin's own scale ([Skin] Skin reflectance scale of the " +
                "style in use), and what a card colours the iris with as an emission is lit as a drawn colour: in the shade the eyes go dark " +
                "with the face. Off: the drawn colours at full, and an iris's emission glows at a fixed brightness (a robot's eyes).");
            SweatLevelsNormals = config.Bind(Section, "Sweat-wet skin levels its normal map", true,
                "Anime styles (2026-12-12): skin wet with sweat (the game's sweat gloss) has a water film that levels its relief finer " +
                "than about a millimetre, so its highlight takes the normal maps at a millimetre's scale - a card's normal map " +
                "upscaled from a coarse one no longer shows its texels as squares in a lamp's highlight. Only from the sweat's " +
                "gloss up (never at the gloss cards are drawn with). The realistic style and photoreal ignore it.");
            StylisedGloss = config.Bind(Section, "Stylised gloss", 0f, new ConfigDescription(
                "Anime styles, optional (2026-12-16, the user; off by default): the skin's highlights and what it mirrors of the " +
                "room shown stronger than real skin's (which mirrors about 4 % of what faces it: a standing leg under a ceiling " +
                "lamp shows almost none) - the long bright streaks down legs and arms of anime renders. 0 off (as real), 1 seven " +
                "times as strong. A look, not a measurement. The realistic style and photoreal ignore it.",
                new AcceptableValueRange<float>(0f, 1f)));
            FilmSmoothnessSetting = config.Bind(Section, "Skin surface film smoothness", 0.55f, new ConfigDescription(
                "The smoothness of the skin's own surface film ([Skin] Skin surface film: sebum and sweat over the skin): 0.55 the " +
                "glossiest of measured skin (2026-12-14; 0.68 before: thin oily streaks under hard light); higher an oiled or " +
                "sweat-wet skin's near-mirror sheen (a liquid film levels the skin's relief).",
                new AcceptableValueRange<float>(0.4f, 0.95f)));
            DeepTissue = config.Bind(Section, "Deep tissue scattering", 1f, new ConfigDescription(
                "Stage 2 (2026-11-11; the body looked like a hollow shell, not solid flesh): the light that goes through the " +
                "dermis into the tissue beneath and spreads there centimetres wide before it comes back out, reddened by the blood it " +
                "passed twice - the warm, deepening red of flesh towards its shaded side, at the terminator and along the edges. A " +
                "second, wide component of the diffusion beside the skin's own (rule packs: skin.default deep). This scales its " +
                "share: 0 the skin's profile alone, 1 as given (the estimate), above it a stronger flesh glow as a look (each " +
                "channel's share at most 1).", new AcceptableValueRange<float>(0f, 4f)));
            HighlightHaze = config.Bind(Section, "Skin highlight haze", 0.15f, new ConfigDescription(
                "Stage 2 (2026-11-11; the skin's highlight read plastic, not creamy): the share of the skin's highlight that goes " +
                "into its broad lobe - the horny layer's coarser relief (the skin's furrows and cell scales) spreads that part of the " +
                "light it mirrors wide around the sharp core, a soft sheen rolling over the form. The total it mirrors stays the same " +
                "(the two lobes share it). 0.15 as before (the two-lobe skin of the games since Kelemen and Szirmay-Kalos); more a " +
                "softer, creamier sheen, less a glossier one. Nails and wet skin keep one smooth lobe.",
                new AcceptableValueRange<float>(0f, 0.7f)));
            TanTransition = config.Bind(Section, "Tan line transition", 1.5f, new ConfigDescription(
                "Stage 2 (2026-11-11; the tan line was a hard edge, a transition is needed): a card's tan pattern (the game's " +
                "sunburn) softened over about this many centimetres, as a real tan line fades - the garment's edge moved while the skin " +
                "tanned. Applied as a character's body texture is built (a change shows on the next load or outfit change). 0: the " +
                "pattern as the game draws it.", new AcceptableValueRange<float>(0f, 5f)));
            AppliedOil = config.Bind(Section, "Applied oil", 0f, new ConfigDescription(
                "Stage 2 (2026-11-11; the aim: oily and fleshy, not a glaze): an oil or lotion spread over the skin. It lies unevenly - " +
                "thick patches and streaks along the strokes, thin or bare skin between them - and where it is thick it levels the " +
                "skin's relief into a near-mirror (smoothness 0.88), each patch its own highlight over the skin's soft sheen, not one " +
                "even glaze over the body. Sweat beads on it, it does not wash it off. How much; 0 none (the skin's own thin sebum film " +
                "only: [Skin] Skin surface film).", new AcceptableValueRange<float>(0f, 1f)));
            RoundSilhouettes = config.Bind(Section, "Round silhouettes (tessellation)", false,
                "Stage 2 (2026-11-11; fingers looked like a cheap modelled cylinder): the body's skin drawn tessellated - Phong " +
                "tessellation, each new vertex pulled towards the corners' tangent planes, so outlines are curves, not the mesh's " +
                "polygon (fingers, the breasts' and buttocks' edges). More subdivisions near the camera, none far off. Not the face " +
                "(its eyes, brows and mouth sit on its surface) and not a card's own tessellated skin. Costs GPU time.");
            RoundSilhouettesMax = config.Bind(Section, "Round silhouettes: most subdivisions", 4f, new ConfigDescription(
                "Stage 2 (2026-11-11): how many times an edge near the camera is cut at most ([Skin] Round silhouettes).",
                new AcceptableValueRange<float>(2f, 8f)));
            RoundSilhouettesRound = config.Bind(Section, "Round silhouettes: roundness", 0.75f, new ConfigDescription(
                "2026-12-16: how far each new vertex goes towards the round shape (Phong tessellation's share; its authors' 3/4. " +
                "It was a fixed 0.5). 0 leaves the mesh's flat triangles.",
                new AcceptableValueRange<float>(0f, 1f)));
            LookPreset = config.Bind(LookSection, "Preset", "Default", new ConfigDescription(
                "A starting point for the skin's look; choosing one writes the taste settings ([Skin] Applied oil, Stylised gloss, " +
                "Skin colour saturation, Skin colour hue shift, Drawn shade colour), which stay free to move afterwards. Default: " +
                "the look as shipped. Oiled: body oil all over and, in the anime style, a moderate stylised gloss.",
                new AcceptableValueList<string>(LookPresets)));
            LookPreset.SettingChanged += (sender, e) => ApplyLookPreset(LookPreset.Value);
            CreaseBounce = config.Bind(Section, "Skin inter-reflection in creases", true,
                "Stage 2 (2026-11-11; the aim: blood colour in the creases): in a crease, a fold or where two parts of the body touch, " +
                "the light the occlusion takes is partly given back by the light bouncing between the skin's own walls, once more of " +
                "the skin's colour each time - the red keeps most of it, so creases deepen towards the skin's red, not grey (the " +
                "multi-bounce occlusion of Jimenez et al. 2016, per channel with the skin's albedo). 2026-11-13: and in a narrow crease " +
                "(the labia, between fingers, the armpit) the light around times the bounces between its walls, 1 / (1 - albedo x F) " +
                "per channel, F the share of the hemisphere that sees the same mesh within a few centimetres (skin debug view 28; at " +
                "most x 3; 2026-11-14: the whole series, chosen against the reference path tracer). Off: the occlusion grey, no series.");
            // 2026-12-13 (the bounce between the walls plays its own part, it does not make up for what the subsurface
            // scattering lacks): a new key, so that the new default reaches the configs there are - the squared series, what is
            // still missing of the bounces once the light around holds one of them. The whole series lit the chest's cleft and the
            // seam of an arm against the body brighter and more orange than the lit skin beside them (the anime style L 82 against
            // 77, in pink light the photoreal style too: kp/reports/skin_loop_20261213/缝隙反光_两种形式.jpg); squared, 76 against 77
            CreaseSquaredSeries = config.Bind(Section, "Crease bounce counted once", true,
                "The crease series ([Skin] Skin inter-reflection in creases) as 1 / (1 - (albedo x F)^2): the light around in a crease " +
                "holds one bounce off its walls already, this is the rest of them (2026-11-13). Off: the whole 1 / (1 - albedo x F), " +
                "the default from 2026-11-14 (nearer the reference path tracer's 5 bounces in deep clefts, renders/" +
                "20261114_085322_crease_ref_r5) until 2026-12-13: it counts that one bounce twice, and open creases in the light (the " +
                "chest's cleft, an arm against the body) came out brighter and more orange than the lit skin beside them. The anime " +
                "and photoreal styles; the realistic style traces no enclosure (its skin stays v1's).");
            // 2026-12-14 (the photoreal style is frozen and the realistic one locked at v1, a merge leaves their
            // pictures as they are; the comparison: kp/reports/skin_loop_20261213/主干对皮肤线_写实拟真.jpg)
            RealisticNewColour = config.Bind(Section, "Realistic styles take the newer skin colour", false,
                "The realistic and photoreal styles: the skin colour rules of 2026-12-13 - a drawn skin lighter than L* 68 keeps real " +
                "skin's chromaticity instead of going paler than anyone's, its hue is brought into the body sites' measured range, and " +
                "the torso's, breasts' and thighs' blood is the body's (it was 0.85 - 0.9 of it). Redder and more saturated skin " +
                "(chest a* +2 in the realistic style, +4 in the photoreal one). Off: as before that day. The anime style always takes them.");
            PhotorealNewCrease = config.Bind(Section, "Photoreal crease bounce as the anime style", false,
                "The photoreal style: the crease series counted once ([Skin] Crease bounce counted once) and its walls no lighter than " +
                "skin (2026-12-14), as the anime style has them: the cleavage darker and redder (L 85 to 79 in a sunlit room). Off: the " +
                "whole series with the drawn colour as the walls' albedo, as the style had it when it was frozen.");
            HighlightHazeWidth = config.Bind(Section, "Skin highlight haze width", 2f, new ConfigDescription(
                "Stage 2 (2026-11-11): how wide the broad lobe ([Skin] Skin highlight haze) is, as a multiple of the sharp lobe's " +
                "roughness (GGX alpha; at most 1). 2 as before.", new AcceptableValueRange<float>(1.5f, 4f)));
            DrawnShade = config.Bind(Section, "Drawn shade colour", 1f, new ConfigDescription(
                "Anime-plus (2026-11-11): how far the skin's shade takes the card's own drawn shade colour - Koikatsu's toon shade, the " +
                "skin colour's hue at its saturation times the card's shadow colour - on the light around, its brightness kept physical " +
                "(only its hue and saturation change: a pink or warm shade instead of a grey one, as the card was drawn). 0: as the " +
                "light makes it, 1 the card's own (the default since 2026-12-14: with the card's own skin colour kept, a pale " +
                "card's shade came out grey and a dark card lost its brown - Koikatsu's shade is what their authors saw), up to 3 its " +
                "hue more saturated. The realistic style ignores it.", new AcceptableValueRange<float>(0f, 3f)));
            DrawnContrast = config.Bind(Section, "Drawn detail contrast", 1f, new ConfigDescription(
                "Anime (2026-12-14): how strongly the skin shows what the card draws on it - the blush, its hatching, the white dots " +
                "under the eyes, painted shading. Cards draw these as faint as Koikatsu's own shading needs them, which about doubles " +
                "them on the screen (measured: a power of 2.0 - 2.2 on the texture's contrast); lit physically they come out at the " +
                "texture's own, half of that. 1: as the texture holds them; 2: as the game showed them. Each texel's ratio to the " +
                "skin's colour around it (the mean over about a fifth of the texture) to this power; lips, areolae, tattoos (far " +
                "from the skin's colour) keep their size, and so does the skin's overall colour. The realistic styles ignore it.",
                new AcceptableValueRange<float>(1f, 3f)));
            LipLines = config.Bind(Section, "Lip lines", true,
                "Stage 2: the lip lines (2026-11-11) - the vermilion's fine furrows running across the lips, about 1.25 mm apart and some " +
                "tens of micrometres deep, sized by the face mesh's own scale: they break the lips' highlight where the lips are dry " +
                "(the saliva fills them) and fade out at a distance before they could flicker. Off: smooth lips.");
            NipplePaintedLight = config.Bind(Section, "Nipple painted light off", true,
                "Stage 2: the light painted into the nipple texture - white glints and streaks on the areola and nipple - given the " +
                "areola's colour around it, and the nipple gloss slider's whitening of the texture kept to the game's default (0.5): " +
                "above it the slider is the surface's gloss, and the highlights are the scene's lights on it and on its relief " +
                "(2026-11-02). Off: the texture and the slider's whitening as the game paints them.");
            BloodByRegion = config.Bind(Section, "Blood colour by region", true,
                "Stage 2 (2026-11-12; the face read as a hollow plastic shell, no flesh): the skin's flush where it has more blood - the " +
                "cheeks, the nose, the ears, the fingers redder, the breasts and the trunk a little paler - over the card's colour, by the " +
                "rule packs' skinRegions blood (estimates) and skin.default's blood, coloured by haemoglobin's absorption through the " +
                "skin's diffusion (as the mucosa's hyperemia). Smooth across the regions (the skin scale map, about a centimetre).");
            TracedScatter = config.Bind(Section, "Subsurface scattering traced", false,
                "2026-12-13 (prototype, off): the lights' light scattered under the skin found by rays on the character's own mesh " +
                "instead of by spreading what the picture shows: for each point of skin, distances drawn from the Christensen-Burley " +
                "profile (2015), a short ray onto the mesh there (King et al. 2013), the lights at that point with a shadow ray " +
                "each, two samples a half-size texel a frame and a history. Light that enters where the camera does not see it " +
                "(round a limb's edge, across a cleft, behind an arm in front) is there. The light around and the deep tissue's " +
                "part stay in screen space. The anime and photoreal styles (the realistic style's skin stays v1's); needs " +
                "[Skin] Subsurface scattering.");
            TracedScatterFilter = config.Bind(Section, "Traced scattering screen filter", 0.35f,
                new ConfigDescription("With [Skin] Subsurface scattering traced: the screen-space spread that still runs over the traced " +
                    "result, as a share of the profile's width - what smooths the few samples' noise (0: none; the scattering comes out " +
                    "wider by about the square of it, 0.35: 6 %).", new AcceptableValueRange<float>(0f, 1f)));
            Transmission = config.Bind(Section, "Light through thin skin", true,
                "Stage 2: against the light, ears, fingers and the wings of the nose glow red: the light entering on the far side crosses " +
                "a few millimetres of skin (Christensen-Burley's profile, the same skin.default). Ray traced at half size: for each of " +
                "the first four lights behind a character's surface, how far the light goes through the character to get there and " +
                "whether it reaches the far side; at most 6 cm of skin.");
            Fuzz = config.Bind(Section, "Peach fuzz", 0.3f, new ConfigDescription(
                "Stage 2: the fine vellus hairs on the skin send light back at grazing angles: a soft sheen along the silhouette and " +
                "towards the terminator (Charlie sheen, as cloth's; the hairs colourless, lit through the skin's colour). Its weight; " +
                "none on nails, lips and wet skin. 0 off.",
                new AcceptableValueRange<float>(0f, 1f)));
            SurfaceFilm = config.Bind(Section, "Skin surface film", 0.3f, new ConfigDescription(
                "Stage 2: the skin's own surface film - the sebum spread over the horny layer, with the water it holds - levels the " +
                "finest furrows and gives the highlight a sharp, dewy core over the horny layer's broad sheen (young skin's tender " +
                "look; without it the skin reads dry). How much of ordinary skin it covers; twice that on the T-zone, none on palms, " +
                "soles, nails, lips and under water or sweat (their own surface). 0 off.",
                new AcceptableValueRange<float>(0f, 1f)));
            // 默认关（2026-11-02）：两遍分离的扩散在横向采样稀疏，间接光的颗粒在每一列留下不同的平均值，竖着一抹成了竖条纹
            // （20261102_022655 / 023830）；要先在低分辨率上密集预滤波再扩散，修好前不开
            // 2026-11-02: on by default (was a work in progress, off): the real side - light from around enters the skin and
            // scatters as the lights' does - and near to it keeps the indirect light's grain off the shade under the nose
            // (skin_blotch, 20261102_134044); at night on / off differ only by a slightly warmer, smoother shade
            ScatterAround = config.Bind(Section, "Scatter the light around", true,
                "Stage 2: the light around (the ray-traced indirect light, the emitters and lights 4 - 15 with it) scatters under the skin " +
                "as the lights' light does, so its sampling grain does not sit on the skin pixel by pixel. One kernel for all three " +
                "channels, the red's distance (the widest): the light around is smooth at the millimetres skin scatters over, so for it " +
                "any kernel within that is the same, and its grain goes without turning into colour (per channel it did); the normal " +
                "maps' detail comes back per pixel. Off: per pixel.");
            GatherRoughReflection = config.Bind(Section, "Gather rough skin reflection", true,
                "Stage 2: the ray-traced reflection on rough skin (its own lobe, alpha 0.3) gathered over a footprint as wide as " +
                "that lobe (the centre and 12 fixed points within 4 half-size texels, by depth): the few rays per texel for so " +
                "broad a lobe showed as fine grain over faces in the shade. None on nails and wet skin (their sharp reflection " +
                "stays). Off: the traced reflection as it comes.");
            Pores = config.Bind(Section, "Pore detail", 0f, new ConfigDescription(
                "Optional: pores on the skin, detail the cards do not draw (it changes the look; off by default). The visible (enlarged) " +
                "pores as measured on East Asian women's faces (about 0.3 mm wide, 10 - 20 a square centimetre on the cheeks, fewer " +
                "elsewhere, as measured): dimples that break up the highlight only (the light under the skin blurs them out of the " +
                "diffuse). As real ones, they show in close views of the face; the body's are too small to see. Where a pore would be " +
                "smaller than a few pixels it fades out (no sparkle). Their depth; 0 off.",
                new AcceptableValueRange<float>(0f, 1f)));
            Veins = config.Bind(Section, "Visible veins", false,
                "Optional: the superficial veins under the skin (the cards do not draw them; off by default). One anatomical model for " +
                "every character (the rule packs' profiles.skinVeins: the back of the hand's network, the cephalic, basilic and median " +
                "veins of the arm, the great and small saphenous veins, the foot's dorsal arch, the external jugular...), carried onto " +
                "each body in its bind pose. Over a vein the skin gives back less red (red light reaches the vein and is absorbed there, " +
                "the diffusion approximation of Jensen et al. 2001), so it looks bluish; deeper veins are fainter and wider. How visible per region: skinRegions' veins.");
            VeinStrength = config.Bind(Section, "Vein strength", 1f, new ConfigDescription(
                "How marked the veins are (1 = a typical adult).", new AcceptableValueRange<float>(0f, 2f)));
            // per part, baked into the vein maps (rebuilt half a second after a change); the hands' a little lower: the backs of the
            // hands' are the most marked of all and stood out (2026-11-02)
            string[] groupNames = { "hands", "arms", "torso and breasts", "legs and feet", "neck and face" };
            VeinGroupStrength = new ConfigEntry<float>[groupNames.Length];
            for (int g = 0; g < groupNames.Length; g++)
                VeinGroupStrength[g] = config.Bind(Section, "Vein strength: " + groupNames[g], g == 0 ? 0.75f : 1f, new ConfigDescription(
                    "The veins of the " + groupNames[g] + " against the rest (1 as the rule pack's regions give them; a region's group: skinRegions' veinGroup).",
                    new AcceptableValueRange<float>(0f, 2f)));
            Constitution = config.Bind(Section, "Constitution", 0f, new ConfigDescription(
                "The body's build for the veins, for every character: -1 soft (more fat under the skin: the veins deeper, fainter), 0 typical " +
                "(a young East Asian woman), +1 lean or athletic (little fat: the veins near the surface, marked). Each character adds its " +
                "own estimate, only towards lean, from its card's muscle lines (body detail over the game's default 0.75; a figure is no " +
                "body-fat measure), or takes the value set for it in the panel (kept per card in kks.rtbridge.skin-characters.txt).",
                new AcceptableValueRange<float>(-1f, 1f)));
            PrepassResolution = config.Bind(Section, "Pre-pass size", PrepassSize.Auto,
                "Video memory (docs/skin/显存.md): the size the skin's scattering pre-pass draws at. Auto: by the bridge's video " +
                "memory tier (High: full; Medium and Low: half; Low also without the light around's spread and without the per-pixel " +
                "smoothness hand-over, their textures given back). Full: the camera's size, 31.5 bytes a pixel (4K about 250 MB). " +
                "Half: half the width and height, about a quarter of that; the skin takes the scattered light back up by depth, its " +
                "finest shadow edges a little softer. Off: no pre-pass, its textures given back; the skin shaded per pixel without the " +
                "light spreading under it (harder).");
            DebugView = config.Bind(Section, "Debug view", 0, new ConfigDescription(
                "0 off; 1 the skin's scattered light alone (as on white skin); 2 where the scattered light is used (green) or not (red); " +
                "3 where on the skin (Koikatsu's own masks: red nails, green lips, blue nipples and areolae, white liquid, yellow the face's T-zone); 4 the light " +
                "through thin skin alone; 5 the peach fuzz alone; 6 the skin's texture coordinates (red u, green v, blue on the face; lines every 0.1, white every 0.5); 7 the skin regions (one colour each, palms and soles white); 8 the regions' values (red sebum, green vellus hair, blue the pores' chance); 9 the veins (their strength, bluer deeper); " +
                "10 the specular's smoothness (grey: black 0.3, white 0.9; the card's gloss sliders, sweat, nails, lips, mucosa); " +
                "11 the lights' highlight alone; 12 the highlight's normal's tilt from the mesh's (red right, green up; the normal " +
                "map, the nipple relief, pores, the liquid's surface); 13 the colour the skin shades with, unlit (the liquid's layer " +
                "over it, the sweat drops' paint taken out); 14 what the skin mirrors of the room alone; " +
                "15 the liquids the liquid simulation handles, highlighted (on the skin: milky films magenta, clear ones cyan, dried " +
                "residue orange, soaked in blue, brighter thicker; the liquid itself in its type's debug colour; the game's painted " +
                "liquid, SkinEffects' and Obi's are not drawn); " +
                "16 the liquid lying on the skin: where it lies, the skin's colour as the liquid reads it off the picture under the " +
                "skin's light (the ground of its layer), unlit; elsewhere the picture as it is - set against 13 at the same view, the " +
                "two should match; 17 - 19 the light the liquid takes for itself, as a white diffuse surface there would show it (set " +
                "against the picture round it): 17 lights 0 - 3 on the side facing the eye, 18 the light around, 19 lights 0 - 3 on " +
                "its far side; 20 the skin's colour as 13 at half its value with the camera's white balance taken out (to read it as a " +
                "number off the picture); 21 / 22 the picture with only one part of the light through thin skin: 21 lights 0 - 3, 22 the " +
                "light around (RtShaders.hlsl SkinTransmissionRayGen); 23 the light around's way through, shown as view 4 shows the light: " +
                "red the straight chord's tissue (white at 2 cm), green the chords' exits' openness x facing, blue their mean red transmittance (each chord that leaves takes the light around at its own exit); 24 the picture " +
                "with the light around through thin skin by its one straight chord (as before the five averaged); 25 the picture with " +
                "the chords stopping where they first leave the skin (not on through the body across a crease); 26 the picture with a " +
                "chord out of the skin looking only as far as a crease's width, a surface of the same mesh met from behind there taken " +
                "for the open (as before 2026-11-12 noon); 27 how the five chords ended, shown as view 4 shows the light: red out into " +
                "the open, blue none through, green met an inner surface of the mesh on the way (it had not left the body), a fifth each; " +
                "28 (2026-11-13) a crease's enclosure F, shown as view 4 shows the light: white where the hemisphere sees only this mesh " +
                "within 2 cm (the light around there times 1 / (1 - (albedo x F)^2): [Skin] Skin inter-reflection in creases).",
                new AcceptableValueRange<int>(0, 28)));
            _animeLook = new StyleLook
            {
                Reflectance = SkinReflectance, Scale = Scale, Deep = DeepTissue, Film = SurfaceFilm, FilmSmoothness = FilmSmoothnessSetting, Haze = HighlightHaze,
                HazeWidth = HighlightHazeWidth, Pores = Pores, Veins = Veins, VeinStrength = VeinStrength, Fuzz = Fuzz,
            };
            _realisticLook = BindLook(config, "Skin Realistic", "the realistic style", 0.6f, "0.6: the default.");
            _photorealLook = BindLook(config, "Skin Photoreal", "photoreal", 0.6f, "0.6: the default (tried again 2026-12-12 late: 0.5, set that day because a pale card came out lighter than real fair skin and lost its relief, was further from the game own picture in every frame compared).");
            _settingsVersion = config.Bind(Section, "Skin settings version", 0, "Kept by the bridge: which of the skin's changed defaults this file has been given.");
            UpgradeSettings();
        }

        // 面板（Ctrl+Shift+End）里的皮肤一栏：开关、滑条、调试视图，中文标签
        // 每个角色的体质（静脉的深浅、显著程度；按角色卡记住，SkinBodyMask.SeedOf）：手动设过的优先，其余 = 全局基准 + 自动估算
        private readonly Dictionary<int, float> _constitutionOf = new Dictionary<int, float>();
        private bool _constitutionLoaded, _constitutionDirty;
        private float _constitutionSavedAt;
        private ChaControl[] _panelCharacters = new ChaControl[0];

        /// <summary>Characters destroyed are dropped here too, whether or not frames run (2026-12-12, the VRAM line: at the title the
        /// last scene's array kept two gone characters and their card data).</summary>
        internal void ForgetGone()
        {
            foreach (ChaControl c in _panelCharacters)
                if (c == null)
                {
                    _panelCharacters = Array.FindAll(_panelCharacters, x => x != null);
                    break;
                }
            DropGone(_sweatBefore);
            DropGone(_siruBefore);
        }

        private static void DropGone<T>(Dictionary<ChaControl, T> table)
        {
            List<ChaControl> gone = null;
            foreach (ChaControl c in table.Keys)
                if (c == null)
                    (gone ?? (gone = new List<ChaControl>())).Add(c);
            if (gone != null)
                foreach (ChaControl c in gone)
                    table.Remove(c);
        }
        private static string ConstitutionFile => System.IO.Path.Combine(BepInEx.Paths.ConfigPath, "kks.rtbridge.skin-characters.txt");

        // 自动估算只往偏瘦推：卡面身体细节（肌肉线条）强度高于游戏默认的 0.75，说明作者画了更明显的肌肉轮廓（现实里皮下脂肪少才
        // 看得出）；等于或低于默认的按标准体质。体型滑条只是身材，不代表体脂率（丰满的可能有肌肉，瘦的也可能体脂高：2026-11-02）。
        // 395 张卡：0.75 最多（216 张默认贴图），0 有 36 张，1.0–2.0 几十张。2.0 → +0.5，1.0 → +0.1
        internal static float AutoConstitution(ChaControl character)
        {
            try
            {
                return Mathf.Clamp((character.fileBody.detailPower - 0.75f) * 0.4f, 0f, 0.5f);
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private void LoadConstitutions()
        {
            if (_constitutionLoaded)
                return;
            _constitutionLoaded = true;
            try
            {
                if (!System.IO.File.Exists(ConstitutionFile))
                    return;
                foreach (string line in System.IO.File.ReadAllLines(ConstitutionFile))
                {
                    string[] kv = line.Split('=');
                    if (kv.Length == 2 && int.TryParse(kv[0].Trim(), out int seed) &&
                        float.TryParse(kv[1].Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float value))
                        _constitutionOf[seed] = Mathf.Clamp(value, -1f, 1f);
                }
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: " + ConstitutionFile + " could not be read: " + e.Message);
            }
        }

        private void SaveConstitutions()
        {
            _constitutionDirty = false;
            _constitutionSavedAt = Time.unscaledTime;
            try
            {
                var lines = new List<string> { "# KKS RT Bridge, skin line: each character's constitution for the veins (-1 soft ... +1 lean), by card seed" };
                foreach (KeyValuePair<int, float> p in _constitutionOf)
                    lines.Add(p.Key + "=" + p.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture));
                System.IO.File.WriteAllLines(ConstitutionFile, lines.ToArray());
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: " + ConstitutionFile + " could not be written: " + e.Message);
            }
        }

        internal float ConstitutionOf(ChaControl character)
        {
            LoadConstitutions();
            int seed = SkinBodyMask.SeedOf(character);
            if (_cardConstitution.TryGetValue(seed, out float card)) // 2026-11-10: the card's own (Ui/CardData.cs) first
                return card;
            if (_constitutionOf.TryGetValue(seed, out float own))
                return own;
            return Mathf.Clamp(Constitution.Value + AutoConstitution(character), -1f, 1f);
        }

        // 2026-11-10 (release prep; the order of 2026-11-11): the constitution a card carries in its
        // extended data (Ui/CardData.cs) comes first, then one set by hand on this machine (the file, by seed), then the estimate.
        // A card saves only a value set by hand (its own, else this machine's: an old file's value goes into the card at its next
        // save), never the estimate, so better estimates later still reach it. Setting it by hand (either panel) sets both
        private readonly Dictionary<int, float> _cardConstitution = new Dictionary<int, float>();

        internal float? OwnConstitution(ChaControl character)
        {
            LoadConstitutions();
            int seed = SkinBodyMask.SeedOf(character);
            if (_cardConstitution.TryGetValue(seed, out float card))
                return card;
            return _constitutionOf.TryGetValue(seed, out float own) ? own : (float?)null;
        }

        internal void SetCardConstitution(ChaControl character, float? value)
        {
            int seed = SkinBodyMask.SeedOf(character);
            if (value.HasValue)
                _cardConstitution[seed] = Mathf.Clamp(value.Value, -1f, 1f);
            else
                _cardConstitution.Remove(seed);
        }

        /// <summary>Sets (null: forgets) the constitution set by hand for a character, as the developers' panel does.</summary>
        internal void SetOwnConstitution(ChaControl character, float? value)
        {
            LoadConstitutions();
            int seed = SkinBodyMask.SeedOf(character);
            if (value.HasValue)
            {
                _constitutionOf[seed] = Mathf.Clamp(value.Value, -1f, 1f);
                _cardConstitution[seed] = _constitutionOf[seed]; // the card's copy follows (saved with the card)
            }
            else
            {
                _constitutionOf.Remove(seed);
                _cardConstitution.Remove(seed);
            }
            _constitutionDirty = true;
        }

        // 体质改变皮下脂肪的厚度：偏瘦时静脉更浅（深度 x 1.4^-c）、更显（x 1.5^c）
        private Vector4 VeinParams(float build, bool active)
        {
            return new Vector4(active && VeinsEff ? VeinContrast * Mathf.Clamp(VeinStrengthEff, 0f, 2f) * Mathf.Pow(1.5f, build) : 0f,
                               Mathf.Pow(1.4f, -build), 0f, 0f);
        }

        private static string NameOf(ChaControl character)
        {
            try
            {
                return character.fileParam != null ? character.fileParam.fullname : character.name;
            }
            catch (Exception)
            {
                return character.name;
            }
        }

        private static readonly string[] DebugNames = { "关", "散射光", "散射覆盖", "部位遮罩", "透光", "绒毛", "UV", "部位颜色", "部位参数", "静脉", "光滑度", "高光", "法线", "颜色", "环境反射", "液体", "液下底色", "液体正面灯光", "液体周围光", "液体背面灯光", "底色读数", "透光·灯", "透光·环境光", "透光·直穿弦", "透光·单弦", "透光·不穿夹缝" };

        // the panel's own toggle and line wrapping (RtBridgePlugin, 0.10.49: IMGUI breaks lines at spaces only, Chinese ran past
        // the column and was cut off)
        private static Func<string, float, string> _wrap = (text, width) => text;

        private void ApplyLookPreset(string preset)
        {
            AppliedOil.Value = (float)AppliedOil.DefaultValue;
            StylisedGloss.Value = (float)StylisedGloss.DefaultValue;
            SkinSaturation.Value = (float)SkinSaturation.DefaultValue;
            SkinHueShift.Value = (float)SkinHueShift.DefaultValue;
            DrawnShade.Value = (float)DrawnShade.DefaultValue;
            if (preset == "Oiled")
            {
                AppliedOil.Value = 1f;
                StylisedGloss.Value = 0.3f;
            }
            _log.LogInfo("Skin look: preset " + preset);
        }

        // 创作者外观：口味类的设置收在一处，预设是起点（写入下面几项），之后仍可逐项拖动
        private void PanelLook(Func<bool, string, bool> toggle)
        {
            GUILayout.Label("皮肤外观（创作者：先选预设，再微调）");
            GUILayout.BeginHorizontal();
            for (int i = 0; i < LookPresets.Length; i++)
                if (GUILayout.Button(LookPresetLabels[i], GUILayout.Width(90f)))
                {
                    if (LookPreset.Value == LookPresets[i])
                        ApplyLookPreset(LookPresets[i]); // the same preset again: back to its values
                    else
                        LookPreset.Value = LookPresets[i];
                }
            GUILayout.EndHorizontal();
            Slider("涂油（身体油，三种风格共用）", AppliedOil, 0f, 1f);
            if (!_realistic)
            {
                Slider("风格化光泽（长亮带；0 = 按实际反射）", StylisedGloss, 0f, 1f);
                Slider("肤色饱和度（1 = 卡面）", SkinSaturation, 0.5f, 3f);
                Slider("肤色色相（负偏粉，正偏桃黄）", SkinHueShift, -80f, 40f);
                Slider("阴影用卡面画的阴影色（0 关）", DrawnShade, 0f, 3f);
                RoundSilhouettes.Value = toggle(RoundSilhouettes.Value, " 圆滑轮廓（近景的手指、脚跟等处不再是折线；占显卡时间）");
                if (RoundSilhouettes.Value)
                    Slider("圆滑程度", RoundSilhouettesRound, 0f, 1f);
            }
            GUILayout.Space(6f);
        }

        internal void PanelSection(Func<bool, string, bool> toggle, Func<string, float, string> wrap)
        {
            _wrap = wrap ?? _wrap;
            GUILayout.Space(6f);
            PanelLook(toggle);
            // 2026-12-12（有些条在有些着色器上没反应）：只列当前风格里有效的；观感各风格一套，拖的就是当前风格的
            StyleLook look = Look;
            GUILayout.Label(_realistic ? "皮肤（" + (_photoreal ? "拟真" : "写实") + "，这一套只管这种风格）" : "皮肤（动漫，这一套只管动漫风格）");
            Slider("皮肤反射率（越高越白净，1 = 卡面画的颜色）", look.Reflectance, 0.3f, 1f);
            if (!_realistic)
                Slider("脸上反光的颜色抹匀（0 = 按光线原样）", _faceLightEven, 0f, 1f);
            _eyesAsFace.Value = toggle(_eyesAsFace.Value, " 眼睛、眼线、眉毛和脸一样受光（关：虹膜的发光贴图固定亮度）");
            if (!_realistic)
            {
                RealSkinColour.Value = toggle(RealSkinColour.Value, " 肤色改成真实皮肤的颜色（会改掉卡片自己的肤色；关 = 用卡片的）");
                if (RealSkinColour.Value)
                {
                    Slider("往真实肤色靠多少（1 = 全部）", RealSkinAmount, 0f, 1f);
                    Slider("最大步长（0 = 不限；浅色卡不被改成小麦色）", RealSkinStepCap, 0f, 30f);
                    RealSkinGamut.Value = toggle(RealSkinGamut.Value == "East Asian", " 目标用东亚肤色（更暖更黄；关 = 通用，偏白人女性数据）") ? "East Asian" : "General";
                }
            }
            Slider("皮肤表面油脂膜（嫩、润的高光核心；0 关）", look.Film, 0f, 1f);
            Slider("油脂膜光滑度", look.FilmSmoothness, 0.4f, 0.95f);
            Slider("高光外圈的柔光", look.Haze, 0f, 0.7f);
            Slider("柔光宽度", look.HazeWidth, 1.5f, 4f);
            Slider("桃子绒毛", look.Fuzz, 0f, 1f);
            Slider("散射距离倍数（近看）", look.Scale, 0f, 3f);
            Slider("皮下深层透光（近看）", look.Deep, 0f, 4f);
            Slider("毛孔（只在镜头很近时可见）", look.Pores, 0f, 1f);
            look.Veins.Value = toggle(look.Veins.Value, " 皮下静脉（手背、前臂、脚背、小腿内侧等处的淡青色血管）");
            if (look.Veins.Value)
                Slider("静脉强度", look.VeinStrength, 0f, 2f);
            for (int g = 0; g < VeinGroupStrength.Length && look.Veins.Value; g++) // 按部位（烘进静脉图：松手半秒后重建，每帧一张）
                Slider(VeinGroupLabels[g], VeinGroupStrength[g], 0f, 2f);
            if (!_realistic) // 写实和拟真恒开：渲染是否正确，不是观感
            {
                On.Value = toggle(On.Value, " 次表面散射（柔和的明暗交界、阴影边缘的红边）");
                TwoLobeSpecular.Value = toggle(TwoLobeSpecular.Value, " 双层高光和部位光滑度（指甲、嘴唇、T 区、手掌脚底、卡面光泽、出汗）");
                SpecularAntialiasing.Value = toggle(SpecularAntialiasing.Value, " 高光抗锯齿（近景法线细节不闪成颗粒）");
                SkinSmoothReflection.Value = toggle(SkinSmoothReflection.Value, " 光追反射按皮肤各处的光滑度（黏膜、嘴唇、汗和液体更清晰）");
                Transmission.Value = toggle(Transmission.Value, " 逆光透光（耳朵、手指等薄处透红）");
                ScatterAround.Value = toggle(ScatterAround.Value, " 间接光也在皮下散射（皮肤上的颗粒抹开）");
                GatherRoughReflection.Value = toggle(GatherRoughReflection.Value, " 去掉皮肤反射的细颗粒");
            }
            AreolaEnhancement.Value = toggle(AreolaEnhancement.Value, " 乳晕增强（下面四项的总开关）");
            if (AreolaEnhancement.Value)
            {
                NippleRelief.Value = toggle(NippleRelief.Value, "   乳头、乳晕贴图画出的凹凸变成真实起伏");
                NippleReliefBaked.Value = toggle(NippleReliefBaked.Value, "     按类型预先算好（去掉贴图里画的高光、边缘和光影）");
                NipplePaintedLight.Value = toggle(NipplePaintedLight.Value, "   去掉乳头贴图里画上去的高光（由真实光泽和起伏出高光）");
                AreolaTexture.Value = toggle(AreolaTexture.Value, "   乳晕皮肤的细褶（按解剖：径向褶、环纹、腺体颗粒）");
            }
            ObiFluidLighting.Value = toggle(ObiFluidLighting.Value, " H 的精液（Obi 液体）按乳白液层、用光追的光照");
            LiquidInterfaces.Value = toggle(LiquidInterfaces.Value, " 液层下的皮肤按光学（皮肤与液体、液体与空气两个界面）");
            LiquidLayer.Value = toggle(LiquidLayer.Value, " 体液按有厚度的液体层（薄处透出皮肤、厚处乳白、边缘鼓起）");
            SweatDropsWater.Value = toggle(SweatDropsWater.Value, " SkinEffects 的液体按真实液体（汗泪口水爱液是清水珠，精液是乳白液层）");
            Slider("体质基准（-1 偏胖 / +1 偏瘦健壮）", Constitution, -1f, 1f);
            // 每个角色：自动（基准 + 卡面肌肉线条的估算）或手动（拖动即记住这张卡；“自动”取消）
            foreach (ChaControl character in _panelCharacters)
            {
                if (character == null || character.sex != 1)
                    continue;
                bool own = OwnConstitution(character).HasValue;
                float value = ConstitutionOf(character);
                GUILayout.BeginHorizontal();
                GUILayout.Label(_wrap("  " + NameOf(character) + (own ? "（手动）" : "（自动 +" + AutoConstitution(character).ToString("0.00") + "）"), 150f), GUILayout.Width(150f));
                float moved = GUILayout.HorizontalSlider(value, -1f, 1f, GUILayout.Width(170f));
                GUILayout.Label(moved.ToString("0.00"), GUILayout.Width(40f));
                if (own && GUILayout.Button("自动", GUILayout.Width(44f)))
                    SetOwnConstitution(character, null);
                GUILayout.EndHorizontal();
                if (!Mathf.Approximately(moved, value))
                    SetOwnConstitution(character, moved);
            }
            GUILayout.Label("皮肤调试视图：" + DebugNames[Mathf.Clamp(DebugView.Value, 0, DebugNames.Length - 1)]);
            for (int row = 0; row * 4 < DebugNames.Length; row++) // four a row: five ran past the panel's column (0.10.49)
            {
                GUILayout.BeginHorizontal();
                for (int i = row * 4; i < Mathf.Min(DebugNames.Length, row * 4 + 4); i++)
                    if (GUILayout.Toggle(DebugView.Value == i, DebugNames[i], GUI.skin.button) && DebugView.Value != i)
                        DebugView.Value = i;
                GUILayout.EndHorizontal();
            }
            // 预览：出汗、液体固定在某个程度看效果（不写配置、不改卡；回到“按游戏”还原原来的值）
            GUILayout.Label(_wrap("预览（不保存，回到“按游戏”还原）", 420f));
            GUILayout.BeginHorizontal();
            GUILayout.Label(_wrap("出汗（H 场景的汗水膜）", 150f), GUILayout.Width(150f));
            float sweat = GUILayout.HorizontalSlider(_sweatPreview < 0f ? -0.1f : _sweatPreview, -0.1f, 1f, GUILayout.Width(170f));
            GUILayout.Label(sweat < 0f ? "按游戏" : sweat.ToString("0.00"), GUILayout.Width(60f));
            GUILayout.EndHorizontal();
            _sweatPreview = sweat < 0f ? -1f : sweat;
            GUILayout.BeginHorizontal();
            GUILayout.Label(_wrap("皮肤上的液体", 150f), GUILayout.Width(150f));
            string[] siruNames = { "按游戏", "无", "少", "多" };
            for (int i = 0; i < siruNames.Length; i++)
                if (GUILayout.Toggle(_siruPreview == i - 1, siruNames[i], GUI.skin.button, GUILayout.Width(56f)) && _siruPreview != i - 1)
                    _siruPreview = i - 1;
            GUILayout.EndHorizontal();
            // the scene record (2026-11-03): the camera, the characters and the H scene now, with a render bot job that
            // puts the camera back (SceneRecord.cs), so an artefact seen at one angle can be shot again
            if (GUILayout.Button("记录当前画面（相机、人物、体位 → UserData\\kks_rt，给 bot 复现）"))
                SceneRecord.Capture(_log, DebugView.Value);
            if (SceneRecord.LastAt >= 0f && Time.realtimeSinceStartup - SceneRecord.LastAt < 15f)
                GUILayout.Label(_wrap("已记录：" + SceneRecord.LastPath, 420f));
#if !KKSRT_NO_LIQUID
            // the vaginal mucus test (2026-11-03): the liquid simulation's ultra-viscous mucus oozing from her vaginal opening
            if (HLiquids.TestMucusMillilitres != null &&
                GUILayout.Button("测试：私处流出阴道黏液（超高黏度，" + HLiquids.TestMucusMillilitres.Value.ToString("0.#") + " mL，约 4 秒）"))
                HLiquids.PlayTestMucus();
            DrawEjaculationSliders();
#endif
            if (GUILayout.Button("皮肤全部恢复默认"))
            {
                foreach (ConfigEntryBase entry in _realisticLook.All.Concat(_photorealLook.All).Concat(_animeLook.All).Concat(new ConfigEntryBase[] { _faceLightEven, _eyesAsFace, SkinSaturation, SkinHueShift, DrawnShade, AppliedOil, On, Scale, TwoLobeSpecular, SpecularAntialiasing, AreolaEnhancement, NippleRelief, NippleReliefBaked, NipplePaintedLight, AreolaTexture, ObiFluidLighting, SkinSmoothReflection, LiquidLayer, LiquidInterfaces, SweatDropsWater, Transmission, Fuzz, SurfaceFilm, ScatterAround, GatherRoughReflection, Pores, Veins, VeinStrength, Constitution, DebugView }).Concat(VeinGroupStrength))
                    entry.BoxedValue = entry.DefaultValue;
                _sweatPreview = -1f;
                _siruPreview = -1;
            }
        }

#if !KKSRT_NO_LIQUID
        // his ejaculation (2026-11-03: sliders for the volume and the highest and lowest pressure; BodyFluids.SpurtTrain);
        // each pressure shown with the exit speed it gives and that speed's reach at 45 degrees (v^2 / g). 2026-11-14 (the liquid
        // line): no thin first fraction any more - semen gels within seconds of leaving and liquefies
        // only after 15 - 30 minutes, so all of it goes as the gel (BodyFluids ThinShare 0): the thin share's slider retired
        private void DrawEjaculationSliders()
        {
            if (BodyFluids.SemenMillilitres == null || BodyFluids.SemenPressureFirst == null || BodyFluids.SemenPressureLast == null)
                return;
            GUILayout.Label(_wrap("射精（男方：实测节律 7 股，第一股最强；改了下一次射精生效）", 420f));
            GUILayout.BeginHorizontal();
            GUILayout.Label(_wrap("射精量", 150f), GUILayout.Width(150f));
            float ml = GUILayout.HorizontalSlider(BodyFluids.SemenMillilitres.Value, 0f, 60f, GUILayout.Width(170f));
            ml = ml < 0.5f ? 0f : Mathf.Round(ml * 2f) / 2f;
            if (!Mathf.Approximately(ml, BodyFluids.SemenMillilitres.Value))
                BodyFluids.SemenMillilitres.Value = ml;
            GUILayout.Label(ml <= 0f ? "按游戏（至多 " + (BodyFluids.SemenLimit != null ? BodyFluids.SemenLimit.Value.ToString("0") : "30") + " mL）" :
                            ml.ToString("0.#") + " mL（实测约 3）");
            GUILayout.EndHorizontal();

            float first = PressureSlider("最大压力（第一股）", BodyFluids.SemenPressureFirst, false);
            float last = PressureSlider("最小压力（最后一股）", BodyFluids.SemenPressureLast, false);
            if (last > first)
                GUILayout.Label(_wrap("最小压力比最大压力还高：各股会越射越强", 420f));
            if (GUILayout.Button("射精恢复实测默认（按游戏的量、50 / 13 cmH₂O）"))
            {
                BodyFluids.SemenMillilitres.Value = 0f;
                BodyFluids.SemenPressureFirst.Value = BodyFluids.PressureFirstMeasured;
                BodyFluids.SemenPressureLast.Value = BodyFluids.PressureLastMeasured;
            }
        }

        private float PressureSlider(string label, BepInEx.Configuration.ConfigEntry<float> entry, bool thin)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(_wrap(label, 150f), GUILayout.Width(150f));
            float p = GUILayout.HorizontalSlider(entry.Value, 1f, 300f, GUILayout.Width(170f));
            p = Mathf.Round(p);
            if (!Mathf.Approximately(p, entry.Value))
                entry.Value = p;
            float v = BodyFluids.SpeedFromPressure(p, thin);
            GUILayout.Label(p.ToString("0") + " cmH₂O ≈ " + v.ToString("0.0") + " m/s，45° 射 " + (v * v / 9.81f * 100f).ToString("0") + " cm");
            GUILayout.EndHorizontal();
            return p;
        }
#endif

        // the panel's preview of sweat and liquid on every character (ChaFileStatus.skinTuyaRate with the game's
        // ChangeSettingSkinGlossPower; ChaControl.SetSiruFlags on every part), held each frame; the values from before put back
        // when it returns to "as the game has it"
        private float _sweatPreview = -1f;
        private int _siruPreview = -1;
        private readonly Dictionary<ChaControl, float> _sweatBefore = new Dictionary<ChaControl, float>();
        private readonly Dictionary<ChaControl, byte[]> _siruBefore = new Dictionary<ChaControl, byte[]>();
        private static readonly ChaFileDefine.SiruParts[] SiruParts =
            (ChaFileDefine.SiruParts[])Enum.GetValues(typeof(ChaFileDefine.SiruParts));

        private void HoldPreview(ChaControl[] characters)
        {
            if (characters == null)
                return;
            foreach (ChaControl c in characters)
            {
                if (c == null || c.fileStatus == null)
                    continue;
                try
                {
                    if (_sweatPreview >= 0f)
                    {
                        if (!_sweatBefore.ContainsKey(c))
                            _sweatBefore[c] = c.fileStatus.skinTuyaRate;
                        if (!Mathf.Approximately(c.fileStatus.skinTuyaRate, _sweatPreview))
                        {
                            c.fileStatus.skinTuyaRate = _sweatPreview;
                            c.ChangeSettingSkinGlossPower();
                        }
                    }
                    if (_siruPreview >= 0)
                    {
                        if (!_siruBefore.ContainsKey(c))
                            _siruBefore[c] = SiruParts.Select(p => c.GetSiruFlags(p)).ToArray();
                        foreach (ChaFileDefine.SiruParts p in SiruParts)
                            if (c.GetSiruFlags(p) != _siruPreview)
                                c.SetSiruFlags(p, (byte)_siruPreview);
                    }
                }
                catch (Exception e)
                {
                    _log.LogWarning("Skin: preview of sweat / liquid failed on " + NameOf(c) + ": " + e.Message);
                    _sweatPreview = -1f;
                    _siruPreview = -1;
                }
            }
            if (_sweatPreview < 0f && _sweatBefore.Count > 0)
            {
                foreach (KeyValuePair<ChaControl, float> before in _sweatBefore)
                    if (before.Key != null && before.Key.fileStatus != null)
                    {
                        before.Key.fileStatus.skinTuyaRate = before.Value;
                        before.Key.ChangeSettingSkinGlossPower();
                    }
                _sweatBefore.Clear();
            }
            if (_siruPreview < 0 && _siruBefore.Count > 0)
            {
                foreach (KeyValuePair<ChaControl, byte[]> before in _siruBefore)
                    if (before.Key != null)
                        for (int i = 0; i < SiruParts.Length && i < before.Value.Length; i++)
                            before.Key.SetSiruFlags(SiruParts[i], before.Value[i]);
                _siruBefore.Clear();
            }
        }

        private static void Slider(string label, ConfigEntry<float> entry, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(_wrap(label, 150f), GUILayout.Width(150f));
            float value = GUILayout.HorizontalSlider(entry.Value, min, max, GUILayout.Width(220f));
            GUILayout.Label(value.ToString("0.00"), GUILayout.Width(50f));
            GUILayout.EndHorizontal();
            if (!Mathf.Approximately(value, entry.Value))
                entry.Value = value;
        }

        // every frame from the bridge's camera hook. active: unified lighting with the characters shaded as the room
        internal void Frame(Camera camera, ChaControl[] characters, UnifiedShading unified, bool active)
        {
            _cpuWatch.Reset();
            _cpuWatch.Start();
            try
            {
                FrameWork(camera, characters, unified, active);
            }
            finally
            {
                _cpuWatch.Stop();
                TallyCpu(_cpuWatch.Elapsed.TotalMilliseconds);
            }
        }

        // the skin's CPU time a frame (its maps built here: a vein map up to about a second), in the log every 30 seconds. Its
        // pre-pass's GPU time the probe cannot see: Unity 2019 has no timer per command buffer (the sample's name shows it in a
        // GPU capture)
        private readonly System.Diagnostics.Stopwatch _cpuWatch = new System.Diagnostics.Stopwatch();
        private double _cpuSum, _cpuMax;
        private int _cpuFrames;
        private float _cpuSince = -1f;

        private void TallyCpu(double ms)
        {
            _cpuSum += ms;
            _cpuMax = Math.Max(_cpuMax, ms);
            _cpuFrames++;
            // 2026-11-12 (a studio scene of 33 characters, the skin's step 90 - 140 ms on some frames): a slow
            // frame's sections logged as they were (at most one such line in 5 s)
            string slow = SkinSections.EndFrame(ms, 30.0);
            if (slow != null)
                _log.LogInfo("Skin: slow frame " + ms.ToString("0.0") + " ms (" + (_panelCharacters?.Length ?? 0) + " characters): " + slow);
            if (_cpuSince < 0f)
                _cpuSince = Time.unscaledTime;
            if (Time.unscaledTime - _cpuSince < 30f)
                return;
            _log.LogInfo("Skin: CPU a frame over " + _cpuFrames + " frames: mean " + (_cpuSum / Math.Max(_cpuFrames, 1)).ToString("0.00") +
                         " ms, max " + _cpuMax.ToString("0.0") + " ms; video memory (ledger skin, Unity side) " +
                         (MemoryLedger.ModuleBytes(LedgerModule) / 1048576.0).ToString("0.0") + " MB; by section " + SkinSections.Report(_cpuFrames));
            _cpuSum = _cpuMax = 0.0;
            _cpuFrames = 0;
            _cpuSince = Time.unscaledTime;
        }

        private void FrameWork(Camera camera, ChaControl[] characters, UnifiedShading unified, bool active)
        {
            long t = SkinSections.Now;
            _realistic = Shader.GetGlobalFloat(RealisticFlagId) > 0.5f;
            _photoreal = Shader.GetGlobalFloat(PhotorealFlagId) > 0.5f;
            // the H scene's semen (Obi Fluid): what it is drawn with (logged once), shaded by the bridge's own fluid shader
            if (_obiShader == null && unified != null)
                _obiShader = unified.BundleShader("ObiFluid");
            ObiFluidProbe.Frame(camera, _log, _obiShader, active && ObiFluidLighting.Value);
            t = SkinSections.Add("obi", t);
#if !KKSRT_NO_LIQUID
            BodyFluids.Frame(); // the game's painted semen hidden while the liquid simulation shoots it (docs/skin/体液.md)
            t = SkinSections.Add("bodyFluids", t);
            SceneExport.Frame(characters, camera); // [Skin] Export the scene for the liquid line: once, the bones posed
            t = SkinSections.Add("sceneExport", t);
            HLiquids.Frame();
            t = SkinSections.Add("hLiquids", t);
#endif
            Shader.SetGlobalVector(SSSId, new Vector4(0f, ScaleEff, ShaderDebugView, TwoLobeEff ? 1f : 0f));
            Shader.SetGlobalVector(LookId, new Vector4(active ? Mathf.Clamp01(FuzzEff) : 0f, 0f,
                GatherEff ? 1f : 0f, active ? Mathf.Clamp01(PoresEff) : 0f));
            Shader.SetGlobalVector(SpecAAId, new Vector4(SpecAAEff ? 1f : 0f, ReliefOn ? 1f : 0f, PaintedLightOff ? 1f : 0f, 0f)); // w below
            // 2026-11-12: the flush by region: per channel log2 of the colour per doubling of the blood, w on (the realistic style too)
            Vector3 blood = active && (_realistic || BloodByRegion.Value) ? TissueFlush.SkinBloodPerDoubling(_log) : Vector3.zero;
            Shader.SetGlobalVector(BloodId, new Vector4(blood.x, blood.y, blood.z, blood != Vector3.zero ? 1f : 0f));
            t = SkinSections.Add("globals", t);
            UpdateProfile();
            UpdateTransmission(active && TransmissionEff);
            UpdateScatter(active && OnEff && !_realistic && TracedScatter.Value);
            t = SkinSections.Add("profile", t);
            // 静脉：体质改变皮下脂肪的厚度：偏瘦时静脉更浅（深度 x 1.4^-c）、更显（x 1.5^c）。
            // VeinContrast、VeinReachScale：见上面的标定
            Shader.SetGlobalVector(VeinId, VeinParams(Mathf.Clamp(Constitution.Value, -1f, 1f), active)); // each character's own on its body
            _panelCharacters = characters ?? new ChaControl[0];
            HoldPreview(characters);
            if (_constitutionDirty && Time.unscaledTime - _constitutionSavedAt > 1f)
                SaveConstitutions();
            t = SkinSections.Add("preview", t);
            Vector3 reach = _meanFreePath.x > 0f ? _meanFreePath : new Vector3((float)DefaultRadius[0], (float)DefaultRadius[1], (float)DefaultRadius[2]);
            Shader.SetGlobalVector(VeinReachId, new Vector4(reach.x, reach.y, reach.z, 0f) * VeinReachScale);
            SkinBodyMask.DumpVeins = DebugView.Value == 9;
            SkinBodyMask.ShowRegions = DebugView.Value == 7;
            SkinBodyMask.ViewCamera = camera;
            // video memory tier (docs/skin/显存.md 4.1): the Low tier's vein maps at 512 (L5), its liquids at most 1024 (L6)
            int vramTier = VramTier();
            SkinBodyMask.VeinSize = vramTier >= 2 ? 512 : 1024;
            SkinLiquidCombiner.MaxSize = vramTier >= 2 ? 1024 : 2048;
            SkinBodyMask.SweatDropsAsWater = SweatDropsWater.Value;
            SkinBodyMask.NippleRelief = ReliefOn;
            SkinBodyMask.NippleBake = ReliefOn && NippleReliefBaked.Value;
            if (PubicHair.StrandShader == null && unified != null)
                PubicHair.StrandShader = unified.BundleShader("PubicStrands");
            if (PubicHair.TubeShader == null && unified != null)
                PubicHair.TubeShader = unified.BundleShader("PubicHairRT");
            PubicHair.On = active && PubicHairStrands.Value;
            TissueFlush.On = active && MucosaFlush.Value;
            TissueFlush.IntimateOn = active && IntimateResponse.Value;
            TissueFlush.Override = ArousalOverride.Value;
            TissueFlush.Pigment = LabiaPigment.Value;
            TanSoftening.Install(_log);
            TanSoftening.WidthCm = active ? Mathf.Clamp(TanTransition.Value, 0f, 5f) : 0f;
            SkinBodyMask.LipLines = active && LipLines.Value;
            SkinColour.RealisticKept = !RealisticNewColour.Value;
            SkinBodyMask.BloodKept = _realistic && !RealisticNewColour.Value;
            SkinColour.On = active && RealColourEff;
            SkinColour.RealAmount = Mathf.Clamp01(RealSkinAmount.Value);
            SkinColour.EastAsian = RealSkinGamut.Value == "East Asian";
            SkinColour.RealStepCap = Mathf.Max(RealSkinStepCap.Value, 0f);
            SkinColour.Reflectance = ReflectanceEff;
            SkinColour.Saturation = Mathf.Clamp(SkinSaturation.Value, 0.5f, 3f);
            SkinColour.DrawnContrast = active && !_realistic ? Mathf.Clamp(DrawnContrast.Value, 1f, 3f) : 1f;
            SkinColour.HueShift = Mathf.Clamp(SkinHueShift.Value, -80f, 40f);
            SkinColour.FaceMatch = FaceMatchesBody.Value;
            Shader.SetGlobalVector(SkinShadeId, new Vector4(active ? Mathf.Clamp(DrawnShade.Value, 0f, 3f) : 0f, 0f, 0f, 0f));
            Shader.SetGlobalVector(SkinBounceId, new Vector4(active && BounceEff ? 1f : 0f,
                (_photoreal && !PhotorealNewCrease.Value) || !CreaseSquaredSeries.Value ? 1f : 0f, // y: 2026-11-14, 1 the whole series
                _photoreal && !PhotorealNewCrease.Value ? 0f : 1f, 0f)); // z: 2026-12-14, 1 the walls no lighter than skin
            UnifiedShading.TessellateBody = active && TessEff;
            // about 60 patches across a texture unit (the body's atlas: a unit about 1.5 m of skin: patches some 2.5 cm), three
            // times as long along v (strokes down the body)
            Shader.SetGlobalVector(SkinOilId, new Vector4(active ? Mathf.Clamp01(AppliedOil.Value) : 0f, 60f, 3f, 1f));
            Shader.SetGlobalVector(GlossLevelId, new Vector4(SweatLevelsNormals.Value ? 1f : 0f, SweatLevelFrom, active ? 6f * Mathf.Clamp01(StylisedGloss.Value) : 0f, 0f)); // 2026-12-12 (KKSUnified.cginc)
            UnifiedShading.TessellationMax = Mathf.Clamp(RoundSilhouettesMax.Value, 2f, 8f);
            UnifiedShading.TessellationRound = Mathf.Clamp01(RoundSilhouettesRound.Value);
            Shader.SetGlobalVector(SkinHazeId, new Vector4(Mathf.Clamp(HazeEff, 0f, 0.7f), Mathf.Clamp(HazeWidthEff, 1.5f, 4f), 0f, 1f));
            Shader.SetGlobalVector(AreolaId, new Vector4(active && AreolaEnhancement.Value && AreolaTexture.Value ? 1f : 0f, 1f, 0f, 0f));
            Shader.SetGlobalVector(FilmSkinId, new Vector4(active ? Mathf.Clamp01(SurfaceFilmEff) : 0f, Mathf.Clamp(FilmSmoothnessEff, 0.4f, 0.95f), FilmF0, 0f));
            if (SkinLiquidCombiner.OverlayShader == null && unified != null)
                SkinLiquidCombiner.OverlayShader = unified.BundleShader("SkinLiquidOverlay");
            Shader.SetGlobalVector(LiquidId, new Vector4(active && LiquidLayer.Value ? 1f : 0f, active && SweatDropsWater.Value ? 1f : 0f, LiquidInterfaces.Value ? 1f : 0f, 0f));
            Shader.SetGlobalFloat(FaceLightEvenId, active ? Mathf.Clamp01(_faceLightEven.Value) : 0f);
            Shader.SetGlobalFloat(EyesAsFaceId, active && _eyesAsFace.Value ? ReflectanceEff : 0f);
            Shader.SetGlobalVector(SkinAlbedoId, new Vector4(active ? ReflectanceEff : 1f, 0f, 0f, 0f));
            t = SkinSections.Add("settings", t);
            _bodyMask.Frame(characters, active, VeinsEff || DebugView.Value == 9, c => VeinParams(ConstitutionOf(c), active),
                            VeinGroupStrength.Select(e => Mathf.Clamp(e.Value, 0f, 2f)).ToArray());
            t = SkinSections.Add("mask", t);
            if (!active || !OnEff || PrepassResolution.Value == PrepassSize.Off || camera == null || characters == null || unified == null)
            {
                Detach();
                return;
            }
            if (_diffusion == null)
            {
                if (_diffusionTried)
                {
                    Detach();
                    return;
                }
                _diffusionTried = true;
                Shader shader = unified.BundleShader("SkinDiffusion");
                if (shader == null || !shader.isSupported)
                {
                    _log.LogWarning("Skin: KKSUnified/SkinDiffusion is not in the shader bundle (or not supported): no subsurface scattering");
                    return;
                }
                _diffusion = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            }
            if (_camera != camera)
            {
                Detach();
                if (_buffer == null)
                    _buffer = new CommandBuffer { name = "KKS RT Bridge: skin scattering" };
                camera.AddCommandBuffer(CameraEvent.BeforeForwardOpaque, _buffer);
                _camera = camera;
            }

            UpdateProfile();
            // video memory: the pre-pass at the camera's size or half of it (docs/skin/显存.md L1); the Low tier also without the
            // light around's spread and the smoothness hand-over (L2, L3), their textures given back. Each pass reads its source
            // by its own size (SkinDiffusion: millimetres a pixel from the texture's height) and the readers take them back up to
            // the screen by depth (KKSUSkin.cginc), the bridge's rays by their size (CharacterSmoothnessAt)
            int tier = vramTier;
            bool half = PrepassResolution.Value == PrepassSize.Half || (PrepassResolution.Value == PrepassSize.Auto && tier >= 1);
            bool lowTier = tier >= 2;
            int width = Mathf.Max(1, half ? (camera.pixelWidth + 1) / 2 : camera.pixelWidth);
            int height = Mathf.Max(1, half ? (camera.pixelHeight + 1) / 2 : camera.pixelHeight);
            _buffer.Clear();
            _buffer.BeginSample(SampleName);
            Timer(true, TimerAll);
            // video memory (docs/skin/显存.md): two camera-sized textures, not four. Each pass reads only its source, so the
            // temporaries are taken as late and given back as early as they can be, and Unity's pool hands a released one back
            // to the next request with the same description: the spread along x gets the light around's raw texture, the
            // scattered irradiance the raw one's (taken with its depth buffer for that, unused: the passes draw with ZTest Always)
            _buffer.GetTemporaryRT(RawId, width, height, 24, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            bool around = ScatterAroundEff && !lowTier && _diffusion.passCount >= 5;
            _buffer.GetTemporaryRT(AroundRawId, width, height, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            // the lights' irradiance and the light around in one draw (two targets), the depth with the first; the smoothness the
            // skin shades with and its distance for the bridge's reflection rays a third (camera-sized like the others)
            bool handSmoothness = SmoothReflectionEff && !lowTier;
            if (!handSmoothness)
                ReleaseSmoothness();
            RenderTexture smoothness = handSmoothness ? SmoothnessTarget(width, height) : null;
            // the tissue (docs/skin/黏膜.md): two 8-bit channels where the format is there (Direct3D 11: R8G8_UNORM)
            if ((int)_tissueFormat < 0)
                _tissueFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.RG16) ? RenderTextureFormat.RG16 : RenderTextureFormat.ARGB32;
            _buffer.GetTemporaryRT(TissueId, width, height, 0, FilterMode.Point, _tissueFormat);
            // the ledger (the performance probe, module skin): the temporaries as they stay in Unity's pool, counted as the probe
            // counts textures (colour and depth bits): Raw and the irradiance one texture, the light around's raw texture and the
            // spread along x another (docs/skin/显存.md)
            long prepassPixels = (long)width * height;
            long aroundBytes = around ? 3L * Mathf.Max(1, width / 4) * Mathf.Max(1, height / 4) * 8L : 0L;
            MemoryLedger.Set(LedgerModule, "pre-pass raw and irradiance", prepassPixels * (64 + 32) / 8);
            MemoryLedger.Set(LedgerModule, "pre-pass around raw and spread", prepassPixels * 64 / 8);
            MemoryLedger.Set(LedgerModule, "pre-pass around quarter", aroundBytes);
            long tissueBytes = prepassPixels * (_tissueFormat == RenderTextureFormat.RG16 ? 2L : 4L);
            MemoryLedger.Set(LedgerModule, "pre-pass tissue", tissueBytes);
            if (width != _loggedWidth || height != _loggedHeight || tier != _loggedTier || around != _loggedAround || (smoothness != null) != _loggedSmooth)
            {
                _loggedWidth = width;
                _loggedHeight = height;
                _loggedTier = tier;
                _loggedAround = around;
                _loggedSmooth = smoothness != null;
                long total = prepassPixels * 20L + tissueBytes + aroundBytes + (smoothness != null ? 2L * MemoryLedger.Bytes(smoothness) : 0L);
                _log.LogInfo("Skin: scattering pre-pass " + width + "x" + height + (half ? " (half)" : "") + ", video memory tier " + tier +
                             (around ? ", the light around spread" : ", the light around not spread") +
                             (smoothness != null ? ", smoothness handed over" : ", no smoothness hand-over") +
                             ": about " + (total / 1048576.0).ToString("0.0") + " MB (with the bridge's copy of the smoothness)");
            }
            Timer(true, TimerDraws);
            _buffer.SetRenderTarget(smoothness != null ? new RenderTargetIdentifier[] { RawId, AroundRawId, TissueId, smoothness } :
                                    new RenderTargetIdentifier[] { RawId, AroundRawId, TissueId }, RawId);
            _buffer.ClearRenderTarget(true, true, Color.clear);
            int draws = 0, missing = 0;
            t = SkinSections.Add("setup", t);
            foreach (ChaControl character in characters)
            {
                if (character == null)
                    continue;
                draws += Draw(character.rendFace, ref missing);
                draws += Draw(character.rendBody, ref missing);
                t = SkinSections.Add("draw", t);
                // 2026-11-12 (generality review K2): the character's other skin - a split body, an uncensor part, a skin accessory
                // (Vulpisfoglia's lower thighs) - scatters as the body does; it had no pre-pass draw, so no light under its skin
                Renderer[] others = _bodyMask.OtherSkinRenderers(character);
                t = SkinSections.Add("draw.otherSkinLookup", t);
                foreach (Renderer other in others)
                    draws += Draw(other, ref missing);
                t = SkinSections.Add("draw", t);
                List<Renderer> tongues = Tongues(character);
                t = SkinSections.Add("draw.tongueLookup", t);
                foreach (Renderer tongue in tongues)
                    draws += Draw(tongue, ref missing, TongueShader);
                t = SkinSections.Add("draw", t);
            }
            Timer(false, TimerDraws);
            // handed over while the pre-pass runs, a frame without skin too (its texture cleared: the rays find no distance that
            // matches and keep the material's): handed null for such a frame, the bridge gave its copy back and made it again the
            // next (a fence wait and 32 MB each time at 4K: bridge_skin 48.8 / 16.9 MB in the probe's log of 20261102_211525)
            HandSmoothness(smoothness);
            if (draws != _lastDraws)
            {
                _log.LogInfo("Skin: scattering " + draws + " skin draws" + (missing > 0 ? " (" + missing + " on SkinPlus without the irradiance pass)" : "") +
                             ", profile d = " + _profile.x.ToString("0.00") + " / " + _profile.y.ToString("0.00") + " / " + _profile.z.ToString("0.00") +
                             " mm, reach " + _profile.w.ToString("0.0") + " mm");
                _lastDraws = draws;
            }
            // the tissue for the spreading passes (each pixel's profile)
            _buffer.SetGlobalTexture(TissueId, TissueId);
            _buffer.SetGlobalVector(TissueOnId, new Vector4(1f, 0f, 0f, 0f));
            // the light around spread at a quarter of the pre-pass's size (its grain averaged first, 4 x 4)
            if (around)
            {
                Timer(true, TimerAround);
                int aroundWidth = Mathf.Max(1, width / 4), aroundHeight = Mathf.Max(1, height / 4);
                _buffer.GetTemporaryRT(AroundSmallId, aroundWidth, aroundHeight, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
                _buffer.GetTemporaryRT(AroundXId, aroundWidth, aroundHeight, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
                _buffer.GetTemporaryRT(AroundId, aroundWidth, aroundHeight, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
                _buffer.Blit(AroundRawId, AroundSmallId, _diffusion, 2);
                _buffer.Blit(AroundSmallId, AroundXId, _diffusion, 3);
                _buffer.Blit(AroundXId, AroundId, _diffusion, 4);
                _buffer.SetGlobalTexture(AroundId, AroundId);
                _buffer.ReleaseTemporaryRT(AroundSmallId);
                _buffer.ReleaseTemporaryRT(AroundXId);
                Timer(false, TimerAround);
            }
            _buffer.ReleaseTemporaryRT(AroundRawId);
            // the scattering spread over the skin, then left for the skin's own pass
            Timer(true, TimerSpread);
            _buffer.GetTemporaryRT(SpreadXId, width, height, 0, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            _buffer.Blit(RawId, SpreadXId, _diffusion, 0);
            _buffer.ReleaseTemporaryRT(RawId);
            _buffer.GetTemporaryRT(IrradianceId, width, height, 24, FilterMode.Point, RenderTextureFormat.ARGBHalf);
            _buffer.Blit(SpreadXId, IrradianceId, _diffusion, 1);
            _buffer.ReleaseTemporaryRT(SpreadXId);
            _buffer.ReleaseTemporaryRT(TissueId);
            Timer(false, TimerSpread);
            _buffer.SetGlobalTexture(IrradianceId, IrradianceId);
            Timer(false, TimerAll);
            _buffer.EndSample(SampleName);

            float scale = ScaleEff;
            // 2026-12-13: with the traced scattering the lights' part comes in spread already: what runs here only smooths it
            float spread = scale * (_scatterOn ? Mathf.Clamp01(TracedScatterFilter.Value) : 1f);
            Shader.SetGlobalVector(ProfileId, _profile * spread);
            Shader.SetGlobalVector(ProfileLipsId, _profileLips * spread);
            Shader.SetGlobalVector(ProfileMucosaId, _profileMucosa * spread);
            float deep = Mathf.Clamp(DeepEff, 0f, 4f);
            bool deepOn = _deep.w > 0.5f && deep > 0f && scale > 0f;
            Shader.SetGlobalVector(DeepId, deepOn ? new Vector4(_deep.x * scale, _deep.y * scale, _deep.z * scale, 1f) : Vector4.zero);
            Shader.SetGlobalVector(DeepWeightId, deepOn ? new Vector4(Mathf.Clamp01(_deepWeight.x * deep), Mathf.Clamp01(_deepWeight.y * deep),
                                                                     Mathf.Clamp01(_deepWeight.z * deep), 0f) : Vector4.zero);
            Shader.SetGlobalVector(ProjId, new Vector4(Mathf.Tan(camera.fieldOfView * 0.5f * Mathf.Deg2Rad), camera.pixelHeight, 0f, 0f));
            Shader.SetGlobalVector(SSSId, new Vector4(draws > 0 && scale > 0f ? 1f : 0f, scale, ShaderDebugView, TwoLobeEff ? 1f : 0f));
            Shader.SetGlobalVector(LookId, new Vector4(Mathf.Clamp01(FuzzEff), around && draws > 0 && scale > 0f ? 1f : 0f,
                GatherEff ? 1f : 0f, Mathf.Clamp01(PoresEff)));
            SkinSections.Add("passes", t);
        }

        // the buffer's work as one named sample (a GPU capture in PIX or RenderDoc shows what it costs; the game's Unity 2019.4.9 has
        // no GPU recorder to read it from here)
        private const string SampleName = "KKS RT skin scattering";

        // 0.10.70: its GPU time by the bridge's D3D11 timestamps (UnityGpuTimers, slots 8 - 11; the record's gpu_unity_skin0 - 3_ms,
        // docs/skin/显存.md 4.3): 0 all of it, 1 drawing the skin into the pre-pass, 2 the spread (x, y), 3 the light around
        private const int TimerAll = UnityGpuTimers.SkinFirst, TimerDraws = UnityGpuTimers.SkinFirst + 1,
                          TimerSpread = UnityGpuTimers.SkinFirst + 2, TimerAround = UnityGpuTimers.SkinFirst + 3;

        private void Timer(bool begin, int slot)
        {
            IntPtr renderEvent = RtBridgePlugin.RenderEventFunc;
            if (renderEvent != IntPtr.Zero)
                _buffer.IssuePluginEvent(renderEvent, begin ? UnityGpuTimers.Begin(slot) : UnityGpuTimers.End(slot));
        }

        // the mouth's tongue (docs/skin/黏膜.md): skin-class, but drawn with the item shader, whose KKSUSKINIRRADIANCE pass draws it
        // into the pre-pass as mucosa. Found by name (Koikatsu's o_tang) under the character's head (objHead) and its H scenes'
        // tongue (objTongueEx; the whole character only when it has neither), looked for again every few seconds (a head or
        // outfit reloaded) or at once when one of them is gone. Each character at its own moment: 17 characters read in together
        // all looked in the same frame every 3 s, some 1700 renderers and a new string for each name (2026-11-03: the
        // same kind of stutter 0.10.71 took out of the per-second character scan)
        private const string TongueShader = "KKSUnified/MainItemPlus";
        private const float TongueLookEvery = 3f;
        // a character -> (when to look again, its tongues)
        private readonly Dictionary<int, KeyValuePair<float, List<Renderer>>> _tongues = new Dictionary<int, KeyValuePair<float, List<Renderer>>>();
        private readonly List<Renderer> _tongueScan = new List<Renderer>();

        private List<Renderer> Tongues(ChaControl character)
        {
            int id = character.GetInstanceID();
            float now = Time.unscaledTime;
            if (_tongues.TryGetValue(id, out KeyValuePair<float, List<Renderer>> seen) && now < seen.Key)
            {
                bool alive = true;
                for (int i = 0; i < seen.Value.Count && alive; i++)
                    alive = seen.Value[i] != null;
                if (alive)
                    return seen.Value;
            }
            var found = new List<Renderer>();
            try
            {
                // 2026-11-12 (generality review K6): the game's own tongue objects - its reference points S_TongueF / S_TongueB (the
                // face's tongue, front and back), rendSimpleTongue, and the H scenes' objTongueEx - not a mesh called "o_tang". The
                // name stays only where the game gives none of these (a head a mod builds otherwise)
                Renderer simple = character.rendSimpleTongue;
                if (simple != null)
                    found.Add(simple);
                Collect(character.GetReferenceInfo(ChaReference.RefObjKey.S_TongueF), found, true);
                Collect(character.GetReferenceInfo(ChaReference.RefObjKey.S_TongueB), found, true);
                Collect(character.objTongueEx, found, true);
                if (found.Count == 0)
                    Collect(character.objHead != null ? character.objHead : character.gameObject, found, false);
            }
            catch (Exception)
            {
            }
            // characters gone: their entries dropped
            if (_tongues.Count > 64)
                foreach (int stale in _tongues.Where(p => now - p.Value.Key > 60f).Select(p => p.Key).ToList())
                    _tongues.Remove(stale);
            _tongues[id] = new KeyValuePair<float, List<Renderer>>(now + TongueLookEvery + (id & 15) * 0.18f, found);
            return found;
        }

        private void Collect(GameObject root, List<Renderer> found, bool all)
        {
            if (root == null)
                return;
            _tongueScan.Clear();
            root.GetComponentsInChildren(true, _tongueScan);
            foreach (Renderer r in _tongueScan)
                if (r != null && !found.Contains(r) && (all || r.name == "o_tang"))
                    found.Add(r);
            _tongueScan.Clear();
        }

        private int Draw(Renderer renderer, ref int missing, string shader = null)
        {
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return 0;
            renderer.GetSharedMaterials(_materials);
            int submeshes = SubmeshCount(renderer);
            int draws = 0;
            for (int i = 0; i < _materials.Count && i < submeshes; i++)
            {
                Material material = _materials[i];
                if (material == null || material.shader == null ||
                    !(shader == null ? material.shader.name.StartsWith(ShaderPrefix, StringComparison.Ordinal) : material.shader.name == shader))
                    continue;
                int pass = material.FindPass(PassName);
                if (pass < 0)
                {
                    missing++;
                    continue;
                }
                _buffer.DrawRenderer(renderer, material, i, pass);
                draws++;
            }
            return draws;
        }

        private static int SubmeshCount(Renderer renderer)
        {
            Mesh mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : null;
            if (mesh == null)
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                mesh = filter != null ? filter.sharedMesh : null;
            }
            return mesh != null ? mesh.subMeshCount : 1;
        }

        // a profile's diffuse mean free path and albedo per channel as Burley's shape distances d = l / s(A) (mm), w how far the
        // kernel reaches (12 d of the widest channel)
        private static Vector4 BurleyProfile(double[] radius, double[] albedo)
        {
            var d = new float[3];
            for (int c = 0; c < 3; c++)
            {
                double a = Math.Max(0.0, Math.Min(1.0, albedo[c]));
                double s = 1.9 - a + 3.5 * (a - 0.8) * (a - 0.8);
                d[c] = (float)Math.Max(radius[c] / Math.Max(s, 0.1), 1e-3);
            }
            return new Vector4(d[0], d[1], d[2], 12f * Mathf.Max(d[0], Mathf.Max(d[1], d[2])));
        }

        // a tissue's own profile from the rule packs (docs/skin/黏膜.md), else skin's
        private Vector4 TissueProfile(string name, Vector4 skin)
        {
            if (MaterialHooks.Engine?.Rules == null || !MaterialHooks.Engine.Rules.Subsurface.TryGetValue(name, out SubsurfaceProfileModel model) ||
                model?.Radius == null || model.Radius.Count < 3 || model.Color == null || model.Color.Count < 3)
            {
                _log.LogInfo("Skin: profile " + name + ": none in the rule packs, skin's");
                return skin;
            }
            Vector4 profile = BurleyProfile(new[] { model.Radius[0], model.Radius[1], model.Radius[2] }, new[] { model.Color[0], model.Color[1], model.Color[2] });
            _log.LogInfo("Skin: profile " + name + " from the rule packs: mean free path " + model.Radius[0] + " / " + model.Radius[1] + " / " +
                         model.Radius[2] + " mm, albedo " + model.Color[0] + " / " + model.Color[1] + " / " + model.Color[2] + " -> d " +
                         profile.x.ToString("0.000") + " / " + profile.y.ToString("0.000") + " / " + profile.z.ToString("0.000") + " mm");
            return profile;
        }

        // skin.default from the rule set (the rule packs' profiles.subsurface), as Burley's shape distances
        private void UpdateProfile()
        {
            string key = MaterialHooks.Engine != null ? MaterialHooks.Engine.CacheKey : "";
            if (key == _profileKey && _profile.w > 0f)
                return;
            _profileKey = key;
            double[] radius = DefaultRadius, albedo = DefaultAlbedo;
            string source = "built-in values";
            SubsurfaceProfileModel model = null;
            if (MaterialHooks.Engine?.Rules != null && MaterialHooks.Engine.Rules.Subsurface.TryGetValue("skin.default", out model) && model?.Radius != null && model.Radius.Count >= 3)
            {
                radius = new[] { model.Radius[0], model.Radius[1], model.Radius[2] };
                if (model.Color != null && model.Color.Count >= 3)
                    albedo = new[] { model.Color[0], model.Color[1], model.Color[2] };
                source = "rule packs";
            }
            _profile = BurleyProfile(radius, albedo);
            float[] d = { _profile.x, _profile.y, _profile.z };
            _meanFreePath = new Vector3((float)radius[0], (float)radius[1], (float)radius[2]);
            _profileLips = TissueProfile("skin.lips", _profile);
            _profileMucosa = TissueProfile("skin.mucosa", _profile);
            _deep = Vector4.zero;
            _deepWeight = Vector3.zero;
            SkinDeepModel deepModel = model?.Deep;
            if (deepModel?.Distance != null && deepModel.Distance.Count >= 3 && deepModel.Weight != null && deepModel.Weight.Count >= 3)
            {
                _deep = new Vector4((float)deepModel.Distance[0], (float)deepModel.Distance[1], (float)deepModel.Distance[2], 1f);
                _deepWeight = new Vector3((float)deepModel.Weight[0], (float)deepModel.Weight[1], (float)deepModel.Weight[2]);
                _log.LogInfo("Skin: deep tissue component d " + _deep.x + " / " + _deep.y + " / " + _deep.z + " mm, weight " + _deepWeight.x + " / " +
                             _deepWeight.y + " / " + _deepWeight.z);
            }

            // the light through thin skin, slab diffusion (RtShaders.hlsl SkinSlabThrough): the reduced extinction sigma_t' from
            // the profile's measured coefficients (else skin1's scattering albedo with this mean free path); the first scattering
            // at z0 = 1 / sigma_t', the extrapolated boundary zb = 2 A D (D = 1 / (3 sigma_t'), A from the index of refraction:
            // the diffuse Fresnel reflectance's fit as in Jensen et al. 2001)
            bool measured = model?.Absorption != null && model.Absorption.Count >= 3 && model.Scattering != null && model.Scattering.Count >= 3;
            double eta = model?.Ior ?? 1.4;
            double fdr = -1.440 / (eta * eta) + 0.710 / eta + 0.668 + 0.0636 * eta;
            double boundary = (1.0 + fdr) / (1.0 - fdr);
            var z0 = new float[3];
            var zb = new float[3];
            var mfp = new float[3];
            for (int c = 0; c < 3; c++)
            {
                double sigmaT, transport;
                if (measured)
                {
                    double sa = Math.Max(model.Absorption[c], 1e-6), ss = Math.Max(model.Scattering[c], 0.0);
                    sigmaT = sa + ss;
                    transport = Math.Sqrt(3.0 * sa * sigmaT);
                }
                else
                {
                    transport = 1.0 / Math.Max(radius[c], 1e-3);
                    sigmaT = transport / Math.Sqrt(3.0 * (1.0 - SkinOneAlbedo[c]));
                }
                z0[c] = (float)(1.0 / sigmaT);
                zb[c] = (float)(2.0 * boundary / (3.0 * sigmaT));
                mfp[c] = (float)(1.0 / transport);
            }
            _slabZ0 = new Vector3(z0[0], z0[1], z0[2]);
            _slabZb = new Vector3(zb[0], zb[1], zb[2]);
            _meanFreePath = new Vector3(mfp[0], mfp[1], mfp[2]);
            _log.LogInfo("Skin: light through thin skin, slab diffusion" + (measured ? " (measured coefficients)" : " (skin1's albedo)") +
                         ": mean free path " + mfp[0].ToString("0.00") + " / " + mfp[1].ToString("0.00") + " / " + mfp[2].ToString("0.00") +
                         " mm, z0 " + z0[0].ToString("0.00") + " / " + z0[1].ToString("0.00") + " / " + z0[2].ToString("0.00") +
                         " mm, zb " + zb[0].ToString("0.00") + " / " + zb[1].ToString("0.00") + " / " + zb[2].ToString("0.00") + " mm");
            _log.LogInfo("Skin: profile skin.default from " + source + ": mean free path " + radius[0] + " / " + radius[1] + " / " + radius[2] +
                         " mm, albedo " + albedo[0] + " / " + albedo[1] + " / " + albedo[2] + " -> d " + d[0].ToString("0.000") + " / " +
                         d[1].ToString("0.000") + " / " + d[2].ToString("0.000") + " mm");
        }

        // milestone 2: the bridge traces the light through thin skin with the profile's diffuse mean free path (the light
        // through t mm of skin: e^(-t / mean free path), RtShaders.hlsl); its texture to the shaders
        // the debug view the shaders get: 23 (the light around's way through, RtShaders.hlsl) is shown as 4 shows the light through
        private float[] _tissueOptics; // the lips' then the mucosa's slab optics: mfp, z0, zb (mm), w 1 when measured (UpdateTransmission)

        private int ShaderDebugView => DebugView.Value == 23 || DebugView.Value == 27 || DebugView.Value == 28 ? 4 : DebugView.Value >= 24 && DebugView.Value <= 26 ? 0 : DebugView.Value;

        private void UpdateTransmission(bool on)
        {
            // 2026-11-11: the measured coefficients as they are, not times [Skin] Scattering distance scale. That scale is a look
            // for the light spreading under the surface; times 3 (look 1) the light went through a 5 cm forearm as through 1.7 cm,
            // whole hands and arms glowing (the hand far too see-through, once the body was back in the rays)
            float scale = ScaleEff;
            Vector3 mfp = _meanFreePath.x > 0f ? _meanFreePath : new Vector3((float)DefaultRadius[0], (float)DefaultRadius[1], (float)DefaultRadius[2]);
            Native.RTB_SetSkinTransmission(on && scale > 0f ? 1 : 0, mfp.x, mfp.y, mfp.z);
            // 2026-11-12: the lips' and the mucosa's own slab optics (TissueFlush.SlabOptics), where the pre-pass says the pixel is
            // that tissue (the labia minora with skin's optics glowed amber through the 2 mm floor)
            if (_tissueOptics == null)
            {
                _tissueOptics = new float[24];
                string[] names = { "skin.lips", "skin.mucosa" };
                for (int k = 0; k < 2; k++)
                {
                    bool got = TissueFlush.SlabOptics(names[k], _log, out Vector3 tMfp, out Vector3 tZ0, out Vector3 tZb);
                    if (!got)
                    {
                        tMfp = _meanFreePath;
                        tZ0 = _slabZ0;
                        tZb = _slabZb;
                    }
                    Vector3[] parts = { tMfp, tZ0, tZb };
                    for (int r = 0; r < 3; r++)
                    {
                        _tissueOptics[k * 12 + r * 4] = parts[r].x;
                        _tissueOptics[k * 12 + r * 4 + 1] = parts[r].y;
                        _tissueOptics[k * 12 + r * 4 + 2] = parts[r].z;
                        _tissueOptics[k * 12 + r * 4 + 3] = got ? 1f : 0f;
                    }
                }
            }
            Native.RTB_SetSkinTissues(_tissueOptics, _tissueOptics.Length);
            if (_slabZ0.x > 0f)
                Native.RTB_SetSkinSlab(_slabZ0.x, _slabZ0.y, _slabZ0.z, _slabZb.x, _slabZb.y, _slabZb.z,
                                       DebugView.Value >= 21 && DebugView.Value <= 28 ? DebugView.Value - 20f : 0f, // debug views 21 - 28
                                       // 2026-11-13: only the anime-plus crease series read it; 2026-11-17:
                                       // the photoreal style's too - the realistic style alone keeps v1's skin
                                       !(_realistic && !_photoreal) && CreaseBounce.Value ? 1f : 0f);
            IntPtr view = Native.RTB_GetSkinTransmissionView(out int width, out int height);
            if (!on || view == IntPtr.Zero || width <= 0 || height <= 0)
            {
                Shader.SetGlobalVector(TransSizeId, Vector4.zero);
                return;
            }
            if (view != _transView)
            {
                if (_transTexture != null && _transTexture.width == width && _transTexture.height == height)
                    _transTexture.UpdateExternalTexture(view);
                else
                {
                    if (_transTexture != null)
                        UnityEngine.Object.Destroy(_transTexture);
                    // the bridge's own memory (its ledger, skin): kept out of the probe's census of Unity textures
                    _transTexture = MemoryLedger.MarkShared(Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBAHalf, false, true, view));
                    _transTexture.name = "KKS RT light through thin skin";
                    _transTexture.filterMode = FilterMode.Point;
                }
                _transView = view;
                _log.LogInfo("Skin: the light through thin skin " + width + "x" + height + " handed to the unified shaders");
            }
            Shader.SetGlobalTexture(TransId, _transTexture);
            Shader.SetGlobalVector(TransSizeId, new Vector4(width, height, 1f, 0f));
        }

        // 2026-12-13: the traced subsurface scattering (SkinScatterRayGen): its profile to the bridge (the shape distances d, mm,
        // scaled as the screen-space spread's), its half-size texture to the unified shaders - as UpdateTransmission
        private void UpdateScatter(bool on)
        {
            float scale = ScaleEff;
            on = on && scale > 0f && _profile.w > 0f;
            Native.RTB_SetSkinScatter(on ? 1 : 0, _profile.x * scale, _profile.y * scale, _profile.z * scale);
            IntPtr view = Native.RTB_GetSkinScatterView(out int width, out int height);
            if (!on || view == IntPtr.Zero || width <= 0 || height <= 0)
            {
                _scatterOn = false;
                Shader.SetGlobalVector(ScatterSizeId, Vector4.zero);
                return;
            }
            if (view != _scatterView)
            {
                if (_scatterTexture != null && _scatterTexture.width == width && _scatterTexture.height == height)
                    _scatterTexture.UpdateExternalTexture(view);
                else
                {
                    if (_scatterTexture != null)
                        UnityEngine.Object.Destroy(_scatterTexture);
                    _scatterTexture = MemoryLedger.MarkShared(Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBAHalf, false, true, view));
                    _scatterTexture.name = "KKS RT light scattered under skin";
                    _scatterTexture.filterMode = FilterMode.Point;
                }
                _scatterView = view;
                _log.LogInfo("Skin: the traced subsurface scattering " + width + "x" + height + " handed to the unified shaders");
            }
            _scatterOn = true;
            Shader.SetGlobalTexture(ScatterId, _scatterTexture);
            Shader.SetGlobalVector(ScatterSizeId, new Vector4(width, height, 1f, 0f));
        }

        internal void Detach()
        {
            if (_camera != null && _buffer != null)
                _camera.RemoveCommandBuffer(CameraEvent.BeforeForwardOpaque, _buffer);
            _camera = null;
            _lastDraws = -1;
            // off: its textures given back. The temporaries Unity's pool frees itself once unused for a few frames; the
            // smoothness texture and the bridge's copy of it are given back here
            ReleaseSmoothness();
            MemoryLedger.Remove(LedgerModule, "pre-pass raw and irradiance");
            MemoryLedger.Remove(LedgerModule, "pre-pass around raw and spread");
            MemoryLedger.Remove(LedgerModule, "pre-pass around quarter");
            if (_loggedWidth != 0)
                _log.LogInfo("Skin: scattering pre-pass off, its textures given back");
            _loggedWidth = _loggedHeight = 0;
        }

        private int _loggedWidth, _loggedHeight, _loggedTier = -1;
        private bool _loggedAround, _loggedSmooth;
        internal const string LedgerModule = "skin"; // docs/显存与性能方案.md 2.1

        // the bridge's video memory tier (docs/显存与性能方案.md 2.1: 0 High, 1 Medium, 2 Low; [Performance] VRAM tier)
        internal static int VramTier() => Mathf.Clamp(RtBridgePlugin.VramTier, 0, 2);

        // the smoothness texture and the bridge's copy of it given back (off, or the Low tier)
        private void ReleaseSmoothness()
        {
            HandSmoothness(null);
            MemoryLedger.Remove(LedgerModule, "smoothness");
            if (_smoothness != null)
            {
                _smoothness.Release();
                UnityEngine.Object.Destroy(_smoothness);
                _smoothness = null;
                _log.LogInfo("Skin: the skin smoothness texture given back");
            }
        }

        // stage 2: the smoothness the skin shades with per pixel (R) and its distance from the camera (G), drawn by the irradiance
        // pre-pass (KKPSkinIrradiance.cginc) for the bridge's reflection rays (RTB_SetCharacterSmoothness): a render texture of
        // its own (the temporary ones have no native pointer), the camera's size; null where RGHalf cannot be drawn
        private RenderTexture _smoothness;
        private IntPtr _smoothnessHanded = IntPtr.Zero;
        private bool _smoothnessFailed;

        private RenderTexture SmoothnessTarget(int width, int height)
        {
            if (_smoothnessFailed || width <= 0 || height <= 0)
                return null;
            if (_smoothness != null && _smoothness.IsCreated() && _smoothness.width == width && _smoothness.height == height)
                return _smoothness;
            HandSmoothness(null); // the native side lets go of the old one first
            if (_smoothness != null)
            {
                _smoothness.Release();
                UnityEngine.Object.Destroy(_smoothness);
                _smoothness = null;
            }
            if (!SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf))
            {
                _smoothnessFailed = true;
                _log.LogWarning("Skin: ARGBHalf render textures not supported: the skin's reflections keep the material's smoothness");
                return null;
            }
            MemoryLedger.Remove(LedgerModule, "smoothness");
            // 2026-11-12: four channels - x the smoothness, y the distance, zw the tissue (lips / cleft skin, mucosa) for the light
            // through thin skin (RtShaders.hlsl)
            _smoothness = new RenderTexture(width, height, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear)
            {
                name = "KKS RT Bridge: skin smoothness",
                filterMode = FilterMode.Point,
                useMipMap = false,
                autoGenerateMips = false,
                hideFlags = HideFlags.HideAndDontSave
            };
            if (!_smoothness.Create())
            {
                _smoothnessFailed = true;
                UnityEngine.Object.Destroy(_smoothness);
                _smoothness = null;
                _log.LogWarning("Skin: the skin smoothness texture could not be created: the skin's reflections keep the material's smoothness");
                return null;
            }
            MemoryLedger.Set(LedgerModule, "smoothness", MemoryLedger.Bytes(_smoothness)); // the bridge's copy: its own ledger, skin
            return _smoothness;
        }

        // the areola's parts as they apply: each under the one switch
        private bool ReliefOn => AreolaEnhancement.Value && NippleRelief.Value;
        private bool PaintedLightOff => AreolaEnhancement.Value && NipplePaintedLight.Value;

        // hands the texture to the bridge (null: none), and tells the skin's shaders whether their reflections were traced with it
        private void HandSmoothness(RenderTexture texture)
        {
            IntPtr pointer = texture != null ? texture.GetNativeTexturePtr() : IntPtr.Zero;
            Shader.SetGlobalVector(SpecAAId, new Vector4(SpecAAEff ? 1f : 0f, ReliefOn ? 1f : 0f,
                PaintedLightOff ? 1f : 0f, pointer != IntPtr.Zero ? 1f : 0f));
            if (pointer == _smoothnessHanded)
                return;
            try
            {
                Native.RTB_SetCharacterSmoothness(pointer, texture != null ? texture.width : 0, texture != null ? texture.height : 0);
                _smoothnessHanded = pointer;
                if (pointer != IntPtr.Zero)
                    _log.LogInfo("Skin: the skin's smoothness handed to the reflection rays (" + texture.width + "x" + texture.height + ")");
            }
            catch (Exception e) // an older native DLL without the export
            {
                _smoothnessFailed = true;
                _smoothnessHanded = IntPtr.Zero;
                _log.LogWarning("Skin: the native bridge takes no skin smoothness (" + e.GetType().Name + "): the material's alone");
            }
        }
    }
    // 2026-11-12 (a studio scene of 33 characters, 2309 props, the skin's step 90 - 140 ms on some frames, a mean
    // of 14.5 ms; 2 characters cost 0.2 - 0.4 ms): the skin's CPU time a frame by section, its sums and maxima over the tally's
    // 30 s (SkinScattering.TallyCpu), and a slow frame's own sections. A section is the time since the previous mark
    internal static class SkinSections
    {
        private static readonly System.Diagnostics.Stopwatch Clock = System.Diagnostics.Stopwatch.StartNew();
        private static readonly Dictionary<string, double> FrameMs = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> SumMs = new Dictionary<string, double>();
        private static readonly Dictionary<string, double> MaxMs = new Dictionary<string, double>();
        private static readonly List<string> Keys = new List<string>();
        private static float _slowLoggedAt = -10f;

        internal static long Now => Clock.ElapsedTicks;

        // the time since `since` added to the section; returns now (the next section's start)
        internal static long Add(string name, long since)
        {
            long now = Clock.ElapsedTicks;
            double ms = (now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            FrameMs.TryGetValue(name, out double was);
            FrameMs[name] = was + ms;
            return now;
        }

        // the frame's sections into the sums; a frame over slowMs: its sections (at most once in 5 s), else null
        internal static string EndFrame(double frameMs, double slowMs)
        {
            string slow = null;
            if (frameMs > slowMs && Time.unscaledTime - _slowLoggedAt > 5f && FrameMs.Count > 0)
            {
                _slowLoggedAt = Time.unscaledTime;
                slow = string.Join(", ", FrameMs.OrderByDescending(p => p.Value).Take(10).Select(p => p.Key + " " + p.Value.ToString("0.0")).ToArray());
            }
            Keys.Clear();
            Keys.AddRange(FrameMs.Keys);
            foreach (string k in Keys)
            {
                double ms = FrameMs[k];
                SumMs.TryGetValue(k, out double sum);
                SumMs[k] = sum + ms;
                MaxMs.TryGetValue(k, out double max);
                MaxMs[k] = Math.Max(max, ms);
            }
            FrameMs.Clear();
            return slow;
        }

        // mean / max ms a frame per section (the largest means first), and cleared
        internal static string Report(int frames)
        {
            string text = string.Join(", ", SumMs.OrderByDescending(p => p.Value).Take(14).Select(p => p.Key + " " +
                (p.Value / Math.Max(frames, 1)).ToString("0.00") + " / " + (MaxMs.TryGetValue(p.Key, out double m) ? m : 0.0).ToString("0.0")).ToArray());
            SumMs.Clear();
            MaxMs.Clear();
            return text.Length > 0 ? text + " (mean / max ms)" : "-";
        }
    }
}
