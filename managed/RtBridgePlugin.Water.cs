// KKS RT Bridge: water surfaces (0.9.4; out of RtBridgePlugin.cs 2026-12-12). Every level water surface the camera draws - the
// map's pools and sea, the studio's water items, a mod's - is drawn by KKSUnified/RoomWater: the light it mirrors, the bottom
// seen through it, its own body. The four nearest the camera go to the bridge with their extent and height (the reflection rays
// meet them, the caustics under them); the ripple texture is taken over; all go back when switched off or on quit.
//
// 2026-12-12 (the studio's water surfaces were not recognised well; a scene of the game's own: a pond as bare ground):
// - what is water is decided by what its shader declares (Materials/WaterLook.cs) or the rule packs' tag "water" (water.yaml),
//   with the surface level; before: "water" in the shader's or the material's name, so the studio's own sea and river items
//   (Xffect/heat_distortion, named in Japanese) and painted water were missed. Material by material: a pool's tiles on the
//   same mesh as its water are no longer drawn as water.
// - a water item has the look its author gave it: its colour and how fast it clouds with depth, measured from its own shader
//   (WaterLook.Measure). It became clear water before, whatever it was: a turquoise pond showed its bed. A map's own water stays
//   clear (the main game's pools and sea as they were).
// - RoomWater's properties have names of their own (the shader's note): a water shader's value of the same name came along.
// - a toon water drawn in the opaque queues goes past them: RoomWater reads what is behind it from the picture and the depth.

