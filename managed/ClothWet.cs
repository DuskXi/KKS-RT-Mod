// KKS RT Bridge, stage 2 (the main line, cloth-wet): how a cloth or hair material looks wet, from its wetting profile in the
// rule packs (profiles.wetting: wetTransparency, filmRoughness, an optional measured wetDarkening), handed to its shader as
// _KKSU_WetLook (KKSUClothWet.cginc reads it with the liquid line's wetness atlas). Called where the liquid sends the
// material's profile to its host (LiquidSystem.SendMaterials), so both read the same kksrt.wetting.
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class ClothWet
    {
        private static readonly int WetLookId = Shader.PropertyToID("_KKSU_WetLook");

        // x wetTransparency (0 none), y filmRoughness (perceptual; 0.05 unset), z measured wetDarkening (< 0: none, worked out
        // in the shader from the liquid's index: Lekner & Dorf 1988), w 1: a profile was found (0: the shader's defaults)
        internal static void Apply(Material material, WettingModel profile)
        {
            if (material == null || !material.HasProperty(WetLookId) && material.shader != null &&
                !material.shader.name.StartsWith("KKSUnified/", System.StringComparison.Ordinal))
                return;
            var look = profile == null
                ? new Vector4(0f, 0.05f, -1f, 0f)
                : new Vector4((float)(profile.WetTransparency ?? 0.0), (float)(profile.FilmRoughness ?? 0.05),
                              profile.WetDarkening.HasValue ? (float)profile.WetDarkening.Value : -1f, 1f);
            material.SetVector(WetLookId, look);
        }
    }
}
