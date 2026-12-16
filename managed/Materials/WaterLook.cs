// KKS RT Bridge, 2026-12-12 (the studio's water surfaces were not recognised): which shaders draw water, and the look a
// water material was given by its author.
//
// Which: by what the shader declares, not by an item's or a map's name. Water shaders have nothing in common but what water does:
// it moves in waves, its colour goes with the depth under it, it foams at the shore, it bends what is seen through it, it throws
// caustics, it mirrors. A shader with properties of three of these six, one of them the waves / the foam / the caustics and one the
// depth / the bending, is a water shader (Lux Water, CalmWater, StylizedWater, Toony Colors Pro's water, whatever a mod ships); one
// that only bends what is behind it (a heat haze's shader: the game's own sea and river items) is water where it lies level.
// A painted see-through surface says nothing in its shader: the rule packs' tag "water" names it (water.yaml).
//
// The look: every such shader has its own words and units for its colour and its depth, so they are not translated but measured:
// the material, as its author left it, is drawn once on a level surface over a black and over a white bed at five depths, where
// the water lies (some go by the world's height), under one white light and the scene's own ambient. What of the bed comes through, and how it goes with the depth, gives the light
// taken out per metre (Sigma) and what the surface itself holds back (Filter) and shows (Film); what it shows over the black bed
// gives the colour of the water's body. One that knows no depth (a tinted heat haze, a painted pane) is its filter and its layer
// over clear water. RoomWater draws those in the scene's own light.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class WaterLook
    {
        internal enum Kind { None, Water, Bends }

        internal struct Look
        {
            internal Vector3 Sigma;   // per metre
            internal Vector3 Least;   // what comes through at any depth (a shader that stops clouding with depth)
            internal Vector3 Body;    // linear albedo
            internal Vector3 Filter;  // what the surface itself lets through
            internal Vector3 Film;    // what the surface itself sends back (albedo x cover)
            internal bool Surface;    // it has no depth of its own: a filter or a painted layer (its texture's) over clear water
            internal string How;
        }

        // clear water, as RoomWater's defaults (a pool, the sea)
        internal static readonly Look Clear = new Look
        {
            Sigma = new Vector3(0.45f, 0.065f, 0.035f), Body = new Vector3(0.000774f, 0.003936f, 0.005423f), Filter = Vector3.one, How = "clear water"
        };

        private const RegexOptions Plain = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        private static readonly Regex Waves = new Regex(@"wave|gerstner|ripple|^_g(amplitude|frequency|steepness|speed|direction)|^_amplitude|steepness|^_flow|bumpspeed|^_speeds?[xy]?$", Plain);
        private static readonly Regex Foam = new Regex(@"foam|shore", Plain);
        private static readonly Regex Caustics = new Regex(@"caustic", Plain);
        private static readonly Regex Depth = new Regex(@"^_?depth|waterdepth|^_density$|shallow|^_absor", Plain);
        private static readonly Regex Bending = new Regex(@"refract|distort|heatforce|bumpamt", Plain);
        private static readonly Regex Mirroring = new Regex(@"reflect|reflcol|^_cube|fresnel", Plain);
        private static readonly Regex WaterName = new Regex(@"(^|[^a-z])(water|ocean)(?![a-z])|[a-z]Water(?![a-z])", RegexOptions.CultureInvariant);
        private static readonly Regex WaterNameLoose = new Regex(@"(^|[^a-z])(water|ocean)(?![a-z])", Plain);
        private static readonly Regex BendingName = new Regex(@"distort|refract", Plain);

        private struct Judged
        {
            internal Kind Kind;
            internal string Why;
        }

        private static readonly Dictionary<Shader, Judged> Shaders = new Dictionary<Shader, Judged>();

        /// <summary>Does this shader draw water (or only bend what is behind it)? By what it declares; once per shader.</summary>
        internal static Kind KindOf(Shader shader, out string why)
        {
            why = null;
            if (shader == null)
                return Kind.None;
            if (!Shaders.TryGetValue(shader, out Judged judged))
            {
                var names = new List<string>();
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                    names.Add(shader.GetPropertyName(i));
                judged.Kind = Judge(shader.name, names, out judged.Why);
                Shaders[shader] = judged;
            }
            why = judged.Why;
            return judged.Kind;
        }

        // apart from Unity: the shader's name and its properties' (the offline check runs it over the census' shaders)
        internal static Kind Judge(string shader, IEnumerable<string> properties, out string why)
        {
            why = null;
            // ours, and a particle's (drawn by its own system, never a level surface)
            if (shader.StartsWith("KKSUnified/", StringComparison.Ordinal) || shader.StartsWith("Hidden/", StringComparison.Ordinal))
                return Kind.None;
            bool waves = false, foam = false, caustics = false, depth = false, bending = false, mirroring = false;
            foreach (string p in properties)
            {
                waves |= Waves.IsMatch(p);
                foam |= Foam.IsMatch(p);
                caustics |= Caustics.IsMatch(p);
                depth |= Depth.IsMatch(p);
                bending |= Bending.IsMatch(p);
                mirroring |= Mirroring.IsMatch(p);
            }
            int signs = (waves ? 1 : 0) + (foam ? 1 : 0) + (caustics ? 1 : 0) + (depth ? 1 : 0) + (bending ? 1 : 0) + (mirroring ? 1 : 0);
            if (signs >= 3 && (waves || foam || caustics) && (depth || bending))
            {
                why = "its shader's" + (waves ? " waves" : "") + (foam ? " foam" : "") + (caustics ? " caustics" : "") + (depth ? " depth" : "") +
                      (bending ? " bending" : "") + (mirroring ? " mirroring" : "");
                return Kind.Water;
            }
            if (WaterName.IsMatch(shader) || WaterNameLoose.IsMatch(shader))
            {
                why = "its shader's name";
                return Kind.Water;
            }
            if (bending || BendingName.IsMatch(shader))
            {
                why = "a shader that bends what is behind it";
                return Kind.Bends;
            }
            return Kind.None;
        }

        // ---- the measurement

        private static GameObject _surface, _bed, _cameraObject, _lightObject;
        private static MeshRenderer _surfaceRenderer, _bedRenderer;
        private static Camera _camera;
        private static Light _light;
        private static Material _bedMaterial;
        private static readonly int BackingId = Shader.PropertyToID("_KKSU_Backing");
        private static Vector3 At;
        private const float Above = 8f;

        private static void Rig(Shader backing, int layer)
        {
            GameObject Plate(string name, float size, out MeshRenderer renderer)
            {
                GameObject plate = GameObject.CreatePrimitive(PrimitiveType.Quad);
                plate.name = name;
                plate.hideFlags = HideFlags.HideAndDontSave;
                UnityEngine.Object.DestroyImmediate(plate.GetComponent<Collider>());
                renderer = plate.GetComponent<MeshRenderer>();
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On; // the bed in the depth texture: its ShadowCaster pass
                renderer.receiveShadows = false;
                renderer.enabled = false;
                plate.transform.localScale = new Vector3(size, size, 1f);
                plate.transform.rotation = Quaternion.Euler(90f, 0f, 0f); // its front up
                return plate;
            }
            if (_surface == null || _surfaceRenderer == null)
                _surface = Plate("KKS RT water probe", 16f, out _surfaceRenderer);
            if (_bed == null || _bedRenderer == null)
                _bed = Plate("KKS RT water probe bed", 60f, out _bedRenderer);
            if (_bedMaterial == null || _bedMaterial.shader != backing)
                _bedMaterial = new Material(backing) { hideFlags = HideFlags.HideAndDontSave };
            if (_lightObject == null || _light == null)
            {
                _lightObject = new GameObject("KKS RT water probe light") { hideFlags = HideFlags.HideAndDontSave };
                _light = _lightObject.AddComponent<Light>();
                _light.type = LightType.Directional;
                _light.color = Color.white;
                _light.intensity = 1f;
                _light.shadows = LightShadows.None;
                _light.renderMode = LightRenderMode.ForcePixel;
                _light.enabled = false;
                // from the side: the surface's mirror of it does not reach the camera straight above
                _lightObject.transform.rotation = Quaternion.LookRotation(new Vector3(0.7071f, -0.7071f, 0f));
            }
            if (_cameraObject == null || _camera == null)
            {
                _cameraObject = new GameObject("KKS RT water probe camera") { hideFlags = HideFlags.HideAndDontSave };
                _camera = _cameraObject.AddComponent<Camera>();
                _camera.enabled = false;
                _camera.fieldOfView = 24f;
                _camera.nearClipPlane = 0.5f;
                _camera.farClipPlane = 60f;
                _camera.clearFlags = CameraClearFlags.SolidColor;
                _camera.backgroundColor = Color.black;
                _camera.allowHDR = true;
                _camera.allowMSAA = false;
                _camera.useOcclusionCulling = false;
                _camera.renderingPath = RenderingPath.Forward;
                _camera.depthTextureMode = DepthTextureMode.Depth;
            }
            _cameraObject.transform.SetPositionAndRotation(At + Vector3.up * Above, Quaternion.LookRotation(Vector3.down, Vector3.forward));
            _surface.layer = _bed.layer = layer;
            _surface.transform.position = At;
            _camera.cullingMask = _light.cullingMask = 1 << layer;
        }

        // what the camera sees, each channel's median
        private static Vector3 Shoot(Material water, float depth, float bed, bool light)
        {
            const int size = 16;
            RenderTexture target = null, before = RenderTexture.active;
            Texture2D read = null;
            try
            {
                _bed.transform.position = At + Vector3.down * depth;
                _bedMaterial.SetVector(BackingId, new Vector4(bed, bed, bed, 1f));
                _bedRenderer.sharedMaterial = _bedMaterial;
                _surfaceRenderer.sharedMaterial = water;
                _bedRenderer.enabled = _surfaceRenderer.enabled = true;
                _light.enabled = light;
                target = RenderTexture.GetTemporary(size * 8, size * 8, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                _camera.targetTexture = target;
                _camera.Render();
                RenderTexture.active = target;
                read = new Texture2D(size * 8, size * 8, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, size * 8, size * 8), 0, 0, false);
                read.Apply(false);
                Color[] colours = read.GetPixels();
                var channel = new float[3][];
                for (int c = 0; c < 3; c++)
                {
                    channel[c] = new float[colours.Length];
                    for (int i = 0; i < colours.Length; i++)
                    {
                        float v = colours[i][c];
                        if (float.IsNaN(v) || float.IsInfinity(v))
                            return new Vector3(float.NaN, float.NaN, float.NaN);
                        channel[c][i] = v;
                    }
                    Array.Sort(channel[c]);
                }
                return new Vector3(channel[0][colours.Length / 2], channel[1][colours.Length / 2], channel[2][colours.Length / 2]);
            }
            finally
            {
                _bedRenderer.enabled = _surfaceRenderer.enabled = false;
                _surfaceRenderer.sharedMaterial = null;
                _light.enabled = false;
                _camera.targetTexture = null;
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                if (read != null)
                    UnityEngine.Object.Destroy(read);
            }
        }

        private static bool Bad(Vector3 v) => float.IsNaN(v.x + v.y + v.z);

        private static float Luminance(Vector3 v) => 0.2126f * v.x + 0.7152f * v.y + 0.0722f * v.z;

        private static readonly float[] Depths = { 0.15f, 0.4f, 1f, 2.5f, 6f };

        // least squares of ln T = ln a - sigma d over the depths that still let something through; a: what the surface lets through
        private static float Fit(Func<int, float> through, out float atSurface)
        {
            double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
            int points = 0;
            for (int i = 0; i < Depths.Length; i++)
            {
                float t = through(i);
                if (t < 0.02f)
                {
                    if (points >= 2)
                        break;
                    t = 0.005f; // gone already: at least this fast
                }
                double w = t, x = Depths[i], y = Math.Log(t); // (by what comes through: the dark end is the probe's noise)
                n += w;
                points++;
                sx += w * x;
                sy += w * y;
                sxx += w * x * x;
                sxy += w * x * y;
                if (t <= 0.005f)
                    break;
            }
            double d = n * sxx - sx * sx;
            double slope = Math.Abs(d) > 1e-9 ? (n * sxy - sx * sy) / d : 0.0;
            slope = Math.Min(slope, 0.0);
            atSurface = Mathf.Clamp01((float)Math.Exp((sy - slope * sx) / Math.Max(n, 1e-9)));
            return Mathf.Clamp((float)-slope, 0f, 20f);
        }

        /// <summary>The look of a water material on its own shader (main thread, outside a camera's rendering); clear water where it
        /// shows nothing of its own or cannot be measured.</summary>
        internal static Look Measure(Material material, Shader backing, Vector3 at)
        {
            At = at;
            Look look = Clear;
            if (material == null || backing == null)
            {
                look.How = "clear water (no probe shader in the bundle)";
                return look;
            }
            int layer = 31;
            Camera main = Camera.main;
            while (layer > 8 && main != null && (main.cullingMask & (1 << layer)) != 0)
                layer--;
            var black = new Vector3[Depths.Length];
            var through = new Vector3[Depths.Length];
            Vector3 dark;
            int last = Depths.Length - 1;
            try
            {
                Rig(backing, layer);
                for (int i = 0; i <= last; i++)
                {
                    black[i] = Shoot(material, Depths[i], 0f, true);
                    Vector3 white = Shoot(material, Depths[i], 1f, true);
                    if (Bad(black[i]) || Bad(white))
                    {
                        look.How = "clear water (its shader drew no finite picture in the probe)";
                        return look;
                    }
                    for (int c = 0; c < 3; c++)
                        through[i][c] = Mathf.Clamp(white[c] - black[i][c], 0f, 1f);
                }
                dark = Shoot(material, Depths[last], 0f, false);
            }
            catch (Exception e)
            {
                look.How = "clear water (not measured: " + e.Message + ")";
                return look;
            }
            string seen = "through";
            for (int i = 0; i <= last; i++)
                seen += (i > 0 ? " / " : " ") + through[i].ToString("0.00");
            seen += " at 0.15 / 0.4 / 1 / 2.5 / 6 m, over black " + black[0].ToString("0.000") + " ... " + black[last].ToString("0.000") + ", light off " + dark.ToString("0.000");
            if (Luminance(through[last]) > 0.97f)
            {
                look.How = "clear water (shows nothing of its own; " + seen + ")";
                return look;
            }
            // the light on the probe: where the shader takes light, its colours are what it sends back of it
            Color[] up = { Color.black };
            RenderSettings.ambientProbe.Evaluate(new[] { Vector3.up }, up);
            bool lit = Luminance(black[last] - dark) > 0.1f * Mathf.Max(Luminance(black[last]), 1e-4f);
            float received = lit ? 0.7071f + Mathf.Max(Luminance(new Vector3(up[0].r, up[0].g, up[0].b)), 0f) : 1f;
            // how the light through goes with the depth: what the surface itself lets through x exp(-sigma d), by the luminance (a
            // shader that tints what it lets through by its own body's colour leaves nothing of a channel: read alone, 6 per metre
            // of blue against 0.9 of red in blue water - feet in the pond turned yellow; the channels below)
            // some stop at a depth of their own and tint what is below by a fixed colour (CalmWater): what comes through there stays
            if (Luminance(through[last]) > 0.03f && (through[last] - through[last - 1]).magnitude < 0.03f && Luminance(through[0] - through[last]) > 0.1f)
                for (int c = 0; c < 3; c++)
                    look.Least[c] = Mathf.Clamp(through[last][c], 0f, 0.95f);
            Vector3 least = look.Least;
            var fades = new Vector3[Depths.Length];
            for (int i = 0; i <= last; i++)
                for (int c = 0; c < 3; c++)
                    fades[i][c] = Mathf.Clamp01((through[i][c] - least[c]) / (1f - least[c]));
            float grey = Fit(i => Luminance(fades[i]), out float lets);
            Vector3 sigma = Vector3.zero, body = Vector3.zero, film = Vector3.zero;
            float taken = Luminance(through[0] - through[last]); // taken out between the shallowest and the deepest bed
            if (grey < 0.02f || taken < 0.03f)
            {
                // no depth of its own: what it lets through and shows is its surface's, over clear water
                look.Surface = true;
                for (int c = 0; c < 3; c++)
                {
                    look.Filter[c] = Mathf.Clamp01(through[0][c]);
                    look.Film[c] = Mathf.Clamp(black[0][c] / received, 0f, 0.9f);
                }
                look.How = "its author's surface over clear water (" + (lit ? "lit" : "not lit") + "; " + seen + ")";
                return look;
            }
            float cover = 1f - lets;
            // a little held back at the surface beside a water that clouds with depth is the fit's error, not a layer
            if (cover < 0.2f)
                cover = 0f;
            for (int c = 0; c < 3; c++)
            {
                body[c] = Mathf.Clamp(Mathf.Max((black[last][c] - black[0][c]) / taken, 0f), 0f, 10f);
                film[c] = cover > 0f ? Mathf.Clamp((black[0][c] - body[c] * Mathf.Max(lets - Luminance(through[0]), 0f)) / received, 0f, 0.9f) : 0f;
                body[c] = Mathf.Clamp(body[c] / received, 0f, 0.9f);
            }
            float bodyGrey = Mathf.Max(Luminance(body), 1e-4f), clearGrey = Luminance(Clear.Sigma);
            for (int c = 0; c < 3; c++)
            {
                int channel = c;
                float own = Fit(i => fades[i][channel], out _);
                // coloured water takes out least of the colour it sends back (wine, a green pond); where the probe says so, as measured
                // (within a factor of two); else evenly, and water's own: red first
                sigma[c] = (own - grey) * (body[c] - bodyGrey) < 0f ? Mathf.Clamp(own, grey * 0.5f, grey * 2f) :
                           Mathf.Max(grey + Clear.Sigma[c] - clearGrey, 0.02f);
            }
            look.Sigma = sigma;
            look.Body = body;
            look.Film = film;
            look.Filter = Vector3.one * (1f - cover);
            look.How = "as its author's shader draws it (" + (lit ? "lit" : "not lit") + "; " + seen + ")";
            return look;
        }

        /// <summary>Unity is going or the bridge is switched off: the probe's objects away.</summary>
        internal static void Forget()
        {
            foreach (GameObject o in new[] { _surface, _bed, _cameraObject, _lightObject })
                if (o != null)
                    UnityEngine.Object.Destroy(o);
            if (_bedMaterial != null)
                UnityEngine.Object.Destroy(_bedMaterial);
            _surface = _bed = _cameraObject = _lightObject = null;
        }
    }
}
