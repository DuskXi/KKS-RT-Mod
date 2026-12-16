// KKS RT Bridge 0.11: the resolution stages that are code, not rules: they read what a material's own properties and
// textures say (a PBR card's metallic / smoothness, Koikatsu's metal mask, Vanilla Plus' reflection) at the asset layer.
// Each has an id; a plugin registering a stage with the same id replaces it. No Unity types here (the offline test
// tools\materials\KKSRT.Tool compiles this file): the texture probe comes in through TextureHasMetal.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;

namespace KKSRTBridge
{
    internal static class BuiltinStages
    {
        /// <summary>Does the texture in this material property have metal (the line mask's / metallic map's red above 0.1
        /// anywhere)? Set by the host (RtBridgePlugin.LineMaskHasMetal: read once per texture from a small GPU copy).</summary>
        internal static Func<MaterialFacts, string, bool> TextureHasMetal = (facts, property) => false;

        internal static IEnumerable<IMaterialStage> All()
        {
            yield return new MaterialPropertyStage();
            yield return new ClassSlotStage();
            yield return new CharacterAssetStage();
            yield return new MapAssetStage();
        }
    }

    /// <summary>The class the material carries (_KKSU_Class, written by the bridge from the rules, or changed since by someone
    /// else, e.g. Material Editor) is the one its surface is resolved with.</summary>
    internal sealed class ClassSlotStage : IMaterialStage
    {
        public string Id => "kksrt.character-class-slot";
        public int Order => 60;
        public bool AppliesTo(MaterialFacts facts) => facts.Number("classSlot").HasValue;

        public void Resolve(MaterialFacts facts, IResolveContext context)
        {
            int slot = (int)facts.Number("classSlot").Value;
            if (slot < 0 || slot >= Params.Classes.Length)
                return;
            string name = Params.Classes[slot];
            if (context.TryGet(Params.Class, out ParamValue now) && now.Text == name)
                return;
            context.Set(Params.Class, ParamValue.OfText(name, ParamType.Enum), Layer.Material, "_KKSU_Class on the material");
        }
    }

    /// <summary>What a character material itself says about its surface for the rays (0.9.45 / 0.9.46, unchanged): a PBR card's
    /// metallic and smoothness (or its metallic map: metal where the map has any), Koikatsu's metal mask (a sheen) and Vanilla
    /// Plus' reflection (a metal as strong as its blend). Over the class's default (rules: character-surface).</summary>
    internal sealed class CharacterAssetStage : IMaterialStage
    {
        public string Id => "kksrt.character-asset";
        public int Order => 200;
        public bool AppliesTo(MaterialFacts facts) => facts.Text(MaterialFacts.Kind) == "character";

        private static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;
        private static float Max(float a, float b) => a > b ? a : b;
        private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;

        private static void Smoothness(IResolveContext c, float smoothness, string note) =>
            c.Set(Params.Roughness, ParamValue.Number(1.0 - smoothness), Layer.Asset, note);

        public void Resolve(MaterialFacts facts, IResolveContext c)
        {
            // the class's smoothness as the rules gave it (what the asset readings below build on)
            float smoothness = (float)(1.0 - c.Number(Params.Roughness, 1.0));
            double? pbr = c.Property("_KKSU_Pbr"), pbrMetal = c.Property("_KKSU_PbrMetal");
            if (pbr.HasValue && (float)pbr.Value > 0.5f && pbrMetal.HasValue)
            {
                float metal = (float)pbrMetal.Value;
                if (metal < 0f)
                {
                    c.Property("texid:_KKSU_MetalMap");
                    bool any = BuiltinStages.TextureHasMetal(facts, "_KKSU_MetalMap");
                    Smoothness(c, 0.6f, "PBR card with a metallic map");
                    c.Set(Params.Metallic, ParamValue.Number(any ? 1f : 0f), Layer.Asset, any ? "its metallic map has metal" : "its metallic map has no metal");
                }
                else
                {
                    double? s = c.Property("_KKSU_PbrSmooth");
                    if (s.HasValue)
                        Smoothness(c, (float)s.Value, "PBR card's smoothness");
                    c.Set(Params.Metallic, ParamValue.Number(metal), Layer.Asset, "PBR card's metallic");
                }
                return;
            }
            double? useKKMetal = c.Property("_UseKKMetal");
            if (!useKKMetal.HasValue)
                return;
            bool kkMetal = (float)useKKMetal.Value > 0.5f;
            double? blendProp = c.Property("_ReflectiveBlend");
            float blend = blendProp.HasValue ? (float)blendProp.Value : 0f;
            double? rampFull = c.Property("_AnotherRampFull");
            bool whole = rampFull.HasValue && (float)rampFull.Value > 0.5f;
            bool mapped = whole;
            if (!mapped && c.Property("texid:_LineMask").HasValue)
                mapped = BuiltinStages.TextureHasMetal(facts, "_LineMask");
            if (mapped && !kkMetal && blend > 0.01f)
            {
                double? reflective = c.Property("_Reflective");
                Smoothness(c, Max(smoothness, Clamp(reflective.HasValue ? (float)reflective.Value : 0.75f, 0.4f, 0.95f)), "Vanilla Plus reflection");
                c.Set(Params.Metallic, ParamValue.Number(Clamp01(blend)), Layer.Asset, "Vanilla Plus reflection blend");
            }
            else if (mapped && kkMetal && smoothness < 0.7f)
            {
                Smoothness(c, 0.7f, "Koikatsu metal mask (a sheen)");
                c.Set(Params.Metallic, ParamValue.Number(0f), Layer.Asset, "Koikatsu metal mask (a dielectric sheen)");
            }
        }
    }

    /// <summary>What a map material's own Standard values say (as the rays read them: RtBridgePlugin.SendRoomSurface), for the
    /// inspector. Bare metal (metallic 0.7 and up) is taken as meant; lower values were set by eye and count as 0.</summary>
    internal sealed class MapAssetStage : IMaterialStage
    {
        public string Id => "kksrt.map-asset";
        public int Order => 200;
        public bool AppliesTo(MaterialFacts facts) => facts.Text(MaterialFacts.Kind) == "map";

        public void Resolve(MaterialFacts facts, IResolveContext c)
        {
            double? gloss = c.Property("_Glossiness"), scale = c.Property("_GlossMapScale"), metal = c.Property("_Metallic");
            if (gloss.HasValue)
            {
                bool map = facts.HasKeyword("_METALLICGLOSSMAP") || facts.HasKeyword("_SPECGLOSSMAP");
                float smoothness = map && scale.HasValue ? (float)scale.Value * 0.75f : (float)gloss.Value;
                c.Set(Params.Roughness, ParamValue.Number(1.0 - smoothness), Layer.Asset, map ? "the map's gloss map scale" : "the map's _Glossiness");
            }
            if (metal.HasValue)
            {
                float m = (float)metal.Value;
                if (m >= 0.7f)
                    c.Set(Params.Metallic, ParamValue.Number(m), Layer.AssetExplicit, "the map's _Metallic (bare metal)");
                else
                    c.Set(Params.Metallic, ParamValue.Number(0.0), Layer.Asset, "the map's _Metallic " + m.ToString("0.00") + " (below 0.7: set by eye, taken as 0)");
            }
        }
    }
}
