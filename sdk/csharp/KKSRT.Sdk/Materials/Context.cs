// KKS RT Bridge SDK: interfaces reserved for later stages. They are part of the published API now so that plugins and
// rule packs can be written against them; the bridge stores and shows what they give, and has no effect from them yet.
//
//   * Skin: body regions and subsurface scattering profiles (stage 2, characters).
//   * Render context: the game's mode (main game, Free H, maker, CharaStudio, a dance / video capture) and quality hints,
//     so the renderer and plugins can trade speed for quality (stage: performance; studio and video modes).

using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials
{
    /// <summary>Body regions a skin material or a region mask can name (kksrt.bodyRegion). Only added to, never renamed.</summary>
    public static class BodyRegions
    {
        public static readonly string[] All =
        {
            "face", "lips", "eyelids", "nose", "ears", "neck", "body", "chest", "nipples", "back", "arms", "hands", "nails",
            "legs", "feet", "genitals",
        };
    }

    /// <summary>A subsurface scattering profile, as a rule pack defines it under profiles.subsurface.</summary>
    [Model(Doc = "A subsurface scattering profile: how far light travels under the surface, per colour.")]
    public sealed class SubsurfaceProfileModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("radius", Required = true, Doc = "Mean free path per channel, millimetres (Christensen-Burley). Skin about [3.7, 1.4, 1.1].")]
        public List<double> Radius;
        [Field("color", Doc = "Albedo of the scattering (linear RGB).")] public List<double> Color;
        [Field("ior", Min = 1, Doc = "Index of refraction of the surface.")] public double? Ior;
        [Field("anisotropy", Min = -1, Max = 1, Doc = "Forward (positive) or backward scattering.")] public double? Anisotropy;
        [Field("absorption", Doc = "Measured absorption coefficient sigma_a per channel, per millimetre (Jensen et al. 2001 skin1: [0.032, 0.17, 0.48]). " +
                                    "Optional: with scattering, the light through thin parts (slab diffusion); the mean free path is 1 / sqrt(3 sigma_a (sigma_a + sigma_s')).")]
        public List<double> Absorption;
        [Field("scattering", Doc = "Measured reduced scattering coefficient sigma_s' per channel, per millimetre (skin1: [0.74, 0.88, 1.01]). Optional, with absorption.")]
        public List<double> Scattering;
        [Field("blood", Doc = "The tissue's blood and how arousal changes it (hyperemia): its colour follows the change of its diffuse reflectance " +
                              "from haemoglobin absorption over the reduced scattering above (needs scattering). Absent: no change.")]
        public TissueBloodModel Blood;
        [Field("deep", Doc = "skin.default only: the light that goes through the dermis into the tissue beneath (subcutaneous fat) and spreads " +
                             "there centimetres wide before it comes back out, reddened by the blood it passed twice - a second, wide " +
                            "component of the diffusion profile beside the skin's own. Absent: the skin's profile alone.")]
        public SkinDeepModel Deep;
        [Field("realColour", Doc = "skin.default only: the measured gamut of real skin the characters' drawn skin colour is brought into - its " +
                                   "lightness and hue kept, its chroma raised to real skin's at that lightness. Absent: the drawn colour as it is.")]
        public SkinColourModel RealColour;
        [Field("doc", Doc = "What it is for.")] public string Doc;

        public string Name; // the key it was defined under
    }

    /// <summary>The deep tissue's share of the skin's diffusion (profiles.subsurface.skin.default.deep).</summary>
    [Model(Doc = "The deep component of skin's diffusion profile: what of the diffusely remitted light per channel came up from the tissue " +
                 "under the dermis (weight), and how far it spread there (Christensen-Burley shape distance d per channel). The profile is " +
                 "(1 - weight) x the skin's own + weight x this one, per channel.")]
    public sealed class SkinDeepModel : DataModel
    {
        [Field("distance", Doc = "Burley shape distance d per channel, millimetres (90 % of the energy within about 6 d).")] public List<double> Distance;
        [Field("weight", Doc = "Its share of the remitted light per channel, 0..1.")] public List<double> Weight;
    }

    /// <summary>The gamut of real skin colour (profiles.subsurface.skin.default.realColour).</summary>
    [Model(Doc = "Real skin's colour gamut in CIELAB (D65): the chroma it has at a given lightness, and the hues that count as human skin. A " +
                 "character's drawn skin colour (its body's or face's texture, the median of its texels) keeps its lightness, and its hue " +
                 "within the skin's (hueSkin); where its chroma is below the table's at that lightness it is raised to it, faded out for " +
                 "hues outside the range (a blue or green fantasy skin stays as drawn).")]
    public sealed class SkinColourModel : DataModel
    {
        [Field("lightness", Doc = "CIELAB L* of the table's points, rising.")] public List<double> Lightness;
        [Field("chroma", Doc = "Real skin's chroma C*ab at each of those lightnesses.")] public List<double> Chroma;
        [Field("lightnessRealistic", Doc = "The lightness points of the table the realistic styles keep while their look is frozen; absent: lightness.")] public List<double> LightnessRealistic;
        [Field("chromaRealistic", Doc = "The chroma at each of lightnessRealistic.")] public List<double> ChromaRealistic;
        [Field("lightnessEastAsian", Doc = "The lightness points of East Asian skin's table (the anime style's option); absent: lightness.")] public List<double> LightnessEastAsian;
        [Field("chromaEastAsian", Doc = "The chroma at each of lightnessEastAsian.")] public List<double> ChromaEastAsian;
        [Field("hueSkinEastAsian", Doc = "[from, to]: hueSkin for East Asian skin; absent: hueSkin.")] public List<double> HueSkinEastAsian;
        [Field("hue", Doc = "[from, to]: the hue angles h_ab (degrees) that count as human skin.")] public List<double> Hue;
        [Field("hueSkin", Doc = "[from, to]: the hue angles the skin of a person's body sites has on average; a hue that counts as human skin " +
                                "is brought into it. Absent: the drawn hue is kept.")] public List<double> HueSkin;
        [Field("fade", Min = 0, Doc = "Degrees outside that range over which the change fades out.")] public double? Fade;
        [Field("strength", Min = 0, Max = 1, Doc = "How far towards the table (1 all the way).")] public double? Strength;
    }

    /// <summary>A tissue's blood at rest and at full arousal (profiles.subsurface.*.blood).</summary>
    [Model(Doc = "A tissue's blood: its volume fraction and oxygen saturation at rest and at full arousal, and how fast it changes " +
                 "between them. The tissue's colour is taken as drawn at rest and scaled by the ratio of its diffuse reflectance " +
                 "(Jensen et al. 2001's dipole) with the aroused blood to that with the resting blood, per channel (650 / 550 / 450 nm).")]
    public sealed class TissueBloodModel : DataModel
    {
        [Field("volume", Min = 0, Max = 1, Doc = "Blood volume fraction at rest (0.018: 1.8 %).")] public double? Volume;
        [Field("saturation", Min = 0, Max = 1, Doc = "Oxygen saturation of that blood at rest (0..1).")] public double? Saturation;
        [Field("arousedVolume", Min = 0, Max = 1, Doc = "Blood volume fraction at full arousal (vasocongestion).")] public double? ArousedVolume;
        [Field("arousedSaturation", Min = 0, Max = 1, Doc = "Oxygen saturation at full arousal (faster flow can raise it, pooling lower it).")] public double? ArousedSaturation;
        [Field("rise", Min = 0, Doc = "Time constant of the build-up, seconds (first order).")] public double? Rise;
        [Field("fall", Min = 0, Doc = "Time constant of the resolution once arousal drops, seconds (first order).")] public double? Fall;
    }

    /// <summary>Supplies subsurface profiles from code (a plugin with measured skin data). Rule packs supply them as data.</summary>
    public interface ISkinProfileProvider
    {
        string Id { get; }
        IEnumerable<SubsurfaceProfileModel> Profiles();
    }

    /// <summary>Supplies a character's body region mask (later: painted masks per body texture).</summary>
    public interface IBodyRegionProvider
    {
        string Id { get; }
        /// <summary>The mask texture's name for a body / face material, or null. Channels: see the specification.</summary>
        string RegionMaskFor(MaterialFacts facts);
    }

    public enum GameMode
    {
        [DataName("unknown")] Unknown,
        [DataName("title")] Title,
        [DataName("main")] MainGame,
        [DataName("freeh")] FreeH,
        [DataName("maker")] Maker,
        [DataName("studio")] Studio,
        [DataName("video")] Video,
    }

    public enum RenderQuality
    {
        [DataName("interactive")] Interactive, // play: frame time first
        [DataName("capture")] Capture,         // screenshots, video frames: quality first, frame time second
        [DataName("offline")] Offline,         // rendering a sequence frame by frame: as many samples as it takes
    }

    public sealed class RenderContext
    {
        public GameMode Mode = GameMode.Unknown;
        public RenderQuality Quality = RenderQuality.Interactive;
        /// <summary>Video / dance capture: the frame rate the frames are for (0 = real time).</summary>
        public float CaptureFps;
        /// <summary>Studio: the scene file loaded, if any.</summary>
        public string Scene;

        public override string ToString() =>
            "mode " + Mode + ", quality " + Quality + (CaptureFps > 0 ? ", capture " + CaptureFps + " fps" : "") + (Scene != null ? ", scene " + Scene : "");
    }

    public interface IRenderModeListener
    {
        void OnRenderContextChanged(RenderContext context);
    }
}
