// KKS RT Bridge, stage 2 (the skin line, 2026-11-04: the pubic hair painted on the skin looks out of place at this
// quality, so it is made hair with volume). Koikatsu paints the pubic hair over the skin in the body's own shader (KKPDiffuse.cginc:
// the type's overlay _overtex2 at uv2 x the vertex colour's blue, in _overcolor2; ChaControl.ChangeSettingUnderhair sets it).
// Here the hair is grown as strands from that overlay over the body mesh's pubic area, once per overlay, colour and mesh, on a
// worker thread, and drawn as a mesh skinned with the body (its bones, its bind pose; PubicStrands.shader). The painted hair
// then stays off the skin (_KKSU_UnderhairStrands). From the overlay alone, so the game's 14 types and the mods' (96 in the user's
// game, bot job skin_underhair_types) all grow their own hair:
//   - where: the overlay's coverage, blurred over about 2 mm, against its own 90th percentile: the densest part at the measured
//     centre density, thinning as the paint thins towards the edge
//   - which way: along the overlay's strokes (the structure tensor of its alpha, about 1.5 mm), turned from the overlay's
//     coordinates onto the skin by each triangle's own mapping; pointing down the body (the mons' hair grows downwards), straight
//     down where the paint shows no strokes
//   - how long: the measured full length, but no more than three times the length of the overlay's strokes (their
//     autocorrelation along the strokes): a shaved type's stubble paints dots, a natural type long strokes (the type is the
//     grooming; estimate)
//   - its shape: leaves the skin at the measured angle (about 60 degrees where it is dense, 35 at the edge) and curls (a helix
//     of the estimated curl radius); kept above the skin's local plane
// For the ray tracer (2026-11-04: a ray-traced body of its own - shadows, scattering, reflections) each strand is built
// again as a thin three-sided tube of the fibre's own width, skinned the same way, on a renderer the bridge sends to its
// acceleration structure (PubicHairRT.shader: it draws nothing itself): the hair shades the skin and itself in the traced light,
// shows in reflections, passes its share of light (hair class), and is lit and seen by the indirect rays.
// Measured values and their sources: kp/notes/pubic_hair_data_2026-11-04.md (docs/skin/阴毛.md).
// Clothes: each strand is hidden where the game hides the skin at its root (the body's clothing mask _AlphaMask with _alpha_a /
// _alpha_b, as KKPDiffuse.cginc AlphaClip: a swimsuit, a bodysuit, panties pulled aside each as the game shows the skin), and all
// of them while a bottom, shorts or pantyhose are fully on (those need not mask the skin under them). A stopgap (
// 2026-11-04: keep the strands, settle the clash with clothes for now): while one of those is half on (panties pulled aside, a
// bottom half down) the strands are pressed down towards the skin (_KKSU_StrandLoft) so they do not poke through the cloth beside
// them. Later, with volume collision, the hair is to be pressed by the underwear by an algorithm of its own, by default:
// each point's height over its root (uv3 x) is what that will scale.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal static class PubicHair
    {
        internal static bool On = true;              // [Skin] Pubic hair strands (SkinScattering.cs)
        internal static Shader StrandShader;         // KKSUnified/PubicStrands (SkinScattering.cs)
        internal static Shader TubeShader;           // KKSUnified/PubicHairRT (SkinScattering.cs): the tubes for the ray tracer

        // measured (实测) and estimated (估计) values, kp/notes/pubic_hair_data_2026-11-04.md
        private const float DiameterM = 90e-6f, DiameterSdM = 20e-6f;   // 实测: women's pubic hair 88 um
        private const float DensityPerCm2 = 60f;                         // 转引: about 60 / cm2 at the centre (+-50 %)
        private const float FullLengthM = 0.045f, LengthSigma = 0.25f;  // 转引: full length median 45 mm, lognormal
        private const float FullShare = 0.7f;                            // 转引: about 70 % of the hairs at full length (resting)
        private const float CurlRadiusM = 0.004f, CurlSigma = 0.3f;     // 估计: curvature about 0.25 / mm
        private const float PitchDeg = 35f;                              // 估计: the helix's pitch angle
        private const float EmergenceCentreDeg = 60f, EmergenceEdgeDeg = 35f; // 实测 centre; edge 估计
        private const float SegmentM = 0.0015f;                          // a point every 1.5 mm along a strand
        private const int MaxPoints = 32;
        private const float AboveSkinM = 0.0003f;                        // strand points kept this far above the root's plane
        private const int Size = 512;                                     // the overlay read at this size (0.2 mm a texel on the body)
        private const int MaxStrands = 20000;
        private const float PressedLoft = 0.3f;  // stopgap: the share of their height the strands keep beside half-on clothes

        private static readonly int StrandsId = Shader.PropertyToID("_KKSU_UnderhairStrands");
        internal static int StrandsPropertyId => StrandsId;

        private sealed class Build
        {
            public volatile bool Done;
            public bool Failed;
            public string Note;
            // the strands' mesh data, built on the worker
            public Vector3[] Vertices;
            public Vector3[] Normals;
            public Vector4[] Tangents;
            public Vector2[] Uv0, Uv1, RootUv, Height;
            public Color[] Colours;
            public BoneWeight[] Weights;
            public int[] Triangles;
            public Mesh Mesh;
            // the ray tracer's tubes
            public Vector3[] TubeVertices, TubeNormals;
            public BoneWeight[] TubeWeights;
            public int[] TubeTriangles;
            public Mesh TubeMesh;
            public Color Albedo; // linear
            public Texture2D Colour; // the tubes' flat colour (sRGB)
            public int StrandCount, TubeTriangleCount; // for the render bot's statistics
            public bool Shown; // 2026-11-18: given to a body once (ForgetGone frees only those no body shows any more)
        }

        private sealed class Live
        {
            public SkinnedMeshRenderer Renderer, Tubes;
            public string Key, BaseKey; // BaseKey: the key without the mucosa's part
            public Build Build;
        }

        private static readonly Dictionary<string, Build> _builds = new Dictionary<string, Build>();
        private static readonly Dictionary<int, Live> _live = new Dictionary<int, Live>();
        private static readonly HashSet<string> _logged = new HashSet<string>();

        // per frame, for a character's body renderer: whether its pubic hair is drawn as strands now (the painted hair then off)
        internal static bool Frame(ChaControl character, SkinnedMeshRenderer body, ManualLogSource log)
        {
            if (body == null)
                return false;
            int id = body.GetInstanceID();
            _live.TryGetValue(id, out Live live);
            string key = null, baseKey = null;
            Build build = null;
            if (On && StrandShader != null && character != null && character.sex == 1)
                build = BuildFor(character, body, log, out key, out baseKey);
            // the strands grown before the mucosa was known stay until the new ones (off the mucosa) are done: no flash of the painted hair
            if (build != null && !build.Done && live != null && live.Renderer != null && live.BaseKey == baseKey && live.Build != null &&
                live.Build.Done && !live.Build.Failed)
            {
                build = live.Build;
                key = live.Key;
            }
            if (build == null || !build.Done || build.Failed)
            {
                Show(live, false);
                return false;
            }
            if (build.Mesh == null && build.Vertices != null)
                build.Mesh = MakeMesh(build, body.sharedMesh);
            if (build.TubeMesh == null && build.TubeVertices != null)
                build.TubeMesh = MakeTubeMesh(build, body.sharedMesh);
            if (build.Mesh == null)
            {
                Show(live, false);
                return false;
            }
            if (live == null || live.Renderer == null || live.Key != key)
            {
                string before = live != null ? live.Key : null;
                if (live != null && live.Renderer != null)
                    UnityEngine.Object.Destroy(live.Renderer.gameObject);
                if (live != null && live.Tubes != null)
                    UnityEngine.Object.Destroy(live.Tubes.gameObject);
                live = new Live { Renderer = MakeRenderer(body, build.Mesh), Tubes = MakeTubes(body, build), Key = key, BaseKey = baseKey, Build = build };
                _live[id] = live;
                build.Shown = true;
                // the strands grown before the mucosa was known are not wanted again (the mesh's mucosa stays known)
                if (before != null && before == baseKey && key != baseKey)
                    DropUnused(before);
            }
            bool visible = body.enabled && body.gameObject.activeInHierarchy && !Covered(character);
            bool pressed = visible && HalfCovered(character);
            if (visible)
            {
                CopyMask(SkinBodyMask.SkinMaterialOf(character, body, false), live.Renderer.sharedMaterial);
                live.Renderer.sharedMaterial.SetFloat(LoftId, pressed ? PressedLoft : 1f);
            }
            Show(live, visible);
            // the tubes as they are built (not pressed): out of the rays while the drawn strands are pressed (stopgap)
            if (live.Tubes != null && live.Tubes.enabled != (visible && !pressed))
                live.Tubes.enabled = visible && !pressed;
            return visible;
        }

        // the render bot's numbers beside each picture (BotStats): the bodies whose pubic hair is drawn as strands now, their strands,
        // and the tubes' triangles the rays see now
        internal static IDictionary<string, object> Stats()
        {
            int bodies = 0, strands = 0, tubes = 0;
            foreach (Live live in _live.Values)
            {
                if (live == null || live.Renderer == null || !live.Renderer.enabled || live.Build == null)
                    continue;
                bodies++;
                strands += live.Build.StrandCount;
                if (live.Tubes != null && live.Tubes.enabled)
                    tubes += live.Build.TubeTriangleCount;
            }
            return new Dictionary<string, object>
            {
                // 2026-11-18 (read-only): strands still growing on a worker
                { "skinPubicGrowing", _builds.Values.Count(b => b != null && !b.Done) },
                { "skinPubicStrandsOn", On },
                { "skinPubicBodies", bodies },
                { "skinPubicStrands", strands },
                { "skinPubicTubeTriangles", tubes },
            };
        }

        private static readonly int LoftId = Shader.PropertyToID("_KKSU_StrandLoft");
        private static readonly int AlphaMaskId = Shader.PropertyToID("_AlphaMask");
        private static readonly int AlphaAId = Shader.PropertyToID("_alpha_a"), AlphaBId = Shader.PropertyToID("_alpha_b");

        // the body's clothing mask as the game has set it now (it changes with the clothes and their state)
        private static void CopyMask(Material body, Material strands)
        {
            if (body == null || strands == null || !body.HasProperty(AlphaMaskId))
                return;
            strands.SetTexture(AlphaMaskId, body.GetTexture(AlphaMaskId));
            strands.SetTextureScale(AlphaMaskId, body.GetTextureScale(AlphaMaskId));
            strands.SetTextureOffset(AlphaMaskId, body.GetTextureOffset(AlphaMaskId));
            strands.SetFloat(AlphaAId, body.HasProperty(AlphaAId) ? body.GetFloat(AlphaAId) : 0f);
            strands.SetFloat(AlphaBId, body.HasProperty(AlphaBId) ? body.GetFloat(AlphaBId) : 0f);
        }

        // 2026-11-18 (the reload leak scan: its builds' meshes and textures 2 more a load, _live's bodies destroyed): by owner,
        // every 2 s from the bridge's owner check - a body gone (its strands went with it: children of the body) is forgotten,
        // and a finished build no living body shows any more is freed (DropUnused)
        private static readonly List<int> _deadBodies = new List<int>();
        private static readonly List<string> _unusedBuilds = new List<string>();

        internal static void ForgetGone()
        {
            _deadBodies.Clear();
            foreach (KeyValuePair<int, Live> kv in _live)
                if (kv.Value == null || kv.Value.Renderer == null)
                    _deadBodies.Add(kv.Key);
            foreach (int id in _deadBodies)
            {
                Live dead = _live[id];
                if (dead != null && dead.Tubes != null)
                    UnityEngine.Object.Destroy(dead.Tubes.gameObject);
                _live.Remove(id);
            }
            _deadBodies.Clear();
            _unusedBuilds.Clear();
            foreach (KeyValuePair<string, Build> kv in _builds)
                if (kv.Value != null && kv.Value.Done && kv.Value.Shown) // one never shown yet may be about to be (Frame)
                    _unusedBuilds.Add(kv.Key);
            foreach (string key in _unusedBuilds)
                DropUnused(key); // keeps a build any living body still shows
            _unusedBuilds.Clear();
        }

        // a build no body shows any more: out of the cache, its meshes and texture freed
        private static void DropUnused(string key)
        {
            if (key == null || !_builds.TryGetValue(key, out Build old) || !old.Done)
                return;
            foreach (Live other in _live.Values)
                if (other != null && other.Build == old)
                    return;
            _builds.Remove(key);
            if (old.Mesh != null)
                UnityEngine.Object.Destroy(old.Mesh);
            if (old.TubeMesh != null)
                UnityEngine.Object.Destroy(old.TubeMesh);
            if (old.Colour != null)
                UnityEngine.Object.Destroy(old.Colour);
        }

        private static void Show(Live live, bool on)
        {
            if (live != null && live.Renderer != null && live.Renderer.enabled != on)
                live.Renderer.enabled = on;
            if (!on && live != null && live.Tubes != null && live.Tubes.enabled)
                live.Tubes.enabled = false;
        }

        // 2026-11-12 (generality review K9): what is worn over the crotch, by the game's own data, not fixed clothes slots: an item
        // whose list entry says it hides the crotch (KokanHide; a mod's clothes set it in their list file), fully on - the game's
        // IsKokanHide, which also counts a one-piece in the top's slot and leaves a skirt out - or pantyhose (tight on the skin)
        // fully on: the strands would poke through
        private const int Pantyhose = 5; // ChaFileDefine.ClothesKind.panst

        private static bool Covered(ChaControl character)
        {
            try
            {
                if (character.IsKokanHide())
                    return true;
                byte[] state = character.fileStatus != null ? character.fileStatus.clothesState : null;
                return character.IsClothes(Pantyhose) && state != null && Pantyhose < state.Length && state[Pantyhose] == 0;
            }
            catch
            {
                return true;
            }
        }

        // such an item on but half (pulled aside or half down): beside the crotch, the hair would poke through it
        private static bool HalfCovered(ChaControl character)
        {
            try
            {
                byte[] state = character.fileStatus != null ? character.fileStatus.clothesState : null;
                ListInfoBase[] info = character.infoClothes;
                if (state == null)
                    return false;
                for (int kind = 0; kind < state.Length; kind++)
                {
                    if (state[kind] != 1 || !character.IsClothes(kind))
                        continue;
                    bool hides = kind == Pantyhose ||
                                 (info != null && kind < info.Length && info[kind] != null && info[kind].GetInfo(ChaListDefine.KeyType.KokanHide) == "1");
                    if (hides)
                        return true;
                }
            }
            catch
            {
                return false;
            }
            return false;
        }

        private static Build BuildFor(ChaControl character, SkinnedMeshRenderer body, ManualLogSource log, out string key, out string baseKey)
        {
            key = baseKey = null;
            Material m = SkinBodyMask.SkinMaterialOf(character, body, false); // generality review K11
            Mesh mesh = body.sharedMesh;
            if (m == null || mesh == null || !m.HasProperty("_overtex2"))
                return null;
            Texture tex = m.GetTexture("_overtex2");
            Color colour = m.HasProperty("_overcolor2") ? m.GetColor("_overcolor2") : Color.white;
            if (tex == null || tex.width < 8 || colour.a <= 0.01f)
                return null;
            Vector2 scale = m.GetTextureScale("_overtex2"), offset = m.GetTextureOffset("_overtex2");
            float metres = SkinBodyMask.MetresPerUnit(body);
            if (metres <= 0f)
                metres = 1f;
            baseKey = tex.GetInstanceID() + "|" + colour.r.ToString("0.000") + "," + colour.g.ToString("0.000") + "," + colour.b.ToString("0.000") + "," +
                      colour.a.ToString("0.00") + "|" + mesh.GetInstanceID() + "|" + scale + offset + "|" + metres.ToString("0.000");
            // 2026-11-11: the mucosa by the mesh's shape (SkinBodyMask's region map, built a moment after the body appears): no hair grows
            // on it. Until it is known the strands grow everywhere the paint says; once it is, once more without the mucosa
            float[] mucosa = SkinBodyMask.MucosaShareOf(mesh);
            if (mucosa != null && mucosa.Length != mesh.vertexCount)
                mucosa = null;
            key = baseKey + (mucosa != null ? "|mucosa" : "");
            if (_builds.TryGetValue(key, out Build build))
            {
                if (build.Done && build.Note != null && _logged.Add(key))
                    log.LogInfo("Skin: pubic hair strands for " + tex.name + " on " + mesh.name + ": " + build.Note);
                return build;
            }
            if (!SkinBodyMask.TakeFirstTime()) // 2026-11-12: the overlay read back from the GPU below: a few a frame (SkinBodyMask.TakeFirstTime)
                return null;
            build = new Build();
            _builds[key] = build;
            if (!mesh.isReadable)
            {
                build.Failed = true;
                build.Done = true;
                build.Note = "the body mesh is not readable: the painted hair stays";
                return build;
            }
            Color32[] px = Read(tex);
            if (px == null)
            {
                build.Failed = true;
                build.Done = true;
                build.Note = tex.name + " could not be read: the painted hair stays";
                return build;
            }
            var input = new Input
            {
                Pixels = px,
                Colour = QualitySettings.activeColorSpace == ColorSpace.Linear ? colour.linear : colour,
                Linear = QualitySettings.activeColorSpace == ColorSpace.Linear,
                Scale = scale,
                Offset = offset,
                Vertices = mesh.vertices,
                Normals = mesh.normals,
                Colours = mesh.colors,
                Triangles = mesh.triangles,
                Weights = mesh.boneWeights,
                Mucosa = mucosa,
                Seed = tex.name.GetHashCode() ^ mesh.vertexCount,
                MetresPerUnit = metres,
            };
            try
            {
                if (SkinBodyMask.BodyUp(SkinBodyMask.AnchorsInMeshSpace(character, body.bones, mesh.bindposes, false), out Vector3 up))
                    input.Down = -up;
            }
            catch (Exception)
            {
            }
            var uv2 = new List<Vector2>();
            mesh.GetUVs(2, uv2);
            input.Uv2 = uv2.ToArray();
            input.Uv0 = mesh.uv;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    // grown in metres (the constants are), handed back in the mesh's units
                    float k = input.MetresPerUnit;
                    bool scaled = Mathf.Abs(k - 1f) > 1e-4f;
                    if (scaled)
                        input.Vertices = input.Vertices.Select(v => v * k).ToArray();
                    Grow(input, build);
                    if (scaled)
                    {
                        if (build.Vertices != null)
                            for (int i = 0; i < build.Vertices.Length; i++)
                                build.Vertices[i] /= k;
                        if (build.TubeVertices != null)
                            for (int i = 0; i < build.TubeVertices.Length; i++)
                                build.TubeVertices[i] /= k;
                    }
                }
                catch (Exception e)
                {
                    build.Failed = true;
                    build.Note = "failed: " + e.Message;
                }
                build.Done = true;
            });
            return build;
        }

        private static Color32[] Read(Texture texture)
        {
            try
            {
                RenderTexture rt = RenderTexture.GetTemporary(Size, Size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(texture, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
                copy.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
                copy.Apply(false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                Color32[] px = copy.GetPixels32();
                UnityEngine.Object.Destroy(copy);
                return px;
            }
            catch
            {
                return null;
            }
        }

        private sealed class Input
        {
            public Color32[] Pixels;
            public Color Colour;
            public bool Linear;
            public Vector2 Scale, Offset;
            public Vector3[] Vertices, Normals;
            public Color[] Colours;
            public Vector2[] Uv2, Uv0;
            public int[] Triangles;
            public BoneWeight[] Weights;
            public float[] Mucosa; // per vertex, 0..1 (SkinBodyMask.MucosaShareOf; null: not known, or none on this mesh)
            // 2026-11-12 (generality review K3 / K12): metres a mesh unit (measured, SkinBodyMask.MetresPerUnit; the worker grows in
            // metres) and the body's down in the mesh (the game's anchors, else the mesh's -Y)
            public float MetresPerUnit = 1f;
            public Vector3 Down = Vector3.down;
            public int Seed;
        }

        // ---- the worker: the overlay's fields, the roots, the strands, the mesh data
        private static void Grow(Input input, Build build)
        {
            int n = Size * Size;
            var alpha = new float[n];
            double cr = 0, cg = 0, cb = 0, cw = 0;
            for (int i = 0; i < n; i++)
            {
                Color32 c = input.Pixels[i];
                float a = c.a / 255f;
                alpha[i] = a;
                if (a > 0.3f)
                {
                    cr += ToLinear(c.r / 255f, input.Linear) * a;
                    cg += ToLinear(c.g / 255f, input.Linear) * a;
                    cb += ToLinear(c.b / 255f, input.Linear) * a;
                    cw += a;
                }
            }
            Vector3 paint = cw > 0 ? new Vector3((float)(cr / cw), (float)(cg / cw), (float)(cb / cw)) : Vector3.one;
            var albedo = new Color(Mathf.Clamp01(paint.x * input.Colour.r), Mathf.Clamp01(paint.y * input.Colour.g), Mathf.Clamp01(paint.z * input.Colour.b), 1f);

            // the pubic area's triangles (all three vertices blue, 0.5 or more) and the metres a unit of the overlay's coordinates spans
            Vector3[] V = input.Vertices;
            Vector2[] U = input.Uv2;
            Color[] C = input.Colours;
            int[] T = input.Triangles;
            if (C == null || C.Length != V.Length || U == null || U.Length != V.Length)
                throw new Exception("the body mesh has no vertex colours or uv2");
            var tris = new List<int>();
            double area = 0, uvArea = 0;
            for (int t = 0; t + 2 < T.Length; t += 3)
            {
                int a = T[t], b = T[t + 1], c = T[t + 2];
                // the pubic area: blue vertex colour (the game's own mark; 0 or 1 on its bodies). Half or more, not all but exactly
                // 1: a mod's body painted a little under 1 keeps its area (generality review K16)
                if (C[a].b < 0.5f || C[b].b < 0.5f || C[c].b < 0.5f)
                    continue;
                tris.Add(t);
                area += 0.5 * Vector3.Cross(V[b] - V[a], V[c] - V[a]).magnitude;
                Vector2 ua = Tex(U[a], input), ub = Tex(U[b], input), uc = Tex(U[c], input);
                uvArea += 0.5 * Math.Abs((ub.x - ua.x) * (uc.y - ua.y) - (ub.y - ua.y) * (uc.x - ua.x));
            }
            if (tris.Count == 0 || uvArea <= 0)
                throw new Exception("no pubic area on this body mesh (vertex colour blue)");
            float metresPerUv = (float)Math.Sqrt(area / uvArea);
            float texelM = metresPerUv / Size;

            // coverage (about 2 mm) and the strokes' direction (structure tensor, about 1.5 mm)
            float[] cover = Blur(alpha, 0.002f / texelM);
            var gx = new float[n];
            var gy = new float[n];
            float At(int xx, int yy) => alpha[Mathf.Clamp(yy, 0, Size - 1) * Size + Mathf.Clamp(xx, 0, Size - 1)];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    gx[y * Size + x] = (At(x + 1, y - 1) + 2 * At(x + 1, y) + At(x + 1, y + 1)) - (At(x - 1, y - 1) + 2 * At(x - 1, y) + At(x - 1, y + 1));
                    gy[y * Size + x] = (At(x - 1, y + 1) + 2 * At(x, y + 1) + At(x + 1, y + 1)) - (At(x - 1, y - 1) + 2 * At(x, y - 1) + At(x + 1, y - 1));
                }
            var jxx = new float[n];
            var jyy = new float[n];
            var jxy = new float[n];
            for (int i = 0; i < n; i++)
            {
                jxx[i] = gx[i] * gx[i];
                jyy[i] = gy[i] * gy[i];
                jxy[i] = gx[i] * gy[i];
            }
            float sigmaJ = 0.0015f / texelM;
            jxx = Blur(jxx, sigmaJ);
            jyy = Blur(jyy, sigmaJ);
            jxy = Blur(jxy, sigmaJ);
            var theta = new float[n];
            var coherence = new float[n];
            for (int i = 0; i < n; i++)
            {
                // along the strokes: the eigenvector of the smaller eigenvalue
                theta[i] = 0.5f * Mathf.Atan2(2f * jxy[i], jxx[i] - jyy[i]) + Mathf.PI * 0.5f;
                float lam = Mathf.Sqrt((jxx[i] - jyy[i]) * (jxx[i] - jyy[i]) + 4f * jxy[i] * jxy[i]);
                coherence[i] = lam / (jxx[i] + jyy[i] + 1e-9f);
            }
            var painted = new List<float>();
            for (int i = 0; i < n; i++)
                if (cover[i] > 0.02f)
                    painted.Add(cover[i]);
            if (painted.Count == 0)
                throw new Exception("the overlay paints no hair");
            painted.Sort();
            float reference = Mathf.Max(painted[(int)(painted.Count * 0.9f)], 1e-3f);
            var rng = new System.Random(input.Seed);
            float strokeM = StrokeLength(alpha, theta, texelM, rng);
            float fullM = Mathf.Min(FullLengthM, 3f * strokeM);

            // the roots and the strands
            var strands = new List<Vector3[]>();
            var strandRoot = new List<int>(); // its triangle
            var strandBary = new List<Vector3>();
            var strandNormal = new List<Vector3>();
            var strandDiameter = new List<float>();
            int bare = 0; // roots left out on mucosa
            foreach (int t in tris)
            {
                int a = T[t], b = T[t + 1], c = T[t + 2];
                Vector3 pa = V[a], pb = V[b], pc = V[c];
                float triArea = 0.5f * Vector3.Cross(pb - pa, pc - pa).magnitude;
                Vector2 ua = Tex(U[a], input), ub = Tex(U[b], input), uc = Tex(U[c], input);
                // d position / d (u, v): the triangle's own mapping from the overlay onto the skin
                float du1 = ub.x - ua.x, dv1 = ub.y - ua.y, du2 = uc.x - ua.x, dv2 = uc.y - ua.y;
                float det = du1 * dv2 - du2 * dv1;
                if (Mathf.Abs(det) < 1e-12f)
                    continue;
                Vector3 e1 = pb - pa, e2 = pc - pa;
                Vector3 dPdu = (e1 * dv2 - e2 * dv1) / det, dPdv = (e2 * du1 - e1 * du2) / det;
                int count = Poisson(rng, triArea * 1e4f * DensityPerCm2);
                for (int k = 0; k < count && strands.Count < MaxStrands; k++)
                {
                    float r1 = (float)rng.NextDouble(), r2 = (float)rng.NextDouble();
                    if (r1 + r2 > 1f) { r1 = 1f - r1; r2 = 1f - r2; }
                    var w = new Vector3(1f - r1 - r2, r1, r2);
                    Vector2 uv = ua * w.x + ub * w.y + uc * w.z;
                    if (uv.x < 0f || uv.x > 1f || uv.y < 0f || uv.y > 1f)
                        continue;
                    float dense = Mathf.Clamp01(Sample(cover, uv) / reference);
                    if (rng.NextDouble() > dense)
                        continue;
                    // no hair on mucosa (the labia minora, the vestibule): hair grows from follicles, which only the skin has; where
                    // the shape blends skin into mucosa, the hair thins in step
                    float[] M = input.Mucosa;
                    float onMucosa = M != null ? M[a] * w.x + M[b] * w.y + M[c] * w.z : 0f;
                    if (onMucosa > 0f && rng.NextDouble() < onMucosa)
                    {
                        bare++;
                        continue;
                    }
                    Vector3 p = pa * w.x + pb * w.y + pc * w.z;
                    Vector3 nrm = (SafeNormal(input.Normals, a) * w.x + SafeNormal(input.Normals, b) * w.y + SafeNormal(input.Normals, c) * w.z).normalized;
                    if (nrm.sqrMagnitude < 0.5f)
                        nrm = Vector3.Cross(e1, e2).normalized;
                    float th = Sample(theta, uv), ch = Sample(coherence, uv);
                    Vector3 down = input.Down - nrm * Vector3.Dot(input.Down, nrm);
                    Vector3 d = dPdu * Mathf.Cos(th) + dPdv * Mathf.Sin(th);
                    d -= nrm * Vector3.Dot(d, nrm);
                    if (d.sqrMagnitude < 1e-12f || ch < 0.15f)
                        d = down;
                    if (d.sqrMagnitude < 1e-12f)
                        d = Vector3.Cross(nrm, Vector3.right);
                    d.Normalize();
                    if (Vector3.Dot(d, input.Down) < 0f)
                        d = -d;
                    float full = fullM * Mathf.Exp(Gauss(rng) * LengthSigma);
                    float length = rng.NextDouble() < FullShare ? full : full * (float)rng.NextDouble();
                    length = Mathf.Max(length, 0.001f);
                    float lift = Mathf.Lerp(EmergenceEdgeDeg, EmergenceCentreDeg, dense) * Mathf.Deg2Rad;
                    strands.Add(Strand(p, nrm, d, length, lift, rng));
                    strandRoot.Add(t);
                    strandBary.Add(w);
                    strandNormal.Add(nrm);
                    strandDiameter.Add(Mathf.Max(DiameterM + Gauss(rng) * DiameterSdM, 40e-6f));
                }
            }
            if (strands.Count == 0)
                throw new Exception("no roots (the overlay's paint falls outside the pubic area)");

            // the mesh data: two vertices a point (pulled apart across the strand in the shader), two triangles a segment
            int vertices = strands.Sum(s => s.Length * 2);
            build.Vertices = new Vector3[vertices];
            build.Normals = new Vector3[vertices];
            build.Tangents = new Vector4[vertices];
            build.Uv0 = new Vector2[vertices];
            build.Uv1 = new Vector2[vertices];
            build.RootUv = new Vector2[vertices];
            build.Height = new Vector2[vertices];
            build.Colours = new Color[vertices];
            build.Weights = new BoneWeight[vertices];
            var triangles = new List<int>(vertices * 3);
            // a random number per strand (uv1 x): its cross-section's shape and turn, and its medulla (Fibre), the same for the drawn
            // strand (PubicStrands.shader) and the ray tracer's tube
            var strandRandom = new List<float>(strands.Count);
            for (int s = 0; s < strands.Count; s++)
                strandRandom.Add((float)rng.NextDouble());
            int at = 0;
            for (int s = 0; s < strands.Count; s++)
            {
                Vector3[] pts = strands[s];
                int t = strandRoot[s];
                BoneWeight weight = Blend(input.Weights, T[t], T[t + 1], T[t + 2], strandBary[s]);
                Vector3 bw = strandBary[s];
                Vector2[] U0 = input.Uv0;
                Vector2 rootUv = U0 != null && U0.Length == V.Length ? U0[T[t]] * bw.x + U0[T[t + 1]] * bw.y + U0[T[t + 2]] * bw.z : Vector2.zero;
                float random = strandRandom[s];
                for (int i = 0; i < pts.Length; i++)
                {
                    Vector3 dir = i + 1 < pts.Length ? pts[i + 1] - pts[i] : pts[i] - pts[i - 1];
                    dir = dir.sqrMagnitude > 1e-14f ? dir.normalized : strandNormal[s];
                    float along = pts.Length > 1 ? (float)i / (pts.Length - 1) : 0f;
                    for (int side = 0; side < 2; side++)
                    {
                        int v = at + i * 2 + side;
                        build.Vertices[v] = pts[i];
                        build.Normals[v] = strandNormal[s];
                        build.Tangents[v] = new Vector4(dir.x, dir.y, dir.z, 1f);
                        build.Uv0[v] = new Vector2(side == 0 ? -1f : 1f, along);
                        build.Uv1[v] = new Vector2(random, strandDiameter[s]);
                        build.RootUv[v] = rootUv;
                        build.Height[v] = new Vector2(Mathf.Max(Vector3.Dot(pts[i] - pts[0], strandNormal[s]), 0f), 0f);
                        build.Colours[v] = albedo;
                        build.Weights[v] = weight;
                    }
                    if (i + 1 < pts.Length)
                    {
                        int q = at + i * 2;
                        triangles.Add(q); triangles.Add(q + 2); triangles.Add(q + 1);
                        triangles.Add(q + 1); triangles.Add(q + 2); triangles.Add(q + 3);
                    }
                }
                at += pts.Length * 2;
            }
            build.Triangles = triangles.ToArray();
            build.Albedo = albedo;
            build.StrandCount = strands.Count;
            Tubes(build, strands, strandNormal, strandDiameter, strandRandom, strandRoot, strandBary, input);
            build.Note = strands.Count + " strands over " + (area * 1e4).ToString("0") + " cm2, painted strokes " + (strokeM * 1000f).ToString("0.0") +
                         " mm -> full length " + (fullM * 1000f).ToString("0.0") + " mm, colour " + albedo.r.ToString("0.00") + "/" + albedo.g.ToString("0.00") +
                         "/" + albedo.b.ToString("0.00") + ", " + vertices + " vertices; for the rays " + build.TubeTriangles.Length / 3 + " triangles" +
                         (input.Mucosa != null ? "; " + bare + " roots on the mucosa left bare" : "; the mucosa not known yet");
        }

        // ---- a strand's fibre (2026-11-11, docs/skin/阴毛.md 3; the same as PubicStrands.shader's StrandFibre, from uv1 x):
        //   - its cross-section an ellipse of the strand's own ratio of axes, log-uniform over 1.3 - 1.8 (估计: no measurement for
        //     pubic hair; head hair by micro-CT 1.2 - 1.9 by curl type), the area of a circle of its diameter; its long axis turned
        //     by an angle of its own from the root's skin normal (seen across the strand), so the strand's width changes as it curls
        //   - its medulla: 22 of 30 continuous, 4 broken, 4 none (实测, women's pubic hair), 0.24 of the fibre's diameter (实测)
        internal static float FibreRatio(float random) => Mathf.Exp(Mathf.Lerp(Mathf.Log(1.3f), Mathf.Log(1.8f), Frac(random * 7.31f + 0.137f)));
        internal static float FibreTurn(float random) => 2f * Mathf.PI * Frac(random * 13.73f + 0.71f);
        private static float Frac(float x) => x - Mathf.Floor(x);

        // the ray tracer's tubes: at every second point of a strand (and its tip) a triangle across it, its corners 0.6 of the
        // fibre's diameter from the axis (an equilateral triangle about as wide as the fibre from any side), joined to the next by
        // three quads; normals out from the axis; the root's bone weights. 2026-11-11: the triangle stretched to the fibre's
        // ellipse (FibreRatio, FibreTurn: the long axis sqrt(ratio) times the round fibre's, the short one over it, the area kept)
        private static void Tubes(Build build, List<Vector3[]> strands, List<Vector3> rootNormals, List<float> diameters, List<float> randoms,
                                  List<int> roots, List<Vector3> bary, Input input)
        {
            var vertices = new List<Vector3>();
            var normals = new List<Vector3>();
            var weights = new List<BoneWeight>();
            var triangles = new List<int>();
            for (int s = 0; s < strands.Count; s++)
            {
                Vector3[] pts = strands[s];
                var picks = new List<int>();
                for (int i = 0; i < pts.Length; i += 2)
                    picks.Add(i);
                if (picks[picks.Count - 1] != pts.Length - 1)
                    picks.Add(pts.Length - 1);
                if (picks.Count < 2)
                    continue;
                int t = roots[s];
                BoneWeight weight = Blend(input.Weights, input.Triangles[t], input.Triangles[t + 1], input.Triangles[t + 2], bary[s]);
                float radius = 0.6f * diameters[s];
                float stretch = Mathf.Sqrt(FibreRatio(randoms[s])), turn = FibreTurn(randoms[s]);
                int first = vertices.Count;
                for (int k = 0; k < picks.Count; k++)
                {
                    int i = picks[k];
                    Vector3 along = k + 1 < picks.Count ? pts[picks[k + 1]] - pts[i] : pts[i] - pts[picks[k - 1]];
                    along = along.sqrMagnitude > 1e-14f ? along.normalized : rootNormals[s];
                    Vector3 a = rootNormals[s] - along * Vector3.Dot(rootNormals[s], along);
                    if (a.sqrMagnitude < 1e-8f)
                        a = Vector3.Cross(along, Vector3.right);
                    a.Normalize();
                    Vector3 b = Vector3.Cross(along, a);
                    // the ellipse's long and short axes (as PubicStrands.shader StrandFibre)
                    Vector3 major = a * Mathf.Cos(turn) + b * Mathf.Sin(turn), minor = Vector3.Cross(along, major);
                    for (int c = 0; c < 3; c++)
                    {
                        float angle = c * (2f * Mathf.PI / 3f);
                        float x = Mathf.Cos(angle), y = Mathf.Sin(angle);
                        Vector3 corner = major * (x * stretch) + minor * (y / stretch);
                        Vector3 outward = (major * (x / stretch) + minor * (y * stretch)).normalized; // the ellipse's normal there
                        vertices.Add(pts[i] + corner * radius);
                        normals.Add(outward);
                        weights.Add(weight);
                    }
                }
                for (int k = 0; k + 1 < picks.Count; k++)
                    for (int c = 0; c < 3; c++)
                    {
                        int p0 = first + k * 3 + c, p1 = first + k * 3 + (c + 1) % 3;
                        int q0 = p0 + 3, q1 = p1 + 3;
                        triangles.Add(p0); triangles.Add(q0); triangles.Add(p1);
                        triangles.Add(p1); triangles.Add(q0); triangles.Add(q1);
                    }
            }
            build.TubeVertices = vertices.ToArray();
            build.TubeNormals = normals.ToArray();
            build.TubeWeights = weights.ToArray();
            build.TubeTriangles = triangles.ToArray();
            build.TubeTriangleCount = build.TubeTriangles.Length / 3;
        }

        // a strand from its root p (normal n, direction along the skin d): a helix round an axis that leaves the skin at half the
        // emergence angle, of the curl radius, starting at a random phase; its points kept above the root's plane
        private static Vector3[] Strand(Vector3 p, Vector3 n, Vector3 d, float length, float lift, System.Random rng)
        {
            Vector3 axis = (d * Mathf.Cos(lift * 0.5f) + n * Mathf.Sin(lift * 0.5f)).normalized;
            Vector3 e1 = (n - axis * Vector3.Dot(axis, n)).normalized;
            if (e1.sqrMagnitude < 0.5f)
                e1 = Vector3.Cross(axis, Vector3.right).normalized;
            Vector3 e2 = Vector3.Cross(axis, e1);
            float radius = CurlRadiusM * Mathf.Exp(Gauss(rng) * CurlSigma);
            float pitch = PitchDeg * Mathf.Deg2Rad;
            float phase = (float)rng.NextDouble() * 2f * Mathf.PI;
            int count = Mathf.Clamp((int)(length / SegmentM) + 1, 4, MaxPoints);
            var pts = new Vector3[count];
            for (int i = 0; i < count; i++)
            {
                float s = length * i / (count - 1);
                float turn = s * Mathf.Cos(pitch) / radius;
                Vector3 q = p + axis * (s * Mathf.Sin(pitch)) +
                            radius * ((Mathf.Cos(phase + turn) - Mathf.Cos(phase)) * e1 + (Mathf.Sin(phase + turn) - Mathf.Sin(phase)) * e2);
                float above = Vector3.Dot(q - p, n);
                if (i > 0 && above < AboveSkinM)
                    q += n * (AboveSkinM - above);
                pts[i] = q;
            }
            return pts;
        }

        // the painted strokes' length: how far the overlay stays alike along its strokes (the lag where its autocorrelation along
        // the local stroke direction falls to 1/e), over the painted texels
        private static float StrokeLength(float[] alpha, float[] theta, float texelM, System.Random rng)
        {
            var samples = new List<int>();
            for (int i = 0; i < alpha.Length; i++)
                if (alpha[i] > 0.3f)
                    samples.Add(i);
            if (samples.Count < 20)
                return FullLengthM;
            double mean = 0, meanSq = 0;
            foreach (float a in alpha) { mean += a; meanSq += a * a; }
            mean /= alpha.Length;
            meanSq /= alpha.Length;
            double variance = Math.Max(meanSq - mean * mean, 1e-9);
            int picks = Math.Min(3000, samples.Count);
            var chosen = new int[picks];
            for (int k = 0; k < picks; k++)
                chosen[k] = samples[rng.Next(samples.Count)];
            int maxLag = Mathf.Min(Size / 4, Mathf.CeilToInt(FullLengthM / texelM));
            // over the painted texels the mean of a(p) a(p + r d) against the whole overlay's mean and variance
            double first = 0;
            for (int r = 0; r <= maxLag; r++)
            {
                double sum = 0;
                foreach (int i in chosen)
                {
                    int x = i % Size, y = i / Size;
                    float th = theta[i];
                    int xx = Mathf.Clamp(Mathf.RoundToInt(x + r * Mathf.Cos(th)), 0, Size - 1);
                    int yy = Mathf.Clamp(Mathf.RoundToInt(y + r * Mathf.Sin(th)), 0, Size - 1);
                    sum += alpha[i] * alpha[yy * Size + xx];
                }
                double ac = (sum / picks - mean * mean) / variance;
                if (r == 0)
                    first = ac;
                else if (ac < first / Math.E)
                    return r * texelM;
            }
            return maxLag * texelM;
        }

        private static Vector2 Tex(Vector2 uv2, Input input) => new Vector2(uv2.x * input.Scale.x + input.Offset.x, uv2.y * input.Scale.y + input.Offset.y);

        private static float Sample(float[] field, Vector2 uv)
        {
            float x = Mathf.Clamp(uv.x * Size - 0.5f, 0f, Size - 1.001f), y = Mathf.Clamp(uv.y * Size - 0.5f, 0f, Size - 1.001f);
            int x0 = (int)x, y0 = (int)y;
            float fx = x - x0, fy = y - y0;
            float a = field[y0 * Size + x0], b = field[y0 * Size + x0 + 1], c = field[(y0 + 1) * Size + x0], d = field[(y0 + 1) * Size + x0 + 1];
            return Mathf.Lerp(Mathf.Lerp(a, b, fx), Mathf.Lerp(c, d, fx), fy);
        }

        // separable Gaussian blur (sigma in texels), clamped at the edges
        private static float[] Blur(float[] src, float sigma)
        {
            int radius = Mathf.Clamp(Mathf.CeilToInt(sigma * 3f), 1, 64);
            var kernel = new float[radius * 2 + 1];
            float total = 0;
            for (int i = -radius; i <= radius; i++)
                total += kernel[i + radius] = Mathf.Exp(-0.5f * i * i / (sigma * sigma));
            for (int i = 0; i < kernel.Length; i++)
                kernel[i] /= total;
            var tmp = new float[src.Length];
            var dst = new float[src.Length];
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float s = 0;
                    for (int k = -radius; k <= radius; k++)
                        s += kernel[k + radius] * src[y * Size + Mathf.Clamp(x + k, 0, Size - 1)];
                    tmp[y * Size + x] = s;
                }
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    float s = 0;
                    for (int k = -radius; k <= radius; k++)
                        s += kernel[k + radius] * tmp[Mathf.Clamp(y + k, 0, Size - 1) * Size + x];
                    dst[y * Size + x] = s;
                }
            return dst;
        }

        private static Vector3 SafeNormal(Vector3[] normals, int i) => normals != null && i < normals.Length ? normals[i] : Vector3.zero;

        // the root's bone weights: the triangle's three vertices' blended by the root's barycentric weights, the four largest kept
        private static BoneWeight Blend(BoneWeight[] weights, int a, int b, int c, Vector3 w)
        {
            var sum = new Dictionary<int, float>();
            void Add(BoneWeight bw, float f)
            {
                if (f <= 0f) return;
                void One(int bone, float x) { if (x > 0f) { sum.TryGetValue(bone, out float y); sum[bone] = y + x * f; } }
                One(bw.boneIndex0, bw.weight0); One(bw.boneIndex1, bw.weight1); One(bw.boneIndex2, bw.weight2); One(bw.boneIndex3, bw.weight3);
            }
            if (weights == null || weights.Length == 0)
                return new BoneWeight { boneIndex0 = 0, weight0 = 1f };
            Add(weights[a], w.x);
            Add(weights[b], w.y);
            Add(weights[c], w.z);
            var top = sum.OrderByDescending(kv => kv.Value).Take(4).ToArray();
            float total = top.Sum(kv => kv.Value);
            if (total <= 0f)
                return weights[a];
            var result = new BoneWeight();
            for (int i = 0; i < top.Length; i++)
            {
                float x = top[i].Value / total;
                switch (i)
                {
                    case 0: result.boneIndex0 = top[i].Key; result.weight0 = x; break;
                    case 1: result.boneIndex1 = top[i].Key; result.weight1 = x; break;
                    case 2: result.boneIndex2 = top[i].Key; result.weight2 = x; break;
                    case 3: result.boneIndex3 = top[i].Key; result.weight3 = x; break;
                }
            }
            return result;
        }

        private static float ToLinear(float c, bool linear) => linear ? Mathf.GammaToLinearSpace(c) : c;

        private static float Gauss(System.Random rng)
        {
            double u1 = 1.0 - rng.NextDouble(), u2 = rng.NextDouble();
            return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
        }

        private static int Poisson(System.Random rng, float mean)
        {
            if (mean > 30f)
                return Mathf.Max(0, Mathf.RoundToInt(mean + Gauss(rng) * Mathf.Sqrt(mean)));
            double l = Math.Exp(-mean), p = 1.0;
            int k = 0;
            do { k++; p *= rng.NextDouble(); } while (p > l);
            return k - 1;
        }

        // ---- main thread: the mesh and its renderer, skinned as the body is
        private static Mesh MakeMesh(Build build, Mesh body)
        {
            var mesh = new Mesh { name = "KKSU_PubicStrands" };
            if (build.Vertices.Length > 65000)
                mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = build.Vertices;
            mesh.normals = build.Normals;
            mesh.tangents = build.Tangents;
            mesh.uv = build.Uv0;
            mesh.uv2 = build.Uv1;
            mesh.uv3 = build.RootUv;
            mesh.uv4 = build.Height;
            mesh.colors = build.Colours;
            mesh.boneWeights = build.Weights;
            mesh.bindposes = body.bindposes;
            mesh.triangles = build.Triangles;
            mesh.bounds = body.bounds;
            build.Vertices = null;
            build.Normals = null;
            build.Tangents = null;
            build.Uv0 = null;
            build.Uv1 = null;
            build.RootUv = null;
            build.Height = null;
            build.Colours = null;
            build.Weights = null;
            build.Triangles = null;
            return mesh;
        }

        private static Mesh MakeTubeMesh(Build build, Mesh body)
        {
            var mesh = new Mesh { name = "KKSU_PubicHairRT" };
            if (build.TubeVertices.Length > 65000)
                mesh.indexFormat = IndexFormat.UInt32;
            mesh.vertices = build.TubeVertices;
            mesh.normals = build.TubeNormals;
            mesh.uv = new Vector2[build.TubeVertices.Length];
            mesh.boneWeights = build.TubeWeights;
            mesh.bindposes = body.bindposes;
            mesh.triangles = build.TubeTriangles;
            mesh.bounds = body.bounds;
            build.TubeVertices = null;
            build.TubeNormals = null;
            build.TubeWeights = null;
            build.TubeTriangles = null;
            return mesh;
        }

        // the ray tracer's tubes: on the character layer and casting (what the bridge takes into its acceleration structure),
        // drawn by nothing (PubicHairRT.shader); the hair's colour as a flat texture (what a ray that hits it sees), hair class
        private static SkinnedMeshRenderer MakeTubes(SkinnedMeshRenderer body, Build build)
        {
            if (TubeShader == null || build.TubeMesh == null)
                return null;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            Color shown = linear ? build.Albedo.gamma : build.Albedo;
            shown.a = 1f;
            if (build.Colour == null)
            {
                build.Colour = new Texture2D(4, 4, TextureFormat.RGBA32, false, false) { name = "KKSU_PubicHairColour", wrapMode = TextureWrapMode.Clamp };
                var pixels = new Color[16];
                for (int i = 0; i < pixels.Length; i++)
                    pixels[i] = shown;
                build.Colour.SetPixels(pixels);
                build.Colour.Apply(false, false);
            }
            var go = new GameObject("KKSU_PubicHairRT");
            go.layer = body.gameObject.layer;
            go.transform.SetParent(body.transform, false);
            var smr = go.AddComponent<SkinnedMeshRenderer>();
            smr.bones = body.bones;
            smr.rootBone = body.rootBone;
            smr.sharedMesh = build.TubeMesh;
            var material = new Material(TubeShader) { name = "KKSU_PubicHairRT" };
            material.mainTexture = build.Colour;
            material.SetColor("_Color", shown);
            material.SetFloat("_KKSU_Class", 3f); // UnifiedShading.ClassHair
            smr.sharedMaterial = material;
            smr.localBounds = body.localBounds;
            smr.updateWhenOffscreen = false;
            smr.shadowCastingMode = ShadowCastingMode.On;
            smr.receiveShadows = false;
            smr.quality = SkinQuality.Bone4;
            return smr;
        }

        private static SkinnedMeshRenderer MakeRenderer(SkinnedMeshRenderer body, Mesh mesh)
        {
            var go = new GameObject("KKSU_PubicStrands");
            go.layer = body.gameObject.layer;
            go.transform.SetParent(body.transform, false);
            var smr = go.AddComponent<SkinnedMeshRenderer>();
            smr.bones = body.bones;
            smr.rootBone = body.rootBone;
            smr.sharedMesh = mesh;
            smr.sharedMaterial = new Material(StrandShader) { name = "KKSU_PubicStrands" };
            smr.localBounds = body.localBounds;
            smr.updateWhenOffscreen = false;
            smr.shadowCastingMode = ShadowCastingMode.Off;
            smr.receiveShadows = false;
            smr.quality = SkinQuality.Bone4;
            return smr;
        }
    }
}
