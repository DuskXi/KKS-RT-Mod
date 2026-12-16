// KKS RT Bridge, 2026-12-12 (every shader not taken over yet is taken over): what the room's takeover leaves because it is no lit
// surface - glows, light shafts, smoke, spray and other particles, painted shadows, unlit panes - onto KKSUnified/RoomOverlay.
//
// Particles were nobody's until now: not in the room's scan, so not among the leftovers either, they went out at Unity's values
// with the camera's exposure on top (3.6 times too bright by day, more than ten times at night).
//
// What each is, is measured on its own shader as before (Leftovers: adds to what is behind it, multiplies it, or lies over it).
// Taken are those RoomOverlay can say in full: one texture, one colour, the particles' own colours - or whatever the shader does with
// its texture's channels, measured and compared with its own picture (MeasureOverlay). An effect that lives by something else - a
// second texture, scrolling, noise, a rim - would become a still picture of itself: it keeps its shader and the
// bridge keeps its brightness (Leftovers, one over the exposure), which is all the light there is in an unlit effect.

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    public partial class RtBridgePlugin
    {
        private ConfigEntry<bool> _takeEffects;
        private Shader _overlayShader;
        private readonly HashSet<string> _takenEffectsNoted = new HashSet<string>();
        private readonly List<Material> _effectMaterials = new List<Material>();
        private static readonly Regex MovesItself = new Regex(@"speed|scroll|time|anim|noise|fresnel|rim|flow|^_pan|distort|wave|dissolve|warp|pulse|flicker|refract|bumpamt|cutout",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private Shader OverlayShader()
        {
            if (_overlayShader == null && _unified != null)
                _overlayShader = _unified.BundleShader("RoomOverlay");
            return _overlayShader;
        }

        // particles, trails and lines in the scene (not a character's: the liquids and the H effects have their own ways)
        private int UpdateEffects(Camera camera)
        {
            if (!_takeEffects.Value || OverlayShader() == null)
                return 0;
            int taken = 0;
            foreach (Renderer renderer in FindObjectsOfType<Renderer>())
            {
                if (!(renderer is ParticleSystemRenderer || renderer is TrailRenderer || renderer is LineRenderer) || !renderer.enabled ||
                    (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0 || CharaPart(renderer))
                    continue;
                _effectMaterials.Clear();
                renderer.GetSharedMaterials(_effectMaterials);
                foreach (Material material in _effectMaterials)
                {
                    if (material == null || material.shader == null || _roomSwaps.ContainsKey(material) || Leftovers.Contains(material))
                        continue;
                    if (material.shader.name.StartsWith("KKSUnified/", StringComparison.Ordinal) || Leftovers.DrawsNothing(material))
                        continue;
                    if (TakeOverlay(material, renderer, true))
                        taken++;
                    else
                        Leftovers.Add(material, renderer.gameObject.layer, renderer);
                }
            }
            return taken;
        }

        // a see-through Standard dome or backdrop: what its author saw of it is its glow, or its picture where it has none. Left on
        // Standard the scene's lights lit it: a star dome 2300 m wide stood before a night garden as a grey fog
        private bool TakeBackdrop(Material material, Renderer renderer)
        {
            if (!_takeEffects.Value || OverlayShader() == null || material.shader == null || !material.shader.name.StartsWith("Standard", StringComparison.Ordinal))
                return false;
            Shader own = material.shader;
            bool glows = material.IsKeywordEnabled("_EMISSION") && material.GetColor("_EmissionColor").maxColorComponent > 0.01f;
            Texture map = glows ? material.GetTexture("_EmissionMap") : material.GetTexture("_MainTex");
            Vector2 scale = material.GetTextureScale("_MainTex"), offset = material.GetTextureOffset("_MainTex");
            Color colour = glows ? material.GetColor("_EmissionColor") : material.GetColor("_Color").linear;
            if (glows && colour.maxColorComponent <= 1f)
                colour = colour.linear;
            float alpha = material.GetColor("_Color").a;
            int queue = material.renderQueue;
            Leftovers.Remove(material);
            var copy = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
            _roomSwaps[material] = own;
            Leftovers.OverlaysTaken++; // shown as bright whatever the exposure: nothing for the eye's meter to go by
            material.shader = OverlayShader();
            material.renderQueue = queue;
            if (map != null)
                material.SetTexture("_KKSU_LayerMap", map);
            material.SetVector("_KKSU_LayerST", new Vector4(scale.x, scale.y, offset.x, offset.y));
            material.SetVector("_KKSU_LayerColour", new Vector4(colour.r, colour.g, colour.b, alpha));
            if (_backdropCopies.TryGetValue(material, out Material kept) && kept != null)
                Destroy(kept);
            _backdropCopies[material] = copy;
            material.SetFloat("_KKSU_SrcBlend", (float)BlendMode.One);
            material.SetFloat("_KKSU_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            Logger.LogInfo("Effects: backdrop '" + material.name + "' on '" + renderer.name + "' (" + own.name + ", " + Mathf.Max(renderer.bounds.size.x, renderer.bounds.size.z).ToString("0") +
                           " m) -> RoomOverlay, " + (glows ? "its glow" : "its picture") + " as its author saw it");
            return true;
        }

        // a material on RoomOverlay: its author's state, to put back and to measure again when one of its colours changes
        private sealed class OverlaySwap
        {
            internal Material Copy;    // on its own shader, as it was
            internal bool Measured;    // by its response (MeasureOverlay), not by one colour's name
            internal bool Particles;
            internal string Tinted;    // the one colour
            internal string Map;
            internal readonly Color[] Colours = new Color[OverlayColours.Length];
            internal float Alpha;
            internal float MeasuredAlpha = 1f; // its _alpha when measured: a change after it scales the opacity
            internal float LayerAlpha = 1f;    // RoomOverlay's opacity then
            internal bool Waits;       // changed, not measured again yet
            internal int Changes;      // colour changes in the last few seconds: an animated one goes back to its own shader
            internal float ChangesFrom;
        }
        private readonly HashSet<Material> _overlaysAnimated = new HashSet<Material>();

        private static readonly string[] OverlayColours = { "_Color", "_Color2", "_Color3", "_TintColor" };
        private readonly Dictionary<Material, OverlaySwap> _overlaySwaps = new Dictionary<Material, OverlaySwap>();
        private readonly List<Material> _overlaysGone = new List<Material>();
        private float _nextOverlayWatch;
        private static Texture2D _overlayBlack, _overlayRed, _overlayGreen, _overlayBlue, _overlayRamp;

        private struct OverlayLook
        {
            internal Vector3 Base, Red, Green, Blue; // what black and the texture's channels show as, solid
            internal bool Laid;                // the three laid over one another (Koikatsu's colour mask), not added up
            internal float Alpha;              // how solid it is at most
            internal float FromTexture;        // 1: times the texture's alpha, 0 whatever that is
            internal float Cut;                // nothing below this alpha of the texture
            internal Vector4 Place, Turn;      // the studio's picture placement (_Patternuv1, its turn and clamp), z 0: none
        }

        private static Texture2D OverlayTexture(int width, Func<int, Color> at)
        {
            var texture = new Texture2D(width, 1, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            for (int i = 0; i < width; i++)
                texture.SetPixel(i, 0, at(i));
            texture.Apply(false, true);
            return texture;
        }

        private static Vector3 OverlayMean(Color[] pixels)
        {
            Vector3 sum = Vector3.zero;
            foreach (Color c in pixels)
                sum += new Vector3(c.r, c.g, c.b);
            return sum / pixels.Length;
        }

        // 2026-12-12: what an unlit shader does with its texture, measured on it instead of read off its property names: the texture's
        // red, green and blue one by one (the studio's glows paint three colours by them), its alpha as a ramp; then the real texture
        // drawn both ways and compared texel by texel. Only what comes out the same is taken
        private string MeasureOverlay(Material material, string map, bool adds, out OverlayLook look)
        {
            look = default(OverlayLook);
            const int Ramp = 32;
            if (_overlayBlack == null) _overlayBlack = OverlayTexture(1, i => Color.black);
            if (_overlayRed == null) _overlayRed = OverlayTexture(1, i => Color.red);
            if (_overlayGreen == null) _overlayGreen = OverlayTexture(1, i => Color.green);
            if (_overlayBlue == null) _overlayBlue = OverlayTexture(1, i => Color.blue);
            if (_overlayRamp == null) _overlayRamp = OverlayTexture(Ramp, i => new Color(1f, 1f, 1f, (i + 0.5f) / Ramp));
            var probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
            Material trial = null;
            float exposure = Shader.GetGlobalFloat("_KKSU_CameraExposure");
            try
            {
                Vector2 scale = probe.GetTextureScale(map), offset = probe.GetTextureOffset(map);
                probe.SetTextureScale(map, Vector2.one);
                probe.SetTextureOffset(map, Vector2.zero);
                var grey = new Color(0.5f, 0.5f, 0.5f, 1f);
                probe.SetTexture(map, _overlayRamp);
                Color[] overBlack = Leftovers.ProbeColours(probe, Color.black, 1f, Ramp), overGrey = Leftovers.ProbeColours(probe, grey, 1f, Ramp);
                int row = Ramp / 2 * Ramp;
                Func<int, float> shows = i => adds ? Mathf.Max(overBlack[row + i].r, Mathf.Max(overBlack[row + i].g, overBlack[row + i].b))
                                                   : 1f - (overGrey[row + i].r + overGrey[row + i].g + overGrey[row + i].b - overBlack[row + i].r - overBlack[row + i].g - overBlack[row + i].b) / 1.5f;
                float full = shows(Ramp - 1), half = shows(Ramp / 2);
                if (!(full > 1e-3f))
                    return "it shows nothing of a white texture";
                int first = 0;
                while (first < Ramp && shows(first) < 0.002f * full)
                    first++;
                look.Cut = first > 1 ? (float)first / Ramp : 0f;
                int middle = Mathf.Max(first, Ramp / 2);
                float there = shows(middle) / full, alphaThere = (middle + 0.5f) / Ramp;
                if (Mathf.Abs(there - 1f) < 0.04f)
                    look.FromTexture = 0f;
                else if (Mathf.Abs(there - alphaThere / ((Ramp - 0.5f) / Ramp)) < 0.06f)
                    look.FromTexture = 1f;
                else
                    return "its alpha is a curve of its own (" + there.ToString("0.00") + " at " + alphaThere.ToString("0.00") + ")";
                look.Alpha = adds ? 1f : Mathf.Clamp01(look.FromTexture > 0.5f ? full / ((Ramp - 0.5f) / Ramp) : full);
                Texture2D[] channels = { _overlayRed, _overlayGreen, _overlayBlue, _overlayBlack };
                for (int c = 0; c < 4; c++)
                {
                    probe.SetTexture(map, channels[c]);
                    Vector3 response = OverlayMean(Leftovers.ProbeColours(probe, Color.black, 1f, 4)) / look.Alpha;
                    if (c == 0) look.Red = response;
                    else if (c == 1) look.Green = response;
                    else if (c == 2) look.Blue = response;
                    else look.Base = response;
                }
                // the real texture, both ways, over black and over grey
                Texture real = material.GetTexture(map);
                probe.SetTexture(map, real);
                probe.SetTextureScale(map, scale);
                probe.SetTextureOffset(map, offset);
                trial = new Material(OverlayShader()) { hideFlags = HideFlags.HideAndDontSave };
                Shader.SetGlobalFloat("_KKSU_CameraExposure", 1f);
                Color[] onBlack = Leftovers.ProbeColours(probe, Color.black, 1f, 64), onGrey = Leftovers.ProbeColours(probe, grey, 1f, 64);
                var differs = new float[2];
                for (int laid = 0; laid < 2; laid++)
                {
                    look.Laid = laid == 1;
                    SetOverlay(trial, look, real, scale, offset, adds);
                    float apart = 0f, shown = 0f;
                    for (int b = 0; b < 2; b++)
                    {
                        Color[] own = b == 0 ? onBlack : onGrey, ours = Leftovers.ProbeColours(trial, b == 0 ? Color.black : grey, 1f, 64);
                        float bare = b == 0 ? 0f : 0.5f;
                        for (int i = 0; i < own.Length; i++)
                        {
                            // as the screen shows them (a glow at 8 is as white as one at 4)
                            Vector3 x = new Vector3(Mathf.Min(own[i].r, 2f), Mathf.Min(own[i].g, 2f), Mathf.Min(own[i].b, 2f)),
                                    y = new Vector3(Mathf.Min(ours[i].r, 2f), Mathf.Min(ours[i].g, 2f), Mathf.Min(ours[i].b, 2f));
                            apart += (x - y).magnitude;
                            shown += (x - Vector3.one * bare).magnitude;
                        }
                    }
                    if (!(shown > 1e-3f))
                        return "its picture shows nothing";
                    differs[laid] = apart / shown;
                }
                look.Laid = differs[1] < differs[0];
                // 2026-12-13: a studio picture board places its picture by the pattern's placement (_Patternuv1: the BG's sky 0.235 up),
                // not by the texture's transform: tried as well
                float best = Mathf.Min(differs[0], differs[1]);
                if (best >= 0.05f && material.HasProperty("_Patternuv1"))
                {
                    OverlayLook placed = look;
                    placed.Place = material.GetVector("_Patternuv1");
                    placed.Turn = new Vector4(material.HasProperty("_patternrotator1") ? material.GetFloat("_patternrotator1") : 0f,
                                              material.HasProperty("_patternclamp1") ? material.GetFloat("_patternclamp1") : 0f, 0f, 0f);
                    for (int laid = 0; laid < 2; laid++)
                    {
                        placed.Laid = laid == 1;
                        SetOverlay(trial, placed, real, Vector2.one, Vector2.zero, adds);
                        float apart = 0f, shown = 0f;
                        for (int b = 0; b < 2; b++)
                        {
                            Color[] own = b == 0 ? onBlack : onGrey, ours = Leftovers.ProbeColours(trial, b == 0 ? Color.black : grey, 1f, 64);
                            float bare = b == 0 ? 0f : 0.5f;
                            for (int i = 0; i < own.Length; i++)
                            {
                                Vector3 x = new Vector3(Mathf.Min(own[i].r, 2f), Mathf.Min(own[i].g, 2f), Mathf.Min(own[i].b, 2f)),
                                        y = new Vector3(Mathf.Min(ours[i].r, 2f), Mathf.Min(ours[i].g, 2f), Mathf.Min(ours[i].b, 2f));
                                apart += (x - y).magnitude;
                                shown += (x - Vector3.one * bare).magnitude;
                            }
                        }
                        if (shown > 1e-3f && apart / shown < best)
                        {
                            best = apart / shown;
                            look = placed;
                        }
                    }
                }
                return best < 0.05f ? null : "the picture comes out otherwise (" + (100f * differs[0]).ToString("0") + " % apart added up, " +
                    (100f * differs[1]).ToString("0") + " % laid over one another; black " + look.Base.ToString("0.00") + " red " + look.Red.ToString("0.00") + " green " + look.Green.ToString("0.00") +
                    " blue " + look.Blue.ToString("0.00") + ")";
            }
            catch (Exception e)
            {
                return "not measured (" + e.Message + ")";
            }
            finally
            {
                Shader.SetGlobalFloat("_KKSU_CameraExposure", exposure);
                Destroy(probe);
                if (trial != null)
                    Destroy(trial);
            }
        }

        private static void SetOverlay(Material material, OverlayLook look, Texture map, Vector2 scale, Vector2 offset, bool adds)
        {
            material.SetTexture("_KKSU_LayerMap", map);
            material.SetVector("_KKSU_LayerST", new Vector4(scale.x, scale.y, offset.x, offset.y));
            material.SetVector("_KKSU_LayerColour", new Vector4(1f, 1f, 1f, look.Alpha));
            material.SetVector("_KKSU_LayerBase", new Vector4(look.Base.x, look.Base.y, look.Base.z, look.Laid ? 1f : 0f));
            material.SetVector("_KKSU_LayerRed", new Vector4(look.Red.x, look.Red.y, look.Red.z, 1f));
            material.SetVector("_KKSU_LayerGreen", look.Green);
            material.SetVector("_KKSU_LayerBlue", look.Blue);
            material.SetVector("_KKSU_LayerAlpha", new Vector4(look.FromTexture, look.Cut, 0f, 0f));
            material.SetVector("_KKSU_LayerPlace", look.Place);
            material.SetVector("_KKSU_LayerTurn", look.Turn);
            material.SetFloat("_KKSU_LayerVertex", 0f);
            material.SetFloat("_KKSU_LayerKind", adds ? 1f : 0f);
            material.SetFloat("_KKSU_LayerSoft", 0f);
            material.SetFloat("_KKSU_SrcBlend", (float)BlendMode.One);
            material.SetFloat("_KKSU_DstBlend", (float)(adds ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
        }

        private void RememberOverlay(Material material, Material copy, bool measured, bool particles, string map, string tinted)
        {
            if (_overlaySwaps.TryGetValue(material, out OverlaySwap old) && old.Copy != null && old.Copy != copy)
                Destroy(old.Copy);
            var swap = new OverlaySwap { Copy = copy, Measured = measured, Particles = particles, Map = map, Tinted = tinted };
            for (int i = 0; i < OverlayColours.Length; i++)
            {
                if (copy.HasProperty(OverlayColours[i]))
                    material.SetColor(OverlayColours[i], copy.GetColor(OverlayColours[i]));
                swap.Colours[i] = material.GetColor(OverlayColours[i]);
            }
            if (copy.HasProperty("_alpha"))
                material.SetFloat("_alpha", copy.GetFloat("_alpha"));
            swap.Alpha = material.GetFloat("_alpha");
            swap.MeasuredAlpha = swap.Alpha;
            swap.LayerAlpha = material.GetVector("_KKSU_LayerColour").w;
            _overlaySwaps[material] = swap;
        }

        // 2026-12-13 (what the picture shows glowing is in the scene): a backdrop board - the studio's BG picture, a
        // painted sky and sea 22 m wide 16 m off, laid over the scene as its author saw it - is in the rays' scene as what it shows: its
        // picture's light, no light of the scene on it, the light passing by it. Its water mirrored the map's sky until now, white beside
        // the painted blue. As bright as shown: one over the exposure, sent again as that moves
        private float _emissionScaleSent = 1f, _boardScaleSent = -1f;
        private readonly HashSet<Material> _boards = new HashSet<Material>();

        private bool BackdropBoard(Material material, Bounds bounds, Vector3 eye)
        {
            if (material == null || _overlayShader == null || material.shader != _overlayShader || material.GetFloat("_KKSU_LayerKind") > 0.5f)
                return false; // (added and multiplied glows are no surface)
            return Mathf.Max(bounds.size.x, Mathf.Max(bounds.size.y, bounds.size.z)) >= 15f && !bounds.Contains(eye) && bounds.SqrDistance(eye) >= 64f;
        }

        private void SendBoardEmission(Material material, int id)
        {
            _boards.Add(material);
            Vector4 colour = material.GetVector("_KKSU_LayerColour");
            Vector3 rgb = new Vector3(colour.x, colour.y, colour.z) * colour.w;
            if (material.GetVector("_KKSU_LayerRed").w > 0.5f) // measured: each channel by its own
            {
                Vector4 r = material.GetVector("_KKSU_LayerRed"), g = material.GetVector("_KKSU_LayerGreen"), b = material.GetVector("_KKSU_LayerBlue");
                rgb = Vector3.Scale(rgb, new Vector3(r.x, g.y, b.z));
            }
            rgb *= Leftovers.DisplayScale / Mathf.Max(_emissionScaleSent, 1e-6f);
            // 2026-12-13: seen (on screen, in reflections: the sea mirroring a backdrop) as shown, over the exposure; as a light at
            // its colour as any glowing surface (the glow scale's luminance), whatever the exposure: lighting at the shown brightness,
            // a part held the exposure that brightened it (the love hotel's mirror as a board: 6 stops)
            float share = GlowLightsAsShown ? 1f : Mathf.Clamp(_emissionScaleSent / Mathf.Max(Leftovers.DisplayScale, 1e-6f), 0f, 1e4f);
            Texture map = material.GetTexture("_KKSU_LayerMap");
            string signature = "board/" + (map != null ? map.GetInstanceID() + "/" + map.updateCount : "-") + "/" + rgb.ToString("G4") + "/" + share.ToString("G4");
            if (_roomEmissionSent.TryGetValue(id, out string sent) && sent == signature)
                return;
            if (Native.RTB_SetMaterialEmission(id, map != null ? map.GetNativeTexturePtr() : IntPtr.Zero, map != null ? CopyKey(map) : 0, new[] { rgb.x, rgb.y, rgb.z }) == 0 &&
                Native.RTB_SetMaterialLightShare(id, share) == 0)
                _roomEmissionSent[id] = signature;
        }

        // the studio's colour sliders (and whatever else sets the author's colours) reach a taken glow: five times a second
        private void WatchOverlays()
        {
            // the boards' light with the exposure (a tenth of a stop)
            float scale = Leftovers.DisplayScale;
            if (_boards.Count > 0 && (_boardScaleSent <= 0f || Mathf.Abs(Mathf.Log(scale / _boardScaleSent)) > 0.07f))
            {
                _boardScaleSent = scale;
                _boards.RemoveWhere(m => m == null || m.shader != _overlayShader);
                foreach (Material board in _boards)
                    SendBoardEmission(board, board.GetInstanceID());
            }
            if (_overlaySwaps.Count == 0 || Time.unscaledTime < _nextOverlayWatch)
                return;
            _nextOverlayWatch = Time.unscaledTime + 0.2f;
            _overlaysGone.Clear();
            int measured = 0;
            foreach (KeyValuePair<Material, OverlaySwap> entry in _overlaySwaps)
            {
                Material material = entry.Key;
                OverlaySwap swap = entry.Value;
                if (material == null || material.shader != _overlayShader)
                {
                    _overlaysGone.Add(material);
                    continue;
                }
                bool changed = swap.Waits;
                // its opacity alone (a studio item fading in and out by animation, every frame): scaled, not measured again
                float alphaNow = material.GetFloat("_alpha");
                if (alphaNow != swap.Alpha && swap.Copy.HasProperty("_alpha") && swap.Measured && swap.MeasuredAlpha > 1e-3f)
                {
                    swap.Alpha = alphaNow;
                    swap.Copy.SetFloat("_alpha", alphaNow);
                    Vector4 layer = material.GetVector("_KKSU_LayerColour");
                    layer.w = swap.LayerAlpha * Mathf.Max(alphaNow, 0f) / swap.MeasuredAlpha;
                    material.SetVector("_KKSU_LayerColour", layer);
                }
                for (int i = 0; i < OverlayColours.Length; i++)
                {
                    Color now = material.GetColor(OverlayColours[i]);
                    if (now == swap.Colours[i] || !swap.Copy.HasProperty(OverlayColours[i]))
                        continue;
                    swap.Colours[i] = now;
                    swap.Copy.SetColor(OverlayColours[i], now);
                    changed = true;
                }
                float alpha = material.GetFloat("_alpha");
                if (alpha != swap.Alpha && swap.Copy.HasProperty("_alpha"))
                {
                    swap.Alpha = alpha;
                    swap.Copy.SetFloat("_alpha", alpha);
                    changed = true;
                }
                if (!changed)
                    continue;
                if (!swap.Waits)
                {
                    if (Time.unscaledTime - swap.ChangesFrom > 3f)
                    {
                        swap.ChangesFrom = Time.unscaledTime;
                        swap.Changes = 0;
                    }
                    if (++swap.Changes > 5 && swap.Measured)
                    {
                        // its colours animated: no measuring every frame; its own shader, the bridge's brightness (Leftovers)
                        _overlaysAnimated.Add(material);
                        _overlaysGone.Add(material);
                        material.shader = swap.Copy.shader;
                        material.CopyPropertiesFromMaterial(swap.Copy);
                        material.renderQueue = swap.Copy.renderQueue;
                        _roomSwaps.Remove(material);
                        if (Leftovers.OverlaysTaken > 0)
                            Leftovers.OverlaysTaken--;
                        Logger.LogInfo("Effects: '" + material.name + "' changes its colours by itself: back to its own shader, its brightness the bridge's");
                        continue;
                    }
                }
                if (!swap.Measured)
                    material.SetVector("_KKSU_LayerColour", OverlayTint(swap.Copy, swap.Tinted));
                else if (!(swap.Waits = measured++ >= 4)) // (a probe is a few small pictures: the rest at the next look)
                {
                    bool adds = material.GetFloat("_KKSU_LayerKind") > 0.5f;
                    if (MeasureOverlay(swap.Copy, swap.Map, adds, out OverlayLook look) == null)
                        SetOverlay(material, look, swap.Copy.GetTexture(swap.Map), swap.Copy.GetTextureScale(swap.Map), swap.Copy.GetTextureOffset(swap.Map), adds);
                }
            }
            foreach (Material gone in _overlaysGone)
            {
                if (!_overlaySwaps.ContainsKey(gone))
                    continue;
                if (_overlaySwaps[gone].Copy != null)
                    Destroy(_overlaySwaps[gone].Copy);
                _overlaySwaps.Remove(gone);
            }
        }

        private readonly Dictionary<Material, Material> _backdropCopies = new Dictionary<Material, Material>();

        private void RestoreOverlays()
        {
            foreach (KeyValuePair<Material, Material> entry in _backdropCopies)
            {
                if (entry.Key != null && entry.Value != null && entry.Key.shader == _overlayShader)
                {
                    entry.Key.shader = entry.Value.shader;
                    entry.Key.CopyPropertiesFromMaterial(entry.Value);
                    entry.Key.renderQueue = entry.Value.renderQueue;
                }
                if (entry.Value != null)
                    Destroy(entry.Value);
            }
            _backdropCopies.Clear();
            foreach (KeyValuePair<Material, OverlaySwap> entry in _overlaySwaps)
            {
                Material material = entry.Key;
                Material copy = entry.Value.Copy;
                if (material != null && copy != null && material.shader == _overlayShader)
                {
                    material.shader = copy.shader;
                    material.CopyPropertiesFromMaterial(copy);
                    material.renderQueue = copy.renderQueue;
                }
                if (copy != null)
                    Destroy(copy);
            }
            _overlaySwaps.Clear();
        }

        private static Vector4 OverlayTint(Material material, string tinted)
        {
            Color colour = tinted != null ? material.GetColor(tinted) : Color.white;
            Vector4 linear = new Vector4(Mathf.GammaToLinearSpace(colour.r), Mathf.GammaToLinearSpace(colour.g), Mathf.GammaToLinearSpace(colour.b), colour.a);
            if (colour.maxColorComponent > 1f)
                linear = new Vector4(colour.linear.r, colour.linear.g, colour.linear.b, colour.a); // an HDR colour
            if (tinted == "_TintColor") // Unity's particle shaders: a tint of middle grey is the texture as it is (2 x tint x texture)
                linear *= 2f;
            return linear;
        }

        // whether RoomOverlay says all of it, then onto it
        private bool TakeOverlay(Material material, Renderer renderer, bool particles)
        {
            if (!_takeEffects.Value || OverlayShader() == null || material.renderQueue <= 2500 || material.renderQueue >= 5000)
                return false;
            // judged once, by its author's values: one left to the bridge's scale (Leftovers) carries that in its colours now
            if (Leftovers.Contains(material) || _overlaysAnimated.Contains(material))
                return false;
            Shader own = material.shader;
            // a lit particle (Particles/Standard Surface) is shown as its author saw it, like the rest; a lit surface is the room's
            if (!particles && Leftovers.Lit(material))
                return false;
            // 2026-12-13: a live picture of the scene (a render texture) is not its author's: no overlay over the exposure
            if (DrawsLivePicture(material))
            {
                if (_takenEffectsNoted.Add(own.name + "|live"))
                    Logger.LogInfo("Effects: shader '" + own.name + "' (first '" + material.name + "' on '" + renderer.name + "') left: its texture is drawn live (a camera's picture), no picture its author made");
                return false;
            }
            string tinted = null, map = null, why = null, more = null;
            for (int i = 0; i < own.GetPropertyCount() && why == null; i++)
            {
                string name = own.GetPropertyName(i);
                ShaderPropertyType type = own.GetPropertyType(i);
                if (type == ShaderPropertyType.Texture)
                {
                    if (material.GetTexture(name) == null)
                        continue;
                    if (name == "_MainTex" || map == null && name.EndsWith("Tex", StringComparison.OrdinalIgnoreCase))
                        map = name;
                    else
                        why = "a second texture (" + name + ")";
                }
                else if (type == ShaderPropertyType.Color)
                {
                    if (name == "_TintColor" || name == "_Color")
                        tinted = tinted ?? name;
                    else if (material.GetColor(name) is Color c && Mathf.Max(c.r, Mathf.Max(c.g, c.b)) > 0.01f && !name.StartsWith("_Spec", StringComparison.Ordinal))
                        more = more ?? "a second colour (" + name + ")";
                }
                else if (name == "_alpha" || name == "_Cutoff" || name == "_CutoutClip" || name == "_Opacity")
                    more = more ?? "an opacity of its own (" + name + ")";
                else if (type != ShaderPropertyType.Vector && MovesItself.IsMatch(name) && Mathf.Abs(material.GetFloat(name)) > 1e-4f)
                    why = "it moves or changes by itself (" + name + ")";
                else if (type == ShaderPropertyType.Vector && MovesItself.IsMatch(name) && material.GetVector(name).sqrMagnitude > 1e-8f)
                    why = "it moves or changes by itself (" + name + ")";
            }
            if (why == null && map != null && material.GetTexture(map).dimension != TextureDimension.Tex2D)
                why = "its texture is no plain one";
            bool adds = false, multiplies = false;
            if (why == null)
            {
                multiplies = Leftovers.Multiplies(material);
                adds = !multiplies && Leftovers.Additive(material);
                // a black-backed glow laid over the picture instead of added to it blacks it out: only what is proven
                if (!multiplies && !adds && !Leftovers.ProvenCover(material) && more == null)
                    why = "how it blends is not certain";
            }
            // more than one texture times one colour: by what it does with its texture, measured
            OverlayLook look = default(OverlayLook);
            bool measured = false;
            if (why == null && more != null)
            {
                if (particles || multiplies || map == null)
                    why = more;
                else if (MeasureOverlay(material, map, adds, out look) is string differs)
                    why = more + "; " + differs;
                else
                    measured = true;
            }
            if (_takenEffectsNoted.Add(own.name + "|" + why))
                Logger.LogInfo("Effects: shader '" + own.name + "' (queue " + material.renderQueue + ", first '" + material.name + "' on '" + renderer.name + "') " +
                               (why != null ? "keeps its shader: " + why + "; its brightness is the bridge's" :
                                "-> RoomOverlay, " + (multiplies ? "multiplied" : adds ? "added" : "laid over") +
                                (measured ? ", its texture's red, green and blue as " + look.Red.ToString("0.00") + " " + look.Green.ToString("0.00") + " " + look.Blue.ToString("0.00") +
                                            ", solid " + look.Alpha.ToString("0.00") + (look.FromTexture > 0.5f ? " x its alpha" : "") + (look.Cut > 0f ? ", cut below " + look.Cut.ToString("0.00") : "") : "")));
            if (why != null)
                return false;
            Texture texture = map != null ? material.GetTexture(map) : null;
            Vector2 scale = map != null ? material.GetTextureScale(map) : Vector2.one, offset = map != null ? material.GetTextureOffset(map) : Vector2.zero;
            Vector4 linear = OverlayTint(material, tinted);
            var copy = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
            // the edge Unity's particle shaders fade by _InvFade (per metre of depth) with soft particles on; 3 where they say nothing
            float soft = !particles ? 0f : material.HasProperty("_InvFade") ? Mathf.Clamp(material.GetFloat("_InvFade"), 0.01f, 20f) : 3f;
            int queue = material.renderQueue;
            Leftovers.Remove(material);
            _roomSwaps[material] = own;
            if (!particles)
                Leftovers.OverlaysTaken++; // left out of the eye's meter as before
            material.shader = OverlayShader();
            material.renderQueue = queue;
            RememberOverlay(material, copy, measured, particles, map, tinted);
            if (measured)
            {
                SetOverlay(material, look, texture, scale, offset, adds);
                return true;
            }
            material.SetVector("_KKSU_LayerRed", new Vector4(1f, 0f, 0f, 0f)); // (a copied material may carry another's)
            if (texture != null)
                material.SetTexture("_KKSU_LayerMap", texture);
            material.SetVector("_KKSU_LayerST", new Vector4(scale.x, scale.y, offset.x, offset.y));
            material.SetVector("_KKSU_LayerColour", linear);
            material.SetFloat("_KKSU_LayerVertex", particles ? 1f : 0f);
            material.SetFloat("_KKSU_LayerKind", multiplies ? 2f : adds ? 1f : 0f);
            material.SetFloat("_KKSU_LayerSoft", soft);
            material.SetFloat("_KKSU_SrcBlend", (float)(multiplies ? BlendMode.DstColor : BlendMode.One));
            material.SetFloat("_KKSU_DstBlend", (float)(multiplies ? BlendMode.Zero : adds ? BlendMode.One : BlendMode.OneMinusSrcAlpha));
            return true;
        }
    }
}
