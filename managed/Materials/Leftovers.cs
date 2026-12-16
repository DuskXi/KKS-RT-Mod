// KKS RT Bridge, 2026-11-11 (the generality audit, C1 / E6): materials left on their own shaders - no rule and no property
// signature takes them over (a mod's toon glasses, a studio prop's additive lens, Koikatsu's eyebrows and tears, a studio sky
// prop) - are lit by Unity at the game's own scale, while everything the bridge lights is drawn at the scene's (a room or a
// studio scene x90, a night x2500): they came out black in the studio (eyes, brows, gloves) and glowed at night. Their tint is
// scaled by how much brighter the bridge draws the key light than Unity has it (the scale the author's picture needs to sit
// among ours: 1 by day outdoors, about 90 in the studio, a small fraction at night). The values are put back when the scale
// goes, when the material is taken over, and around saves (Perf/SaveGuard through UnifiedShading.SuspendForSave).
// Two kinds: a surface (drawn before the transparent queue: brows, emblems, a prop's body) is lit, so it takes the key light's
// scale; an overlay drawn in the transparent queues from 3000 (a studio lens glow, an additive glow card, a see-through
// silhouette, tears and glasses on a matcap) was made for the screen, so it is shown on the screen as its author saw it: divided
// by the camera's exposure (scaled by the key light it was a blinding glow in the studio, then spread by the glare).

