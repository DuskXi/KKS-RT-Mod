// KKS RT Bridge 0.11: the hooks as the rest of the bridge calls them. Each runs the material system and, should it fail
// (a bug, a plugin's stage throwing, the system not started), logs it once and answers as 0.10.29 did (LegacyMaterialTables),
// so a map or a character never fails to load because of it.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRTBridge.Legacy;
using UnityEngine;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        private static readonly HashSet<string> FailedOnce = new HashSet<string>();
        internal static int Failures;

        private static void Failed(string what, Exception e)
        {
            Failures++;
            if (FailedOnce.Add(what + "|" + e.GetType().Name + "|" + e.Message))
                (Log ?? BepInEx.Logging.Logger.CreateLogSource("KKS RT Bridge")).LogError("Materials: " + what + " failed, answered as 0.10.29 did: " + e);
        }

        private static string MainTexName(Material m) =>
            m != null && m.HasProperty("_MainTex") && m.GetTexture("_MainTex") != null ? m.GetTexture("_MainTex").name : "";

        internal static MapOptic MapOptics(Material material, string rendererName)
        {
            if (Engine != null)
                try
                {
                    return MapOpticsRules(material, rendererName);
                }
                catch (Exception e)
                {
                    Failed("map optics of '" + material.name + "'", e);
                }
            LegacyMaterialTables.Optic o = LegacyMaterialTables.FindOptic(material.name, MainTexName(material), rendererName, out string key, out string where);
            return o == null ? null : new MapOptic
            {
                Name = o.Name, Key = key, Where = where, Smoothness = o.Smoothness, Metallic = o.Metallic, Transmission = o.Transmission, Coat = o.Coat,
                CoatSmoothness = o.CoatSmoothness, Sheen = o.Sheen, SheenRoughness = o.SheenRoughness,
            };
        }

        internal static AtlasPart[] AtlasPartsFor(Material material)
        {
            if (material == null)
                return null;
            if (Engine != null)
                try
                {
                    return AtlasPartsRules(material);
                }
                catch (Exception e)
                {
                    Failed("atlas regions of '" + material.name + "'", e);
                }
            LegacyMaterialTables.OpticPart[] old = LegacyMaterialTables.PartsFor(MainTexName(material));
            if (old == null)
                return null;
            var parts = new AtlasPart[old.Length];
            for (int i = 0; i < old.Length; i++)
            {
                parts[i] = new AtlasPart { Name = old[i].Name };
                Array.Copy(old[i].Values, parts[i].Values, 12);
            }
            return parts;
        }

        internal static bool UnifiedTarget(string shader, out string target)
        {
            if (Engine != null)
                try
                {
                    return UnifiedTargetRules(shader, out target);
                }
                catch (Exception e)
                {
                    Failed("shader family of " + shader, e);
                }
            return LegacyMaterialTables.Mapping.TryGetValue(shader, out target);
        }

        internal static bool PbrTarget(string shader, out string target)
        {
            if (Engine != null)
                try
                {
                    return PbrTargetRules(shader, out target);
                }
                catch (Exception e)
                {
                    Failed("PBR shader family of " + shader, e);
                }
            return LegacyMaterialTables.PbrMapping.TryGetValue(shader, out target);
        }

        /// <summary>0.10.59: the properties a shader family entry carries over at the switch (its copy map: the new shader's
        /// property to the original's), character or PBR use; null when none. queue: its render queue after the switch (0:
        /// the material's own).</summary>
        internal static Dictionary<string, string> ShaderCopies(string shader, out int queue, out Dictionary<string, double> values)
        {
            queue = 0;
            values = null;
            if (Engine == null)
                return null;
            try
            {
                Engine.EnsureBuilt();
                ShaderEntryModel e = Engine.Rules.ShaderFor(ShaderUse.Character, shader) ?? Engine.Rules.ShaderFor(ShaderUse.Pbr, shader);
                if (e == null)
                    return null;
                queue = e.Queue;
                values = e.Values != null && e.Values.Count > 0 ? e.Values : null;
                return e.Copy != null && e.Copy.Count > 0 ? e.Copy : null;
            }
            catch (Exception ex)
            {
                Failed("copied properties of " + shader, ex);
                return null;
            }
        }

        internal static bool EyeTarget(string shader, bool sclera, out string target)
        {
            if (Engine != null)
                try
                {
                    return EyeTargetRules(shader, sclera, out target);
                }
                catch (Exception e)
                {
                    Failed("eye shader of " + shader, e);
                }
            return LegacyMaterialTables.EyeTarget(shader, sclera, out target);
        }

        // 0.10.35: a face overlay's shader (eyelines, eyebrows) -> the rules' face-overlay entry; none before the rules (0.10.29's
        // tables left the overlays on the card's shader)
        internal static bool OverlayTarget(string shader, out string target)
        {
            target = null;
            if (Engine != null)
                try
                {
                    Engine.EnsureBuilt();
                    ShaderEntryModel e = Engine.Rules.ShaderFor(ShaderUse.FaceOverlay, shader);
                    target = e?.To;
                    return e != null;
                }
                catch (Exception e)
                {
                    Failed("face overlay shader of " + shader, e);
                }
            return false;
        }

        /// <summary>0.10.59: how see-through the material is, for the rules (asset.seeThrough: of its main texture's covered
        /// area, the share only partly covering; null: not measured). Set before CharacterClass decides the class.</summary>
        internal static void SetSeeThrough(Material material, float? seeThrough)
        {
            if (Engine == null || material == null)
                return;
            try
            {
                SetNumber(Engine.EntryFor(material, true), "asset.seeThrough", seeThrough);
            }
            catch (Exception e)
            {
                Failed("see-through share of '" + material.name + "'", e);
            }
        }

        internal static int CharacterClass(Material material, string target, bool face, bool skin, bool overlay, string originalShader,
                                           bool pbr, bool pbrMetalMap, float pbrMetallic, float pbrSmoothness)
        {
            if (Engine != null)
                try
                {
                    return CharacterClassRules(material, target, face, skin, overlay, originalShader, pbr, pbrMetalMap, pbrMetallic, pbrSmoothness);
                }
                catch (Exception e)
                {
                    Failed("class of '" + material.name + "'", e);
                }
            bool ramp = material.HasProperty("_AnotherRampFull") && material.GetFloat("_AnotherRampFull") > 0.5f;
            bool hair = pbr && (originalShader ?? "").IndexOf("Hair", StringComparison.OrdinalIgnoreCase) >= 0;
            return LegacyMaterialTables.ClassFor(material.name, target, face, skin, ramp, pbr, hair, pbrMetalMap, pbrMetallic, pbrSmoothness);
        }

        internal static void CharacterSurface(Material material, int cls, bool physical, out float smoothness, out float metallic)
        {
            if (Engine != null)
                try
                {
                    CharacterSurfaceRules(material, cls, physical, out smoothness, out metallic);
                    return;
                }
                catch (Exception e)
                {
                    Failed("surface of '" + material.name + "'", e);
                }
            LegacyMaterialTables.CharacterSurface(cls, physical, LegacySurfaceInputs(material), out smoothness, out metallic);
        }

        internal static LegacyMaterialTables.SurfaceInputs LegacySurfaceInputs(Material material)
        {
            var m = new LegacyMaterialTables.SurfaceInputs();
            double? v;
            m.HasPbr = material.HasProperty("_KKSU_Pbr") && material.GetFloat("_KKSU_Pbr") > 0.5f && material.HasProperty("_KKSU_PbrMetal");
            m.PbrMetal = (v = UnityFacts.ReadProperty(material, "_KKSU_PbrMetal")).HasValue ? (float)v.Value : 0f;
            m.HasPbrSmooth = (v = UnityFacts.ReadProperty(material, "_KKSU_PbrSmooth")).HasValue;
            m.PbrSmooth = v.HasValue ? (float)v.Value : 0f;
            m.MetalMapHasMetal = () => LineMaskHasMetal(material.GetTexture("_KKSU_MetalMap"));
            m.HasUseKKMetal = (v = UnityFacts.ReadProperty(material, "_UseKKMetal")).HasValue;
            m.UseKKMetal = v.HasValue ? (float)v.Value : 0f;
            m.HasReflectiveBlend = (v = UnityFacts.ReadProperty(material, "_ReflectiveBlend")).HasValue;
            m.ReflectiveBlend = v.HasValue ? (float)v.Value : 0f;
            m.HasAnotherRampFull = (v = UnityFacts.ReadProperty(material, "_AnotherRampFull")).HasValue;
            m.AnotherRampFull = v.HasValue ? (float)v.Value : 0f;
            m.HasLineMask = material.HasProperty("_LineMask");
            m.LineMaskHasMetal = () => LineMaskHasMetal(material.GetTexture("_LineMask"));
            m.HasReflective = (v = UnityFacts.ReadProperty(material, "_Reflective")).HasValue;
            m.Reflective = v.HasValue ? (float)v.Value : 0f;
            return m;
        }
    }
}
