// KKS RT Bridge 0.11: the Unity-free half of MaterialHooks: turning a resolved material description into the values the
// bridge used before the material system (an Optic, the atlas regions' floats, a class slot, a smoothness / metallic pair).
// The offline test (tools\materials\KKSRT.Tool) compiles this file, so it checks the very code the game runs.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using KKSRTBridge.Legacy;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        // the value from the overriding layers (the player's force, the material's own, the rules' set), or null
        private static Contribution Override(ResolvedMaterial r, string param)
        {
            Contribution best = null;
            foreach (int layer in new[] { Layer.Set, Layer.Material, Layer.Force })
            {
                Contribution c = r.At(param, layer);
                if (c != null)
                    best = c;
            }
            return best;
        }

        private static float MaxChannel(ParamValue v)
        {
            double m = 0;
            foreach (double n in v.Numbers)
                m = Math.Max(m, n);
            return (float)m;
        }

        internal sealed class MapOptic
        {
            internal string Name, Key, Where;
            internal float Smoothness, Metallic = -1f, Transmission, Coat, CoatSmoothness, Sheen, SheenRoughness;
            // 2026-11-11 the realistic style: the measured albedo range (linear luminance) and relief (mm); -1 not given. Not in
            // Same (the comparison against the 0.10.29 tables) or ToString (the parity log)
            internal float AlbedoMin = -1f, AlbedoMax = -1f, Relief = -1f;
            // a rule that gives only the measured data (no roughness, metallic, ...): the material keeps its own optics in
            // both styles (as an unknown one), the realistic style takes the measured data
            internal bool MeasuredOnly;

            internal bool Same(LegacyMaterialTables.Optic o, string key, string where) =>
                o != null && Name == o.Name && Key == key && Where == where && Smoothness == o.Smoothness && Metallic == o.Metallic &&
                Transmission == o.Transmission && Coat == o.Coat && CoatSmoothness == o.CoatSmoothness && Sheen == o.Sheen && SheenRoughness == o.SheenRoughness;

            public override string ToString() =>
                Name + " s" + Smoothness.ToString("R") + " m" + Metallic.ToString("R") + " t" + Transmission.ToString("R") + " coat " + Coat.ToString("R") + "/" +
                CoatSmoothness.ToString("R") + " sheen " + Sheen.ToString("R") + "/" + SheenRoughness.ToString("R") + " by '" + Key + "' in " + Where;
        }

        /// <summary>The overriding values as the Optic table gave them (null: the material keeps its own). ownSmoothness: its
        /// _Glossiness, for a rule that sets no roughness.</summary>
        private const string MapOpticsGroup = "map-optics"; // rules\kksrt-default\map-optics.yaml: what a map material is

        internal static MapOptic ToMapOptic(ResolvedMaterial r, string materialName, float ownSmoothness)
        {
            Contribution rough = Override(r, Params.Roughness), metal = Override(r, Params.Metallic), trans = Override(r, Params.Transmission),
                         diffuse = Override(r, Params.DiffuseTransmission), coat = Override(r, Params.Clearcoat), coatRough = Override(r, Params.ClearcoatRoughness),
                         sheen = Override(r, Params.SheenColor), sheenRough = Override(r, Params.SheenRoughness);
            Contribution albedoMin = Override(r, Params.AlbedoMin), albedoMax = Override(r, Params.AlbedoMax), relief = Override(r, Params.Relief);
            bool optics = rough != null || metal != null || trans != null || diffuse != null || coat != null || sheen != null;
            if (!optics && albedoMin == null && albedoMax == null && relief == null)
                return null;
            var o = new MapOptic { MeasuredOnly = !optics };
            // the rule that decided (the one whose roughness won, else the first map rule that matched)
            string ruleId = rough?.RuleId ?? metal?.RuleId ?? trans?.RuleId ?? diffuse?.RuleId ?? albedoMin?.RuleId ?? albedoMax?.RuleId ?? relief?.RuleId;
            RuleHit hit = null;
            foreach (RuleHit h in r.Hits)
                if (h.RuleId == ruleId || (ruleId == null && hit == null))
                {
                    hit = h;
                    if (h.RuleId == ruleId)
                        break;
                }
            // 2026-11-12 (creator tools): what the material is, by the map-optics rule that matched it, even when a later rule set
            // its roughness (a creator edit, a player's force): the name decides more than the values (RtBridgePlugin.GlowLegit:
            // a lamp's glass whose smoothness was changed in the creator panel stopped being a light)
            foreach (RuleHit h in r.Hits)
                if (h.GroupId == MapOpticsGroup)
                {
                    hit = h;
                    break;
                }
            o.Name = hit?.Label ?? (rough?.Note ?? "material's own _KKSRT_ values");
            o.Key = hit?.MatchedKey ?? "";
            // as 0.9.72 said it: compared with the material's and the texture's names
            string source = hit?.MatchedSource != null ? (r.Facts.Text(hit.MatchedSource) ?? "").ToLowerInvariant() : "";
            o.Where = source == materialName.ToLowerInvariant() ? "the material" :
                      source == (r.Facts.Text(MaterialFacts.Texture) ?? "").ToLowerInvariant() ? "the texture" : "the renderer";
            if (rough != null)
                o.Smoothness = (float)(1.0 - rough.Value.X);
            else
                o.Smoothness = ownSmoothness;
            if (metal != null)
                o.Metallic = (float)metal.Value.X;
            float t = trans != null ? (float)trans.Value.X : 0f, d = diffuse != null ? (float)diffuse.Value.X : 0f;
            o.Transmission = t > d ? t : d;
            o.Coat = coat != null ? (float)coat.Value.X : 0f;
            o.CoatSmoothness = coatRough != null ? (float)(1.0 - coatRough.Value.X) : 0f;
            o.Sheen = sheen != null ? MaxChannel(sheen.Value) : 0f;
            o.SheenRoughness = sheenRough != null ? (float)sheenRough.Value.X : 0f;
            o.AlbedoMin = albedoMin != null ? (float)albedoMin.Value.X : -1f;
            o.AlbedoMax = albedoMax != null ? (float)albedoMax.Value.X : -1f;
            o.Relief = relief != null ? (float)relief.Value.X : -1f;
            return o;
        }

        internal sealed class AtlasPart
        {
            internal string Name;
            internal readonly float[] Values = new float[12];
        }

        private static readonly Dictionary<string, AtlasPart[]> PartsCache = new Dictionary<string, AtlasPart[]>(StringComparer.Ordinal);
        private static string _partsFingerprint;

        /// <summary>kksrt.atlasParts as the room shader and the rays read them (twelve floats a region, as OpticPart.Values).</summary>
        internal static AtlasPart[] Parts(ParamValue value, string rulesKey)
        {
            if (rulesKey != _partsFingerprint)
            {
                PartsCache.Clear();
                _partsFingerprint = rulesKey;
            }
            string key = value.Data.ToJson(false);
            if (PartsCache.TryGetValue(key, out AtlasPart[] cached))
                return cached;
            var list = new List<AtlasPart>();
            foreach (AtlasPartModel p in AtlasParts.Read(value.Data))
            {
                double size = p.Size ?? 1024.0;
                var part = new AtlasPart { Name = p.Label ?? "" };
                // as the room shader and the rays read them: uv rect (bottom-up), luminance range, blue-minus-red range, optics
                float x0 = (float)p.Rect[0], y0 = (float)p.Rect[1], x1 = (float)p.Rect[2], y1 = (float)p.Rect[3], s = (float)size;
                float[] v =
                {
                    x0 / s, 1f - y1 / s, x1 / s, 1f - y0 / s,
                    p.Luminance != null ? (float)p.Luminance[0] : -1f, p.Luminance != null ? (float)p.Luminance[1] : 2f,
                    p.BlueMinusRed != null ? (float)p.BlueMinusRed[0] : -2f, p.BlueMinusRed != null ? (float)p.BlueMinusRed[1] : 2f,
                    (float)(1.0 - p.Roughness), p.Metallic.HasValue ? (float)p.Metallic.Value : 0f, p.Transmission.HasValue ? (float)p.Transmission.Value : 0f,
                    p.BackRoughness.HasValue ? (float)(1.0 - p.BackRoughness.Value) : -1f,
                };
                Array.Copy(v, part.Values, 12);
                list.Add(part);
            }
            return PartsCache[key] = list.ToArray();
        }

        /// <summary>The class slot (KKSU_CLASS_*) of the resolved kksrt.class (cloth when none).</summary>
        internal static int ClassIndex(ResolvedMaterial r) => Math.Max(0, Array.IndexOf(Params.Classes, r.GetText(Params.Class) ?? "cloth"));

        /// <summary>The surface for the rays: smoothness = 1 - roughness (0 when none), metallic (0 when none).</summary>
        internal static void SurfaceOf(ResolvedMaterial r, out float smoothness, out float metallic)
        {
            smoothness = r.TryGetNumber(Params.Roughness, out double rough) ? (float)(1.0 - rough) : 0f;
            metallic = r.TryGetNumber(Params.Metallic, out double metal) ? (float)metal : 0f;
        }
    }
}