using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class Leftovers
    {
        private static readonly int[] ColourIds =
        {
            Shader.PropertyToID("_Color"), Shader.PropertyToID("_TintColor"), Shader.PropertyToID("_Tint"),
            Shader.PropertyToID("_EmissionColor"),
        };
        private static readonly int[] FloatIds = { Shader.PropertyToID("_Exposure") };
        private static readonly int ColorMaskId = Shader.PropertyToID("_ColorMask");
        private static readonly string[] MaskColourNames = { "_Color2", "_Color3", "_Color1_2", "_Color2_2", "_Color3_2" };
        private static readonly int[] MaskColourIds = System.Array.ConvertAll(MaskColourNames, Shader.PropertyToID);

        private sealed class Saved
        {
            internal bool Overlay;
            internal float Power = 1f; // 2026-11-12: the picture goes as the colours' scale to this power (ColourPower)
            internal readonly List<KeyValuePair<int, Color>> Colours = new List<KeyValuePair<int, Color>>();
            internal readonly List<KeyValuePair<int, float>> Floats = new List<KeyValuePair<int, float>>();
        }

        private static readonly Dictionary<Material, Saved> Materials = new Dictionary<Material, Saved>();
        private static float _scale = 1f, _applied = 1f, _display = 1f, _displayApplied = 1f;
        private static bool _suspended;

        internal static int Count => Materials.Count;

        internal static bool Contains(Material material) => material != null && Materials.ContainsKey(material); // 2026-11-14

        // 2026-11-14 (Diagnostics/GameShaderInputs): the leftovers now - by shader, how many, the scale they are drawn at
        internal static string DescribeForDiagnostics(int max)
        {
            var byShader = new Dictionary<string, int>();
            var sb = new System.Text.StringBuilder("leftovers ").Append(Materials.Count).Append(" at x").Append(_applied.ToString("0.###"))
                .Append(" (overlays x").Append(_displayApplied.ToString("0.###")).Append(_suspended ? ", suspended" : "").Append("):");
            foreach (KeyValuePair<Material, Saved> e in Materials)
            {
                if (e.Key == null || e.Key.shader == null)
                    continue;
                string key = e.Key.shader.name + (e.Value.Overlay ? " (overlay)" : "");
                byShader[key] = byShader.TryGetValue(key, out int n) ? n + 1 : 1;
            }
            int shown = 0;
            foreach (KeyValuePair<string, int> e in byShader.OrderByDescending(k => k.Value))
            {
                if (shown++ >= max)
                    break;
                sb.Append(' ').Append(e.Key).Append(" x").Append(e.Value).Append(',');
            }
            return sb.ToString().TrimEnd(',');
        }

        // 2026-11-12: the overlays, for the eye's meter (RtBridgePlugin.UpdateOverlayMask: left out of it)
        // 2026-12-12: and those taken over (RoomOverlay: RtBridgePlugin.Overlays.cs, which counts them here)
        // 2026-12-13: one of its colours as its author set it, while the bridge scales it (the rays' light takes this, not the
        // scaled one: an overlay's glow scaled over the exposure held the exposure where it was)
        internal static bool OwnColour(Material material, int id, out Color colour)
        {
            colour = default(Color);
            if (material == null || !Materials.TryGetValue(material, out Saved saved))
                return false;
            foreach (KeyValuePair<int, Color> kv in saved.Colours)
                if (kv.Key == id)
                {
                    colour = kv.Value;
                    return true;
                }
            return false;
        }

        internal static bool IsLeftOverlay(Material material) => material != null && Materials.TryGetValue(material, out Saved saved) && saved.Overlay;

        internal static bool IsOverlay(Material material) =>
            material != null && (Materials.TryGetValue(material, out Saved saved) && saved.Overlay ||
                                 OverlaysTaken > 0 && material.shader != null && material.shader.name == "KKSUnified/RoomOverlay" ||
                                 WaterMirrorsDome && material.shader != null && material.shader.name == "KKSUnified/RoomWater");
        // 2026-12-13: water that mirrors a sky dome shown as its author saw it is as bright as that, over the exposure: metered, the
        // exposure followed it and it the exposure, down to a thousandth (a studio night garden with a pond)
        internal static bool WaterMirrorsDome;

        internal static int OverlaysTaken;

        internal static int OverlayCount
        {
            get
            {
                int n = OverlaysTaken;
                foreach (KeyValuePair<Material, Saved> e in Materials)
                    if (e.Value.Overlay)
                        n++;
                return n;
            }
        }

        private static readonly Dictionary<Shader, bool> AdditiveShaders = new Dictionary<Shader, bool>();
        private static readonly Dictionary<Shader, bool> CoverShaders = new Dictionary<Shader, bool>();

        // 2026-12-13: the studio's items glow by a strength of their own (_EmissionPower, the item panel's slider) that no one here
        // read: the moon, the neon, every "glow" item came out unlit once taken over - and a blackboard whose strength is 0 glowed by
        // the colour left beside it. What the strength does is measured in the dark: own, the item's own picture glowing; byColour, its
        // emission map and colour. By shader and detail mask (it may say where)
        private static readonly Dictionary<string, Vector2> GlowResponses = new Dictionary<string, Vector2>();

        // 2026-12-13: what an item's own strength lights of it, drawn on its own shader in the dark with and without (a sword's runes, not
        // its whole blade): its emission map, as bright as it shows at strength 1. One for all that look alike. peak: its brightest
        private static readonly Dictionary<string, KeyValuePair<Texture2D, float>> GlowPictures = new Dictionary<string, KeyValuePair<Texture2D, float>>();

        internal static Texture2D GlowPicture(Material material, out float peak)
        {
            var key = new System.Text.StringBuilder().Append(material.shader.GetInstanceID());
            foreach (string name in new[] { "_MainTex", "_DetailMask", "_ColorMask", "_EmissionMap" })
                if (material.HasProperty(name) && material.GetTexture(name) is Texture t)
                    key.Append('|').Append(t.GetInstanceID());
            foreach (string name in new[] { "_Color", "_Color2", "_Color3", "_EmissionColor" })
                if (material.HasProperty(name))
                    key.Append('|').Append(material.GetColor(name).ToString("F2"));
            string text = key.ToString();
            if (GlowPictures.TryGetValue(text, out KeyValuePair<Texture2D, float> known))
            {
                peak = known.Value;
                return known.Key;
            }
            const int Size = 128;
            Material probe = null;
            Texture2D picture = null;
            peak = 0f;
            try
            {
                probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                probe.SetFloat("_EmissionPower", 1f);
                Color[] with = ProbeColours(probe, Color.black, 0f, Size);
                probe.SetFloat("_EmissionPower", 0f);
                Color[] without = ProbeColours(probe, Color.black, 0f, Size);
                var bright = new float[with.Length];
                for (int i = 0; i < with.Length; i++)
                {
                    Color c = with[i] - without[i];
                    c = new Color(Clean(c.r), Clean(c.g), Clean(c.b), 1f);
                    with[i] = c;
                    bright[i] = c.maxColorComponent;
                }
                System.Array.Sort(bright);
                peak = bright[bright.Length * 99 / 100]; // (a few stray texels are no lamp)
                picture = new Texture2D(Size, Size, TextureFormat.RGBAHalf, true, true)
                    { name = material.name + " glow", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
                picture.SetPixels(with);
                picture.Apply(true, false);
            }
            catch (System.Exception)
            {
                peak = 0f;
            }
            finally
            {
                if (probe != null)
                    Object.Destroy(probe);
            }
            if (peak < 0.05f && picture != null)
            {
                Object.Destroy(picture);
                picture = null;
            }
            GlowPictures[text] = new KeyValuePair<Texture2D, float>(picture, peak);
            return picture;
        }

        private static float Clean(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0f : Mathf.Clamp(v, 0f, 64f);

        // those no material wears any more (a scene gone) go; called with ForgetOwnerless. A dark one keeps its figure only
        private static readonly List<KeyValuePair<Material, Texture2D>> GlowWearers = new List<KeyValuePair<Material, Texture2D>>();

        internal static void WearGlow(Material material, Texture2D picture) => GlowWearers.Add(new KeyValuePair<Material, Texture2D>(material, picture));

        private static void ForgetOwnerlessGlows()
        {
            if (GlowPictures.Count == 0)
                return;
            GlowWearers.RemoveAll(w => w.Key == null || w.Value == null || !w.Key.HasProperty("_EmissionMap") || w.Key.GetTexture("_EmissionMap") != w.Value);
            var worn = new HashSet<Texture2D>();
            foreach (KeyValuePair<Material, Texture2D> w in GlowWearers)
                worn.Add(w.Value);
            foreach (string key in GlowPictures.Keys.ToList())
            {
                Texture2D picture = GlowPictures[key].Key;
                if (ReferenceEquals(picture, null) || worn.Contains(picture))
                    continue;
                if (picture != null)
                    Object.Destroy(picture);
                GlowPictures.Remove(key);
            }
        }

        internal static void ForgetGlowPictures()
        {
            GlowWearers.Clear();
            foreach (KeyValuePair<string, KeyValuePair<Texture2D, float>> e in GlowPictures)
                if (e.Value.Key != null)
                    Object.Destroy(e.Value.Key);
            GlowPictures.Clear();
        }

        internal static void GlowResponse(Material material, out float own, out float byColour)
        {
            Texture mask = material.HasProperty("_DetailMask") ? material.GetTexture("_DetailMask") : null;
            string key = material.shader.GetInstanceID() + ":" + (mask != null ? mask.GetInstanceID() : 0) + (material.IsKeywordEnabled("_EMISSION") ? "e" : "");
            if (!GlowResponses.TryGetValue(key, out Vector2 response))
            {
                Material probe = null;
                try
                {
                    if (_solidBlack == null)
                        _solidBlack = Solid(Color.black);
                    if (_solidWhite == null)
                        _solidWhite = Solid(Color.white);
                    probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                    if (probe.HasProperty("_EmissionColor"))
                        probe.SetColor("_EmissionColor", Color.white);
                    if (probe.HasProperty("_EmissionMap"))
                        probe.SetTexture("_EmissionMap", _solidWhite);
                    float Adds()
                    {
                        probe.SetFloat("_EmissionPower", 0f);
                        float without = ProbeByCamera(probe, Color.black, 0f);
                        probe.SetFloat("_EmissionPower", 1f);
                        return ProbeByCamera(probe, Color.black, 0f) - without;
                    }
                    Neutral(probe, _solidBlack, Color.black);
                    float dark = Adds();
                    Neutral(probe, _solidWhite, Color.white);
                    float white = Adds();
                    response = new Vector2(Mathf.Max(white - dark, 0f), Mathf.Max(dark, 0f));
                    if (float.IsNaN(response.x) || float.IsNaN(response.y))
                        response = Vector2.zero;
                }
                catch (System.Exception)
                {
                    response = Vector2.zero;
                }
                finally
                {
                    if (probe != null)
                        Object.Destroy(probe);
                }
                GlowResponses[key] = response;
                AdditiveLog?.Invoke("Leftovers: shader '" + material.shader.name + "' (" + (mask != null ? mask.name : "no detail mask") + ") glows per unit of _EmissionPower: its own picture x" +
                                    response.x.ToString("0.###") + ", its emission map and colour x" + response.y.ToString("0.###"));
            }
            own = response.x;
            byColour = response.y;
        }
        internal static float DisplayScale => _display; // one over the camera's exposure now
        internal static bool SkyAsSeen = true; // with [Unified lighting] Glows and particles taken over

        // 2026-12-12: proven to lie over what is behind it by its alpha (made solid, nothing comes through)
        internal static bool ProvenCover(Material material)
        {
            if (material == null || material.shader == null)
                return false;
            AdditiveShader(material);
            return CoverShaders.TryGetValue(material.shader, out bool covers) && covers;
        }

        // 2026-11-11: does the shader add its light to what is behind it (a glow, a magic circle, a lens flare: an emitter) or
        // blend over it (a see-through surface)? Its blend state cannot be read at run time (and its properties look alike: the
        // studio's main_item_studio_add and main_item_studio_alpha both carry _MainTex and three colours), so it is measured, once
        // per shader. Both windings are drawn (culling). Main thread, outside a camera's rendering.
        // 2026-11-12: by how much of the backdrop comes through: the quad drawn black and solid (an opaque black texture, alpha
        // and colours at 1) over mid grey and over black - an additive one leaves the backdrop as it was (the two differ by the
        // grey), anything that covers it differs by nothing, whatever it draws itself. Measured: Koikatsu's clothes shader
        // (main_clothes_item, a solid lit pass) drew its shade and specular colours from the black probe brighter than the grey,
        // and the old one-backdrop test (with Unity's black texture, alpha 0) took it as a glow: a studio fan and a cat bag
        // were left on Unity's light as overlays, black in the night scene
        private static Texture2D _solidBlack;

        // 2026-11-12 (generality review T13): the probe above neutralises the colours and alphas it knows by name; a blended shader
        // whose opacity sits in another property (an _Opacity, a mask texture) let the grey through and was taken as a glow.
        // Confirmed on the material as it is: an additive one lets all of what is behind it through (Leftovers.SeeThrough near 1),
        // a blended one only what its alpha leaves
        internal static bool Additive(Material material)
        {
            return AdditiveShader(material) && SeeThrough(material) > 0.9f;
        }

        private static bool AdditiveShader(Material material)
        {
            Shader shader = material != null ? material.shader : null;
            if (shader == null)
                return false;
            if (AdditiveShaders.TryGetValue(shader, out bool additive))
                return additive;
            Material probe = null;
            float overGrey = float.NaN, overBlack = float.NaN, whiteOverGrey = float.NaN;
            try
            {
                if (_solidBlack == null)
                    _solidBlack = Solid(Color.black);
                if (_solidWhite == null)
                    _solidWhite = Solid(Color.white);
                probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                Neutral(probe, _solidBlack, Color.black);
                overGrey = ProbeByCamera(probe, new Color(0.5f, 0.5f, 0.5f, 1f), 1f);
                overBlack = ProbeByCamera(probe, Color.black, 1f);
                // 2026-11-12: and that it draws at all - white in, over the grey: an additive one adds to it. A probe that drew
                // nothing also leaves all of the grey through: it read as a glow (the main game's immediate-mode probe, every
                // character material). Not shown to add: covering, as its passes declare
                Neutral(probe, _solidWhite, Color.white);
                whiteOverGrey = ProbeByCamera(probe, new Color(0.5f, 0.5f, 0.5f, 1f), 1f);
                CoverShaders[shader] = overGrey - overBlack < 0.05f && whiteOverGrey > 0.05f; // solid, it holds all of the grey back (and draws)
                // all of the grey through (0.5 apart): added to it; a little held back still counts (a glow's own fade)
                additive = overGrey - overBlack > 0.4f && whiteOverGrey - 0.5f > 0.02f;
            }
            catch (System.Exception)
            {
                additive = false;
            }
            finally
            {
                if (probe != null)
                    Object.Destroy(probe);
            }
            AdditiveShaders[shader] = additive;
            AdditiveLog?.Invoke("Leftovers: shader '" + shader.name + "' measured " + (additive ? "additive (a glow: shown as its author saw it)" : "covering what is behind it") +
                                " (black in: over grey " + overGrey.ToString("0.###") + ", over black " + overBlack.ToString("0.###") +
                                "; white in over grey " + whiteOverGrey.ToString("0.###") + ")");
            return additive;
        }

        private static Texture2D _solidWhite;

        private static Texture2D Solid(Color colour)
        {
            var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
            texture.SetPixels(new[] { colour, colour, colour, colour });
            texture.Apply(false, true);
            return texture;
        }

        // the probe's copy with the colours and alphas it knows by name set to one colour, solid
        private static void Neutral(Material probe, Texture2D texture, Color colour)
        {
            if (probe.HasProperty("_MainTex"))
                probe.SetTexture("_MainTex", texture);
            foreach (string name in new[] { "_Color", "_Color2", "_Color3", "_TintColor" })
                if (probe.HasProperty(name))
                    probe.SetColor(name, new Color(colour.r, colour.g, colour.b, 1f));
            foreach (string alpha in new[] { "_alpha", "_Alpha" })
                if (probe.HasProperty(alpha))
                    probe.SetFloat(alpha, 1f);
        }

        // the measurement's log line (UnifiedShading sets it)
        internal static System.Action<string> AdditiveLog;

        // 2026-11-13 (the zipmod shader census, ShaderCensus.cs): a census asks about shaders no real material uses (loaded from a
        // mod's bundle for the question, unloaded after) through temporary materials made from them. What its measurements add to
        // the memories here is forgotten when it ends - nothing of it reused for a real material, no shader of it kept - and its
        // log lines are left out. Made and ended on the main thread around one question (no frame in between)
        internal sealed class Scratch : System.IDisposable
        {
            private readonly List<System.Action> _restore = new List<System.Action>();
            private readonly System.Action<string> _log;

            internal Scratch()
            {
                _log = AdditiveLog;
                AdditiveLog = null;
                Keep(AdditiveShaders);
                Keep(SeeThroughs);
                Keep(NoRegions);
                Keep(SeeThroughsByContent);
                Keep(MultiplyShaders);
                Keep(ShadersDraw);
                Keep(LitShaders);
                Keep(LitMeasured);
                Keep(LitTries);
                Keep(Powers);
                Keep(PowerTries);
            }

            private void Keep<TKey, TValue>(Dictionary<TKey, TValue> memory)
            {
                var before = new Dictionary<TKey, TValue>(memory, memory.Comparer);
                _restore.Add(() =>
                {
                    memory.Clear();
                    foreach (KeyValuePair<TKey, TValue> e in before)
                        memory[e.Key] = e.Value;
                });
            }

            public void Dispose()
            {
                foreach (System.Action restore in _restore)
                    restore();
                _restore.Clear();
                AdditiveLog = _log;
            }
        }

        private static readonly Dictionary<int, float> SeeThroughs = new Dictionary<int, float>();
        private static readonly Dictionary<int, bool> NoRegions = new Dictionary<int, bool>();

        // 2026-11-12: does a mask texture hold no regions - one colour throughout (read from a 16 x 16 copy on the GPU, every
        // channel within 0.02), or too small to draw any (16 texels or fewer a side)? A placeholder mask, whatever it is called
        internal static bool HoldsNoRegions(Texture texture)
        {
            if (texture == null)
                return true;
            if (texture.width <= 16 && texture.height <= 16)
                return true;
            int key = texture.GetInstanceID();
            if (NoRegions.TryGetValue(key, out bool none))
                return none;
            RenderTexture before = RenderTexture.active, target = null;
            Texture2D read = null;
            none = false;
            try
            {
                target = RenderTexture.GetTemporary(16, 16, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read = new Texture2D(16, 16, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, 16f, 16f), 0, 0, false);
                read.Apply(false);
                Color min = new Color(9f, 9f, 9f, 9f), max = new Color(-9f, -9f, -9f, -9f);
                foreach (Color c in read.GetPixels())
                {
                    min = new Color(Mathf.Min(min.r, c.r), Mathf.Min(min.g, c.g), Mathf.Min(min.b, c.b), 0f);
                    max = new Color(Mathf.Max(max.r, c.r), Mathf.Max(max.g, c.g), Mathf.Max(max.b, c.b), 0f);
                }
                none = max.r - min.r < 0.02f && max.g - min.g < 0.02f && max.b - min.b < 0.02f;
            }
            catch (System.Exception)
            {
                none = false;
            }
            finally
            {
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                if (read != null)
                    Object.Destroy(read);
            }
            NoRegions[key] = none;
            return none;
        }

        // a texture's mean alpha, read from an 8 x 8 copy on the GPU (the textures are not readable); 1 when it cannot be read
        private static float MeanAlpha(Texture texture)
        {
            RenderTexture before = RenderTexture.active, target = null;
            Texture2D read = null;
            try
            {
                target = RenderTexture.GetTemporary(8, 8, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                Graphics.Blit(texture, target);
                RenderTexture.active = target;
                read = new Texture2D(8, 8, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, 8f, 8f), 0, 0, false);
                read.Apply(false);
                float sum = 0f;
                int n = 0;
                foreach (Color c in read.GetPixels())
                    if (!float.IsNaN(c.a) && !float.IsInfinity(c.a))
                    {
                        sum += Mathf.Clamp01(c.a);
                        n++;
                    }
                return n > 0 ? sum / n : 1f;
            }
            catch (System.Exception)
            {
                return 1f;
            }
            finally
            {
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                if (read != null)
                    Object.Destroy(read);
            }
        }

        // the mean of the finite pixels (NaN when there are none)
        private static float FiniteMean(Texture2D read)
        {
            float sum = 0f;
            int n = 0;
            foreach (Color c in read.GetPixels())
            {
                float v = (c.r + c.g + c.b) / 3f;
                if (!float.IsNaN(v) && !float.IsInfinity(v))
                {
                    sum += v;
                    n++;
                }
            }
            return n > 0 ? sum / n : float.NaN;
        }

        // 2026-11-12 (generality review: the rays' glass came from Unity's Standard only, and an else-if left even that opaque):
        // how much of what is behind a see-through surface comes through it - the material drawn as it is (its textures,
        // colours, alpha and its shader's own blend) over black and over white, the difference what passes (0: it covers what
        // is behind, 1: not there). Once per material.
        // 2026-11-12 (the studio: a speech bubble's white shape, a third of its texture, measured 0.69 - its holes averaged in
        // with the shape at a coarse mip, and the solid bubble was taken for glass): what comes through where the surface is.
        // Drawn 32 x 32; a pixel all of whose backdrop comes through is a hole (not the surface), the others say how much
        // passes there, and the middle of those counts (a cut-out's soft edge pixels do not make it glass)
        // 2026-11-12: how much of the probe the material covers as drawn (pixels where not all of the backdrop comes through), not
        // remembered; NaN when nothing finite came out
        private static float Covers(Material material)
        {
            const int size = 32;
            float[] black = ProbePixels(material, Color.black, 1f, size), white = ProbePixels(material, Color.white, 1f, size);
            int finite = 0, covered = 0;
            for (int i = 0; i < black.Length; i++)
            {
                if (float.IsNaN(black[i]) || float.IsNaN(white[i]))
                    continue;
                finite++;
                if (Mathf.Clamp01(white[i] - black[i]) < 0.98f)
                    covered++;
            }
            return finite > 0 ? covered / (float)finite : float.NaN;
        }

        // 2026-11-12 (the nose lines drawn as solid blocks): does the material, moved to this unified shader, cover no more of what
        // is behind it than it does on its own? The unified shaders blend by their texture's alpha; a shader whose see-through
        // lies elsewhere (Koikatsu's nose line: a white texture of alpha 1 with a dark line, made see-through by its own blend)
        // came out a block of its colour over the whole mesh. Its properties matched (coverage 1.00); what it draws did not.
        // Measured on the material as it is, with its own textures: drawn by its shader and by the target, the share of the probe
        // each covers. Unknown (nothing finite either way): yes
        internal static bool KeepsCoverage(Material material, Shader target, out float own, out float theirs)
        {
            own = theirs = float.NaN;
            if (material == null || material.shader == null || target == null)
                return true;
            Material copy = null;
            try
            {
                own = Covers(material);
                copy = new Material(material) { hideFlags = HideFlags.HideAndDontSave, shader = target };
                theirs = Covers(copy);
            }
            catch (System.Exception)
            {
                return true;
            }
            finally
            {
                if (copy != null)
                    Object.Destroy(copy);
            }
            if (float.IsNaN(own) || float.IsNaN(theirs))
                return true;
            return theirs <= own + 0.25f;
        }

        // 2026-11-12 (a studio scene of 33 characters at one frame a second: one prop's material, copied for each of its 1046
        // instances, measured 1046 times - a render and a read back each, the CPU waiting on the GPU): what a material draws
        // is decided by its shader, keywords, queue and property values; copies alike in all of them are measured once
        private static readonly Dictionary<long, float> SeeThroughsByContent = new Dictionary<long, float>();

        internal static long ContentKey(Material material)
        {
            Shader shader = material.shader;
            unchecked
            {
                long h = 1469598103934665603L;
                void Mix(long v) { h = (h ^ v) * 1099511628211L; }
                Mix(shader.GetInstanceID());
                Mix(material.renderQueue);
                foreach (string keyword in material.shaderKeywords)
                    Mix(keyword.GetHashCode());
                int count = shader.GetPropertyCount();
                for (int i = 0; i < count; i++)
                {
                    int id = shader.GetPropertyNameId(i);
                    switch (shader.GetPropertyType(i))
                    {
                        case UnityEngine.Rendering.ShaderPropertyType.Color:
                            Color c = material.GetColor(id);
                            Mix(c.r.GetHashCode()); Mix(c.g.GetHashCode()); Mix(c.b.GetHashCode()); Mix(c.a.GetHashCode());
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Vector:
                            Vector4 v = material.GetVector(id);
                            Mix(v.GetHashCode());
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Float:
                        case UnityEngine.Rendering.ShaderPropertyType.Range:
                            Mix(material.GetFloat(id).GetHashCode());
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Texture:
                            Texture t = material.GetTexture(id);
                            Mix(t != null ? t.GetInstanceID() : 0);
                            Mix(material.GetTextureScale(id).GetHashCode());
                            Mix(material.GetTextureOffset(id).GetHashCode());
                            break;
                    }
                }
                return h;
            }
        }

        internal static float SeeThrough(Material material)
        {
            if (material == null || material.shader == null)
                return 0f;
            int key = material.GetInstanceID();
            if (SeeThroughs.TryGetValue(key, out float passes))
                return passes;
            long content = ContentKey(material);
            if (SeeThroughsByContent.TryGetValue(content, out passes))
            {
                SeeThroughs[key] = passes;
                return passes;
            }
            Shader shader = material.shader;
            float overBlack = float.NaN, overWhite = float.NaN, covers = 0f;
            passes = 0f;
            try
            {
                const int size = 32;
                float[] black = ProbePixels(material, Color.black, 1f, size), white = ProbePixels(material, Color.white, 1f, size);
                var through = new List<float>();
                double sumBlack = 0, sumWhite = 0;
                int finite = 0;
                for (int i = 0; i < black.Length; i++)
                {
                    if (float.IsNaN(black[i]) || float.IsNaN(white[i]))
                        continue;
                    finite++;
                    sumBlack += black[i];
                    sumWhite += white[i];
                    float t = Mathf.Clamp01(white[i] - black[i]);
                    if (t < 0.98f)
                        through.Add(t);
                }
                float measured = float.NaN;
                if (finite > 0)
                {
                    overBlack = (float)(sumBlack / finite);
                    overWhite = (float)(sumWhite / finite);
                    covers = through.Count / (float)finite;
                    if (through.Count == 0)
                        measured = 1f; // nothing there (or nothing drawn): all of the backdrop through
                    else
                    {
                        through.Sort();
                        measured = through[through.Count / 2];
                    }
                }
                // nothing finite drawn (a pass that needs more of the scene than the probe gives: Unity's Standard): the alpha the
                // material declares by Unity's convention, its colour's times its main texture's (glass keeps it in the texture:
                // by the colour alone every such window was solid)
                if (float.IsNaN(measured) || float.IsInfinity(measured))
                {
                    float alpha = material.HasProperty("_Color") ? material.GetColor("_Color").a : 1f;
                    Texture main = material.HasProperty("_MainTex") ? material.mainTexture : null;
                    if (main != null)
                        alpha *= MeanAlpha(main);
                    measured = 1f - alpha;
                }
                passes = Mathf.Clamp01(measured);
            }
            catch (System.Exception)
            {
                passes = 0f;
            }
            SeeThroughs[key] = passes;
            SeeThroughsByContent[content] = passes;
            AdditiveLog?.Invoke("Leftovers: material '" + material.name + "' (shader '" + shader.name + "') measured: " + passes.ToString("0.##") +
                                " of what is behind it comes through where it is (" + covers.ToString("0.##") + " of the probe; over black " +
                                overBlack.ToString("0.###") + ", over white " + overWhite.ToString("0.###") + ")");
            return passes;
        }

        // 2026-11-11 (the generality audit: what a material is, by what it declares): a solid surface is one whose RenderType
        // says Opaque or TransparentCutout, whatever its queue (the studio's props are cut-out surfaces drawn at queues 3000 -
        // 4904); without a RenderType, the queue as before (below 2501)
        // 2026-11-12 (generality review T14 / G32): one answer for "does it cover what is behind it". What the material declares
        // where Unity defines it (Transparent: no; TransparentCutout: yes); an "Opaque" or a type Unity does not know (Koikatsu's
        // "Custom", none) in the opaque queues: yes; past them, measured (Koikatsu's glasses and tears say Opaque at 4010 and
        // blend; a "Custom" studio prop at 3000 can cover). Before, "Custom" was never solid: the tongue and teeth (main_clothes_item
        // at 2350) were taken as layers over the face
        internal static bool SolidSurface(Material material)
        {
            string type = material.GetTag("RenderType", false, "");
            int queue = material.renderQueue;
            if (queue >= 5000 || type == "Transparent")
                return false;
            if (type == "TransparentCutout")
                return true;
            if (queue <= 2500)
                return true;
            // nothing at all came out of the probe (all of the backdrop through: our RoomStandard on a studio prop's shoe, a
            // shader that needs more of the scene than the probe gives) reads as "not known": then what it declares
            float seen = SeeThrough(material);
            if (seen >= 0.98f)
                return type == "Opaque" && !Invisible(material); // 2026-11-12: unless proven invisible (its shader draws)
            return seen <= 0.05f;
        }

        // 2026-11-17 (the realistic / photoreal line's studio check, cs0006226): the studio sorts its props past the opaque queues
        // (4904, 4907) whatever their shader draws. Taken over at that queue, a solid prop or floor is drawn after the opaque pass
        // and is missing from the camera's depth texture, from which the rays' screen-space steps (occlusion, the half-size
        // surface of the light around, reflections) rebuild the surface: they read what lies behind it (the studio's 100 m floor
        // in blocks of light and dark, its basic-shape walls grey). Solid here: past the opaque queues, writing depth where it
        // says, not blending by the factors it exposes, not an additive glow, and measured covering what is behind it (at most
        // 5 % through). Asked with its own shader still on: ours draws nothing in the probe (and measures as solid)
        internal static bool SolidOutOfSeeThroughQueues = true; // [Debug] Solid parts out of see-through queues (set by the plugin)

        internal static bool SolidPastOpaqueQueues(Material material)
        {
            if (!SolidOutOfSeeThroughQueues || material == null || material.shader == null)
                return false;
            int queue = material.renderQueue;
            if (queue <= 2500 || queue >= 5000)
                return false;
            if (material.HasProperty("_ZWrite") && material.GetFloat("_ZWrite") < 0.5f)
                return false;
            if (material.HasProperty("_SrcBlend") && material.HasProperty("_DstBlend") &&
                !(material.GetInt("_SrcBlend") == (int)UnityEngine.Rendering.BlendMode.One &&
                  material.GetInt("_DstBlend") == (int)UnityEngine.Rendering.BlendMode.Zero))
                return false;
            if (Additive(material))
                return false;
            return SeeThrough(material) <= 0.05f;
        }

        // the queue such a part is drawn at once taken over: Unity's alpha-test queue, in the opaque pass and the depth texture,
        // after the opaque surfaces (a cut-out part among them is drawn as such)
        internal const int SolidPartQueue = 2450;

        // 2026-11-12 (the census): a material whose blend, by the factors it exposes (Unity's Standard and the shaders written
        // after it), keeps what is behind it whole - source x 0 + destination x 1 - draws nothing to the picture: another
        // plugin's shadow-only stand-in (the Graphics port's shadow proxy on 800 of 800 characters' faces and bodies). Not a
        // part left untaken
        internal static bool DrawsNothing(Material material) =>
            material != null && material.HasProperty("_SrcBlend") && material.HasProperty("_DstBlend") &&
            material.GetInt("_SrcBlend") == (int)UnityEngine.Rendering.BlendMode.Zero &&
            material.GetInt("_DstBlend") == (int)UnityEngine.Rendering.BlendMode.One;

        // 2026-11-12 (a studio portrait: its girl in the dark of the rays while the key light shone on her face): a material
        // that draws nothing one sees - all of what is behind it comes through - while its shader does draw (a copy made solid and
        // white shows over black): an author's prop faded to nothing, not a shader the probe cannot draw. Not there for the rays
        // (before, every such prop passed 95 % and stopped 5 %, and a studio scene's layers of them added up to a wall)
        internal static bool Invisible(Material material)
        {
            if (material == null || material.shader == null)
                return false;
            if (DrawsNothing(material))
                return true;
            return SeeThrough(material) >= 0.98f && ShaderDraws(material);
        }

        private static readonly Dictionary<Shader, bool> BehindShaders = new Dictionary<Shader, bool>();

        // 2026-12-12: does the shader draw a surface's back (its Cull cannot be read)? A material seen from behind, over black and
        // over white: it shows something, or holds something back. Once per shader; only asked of see-through ones
        internal static bool SeenFromBehind(Material material)
        {
            Shader shader = material != null ? material.shader : null;
            if (shader == null)
                return false;
            if (BehindShaders.TryGetValue(shader, out bool seen))
                return seen;
            try
            {
                float[] black = ProbePixels(material, Color.black, 1f, 16, true), white = ProbePixels(material, Color.white, 1f, 16, true);
                float most = 0f;
                for (int i = 0; i < black.Length; i++)
                    if (!float.IsNaN(black[i]) && !float.IsNaN(white[i]))
                        most = Mathf.Max(most, Mathf.Max(black[i], 1f - white[i]));
                seen = most > 0.02f;
            }
            catch (System.Exception)
            {
                seen = false;
            }
            BehindShaders[shader] = seen;
            return seen;
        }

        private static readonly Dictionary<Shader, bool> MultiplyShaders = new Dictionary<Shader, bool>();

        // 2026-11-12 (the realistic line: a nose drawn as a solid orange block, another as a black bar): a shader that multiplies
        // what is behind it - it only darkens, it never covers with a colour of its own: Koikatsu's nose lines. Measured once
        // per shader: made solid and white it draws nothing over black (anything times black is black), made solid and black it
        // darkens a grey backdrop, and white does not brighten it. Taken over by an alpha-blended protocol (FaceOverlayPlus,
        // blending by its texture's alpha, which the nose line's texture holds at 1 everywhere) the whole mesh came out in its
        // colour; such a shader keeps its own
        internal static bool Multiplies(Material material)
        {
            Shader shader = material != null ? material.shader : null;
            if (shader == null)
                return false;
            if (MultiplyShaders.TryGetValue(shader, out bool multiplies))
                return multiplies;
            Material probe = null;
            float whiteOverBlack = float.NaN, blackOverGrey = float.NaN, whiteOverGrey = float.NaN;
            try
            {
                if (_solidWhite == null)
                    _solidWhite = Solid(Color.white);
                if (_solidBlack == null)
                    _solidBlack = Solid(Color.black);
                var grey = new Color(0.5f, 0.5f, 0.5f, 1f);
                probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                Neutral(probe, _solidWhite, Color.white);
                whiteOverBlack = ProbeByCamera(probe, Color.black, 1f);
                whiteOverGrey = ProbeByCamera(probe, grey, 1f);
                Neutral(probe, _solidBlack, Color.black);
                blackOverGrey = ProbeByCamera(probe, grey, 1f);
                multiplies = !float.IsNaN(whiteOverBlack) && !float.IsNaN(blackOverGrey) && !float.IsNaN(whiteOverGrey) &&
                             whiteOverBlack < 0.02f && blackOverGrey < 0.45f && whiteOverGrey <= 0.55f &&
                             whiteOverGrey - whiteOverBlack > 0.1f; // the grey comes through white (a black cover would not)
            }
            catch (System.Exception)
            {
                multiplies = false;
            }
            finally
            {
                if (probe != null)
                    Object.Destroy(probe);
            }
            MultiplyShaders[shader] = multiplies;
            AdditiveLog?.Invoke("Leftovers: shader '" + shader.name + "' " + (multiplies ? "multiplies what is behind it (a darkening layer" : "does not multiply") +
                                ": white over black " +
                                    whiteOverBlack.ToString("0.###") + ", black over grey " + blackOverGrey.ToString("0.###") + ", white over grey " +
                                    whiteOverGrey.ToString("0.###") + ")");
            return multiplies;
        }

        private static readonly Dictionary<Shader, bool> ShadersDraw = new Dictionary<Shader, bool>();

        private static bool ShaderDraws(Material material)
        {
            Shader shader = material.shader;
            if (ShadersDraw.TryGetValue(shader, out bool draws))
                return draws;
            Material probe = null;
            float over = float.NaN;
            try
            {
                if (_solidWhite == null)
                    _solidWhite = Solid(Color.white);
                probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                Neutral(probe, _solidWhite, Color.white);
                over = ProbeByCamera(probe, Color.black, 1f);
                draws = !float.IsNaN(over) && over > 0.02f;
            }
            catch (System.Exception)
            {
                draws = false;
            }
            finally
            {
                if (probe != null)
                    Object.Destroy(probe);
            }
            ShadersDraw[shader] = draws;
            AdditiveLog?.Invoke("Leftovers: shader '" + shader.name + "' " + (draws ? "draws" : "draws nothing the probe sees") +
                                " made solid and white (over black " + over.ToString("0.###") + ")");
            return draws;
        }

        // a blended surface by measurement: some of what is behind it comes through, not all (all is "nothing drawn": unknown)
        internal static bool LetsThrough(Material material)
        {
            float seen = SeeThrough(material);
            return seen > 0.05f && seen < 0.98f;
        }

        private static readonly UnityEngine.Rendering.ShaderTagId LightMode = new UnityEngine.Rendering.ShaderTagId("LightMode");
        private static readonly Dictionary<Shader, bool> LitShaders = new Dictionary<Shader, bool>();

        // a pass Unity lights (ForwardBase / Deferred): a lit surface, however see-through; without one an overlay made for the
        // screen (a glow, a lens flare, a silhouette)
        internal static bool Lit(Shader shader)
        {
            if (shader == null)
                return false;
            if (LitShaders.TryGetValue(shader, out bool lit))
                return lit;
            for (int pass = 0; pass < shader.passCount && !lit; pass++)
            {
                string mode = shader.FindPassTagValue(pass, LightMode).name;
                lit = string.Equals(mode, "ForwardBase", System.StringComparison.OrdinalIgnoreCase) || string.Equals(mode, "Deferred", System.StringComparison.OrdinalIgnoreCase);
            }
            LitShaders[shader] = lit;
            return lit;
        }

        private static readonly Dictionary<Shader, bool> LitMeasured = new Dictionary<Shader, bool>();
        private static readonly Dictionary<Shader, int> LitTries = new Dictionary<Shader, int>();

        // 2026-11-12 (the studio's white pictures): a pass tagged for Unity's lights is not yet a lit surface - the studio's
        // picture planes (Shader Forge/main_texture_studio) carry ForwardBase and draw their picture as it is; taken as lit, a
        // backdrop plane lit from behind went black, the meter read the scene 12 stops dark and the picture burnt white. Lit is
        // what the light reaches: the material drawn by a camera of its own with a directional light off and on, once per
        // shader; no difference - unlit. Our own shaders (lit by the bridge, not by Unity's lights) and a material too dark to
        // tell keep what their passes declare
        internal static bool Lit(Material material)
        {
            Shader shader = material != null ? material.shader : null;
            if (!Lit(shader))
                return false;
            if (shader.name.StartsWith("KKSUnified/", System.StringComparison.Ordinal))
                return true;
            if (LitMeasured.TryGetValue(shader, out bool measured))
                return measured;
            // a material too dark to tell (black: off and on both 0) says nothing of its shader: the next one is tried (8 at most)
            LitTries.TryGetValue(shader, out int tries);
            if (tries >= 8)
                return true;
            LitTries[shader] = tries + 1;
            measured = true;
            bool told = false;
            float off = 0f, on = 0f;
            try
            {
                off = DrawLit(material, 0f);
                on = DrawLit(material, 1f);
                float most = Mathf.Max(off, on);
                told = !float.IsNaN(most) && most > 0.01f;
                if (told && Mathf.Abs(on - off) < 0.03f * most)
                    measured = false;
            }
            catch (System.Exception)
            {
                measured = true;
                told = true;
            }
            if (!told)
                return true;
            LitMeasured[shader] = measured;
            AdditiveLog?.Invoke("Leftovers: shader '" + shader.name + "' " + (measured ? "lit by the light" : "not lit by the light (drawn as it is: a picture, a backdrop)") +
                                " (measured: light off " + off.ToString("0.###") + ", on " + on.ToString("0.###") + ")");
            return measured;
        }

        private static float DrawLit(Material material, float intensity)
        {
            float mean = ProbeByCamera(material, Color.black, intensity);
            return float.IsNaN(mean) ? 0f : mean;
        }

        // 2026-11-12 (the census): every probe draws the material this way now - on a quad seen by a camera of its own, under one
        // directional light, over a backdrop of one colour: the mean of the picture (NaN: nothing finite). The immediate-mode
        // probe before (the material's ForwardBase pass set by hand on a quad, Graphics.DrawMeshNow) drew nothing in the main
        // game for nearly every shader - Koikatsu's character shaders, Unity's Standard, our own HairFrontPlus - while it drew
        // them in the studio: all of the backdrop came through, and every character material measured additive, a glow (toon
        // nose lines left on their own shader on 203 of 1100 cards; the takeover highlight called everything an overlay). The
        // camera's probe drew the same shaders in the same session. A camera draws the material as the game's cameras do: Unity
        // picks its passes and sets the light up for them. The quad, camera and light are made once and kept, switched on only
        // for the render (no other code meets a light or a renderer of theirs), on a layer the main camera does not draw, far
        // below the scene
        private static GameObject _probeQuad, _probeCameraObject, _probeLightObject;
        private static MeshRenderer _probeRenderer;
        private static Camera _probeCamera;
        private static Light _probeLight;

        private static float ProbeByCamera(Material material, Color backdrop, float light)
        {
            float[] pixels = ProbePixels(material, backdrop, light, 8);
            double sum = 0;
            int n = 0;
            foreach (float v in pixels)
                if (!float.IsNaN(v))
                {
                    sum += v;
                    n++;
                }
            return n > 0 ? (float)(sum / n) : float.NaN;
        }

        // the probe's picture, size x size, each pixel's mean of red, green and blue (NaN where not finite)
        private static float[] ProbePixels(Material material, Color backdrop, float light, int size, bool fromBehind = false)
        {
            Color[] colours = ProbeColours(material, backdrop, light, size, fromBehind);
            var pixels = new float[colours.Length];
            for (int i = 0; i < colours.Length; i++)
            {
                float v = (colours[i].r + colours[i].g + colours[i].b) / 3f;
                pixels[i] = float.IsNaN(v) || float.IsInfinity(v) ? float.NaN : v;
            }
            return pixels;
        }

        // the same in colour (linear)
        internal static Color[] ProbeColours(Material material, Color backdrop, float light, int size, bool fromBehind = false)
        {
            int layer = 31;
            Camera main = Camera.main;
            while (layer > 8 && main != null && (main.cullingMask & (1 << layer)) != 0)
                layer--;
            Vector3 at = new Vector3(0f, -5000f, 0f);
            if (_probeQuad == null || _probeRenderer == null)
            {
                _probeQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
                _probeQuad.name = "KKS RT probe quad";
                _probeQuad.hideFlags = HideFlags.HideAndDontSave;
                Object.DestroyImmediate(_probeQuad.GetComponent<Collider>());
                _probeRenderer = _probeQuad.GetComponent<MeshRenderer>();
                _probeRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                _probeRenderer.receiveShadows = false;
                _probeRenderer.enabled = false;
            }
            if (_probeLightObject == null || _probeLight == null)
            {
                _probeLightObject = new GameObject("KKS RT probe light") { hideFlags = HideFlags.HideAndDontSave };
                _probeLight = _probeLightObject.AddComponent<Light>();
                _probeLight.type = LightType.Directional;
                _probeLight.color = Color.white;
                _probeLight.shadows = LightShadows.None;
                _probeLight.renderMode = LightRenderMode.ForcePixel;
                _probeLight.enabled = false;
            }
            if (_probeCameraObject == null || _probeCamera == null)
            {
                _probeCameraObject = new GameObject("KKS RT probe camera") { hideFlags = HideFlags.HideAndDontSave };
                _probeCamera = _probeCameraObject.AddComponent<Camera>();
                _probeCamera.enabled = false;
                _probeCamera.orthographic = true;
                _probeCamera.orthographicSize = 0.5f; // the whole quad: its texture over all of it
                _probeCamera.nearClipPlane = 0.1f;
                _probeCamera.farClipPlane = 5f;
                _probeCamera.clearFlags = CameraClearFlags.SolidColor;
                _probeCamera.allowHDR = true;
                _probeCamera.allowMSAA = false;
            }
            _probeQuad.layer = layer;
            _probeQuad.transform.SetPositionAndRotation(at, fromBehind ? Quaternion.Euler(0f, 180f, 0f) : Quaternion.identity);
            _probeLight.cullingMask = 1 << layer;
            _probeLight.intensity = light;
            _probeLightObject.transform.rotation = Quaternion.LookRotation(Vector3.forward); // travelling +z onto the quad's front
            _probeCamera.cullingMask = 1 << layer;
            // 2026-12-12: the backdrop is meant as light (0.5: half); a camera's background is a colour, converted to linear: the mid grey
            // the measures below are written for came out 0.214, and no additive shader was ever measured as one (0.4 of it through)
            _probeCamera.backgroundColor = QualitySettings.activeColorSpace == ColorSpace.Linear ? backdrop.gamma : backdrop;
            _probeCameraObject.transform.SetPositionAndRotation(at + new Vector3(0f, 0f, -1f), Quaternion.LookRotation(Vector3.forward));
            RenderTexture target = null, before = RenderTexture.active;
            Texture2D read = null;
            try
            {
                _probeRenderer.sharedMaterial = material;
                _probeRenderer.enabled = true;
                _probeLight.enabled = light > 0f;
                target = RenderTexture.GetTemporary(size, size, 16, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                _probeCamera.targetTexture = target;
                _probeCamera.Render();
                RenderTexture.active = target;
                read = new Texture2D(size, size, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, size, size), 0, 0, false);
                read.Apply(false);
                return read.GetPixels();
            }
            finally
            {
                _probeRenderer.enabled = false;
                _probeRenderer.sharedMaterial = null;
                _probeLight.enabled = false;
                _probeCamera.targetTexture = null;
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                if (read != null)
                    Object.Destroy(read);
            }
        }
        internal static float Applied => _applied;

        // a material left on its own shader: its tint values remembered, the current scale applied
        // 2026-11-12: the layers Unity lets the key light reach (its culling mask; -1 not known)
        internal static int KeyLightMask = -1;

        // layer: the renderer's (-1 not known). 2026-11-12 (the studio's starry sky white): a surface Unity's key light does not
        // reach - the studio's character light lights its layer 10 alone, a sky dome on another layer shows its own glow and
        // the ambient - is shown as its author saw it, not on the key light's scale (x90 the sky burnt white and the girl
        // before it went black under the exposure it set)
        // 2026-11-18 (the reload leak; the rule: forget by owner): the renderers each remembered material was found
        // on; once all of them are destroyed its own values go back and it is forgotten (ForgetOwnerless, from the room scan).
        // Kept, every load of a scene left its leftovers (and the textures they reference) alive: 27 more a load of minshuku
        private static readonly Dictionary<Material, List<Renderer>> Owners = new Dictionary<Material, List<Renderer>>();
        private static readonly List<Material> OwnerlessScratch = new List<Material>();
        private static readonly List<Material> OwnerCheck = new List<Material>();

        internal static void ForgetOwnerless()
        {
            ForgetOwnerlessGlows();
            OwnerlessScratch.Clear();
            foreach (KeyValuePair<Material, List<Renderer>> kv in Owners)
            {
                // an owner counts while it lives and still uses the material (an outfit change may keep the renderer)
                Material held = kv.Key;
                kv.Value.RemoveAll(r =>
                {
                    if (r == null)
                        return true;
                    r.GetSharedMaterials(OwnerCheck);
                    return !OwnerCheck.Contains(held);
                });
                if (kv.Value.Count == 0 || kv.Key == null || !Materials.ContainsKey(kv.Key))
                    OwnerlessScratch.Add(kv.Key);
            }
            foreach (Material m in OwnerlessScratch)
            {
                Owners.Remove(m);
                if (m == null)
                    Materials.Remove(m);
                else
                    Remove(m); // its own values back (a material asset may be used again), forgotten
            }
            OwnerlessScratch.Clear();
        }

        private static void NoteOwner(Material material, Renderer owner)
        {
            if (owner == null)
                return;
            if (!Owners.TryGetValue(material, out List<Renderer> owners))
                Owners[material] = owners = new List<Renderer>(1);
            if (!owners.Contains(owner))
                owners.Add(owner);
        }

        internal static void Add(Material material, int layer = -1, Renderer owner = null)
        {
            if (material == null)
                return;
            if (Materials.ContainsKey(material))
            {
                NoteOwner(material, owner);
                return;
            }
            var saved = new Saved();
            foreach (int id in FloatIds)
                if (material.HasProperty(id))
                    saved.Floats.Add(new KeyValuePair<int, float>(id, material.GetFloat(id)));
            // 2026-11-12: an exposure multiplies the whole picture the shader draws (Unity's Skybox/Cubemap: texture x _Tint x
            // _Exposure): scaled alone. Both scaled, a studio sky dome took the scale twice - squared, thousands of times over
            // white at the studio's low exposure - and the glare spread it over the whole picture as a white veil
            if (saved.Floats.Count == 0)
                foreach (int id in ColourIds)
                    if (material.HasProperty(id))
                        saved.Colours.Add(new KeyValuePair<int, Color>(id, material.GetColor(id)));
            // 2026-11-12 (generality review T12): Koikatsu's colour mask protocol - the mask's red, green and blue regions take
            // _Color, _Color2 and _Color3 (and a studio prop's patterns their _Color1_2 - _Color3_2): every region's colour on the
            // same scale. Only _Color was scaled: a studio prop's pink in its second colour stayed on Unity's scale beside a white
            // first colour 90 times over, and came out a washed beige
            if (saved.Floats.Count == 0 && material.HasProperty(ColorMaskId))
                foreach (int id in MaskColourIds)
                    if (material.HasProperty(id))
                        saved.Colours.Add(new KeyValuePair<int, Color>(id, material.GetColor(id)));
            if (saved.Colours.Count == 0 && saved.Floats.Count == 0)
                return;
            // an overlay: no pass Unity lights, or an additive glow (measured: a magic circle on a lit Shader Forge pass, taken
            // as a surface at the key light's scale x90, burnt the picture white); a lit see-through prop is a surface
            // 2026-11-12 (the studio's starry scene: a night sky sphere shown "as its author saw it", divided by the exposure, came
            // out white; kept at Unity's values the scene matched the studio's own picture): a sky (what the material declares: the
            // Background render type or queue) is the scene's backdrop, not something made for the screen - on the scene's scale
            bool sky = material.GetTag("RenderType", false, "") == "Background" || material.renderQueue <= 1000;
            // 2026-12-12: a sky its author put round the scene is shown as he saw it, whatever the exposure, and the eye does not meter
            // it. On the scene's scale (90 times in the studio) it was as bright as the eye made it: a night garden, its people in
            // dim light, opened the eye by four stops and its black sky stood before it as a grey-blue fog, nine times as bright as
            // drawn; by day a blue sky over the whole picture closed the eye and left the girl in front of it a black shape
            saved.Overlay = sky ? SkyAsSeen : (!Lit(material) || Additive(material) ||
                            (layer >= 0 && layer < 32 && KeyLightMask != -1 && (KeyLightMask & (1 << layer)) == 0));
            saved.Power = ColourPower(material, saved);
            Materials[material] = saved;
            NoteOwner(material, owner);
            // once per shader and kind: what is scaled (to see what each leftover is)
            if (AddLogged.Add(material.shader.name + "|" + saved.Overlay))
            {
                var names = new List<string>();
                foreach (KeyValuePair<int, Color> c in saved.Colours)
                {
                    int mask = System.Array.IndexOf(MaskColourIds, c.Key);
                    names.Add(mask >= 0 ? MaskColourNames[mask] : c.Key == ColourIds[0] ? "_Color" : c.Key == ColourIds[1] ? "_TintColor" :
                              c.Key == ColourIds[2] ? "_Tint" : "_EmissionColor");
                }
                foreach (KeyValuePair<int, float> f in saved.Floats)
                    names.Add("_Exposure");
                AdditiveLog?.Invoke("Leftovers: '" + material.name + "' on " + material.shader.name + " (queue " + material.renderQueue + "): " +
                                    (saved.Overlay ? "an overlay (shown as its author saw it)" : "a surface (on the scene's scale)") + ", scaling " +
                                    string.Join(" ", names.ToArray()) + (saved.Power != 1f ? ", power " + saved.Power.ToString("0.##") : ""));
            }
            if (!_suspended)
                Apply(material, saved, saved.Overlay ? _displayApplied : _applied);
        }

        private static readonly Dictionary<Shader, float> Powers = new Dictionary<Shader, float>();
        private static readonly Dictionary<Shader, int> PowerTries = new Dictionary<Shader, int>();
        private static readonly HashSet<string> AddLogged = new HashSet<string>();

        // 2026-11-12 (the studio's white backdrops): how the picture a shader draws goes with the colours this class scales. Two
        // of them multiplied (a studio picture plane, main_texture_studio: its tint and its emission colour) took the scale
        // twice - x100 each at an exposure of 0.01, ten thousand in all, a teal backdrop white. Measured once per shader on this
        // material: drawn over black as it is and with every scaled colour x1.25; the picture's ratio gives the power (1: one
        // colour's worth, 2: two multiplied), and each colour is then scaled by the scale to one over it. Nothing to see: 1, as
        // before
        private static float ColourPower(Material material, Saved saved)
        {
            Shader shader = material.shader;
            // 2026-11-12: surfaces too - the camera's probe lights them. A lit surface's colour enters as an sRGB colour Unity
            // turns linear (power 2.2): scaled by the scale itself (power taken as 1), a studio prop left on its own shader came
            // out 90^2.2 times over instead of 90, burnt white (a portrait's pink disc, beige over the girl in front of it)
            if (saved.Colours.Count + saved.Floats.Count < 1 || shader == null)
                return 1f;
            if (Powers.TryGetValue(shader, out float power))
                return power;
            // a colour Unity turns linear goes to the picture to the power 2.2 (the colour space is linear): what a material too
            // dark to tell (black, or nothing the probe sees) takes, without settling the shader (the next one is tried, 8 at most)
            power = QualitySettings.activeColorSpace == ColorSpace.Linear ? 2.2f : 1f;
            // 2026-12-13: an exposure too. Unity's Skybox/Cubemap declares its _Exposure [Gamma]: turned linear like a colour, the sky
            // dome went as the 2.2nd power of what it was given - 15 times asked, 400 times drawn - and no scale ever fitted it: the
            // grey fog before the night garden, its white pond, the eye's exposure chasing both. What cannot be told goes by the
            // declaration
            if (saved.Colours.Count == 0)
            {
                int at = shader.FindPropertyIndex("_Exposure");
                if (at < 0 || (shader.GetPropertyFlags(at) & UnityEngine.Rendering.ShaderPropertyFlags.Gamma) == 0)
                    power = 1f;
            }
            PowerTries.TryGetValue(shader, out int tries);
            PowerTries[shader] = tries + 1;
            float plain = float.NaN, raised = float.NaN;
            try
            {
                // 2026-11-12: down, under a weaker light - Koikatsu's shaders clip their colour at 1: raised x1.25 the probe read
                // 0.765 -> 0.989 (main_item_studio: power 1.15, the colours then scaled 90^(1/1.15) and burnt). Lowered x0.8 the
                // picture stays inside the clip
                plain = ProbeByCamera(material, Color.black, 0.5f);
                foreach (KeyValuePair<int, Color> c in saved.Colours)
                    material.SetColor(c.Key, new Color(c.Value.r * 0.8f, c.Value.g * 0.8f, c.Value.b * 0.8f, c.Value.a));
                foreach (KeyValuePair<int, float> f in saved.Floats)
                    material.SetFloat(f.Key, f.Value * 0.8f);
                raised = ProbeByCamera(material, Color.black, 0.5f);
            }
            catch (System.Exception)
            {
            }
            finally
            {
                foreach (KeyValuePair<int, Color> c in saved.Colours)
                    material.SetColor(c.Key, c.Value);
                foreach (KeyValuePair<int, float> f in saved.Floats)
                    material.SetFloat(f.Key, f.Value);
            }
            bool told = !float.IsNaN(plain) && !float.IsNaN(raised) && plain > 1e-3f && raised > 0f && plain < 0.95f;
            if (told)
                power = Mathf.Clamp(Mathf.Log(raised / plain) / Mathf.Log(0.8f), 0.5f, 4f);
            if (!told && tries < 7)
                return power;
            Powers[shader] = power;
            AdditiveLog?.Invoke("Leftovers: shader '" + shader.name + "' draws as its " + (saved.Colours.Count > 0 ? saved.Colours.Count + " colours" : "exposure") + " to the power " + power.ToString("0.##") +
                                " (over black " + plain.ToString("0.###") + ", colours x0.8 " + raised.ToString("0.###") + (told ? "" : ", not told: taken as") + ")");
            return power;
        }

        // the material drawn over black, lit (the camera's probe): the mean of the picture
        private static float ProbeMean(Material material) => ProbeByCamera(material, Color.black, 1f);

        // the same, as a condition (always true)
        internal static bool AddAndFirst(Material material, Renderer owner = null)
        {
            Add(material, -1, owner);
            return true;
        }

        // taken over (or gone): its own values back first
        internal static void Remove(Material material)
        {
            UncapShadowColour(material); // 2026-11-14
            if (material == null || !Materials.TryGetValue(material, out Saved saved))
                return;
            Apply(material, saved, 1f, false); // its own values back: not logged (a takeover tried each check logged twice)
            Materials.Remove(material);
            Owners.Remove(material);
        }

        // 2026-11-14 (option (A), after the bright street's suspects: Angelina's liner, Koikatsu's eye white shader left on
        // her face renderer, came out pale violet where the ray-traced shadow put her face in the sun's shadow - and dark navy, as
        // the game draws it, where the face was lit): an eye white's shader turns its shadow side towards _shadowcolor when that
        // is over a half (a screen-like blend: the white of an eye in shade goes lavender), so a dark layer drawn with it brightens
        // in shadow. On a face renderer, where such a shader draws a layer and not an eye white (UnifiedShading picks them by the
        // shader's role, the rule packs' sclera, never by name), the shadow colour is capped at a half: the shadow side darkens
        // (multiplied), the lit side is as before, the physical shadow on the face stays. Put back when the material leaves the
        // leftovers or unified shading goes off; each material logged once
        private static readonly Dictionary<Material, Color> ShadowCapped = new Dictionary<Material, Color>();
        private static readonly HashSet<int> ShadowCapLogged = new HashSet<int>();
        private static readonly int ShadowColourId = Shader.PropertyToID("_shadowcolor");

        // [Debug] Leftovers keep their shadow colour (the A/B in one session): no cap, the capped ones put back
        internal static bool ShadowCapOff
        {
            get => _shadowCapOff;
            set
            {
                if (value && !_shadowCapOff)
                    UncapAll();
                _shadowCapOff = value;
            }
        }

        private static bool _shadowCapOff;

        internal static void CapShadowColour(Material material, string why)
        {
            if (_shadowCapOff || material == null || ShadowCapped.ContainsKey(material) || !material.HasProperty(ShadowColourId))
                return;
            Color c = material.GetColor(ShadowColourId);
            if (c.r <= 0.5f && c.g <= 0.5f && c.b <= 0.5f)
                return;
            ShadowCapped[material] = c;
            var capped = new Color(Mathf.Min(c.r, 0.5f), Mathf.Min(c.g, 0.5f), Mathf.Min(c.b, 0.5f), c.a);
            material.SetColor(ShadowColourId, capped);
            if (ShadowCapLogged.Add(material.GetInstanceID()))
                AdditiveLog?.Invoke("Leftovers: '" + material.name + "' (" + material.shader.name + ", " + why + "): _shadowcolor (" +
                                    c.r.ToString("0.###") + "," + c.g.ToString("0.###") + "," + c.b.ToString("0.###") + ") capped at a half - " +
                                    "its shadow side darkens instead of brightening");
        }

        private static void UncapShadowColour(Material material)
        {
            if (material == null || !ShadowCapped.TryGetValue(material, out Color c))
                return;
            material.SetColor(ShadowColourId, c);
            ShadowCapped.Remove(material);
        }

        private static void UncapAll()
        {
            foreach (KeyValuePair<Material, Color> e in ShadowCapped)
                if (e.Key != null)
                    e.Key.SetColor(ShadowColourId, e.Value);
            ShadowCapped.Clear();
        }

        // the scale, from the key light (RtBridgePlugin.SendRoomLights); applied when it moves by more than 3 %
        internal static void SetScale(float scale)
        {
            _scale = float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0f ? 1f : Mathf.Clamp(scale, 1e-4f, 1e4f);
            if (_suspended || Mathf.Abs(_scale / _applied - 1f) < 0.03f)
                return;
            _applied = _scale;
            ApplyAll(_applied, _displayApplied, false);
        }

        // the overlays' scale: one over the camera's exposure (drawn to shown), applied when it moves by more than 3 %
        internal static void SetDisplayScale(float scale)
        {
            _display = float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0f ? 1f : Mathf.Clamp(scale, 1e-3f, 1e4f);
            if (_suspended || Mathf.Abs(_display / _displayApplied - 1f) < 0.03f)
                return;
            _displayApplied = _display;
            ApplyAll(_applied, _displayApplied, true);
        }

        // around a save: the materials' own values in the file
        internal static void Suspend()
        {
            if (_suspended)
                return;
            _suspended = true;
            ApplyAll(1f, 1f, false);
        }

        internal static void Resume()
        {
            if (!_suspended)
                return;
            _suspended = false;
            _applied = _scale;
            _displayApplied = _display;
            ApplyAll(_applied, _displayApplied, false);
        }

        // unified shading off: everything back and forgotten
        internal static void RestoreAll()
        {
            UncapAll(); // 2026-11-14
            ApplyAll(1f, 1f, false);
            Materials.Clear();
            Owners.Clear();
            _applied = 1f;
            _displayApplied = 1f;
        }

        // 2026-11-12: every leftover again at the current scales (a test switch changed)
        internal static void Reapply()
        {
            if (!_suspended)
                ApplyAll(_applied, _displayApplied, false);
        }

        // overlaysOnly: only the overlays (their scale moved)
        private static void ApplyAll(float scale, float display, bool overlaysOnly)
        {
            var gone = new List<Material>();
            foreach (KeyValuePair<Material, Saved> e in Materials)
            {
                if (e.Key == null)
                {
                    gone.Add(e.Key);
                    continue;
                }
                if (!overlaysOnly || e.Value.Overlay)
                    Apply(e.Key, e.Value, e.Value.Overlay ? display : scale);
            }
            foreach (Material m in gone)
                Materials.Remove(m);
        }

        private static readonly Dictionary<int, float> LoggedScales = new Dictionary<int, float>(); // 2026-11-12: the scale last logged

        // 2026-11-12: a test switch ([Debug] Leftover kept at Unity scale): leftovers whose name holds it keep Unity's values
        internal static string DebugKeepName = "";

        private static void Apply(Material material, Saved saved, float scale, bool log = true)
        {
            if (!string.IsNullOrEmpty(DebugKeepName) && material.name.IndexOf(DebugKeepName, System.StringComparison.OrdinalIgnoreCase) >= 0)
                scale = 1f;
            // each colour by the scale to one over the shader's power (ColourPower): the picture by the scale itself
            float colourScale = saved.Power > 1.05f || saved.Power < 0.95f ? Mathf.Pow(Mathf.Max(scale, 1e-6f), 1f / saved.Power) : scale;
            foreach (KeyValuePair<int, Color> c in saved.Colours)
                material.SetColor(c.Key, new Color(c.Value.r * colourScale, c.Value.g * colourScale, c.Value.b * colourScale, c.Value.a));
            foreach (KeyValuePair<int, float> f in saved.Floats)
                material.SetFloat(f.Key, f.Value * colourScale);
            // 2026-11-12 (a studio sky white): what each leftover is drawn at, logged when its scale moves by more than 4 times
            // (by material, not by its record: a material a takeover tries again each second is forgotten and added back each time)
            int logId = material.GetInstanceID();
            if (log && (!LoggedScales.TryGetValue(logId, out float logged) || scale > logged * 4f || scale < logged / 4f))
            {
                LoggedScales[logId] = scale;
                var parts = new List<string>();
                foreach (KeyValuePair<int, Color> c in saved.Colours)
                {
                    Color now = material.GetColor(c.Key);
                    parts.Add("(" + c.Value.r.ToString("0.##") + "," + c.Value.g.ToString("0.##") + "," + c.Value.b.ToString("0.##") + ")->(" +
                              now.r.ToString("0.#") + "," + now.g.ToString("0.#") + "," + now.b.ToString("0.#") + ")");
                }
                foreach (KeyValuePair<int, float> f in saved.Floats)
                    parts.Add(f.Value.ToString("0.###") + "->" + material.GetFloat(f.Key).ToString("0.#"));
                AdditiveLog?.Invoke("Leftovers: '" + material.name + "' (" + material.shader.name + ", queue " + material.renderQueue + ", " +
                                    (saved.Overlay ? "overlay" : "surface") + ") drawn at x" + scale.ToString("0.###") + " (colours x" +
                                    colourScale.ToString("0.###") + "): " + string.Join(" ", parts.ToArray()));
            }
        }
    }
}