using System;
using System.Collections.Generic;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSRTBridge
{
    public partial class RtBridgePlugin
    {
        private ConfigEntry<bool> _authorWater;

        private sealed class WaterSwap
        {
            internal Shader Own;
            internal Material Copy; // as it was: a property RoomWater does not declare is lost with the switch
        }

        private readonly Dictionary<Material, Shader> _waterSwaps = new Dictionary<Material, Shader>(); // each one's own shader
        private readonly Dictionary<Material, WaterSwap> _waterOwn = new Dictionary<Material, WaterSwap>();
        private readonly Dictionary<long, WaterLook.Look> _waterLooks = new Dictionary<long, WaterLook.Look>(); // by content: copies alike are measured once
        private readonly Dictionary<int, KeyValuePair<Shader, bool>> _waterTags = new Dictionary<int, KeyValuePair<Shader, bool>>();
        private Shader _waterShader;
        private bool _waterShaderMissing;
        private readonly float[] _waterData = new float[20];
        private int _waterCount;

        private static readonly int WaterNormalId = Shader.PropertyToID("_KKSU_WaterNormal"), WaterNormalScaleId = Shader.PropertyToID("_KKSU_WaterNormalScale"),
                                    WaterTilingId = Shader.PropertyToID("_KKSU_WaterTiling"), WaterSpeedId = Shader.PropertyToID("_KKSU_WaterSpeed"),
                                    WaterSigmaId = Shader.PropertyToID("_KKSU_WaterSigma"), WaterBodyId = Shader.PropertyToID("_KKSU_WaterBody"),
                                    WaterFilmId = Shader.PropertyToID("_KKSU_WaterFilm"), WaterFilterId = Shader.PropertyToID("_KKSU_WaterFilter"),
                                    WaterFilmMapId = Shader.PropertyToID("_KKSU_WaterFilmMap"),
                                    WaterFilmStId = Shader.PropertyToID("_KKSU_WaterFilmST"), WaterTracedId = Shader.PropertyToID("_KKSU_WaterTraced"),
                                    HasRipplesId = Shader.PropertyToID("_KKSU_HasRipples");

        // 2026-11-14 (the photoreal beach pale - the sea as white as the sky once the rays take over): the water
        // was a mirror (smoothness 0.97: GGX alpha 0.002) under its normal (0, 1, 0), so the far sea, seen at a grazing angle,
        // reflected the horizon's sky with a Fresnel of nearly 1. A sea is not flat: Cox and Munk measured its slope variance
        // against the wind (sigma^2 = 0.003 + 0.00512 U, U the wind in m/s, a clean surface); its facets tilt towards the eye,
        // so it mirrors less at a grazing angle and a higher, bluer part of the sky. As a GGX surface of Gaussian slopes, alpha
        // is about sigma: 0.15 at 4 m/s (a usual coastal wind), 0.055 calm (indoors). The bridge's reflection rays sample that
        // lobe (smoothness = 1 - sqrt(alpha), RoughnessOf); RoomWater takes the same alpha for its Fresnel (a rough surface's
        // directional albedo) and its sun glint
        private static readonly int WaterAlphaId = Shader.PropertyToID("_KKSU_WaterAlpha");
        private static readonly int WaterWindId = Shader.PropertyToID("_KKSU_WaterWind");
        private static readonly int WaterFetchId = Shader.PropertyToID("_KKSU_WaterFetch");
        private static readonly int WaterWavesId = Shader.PropertyToID("_KKSU_WaterWaves");
        internal int _waterWaveBits; // bit i: surface i of the rays' four has the spectrum's waves (RTB_SetWaterWave)

        // a map's own water (or every water, its author's look off): the spectrum's waves; a water placed in the scene: its author's ripples
        private bool SpectrumWaves(Renderer renderer) => !(_authorWater.Value && Placed(renderer));

        private void SendWaterRoughness()
        {
            if (!_loaded)
                return;
            bool rough = _waterRough == null || _waterRough.Value;
            float wind = _mapIndoors ? 0f : Mathf.Max(_waterWind != null ? _waterWind.Value : 4f, 0f);
            // 2026-12-13: the roughness each pixel's own (only the waves it cannot show: WaterAlphaAt on both sides); calm water
            // (indoors) as a light air of 0.5 m/s
            float air = Mathf.Max(wind, 0.5f);
            Native.RTB_SetWater(_waterCount, _waterData, 0.97f);
            Native.RTB_SetWaterWind(rough ? air : 0f);
            Shader.SetGlobalFloat(WaterAlphaId, rough ? 1f : 0f); // 0: RoomWater's flat-surface Fresnel, as before
            Shader.SetGlobalFloat(WaterWindId, air);
        }
        private string _waterSummary = "";

        // 0.9.99: the globals of KKSULights.cginc's KKSU_WaterCaustics (0.9.71's shader side; nothing sent them until now)
        private static readonly int CausticRipplesId = Shader.PropertyToID("_KKSU_WaterRipples");
        private static readonly int CausticRippleId = Shader.PropertyToID("_KKSU_WaterRipple");
        private static readonly int CausticSpeedId = Shader.PropertyToID("_KKSU_WaterDrift");
        private static readonly int WaterRectsId = Shader.PropertyToID("_KKSU_WaterRects");
        private static readonly int WaterHeightsId = Shader.PropertyToID("_KKSU_WaterHeights");
        private static readonly int WaterAbsorbId = Shader.PropertyToID("_KKSU_WaterAbsorption");
        private static readonly int CausticsId = Shader.PropertyToID("_KKSU_WaterCaustic");
        private readonly Vector4[] _waterRects = new Vector4[4];

        private void SendCaustics(int count, Material water)
        {
            Vector4 heights = Vector4.zero;
            for (int i = 0; i < 4; i++)
            {
                _waterRects[i] = i < count ? new Vector4(_waterData[i * 5], _waterData[i * 5 + 1], _waterData[i * 5 + 2], _waterData[i * 5 + 3]) : Vector4.zero;
                heights[i] = i < count ? _waterData[i * 5 + 4] : 0f;
            }
            Shader.SetGlobalVectorArray(WaterRectsId, _waterRects);
            Shader.SetGlobalVector(WaterHeightsId, heights);
            bool on = count > 0 && water != null && UnifiedActive && water.HasProperty(WaterSigmaId);
            if (!on)
            {
                Shader.SetGlobalVector(CausticRippleId, Vector4.zero); // w 0: no water
                return;
            }
            Texture ripples = water.GetTexture(WaterNormalId);
            bool hasRipples = ripples != null && Mathf.Abs(water.GetFloat(HasRipplesId) - 1f) < 0.5f; // a normal map (a noise texture is none)
            if (hasRipples)
                Shader.SetGlobalTexture(CausticRipplesId, ripples);
            // the mip whose texel is about the finite step (a 96th of the ripples' size)
            float lod = hasRipples ? Mathf.Max(0f, Mathf.Log(Mathf.Max(ripples.width, 1) / 96f, 2f)) : 0f;
            Shader.SetGlobalVector(CausticRippleId, new Vector4(water.GetFloat(WaterTilingId), water.GetFloat(WaterNormalScaleId), hasRipples ? 1f : 0f, count));
            int mip = Mathf.Clamp(Mathf.RoundToInt(lod), 0, hasRipples ? Mathf.Max(ripples.mipmapCount - 1, 0) : 0);
            Shader.SetGlobalVector(CausticsId, new Vector4(_caustics.Value, mip, hasRipples ? Mathf.Max(ripples.width >> mip, 1) : 1f,
                hasRipples ? Mathf.Max(ripples.height >> mip, 1) : 1f));
            Shader.SetGlobalVector(CausticSpeedId, water.GetVector(WaterSpeedId));
            Shader.SetGlobalVector(WaterAbsorbId, water.GetVector(WaterSigmaId));
        }

        // ---- which surfaces are water

        private bool WaterOn => UnifiedActive && _reflections.Value && _rtWater.Value && WaterShader() != null;

        private Shader WaterShader()
        {
            if (_waterShader == null)
            {
                _waterShader = _unified != null ? _unified.BundleShader("RoomWater") : null;
                if (_waterShader == null)
                {
                    if (!_waterShaderMissing)
                        Logger.LogWarning("Water: KKSUnified/RoomWater is not in the shader bundle; the map keeps its own water");
                    _waterShaderMissing = true;
                }
            }
            return _waterShader;
        }

        // the room's materials leave a water alone: it is UpdateWater's (the one place both ask)
        private bool TakenAsWater(Renderer renderer, Material material, int slot)
        {
            return _waterSwaps.ContainsKey(material) || (WaterOn && !_roomSwaps.ContainsKey(material) && IsWater(renderer, material, slot, out _, out _));
        }

        private bool IsWater(Renderer renderer, Material material, int slot, out Bounds bounds, out string why)
        {
            bounds = default(Bounds);
            why = null;
            if (material == null || material.shader == null)
                return false;
            Shader own = _waterSwaps.TryGetValue(material, out Shader before) ? before : material.shader;
            WaterLook.Kind kind = WaterLook.KindOf(own, out why);
            bool tagged = false;
            if (!_waterSwaps.ContainsKey(material))
            {
                // the rule packs' word, for a surface that lets something through (or whose shader is water's): "water" or "not-water"
                bool seeThrough = material.renderQueue > 2500 && !Leftovers.SolidSurface(material);
                if (kind == WaterLook.Kind.None && !seeThrough)
                    return false;
                if (WaterTag(renderer, material, "not-water"))
                    return false;
                tagged = kind == WaterLook.Kind.None && WaterTag(renderer, material, "water");
                if (kind == WaterLook.Kind.None && !tagged)
                    return false;
                if (tagged)
                    why = "the rule packs' tag";
            }
            // level: thin for its size (a water shader's own waves may lift its mesh by up to 2 m)
            bounds = SurfaceBounds(renderer, slot);
            float side = Mathf.Min(bounds.size.x, bounds.size.z);
            return kind == WaterLook.Kind.Water ? side >= 0.4f && bounds.size.y <= Mathf.Max(0.3f, 0.1f * side) || side >= 1f && bounds.size.y <= 2f && bounds.size.y < side :
                   side >= (tagged ? 0.4f : 1f) && bounds.size.y <= Mathf.Max(0.1f, 0.05f * side);
        }

        private bool WaterTag(Renderer renderer, Material material, string tag)
        {
            int key = material.GetInstanceID() ^ (tag.Length << 26);
            if (_waterTags.TryGetValue(key, out KeyValuePair<Shader, bool> known) && known.Key == material.shader)
                return known.Value;
            MaterialHooks.MapOptics(material, renderer.name); // described (once): the tags come with it
            bool is_ = MaterialHooks.Tagged(material, tag);
            _waterTags[key] = new KeyValuePair<Shader, bool>(material.shader, is_);
            return is_;
        }

        // the part of the mesh this material draws, in the world
        private static Bounds SurfaceBounds(Renderer renderer, int slot)
        {
            Bounds whole = renderer.bounds;
            if (!(renderer is MeshRenderer) || renderer.isPartOfStaticBatch)
                return whole;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null || mesh.subMeshCount < 2 || slot >= mesh.subMeshCount)
                return whole;
            Bounds local = mesh.GetSubMesh(slot).bounds;
            if (local.size == Vector3.zero)
                return whole;
            Matrix4x4 m = renderer.transform.localToWorldMatrix;
            var part = new Bounds(m.MultiplyPoint3x4(local.center), Vector3.zero);
            for (int i = 0; i < 8; i++)
                part.Encapsulate(m.MultiplyPoint3x4(local.center + Vector3.Scale(local.extents, new Vector3((i & 1) * 2 - 1, (i & 2) - 1, (i & 4) / 2 - 1))));
            return part;
        }

        // placed by somebody (a studio item), not the map's: such things hang under the game's common space
        private static bool Placed(Renderer renderer)
        {
            GameObject common = Manager.Scene.commonSpace;
            return common != null && renderer.transform.IsChildOf(common.transform);
        }

        // ---- the takeover

        private struct WaterFound
        {
            internal float Distance;
            internal Renderer Renderer;
            internal Material Material;
            internal Bounds Bounds;
            internal string Why;
        }

        private readonly List<Material> _waterMaterials = new List<Material>();

        private void UpdateWater(Vector3 near)
        {
            if (!UnifiedActive || !_reflections.Value || !_rtWater.Value)
            {
                RestoreWater();
                Native.RTB_SetWater(0, null, 0f);
                SendCaustics(0, null);
                return;
            }
            if (WaterShader() == null)
                return;
            var found = new List<WaterFound>();
            foreach (Renderer renderer in _drawnRenderers)
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                renderer.GetSharedMaterials(_waterMaterials);
                for (int slot = 0; slot < _waterMaterials.Count; slot++)
                {
                    Material material = _waterMaterials[slot];
                    if (material == null || _roomSwaps.ContainsKey(material) || !IsWater(renderer, material, slot, out Bounds b, out string why))
                        continue;
                    found.Add(new WaterFound { Distance = b.SqrDistance(near), Renderer = renderer, Material = material, Bounds = b, Why = why });
                }
            }
            found.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            var summary = new StringBuilder();
            foreach (WaterFound f in found)
                if (!_waterSwaps.ContainsKey(f.Material))
                    TakeWater(f);
            // 2026-12-12: water laid out of several pieces side by side is one surface for the rays, which know four
            var surfaces = new List<Bounds>();
            var holds = new int[found.Count];
            for (int i = 0; i < found.Count; i++)
            {
                Bounds b = found[i].Bounds;
                holds[i] = -1;
                for (int k = 0; k < surfaces.Count && holds[i] < 0; k++)
                {
                    Bounds one = surfaces[k], both = one, near_ = one;
                    both.Encapsulate(b);
                    near_.Expand(new Vector3(0.2f, 0.06f, 0.2f));
                    if (Mathf.Abs(one.max.y - b.max.y) < 0.03f && near_.Intersects(b) &&
                        both.size.x * both.size.z <= 1.25f * (one.size.x * one.size.z + b.size.x * b.size.z))
                    {
                        surfaces[k] = both;
                        holds[i] = k;
                    }
                }
                if (holds[i] < 0)
                {
                    holds[i] = surfaces.Count;
                    surfaces.Add(b);
                }
            }
            int count = Math.Min(surfaces.Count, 4);
            for (int i = found.Count - 1; i >= 0; i--) // (from the far end: a material on several surfaces is traced if one of them is)
                found[i].Material.SetFloat(WaterTracedId, holds[i] < count ? 1f : 0f);
            for (int i = 0; i < count; i++)
            {
                Bounds b = surfaces[i];
                WaterFound first = found[Array.IndexOf(holds, i)];
                _waterData[i * 5] = b.min.x;
                _waterData[i * 5 + 1] = b.min.z;
                _waterData[i * 5 + 2] = b.max.x;
                _waterData[i * 5 + 3] = b.max.z;
                _waterData[i * 5 + 4] = b.max.y;
                summary.Append(i > 0 ? "; " : "").Append(first.Renderer.name).Append(" (").Append(_waterSwaps.TryGetValue(first.Material, out Shader was) && was != null ? was.name : "?")
                    .Append(") ").Append(b.size.x.ToString("0")).Append('x').Append(b.size.z.ToString("0")).Append(" m at height ").Append(b.max.y.ToString("0.00"));
            }
            if (found.Count > count)
                summary.Append("; ").Append(found.Count).Append(" pieces, ").Append(surfaces.Count - count).Append(" surfaces not in the rays");
            _waterWaveBits = 0;
            for (int i = 0; i < count; i++)
                if (SpectrumWaves(found[Array.IndexOf(holds, i)].Renderer))
                    _waterWaveBits |= 1 << i;
            _waterCount = count;
            SendWaterRoughness();
            SendCaustics(count, count > 0 ? found[0].Material : null); // 0.9.99
            string text = summary.ToString();
            if (text != _waterSummary)
            {
                _waterSummary = text;
                Logger.LogInfo("Water by the rays: " + (count > 0 ? text : "none here"));
            }
        }

        private void TakeWater(WaterFound f)
        {
            Material material = f.Material;
            Leftovers.Remove(material); // its own values back before they are read
            Shader own = material.shader;
            WaterLook.Look look = WaterLook.Clear;
            bool bends = WaterLook.KindOf(own, out _) == WaterLook.Kind.Bends;
            // (a surface that only bends what is behind it is nothing but its author's tint and ripples, a map's as well)
            if (_authorWater.Value && (bends || Placed(f.Renderer)))
            {
                long content = Leftovers.ContentKey(material);
                if (!_waterLooks.TryGetValue(content, out look))
                    _waterLooks[content] = look = WaterLook.Measure(material, _unified.BundleShader("ProbeBacking"), f.Bounds.center);
            }
            Texture ripples = null;
            foreach (string property in material.GetTexturePropertyNames())
                if ((property.IndexOf("normal", StringComparison.OrdinalIgnoreCase) >= 0 || property.IndexOf("bump", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    material.GetTexture(property) is Texture t && t.dimension == UnityEngine.Rendering.TextureDimension.Tex2D)
                {
                    ripples = t;
                    break;
                }
            // a heat haze's noise and how far it bends the picture: the ripples of the game's own sea and river items
            float force = 0f, rate = 0f, repeat = 1f, noiseMean = 0.5f;
            bool noise = false;
            if (bends && ripples == null)
                foreach (string property in material.GetTexturePropertyNames())
                    if (property.IndexOf("noise", StringComparison.OrdinalIgnoreCase) >= 0 && material.GetTexture(property) is Texture2D n)
                    {
                        ripples = n;
                        noise = true;
                        noiseMean = MeanColour(n).r;
                        repeat = Mathf.Max(Mathf.Abs(material.GetTextureScale(property).x), 0.01f);
                        force = material.HasProperty("_HeatForce") ? Mathf.Clamp(material.GetFloat("_HeatForce"), 0f, 0.3f) : 0.05f;
                        rate = material.HasProperty("_HeatTime") ? material.GetFloat("_HeatTime") / 20f : 0.02f; // (its _Time.x: a twentieth)
                        break;
                    }
            Texture painted = look.Surface && material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
            Vector2 scale = painted != null ? material.GetTextureScale("_MainTex") : Vector2.one, offset = painted != null ? material.GetTextureOffset("_MainTex") : Vector2.zero;
            int queue = material.renderQueue;
            _waterOwn[material] = new WaterSwap { Own = own, Copy = new Material(material) { hideFlags = HideFlags.HideAndDontSave } };
            _waterSwaps[material] = own;
            material.shader = _waterShader;
            // past the opaque queues (a toon water at 2000): it reads the picture and the depth behind it
            material.renderQueue = queue <= 2500 ? 2999 : queue;
            if (ripples != null)
                material.SetTexture(WaterNormalId, ripples);
            material.SetFloat(HasRipplesId, noise ? 2f : ripples != null ? 1f : 0f);
            material.SetFloat(WaterFetchId, Mathf.Max(Mathf.Min(f.Bounds.size.x, f.Bounds.size.z), 0.5f)); // 2026-12-13
            // 2026-12-13: the spectrum's waves on a map's own water; a water placed in the scene keeps its author's ripples, as its
            // colour (the studio's pond under the spectrum's 4 m/s lost the legs mirrored in it)
            material.SetFloat(WaterWavesId, SpectrumWaves(f.Renderer) ? 1f : 0f);
            if (noise)
            {
                const float tilt = 0.12f; // the noise's slopes: those of wind ripples (about 7 degrees at the noise's extremes)
                material.SetFloat("_KKSU_WaterNoiseMean", noiseMean);
                material.SetFloat(WaterNormalScaleId, tilt);
                material.SetFloat("_KKSU_WaterRefract", force / tilt); // the picture bent as far as its author bent it
                material.SetFloat(WaterTilingId, Mathf.Clamp(Mathf.Min(f.Bounds.size.x, f.Bounds.size.z) / repeat, 1f, 20f));
                material.SetVector(WaterSpeedId, new Vector4(rate, rate, 0f, 0f));
            }
            material.SetVector(WaterSigmaId, look.Sigma);
            material.SetVector("_KKSU_WaterLeast", look.Least);
            material.SetVector(WaterBodyId, look.Body);
            Vector3 film = look.Film, filter = look.Filter;
            float kind = 0f;
            if (painted != null && painted.dimension == UnityEngine.Rendering.TextureDimension.Tex2D)
            {
                Color mean = MeanColour(painted);
                var bright = new Vector3(mean.r, mean.g, mean.b);
                if (Mathf.Max(film.x, Mathf.Max(film.y, film.z)) < 0.01f && (bright - filter).magnitude < 0.1f)
                    kind = 2f; // the texture is the filter: what comes through is multiplied by it
                else if (mean.a > 0.02f)
                {
                    // measured as a whole: shared out by the texture, its colour and its alpha
                    kind = 1f;
                    for (int c = 0; c < 3; c++)
                    {
                        film[c] = Mathf.Clamp(film[c] / Mathf.Max(bright[c] * mean.a, 0.02f), 0f, 1.5f);
                        filter[c] = Mathf.Clamp01(1f - (1f - filter[c]) / mean.a);
                    }
                }
                if (kind > 0f)
                {
                    material.SetTexture(WaterFilmMapId, painted);
                    material.SetVector(WaterFilmStId, new Vector4(scale.x, scale.y, offset.x, offset.y));
                }
            }
            material.SetVector(WaterFilmId, new Vector4(film.x, film.y, film.z, kind));
            material.SetVector(WaterFilterId, new Vector4(filter.x, filter.y, filter.z, look.Surface ? 1f : 0f));
            Logger.LogInfo("Water: '" + material.name + "' (" + own.name + ", queue " + queue + ") on '" + f.Renderer.name + "' by " + f.Why + ", " +
                           f.Bounds.size.x.ToString("0.0") + " x " + f.Bounds.size.z.ToString("0.0") + " m -> RoomWater, " + look.How + ": per metre " + look.Sigma.ToString("0.000") + (look.Least != Vector3.zero ? " down to " + look.Least.ToString("0.00") : "") +
                           ", body " + look.Body.ToString("0.000") + (look.Filter != Vector3.one || look.Film != Vector3.zero ? ", the surface lets through " + look.Filter.ToString("0.00") +
                           " and sends back " + look.Film.ToString("0.000") + (kind > 1.5f ? " (its texture '" + painted.name + "' the filter)" : kind > 0.5f ? " (by its texture '" + painted.name + "')" : "") : "") + (ripples != null ? ", ripples '" + ripples.name + "'" : ", no ripple texture"));
        }

        // a texture's mean (linear), read from its smallest copy
        private static Color MeanColour(Texture texture)
        {
            RenderTexture small = null, before = RenderTexture.active;
            Texture2D read = null;
            try
            {
                const int size = 16;
                small = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, small);
                RenderTexture.active = small;
                read = new Texture2D(size, size, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, size, size), 0, 0, false);
                read.Apply(false);
                Color sum = Color.clear;
                Color[] pixels = read.GetPixels();
                foreach (Color c in pixels)
                    sum += c;
                return sum / pixels.Length;
            }
            finally
            {
                RenderTexture.active = before;
                if (small != null)
                    RenderTexture.ReleaseTemporary(small);
                if (read != null)
                    Destroy(read);
            }
        }

        // 2026-12-12: the sky a water mirrors is the one the picture shows. A studio scene's sky is often a dome its author put round
        // it - a starry night - while the map's (by day) is what the rays leave into: a night pond mirrored a noon sky and came out
        // white. With a dome round the camera (unlit, over 100 m: Leftovers' backdrops), what it shows above the horizon is looked at
        // once a second, as drawn into the scene now, and the mirrored sky is brought to its brightness. 1: no dome, or no water
        private float _backdropSky = 1f, _nextBackdrop;
        internal static float MirroredSkyNow = 1f;
        private Camera _backdropCamera;
        private string _backdropLogged = "";

        private static bool _debugDomes = false;

        private string DomeLight(RenderTexture target)
        {
            _backdropCamera.Render();
            RenderTexture.active = target;
            var read = new Texture2D(16, 16, TextureFormat.RGBAHalf, false, true);
            read.ReadPixels(new Rect(0f, 0f, 16f, 16f), 0, 0, false);
            read.Apply(false);
            Vector3 sum = Vector3.zero;
            float most = 0f;
            foreach (Color c in read.GetPixels())
            {
                sum += new Vector3(c.r, c.g, c.b) / 256f;
                most = Mathf.Max(most, Mathf.Max(c.r, Mathf.Max(c.g, c.b)));
            }
            Destroy(read);
            return sum.ToString("0.000") + " most " + most.ToString("0.000");
        }

        private float BackdropSky()
        {
            MirroredSkyNow = _backdropSky;
            if (Time.unscaledTime < _nextBackdrop)
                return _backdropSky;
            _nextBackdrop = Time.unscaledTime + 1f;
            Camera main = Camera.main;
            Vector4 unified = Shader.GetGlobalVector("_KKSU_Unified");
            if (_waterCount == 0 || main == null || !UnifiedActive || unified.x < 0.5f) // (not lit yet: nothing to measure by)
            {
                Leftovers.WaterMirrorsDome = false;
                return _backdropSky = 1f;
            }
            Vector3 eye = main.transform.position;
            var domes = new List<KeyValuePair<Renderer, int>>();
            foreach (Renderer r in _drawnRenderers)
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                    continue;
                Bounds b = r.bounds;
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null || m.shader.name == "KKSUnified/RoomStandard")
                    continue;
                // 2026-12-13: and a backdrop picture shown as its author saw it (the studio's BG board: a painted sky and sea 22 m wide, 16 m
                // off), whose water mirrored the map's daylight sky - white once the eye opened up for the girl before it
                bool dome = Mathf.Max(b.size.x, b.size.z) >= 100f && b.size.y >= 40f && b.Contains(eye);
                bool board = !dome && Mathf.Max(b.size.x, Mathf.Max(b.size.y, b.size.z)) >= 15f && b.SqrDistance(eye) >= 64f && Leftovers.IsOverlay(m);
                if (!dome && !board)
                    continue;
                domes.Add(new KeyValuePair<Renderer, int>(r, r.gameObject.layer));
            }
            Leftovers.WaterMirrorsDome = domes.Count > 0 && Leftovers.SkyAsSeen && InStudioApp; // (the main game's metering as it is)
            if (domes.Count == 0)
                return _backdropSky = 1f;
            int layer = 31;
            while (layer > 8 && (main.cullingMask & (1 << layer)) != 0)
                layer--;
            RenderTexture target = null, before = RenderTexture.active;
            Texture2D read = null;
            try
            {
                if (_backdropCamera == null)
                {
                    _backdropCamera = new GameObject("KKS RT backdrop probe") { hideFlags = HideFlags.HideAndDontSave }.AddComponent<Camera>();
                    _backdropCamera.enabled = false;
                    _backdropCamera.fieldOfView = 90f;
                    _backdropCamera.nearClipPlane = 1f;
                    _backdropCamera.farClipPlane = 10000f;
                    _backdropCamera.clearFlags = CameraClearFlags.SolidColor;
                    _backdropCamera.backgroundColor = Color.black;
                    _backdropCamera.allowHDR = true;
                    _backdropCamera.allowMSAA = false;
                    _backdropCamera.useOcclusionCulling = false;
                }
                _backdropCamera.cullingMask = 1 << layer;
                // where the water mirrors: the view turned up about the horizon (straight up only looking straight down)
                Vector3 look = main.transform.forward;
                look = new Vector3(look.x, Mathf.Abs(look.y) + 0.2f, look.z).normalized;
                _backdropCamera.transform.SetPositionAndRotation(eye, Quaternion.LookRotation(look, Mathf.Abs(look.y) > 0.98f ? Vector3.forward : Vector3.up));
                target = RenderTexture.GetTemporary(16, 16, 16, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                _backdropCamera.targetTexture = target;
                // (what is drawn as its author saw it divides by this: between the cameras it is not the main one's)
                float exposure = Shader.GetGlobalFloat("_KKSU_CameraExposure");
                Shader.SetGlobalFloat("_KKSU_CameraExposure", 1f / Mathf.Max(Leftovers.DisplayScale, 1e-6f));
                try
                {
                    if (_debugDomes)
                    {
                        var each = new System.Text.StringBuilder("Water: domes one by one at exposure " + (1f / Mathf.Max(Leftovers.DisplayScale, 1e-6f)).ToString("0.00000") + ": nothing " + DomeLight(target));
                        foreach (KeyValuePair<Renderer, int> d in domes)
                        {
                            d.Key.gameObject.layer = layer;
                            each.Append("; '").Append(d.Key.name).Append("' (").Append(d.Key.sharedMaterial.shader.name).Append(") ").Append(DomeLight(target));
                            d.Key.gameObject.layer = d.Value;
                        }
                        Logger.LogInfo(each.ToString());
                    }
                    foreach (KeyValuePair<Renderer, int> d in domes)
                        d.Key.gameObject.layer = layer;
                    _backdropCamera.Render();
                }
                finally
                {
                    Shader.SetGlobalFloat("_KKSU_CameraExposure", exposure);
                }
                RenderTexture.active = target;
                read = new Texture2D(16, 16, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, 16f, 16f), 0, 0, false);
                read.Apply(false);
                float sum = 0f;
                Color[] pixels = read.GetPixels();
                foreach (Color c in pixels)
                {
                    float l = 0.2126f * c.r + 0.7152f * c.g + 0.0722f * c.b;
                    sum += float.IsNaN(l) || float.IsInfinity(l) ? 0f : Mathf.Max(l, 0f);
                }
                float shown = sum / pixels.Length / (unified.y > 0f ? unified.y : 1f);
                _backdropSky = Mathf.Clamp(shown, 0f, 1000f);
                // (again when it has changed a lot: the eye settling, the sky turned)
                string text = domes.Count + " (" + domes[0].Key.name + ", 2^" + Mathf.Round(Mathf.Log(Mathf.Max(_backdropSky, 1e-4f), 2f) / 2f) * 2f + ")";
                if (text != _backdropLogged)
                {
                    _backdropLogged = text;
                    Logger.LogInfo("Water: a sky dome round the camera, " + text + ": the water mirrors a sky as bright as it shows (x" + _backdropSky.ToString("0.0000") + ")");
                }
            }
            finally
            {
                foreach (KeyValuePair<Renderer, int> d in domes)
                    d.Key.gameObject.layer = d.Value;
                if (_backdropCamera != null)
                    _backdropCamera.targetTexture = null;
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                if (read != null)
                    Destroy(read);
            }
            return _backdropSky;
        }

        private void RestoreWater()
        {
            foreach (KeyValuePair<Material, WaterSwap> entry in _waterOwn)
            {
                Material material = entry.Key;
                WaterSwap swap = entry.Value;
                if (material != null && swap.Own != null && material.shader == _waterShader)
                {
                    material.shader = swap.Own;
                    if (swap.Copy != null)
                    {
                        material.CopyPropertiesFromMaterial(swap.Copy);
                        material.renderQueue = swap.Copy.renderQueue;
                    }
                }
                if (swap.Copy != null)
                    Destroy(swap.Copy);
            }
            if (_waterSwaps.Count > 0)
                Logger.LogInfo("Water: " + _waterSwaps.Count + " materials back to their own shader");
            _waterSwaps.Clear();
            _waterOwn.Clear();
            _waterSummary = "";
        }
    }
}
