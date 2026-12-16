// KKS RT Bridge, 2026-11-12 (creator tools): the highlight views and the selection's outline, drawn over the picture on the
// camera the bridge hooked (after its exposure, as Diagnostics/TakeoverHighlight does), in flat colours with Unity's own
// Hidden/Internal-Colored (no shader of ours: works with any shader bundle).
//
// Views ([Creator] Highlight view; rebuilt once a second while on):
//   NotTakenOver  parts still on their own shader: magenta a surface, orange an overlay (the [Debug] highlight's colours)
//   Emitters      what gives off light: yellow a real glow (the rays use it as a light), olive a map's fake brightening, gold a
//                 character's emission mask, orange a shader that ignores light (effects)
//   SeeThrough    cyan blended see-through, green cut out by its texture, light blue passing light in the rays (glass)
//   BlocksLight   what the rays meet: red solid, orange cut out, yellow passing part of the light; blue drawn but not in the rays
//   ByClass       characters by class (cloth, skin, face, hair, leather, metal, gem, sheer), maps by their optic (a hue per name)
//
// The outline (every frame the panel has a selection): the part drawn eight times, shifted by a few pixels each way, behind a
// small depth offset - where the part itself is in the depth buffer the shifted copies fail the depth test, so only a ring
// around what is visible of it remains; a faint fill on it, and a fainter one where it is hidden behind something.

using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Creator
{
    public enum CreatorView
    {
        Off,
        NotTakenOver,
        Emitters,
        SeeThrough,
        BlocksLight,
        ByClass,
    }

    internal sealed class Highlights
    {
        internal static readonly string[] ViewNames = { "关", "没接管", "发光体", "半透明", "挡光", "类别" };

        internal static string Legend(CreatorView view)
        {
            switch (view)
            {
                case CreatorView.NotTakenOver: return "品红：留在自己着色器上的表面 · 橙：没接管的叠加层（镜头光晕、透明贴片）";
                case CreatorView.Emitters: return "黄：真发光（光追当光源）· 橄榄：地图提亮的假发光 · 金：人物的自发光遮罩 · 橙：不受光的着色器（特效）";
                case CreatorView.SeeThrough: return "青：混合半透明 · 绿：按贴图镂空 · 浅蓝：光线里透光（玻璃这类）";
                case CreatorView.BlocksLight: return "红：光线里实心挡光 · 橙：按贴图镂空 · 黄：透过一部分光 · 蓝：画面上有、光线里没有（不挡光）";
                case CreatorView.ByClass: return "布 蓝 · 皮肤 肤色 · 脸 粉 · 头发 棕 · 皮革 深橙 · 金属 银 · 宝石 紫 · 薄纱 浅绿 · 地图材质每种一个颜色 · 灰：地图材质规则不认识";
                default: return "";
            }
        }

        internal static readonly Color[] ClassColours =
        {
            new Color(0.25f, 0.45f, 1f, 0.5f), new Color(1f, 0.72f, 0.55f, 0.5f), new Color(1f, 0.45f, 0.7f, 0.5f), new Color(0.55f, 0.33f, 0.15f, 0.55f),
            new Color(0.75f, 0.35f, 0.05f, 0.55f), new Color(0.82f, 0.86f, 0.9f, 0.55f), new Color(0.65f, 0.25f, 0.95f, 0.55f), new Color(0.6f, 1f, 0.6f, 0.5f),
        };

        private readonly ManualLogSource _log;
        private readonly Bridge _bridge;
        private readonly Dictionary<int, Material> _flat = new Dictionary<int, Material>();
        private readonly List<Material> _materials = new List<Material>();
        private CommandBuffer _view, _outline;
        private Camera _viewCamera, _outlineCamera;
        private CreatorView _built = CreatorView.Off;
        private float _next;
        private bool _warned;
        internal string ViewSummary = "";
        internal int ViewParts;

        internal Highlights(ManualLogSource log, Bridge bridge)
        {
            _log = log;
            _bridge = bridge;
        }

        // ---- flat colour materials, one per colour (Internal-Colored reads its own _Color)

        private Material Flat(Color colour, CompareFunction zTest, float zBias, CullMode cull = CullMode.Off)
        {
            int key = ((int)(colour.r * 63f) << 24) ^ ((int)(colour.g * 63f) << 18) ^ ((int)(colour.b * 63f) << 12) ^ ((int)(colour.a * 63f) << 6) ^
                      ((int)zTest << 2) ^ (zBias > 0f ? 1 : 0) ^ ((int)cull << 30);
            if (_flat.TryGetValue(key, out Material m) && m != null)
                return m;
            Shader shader = Shader.Find("Hidden/Internal-Colored");
            if (shader == null)
            {
                if (!_warned)
                    _log.LogWarning("Creator: Hidden/Internal-Colored not found; no highlights");
                _warned = true;
                return null;
            }
            m = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
            m.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
            m.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
            m.SetInt("_Cull", (int)cull);
            m.SetInt("_ZWrite", 0);
            m.SetInt("_ZTest", (int)zTest);
            if (m.HasProperty("_ZBias"))
                m.SetFloat("_ZBias", zBias);
            m.SetColor("_Color", colour);
            _flat[key] = m;
            return m;
        }

        private static int Submeshes(Renderer r)
        {
            if (r is SkinnedMeshRenderer smr)
                return smr.sharedMesh != null ? smr.sharedMesh.subMeshCount : 0;
            MeshFilter f = r.GetComponent<MeshFilter>();
            return f != null && f.sharedMesh != null ? f.sharedMesh.subMeshCount : 0;
        }

        private static bool Ours(Shader s) => s.name.StartsWith("KKSUnified/", StringComparison.Ordinal);

        // ---- the views

        internal void UpdateView(Camera camera, CreatorView view)
        {
            if (view == CreatorView.Off || camera == null)
            {
                DetachView();
                _built = CreatorView.Off;
                ViewSummary = "";
                return;
            }
            if (_viewCamera != camera)
            {
                DetachView();
                _next = 0f;
            }
            if (view != _built)
                _next = 0f;
            if (Time.unscaledTime < _next)
                return;
            _next = Time.unscaledTime + 1f;
            if (_view == null)
                _view = new CommandBuffer { name = "KKS RT Bridge: creator highlight view" };
            if (_viewCamera != camera)
            {
                camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _view);
                _viewCamera = camera;
            }
            _built = view;
            _view.Clear();
            var counts = new Dictionary<string, int>();
            int parts = 0;
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff ||
                    r.shadowCastingMode == ShadowCastingMode.ShadowsOnly || (camera.cullingMask & (1 << r.gameObject.layer)) == 0)
                    continue;
                int submeshes = Submeshes(r);
                if (submeshes == 0)
                    continue;
                bool inRays = _bridge.InRays != null && _bridge.InRays(r);
                r.GetSharedMaterials(_materials);
                for (int i = 0; i < _materials.Count; i++)
                {
                    Material m = _materials[i];
                    if (m == null || m.shader == null || Leftovers.DrawsNothing(m))
                        continue;
                    string what = Classify(view, m, i >= submeshes, inRays, out Color colour);
                    if (what == null)
                        continue;
                    Material flat = Flat(colour, CompareFunction.LessEqual, 0f);
                    if (flat == null)
                        return;
                    _view.DrawRenderer(r, flat, Mathf.Min(i, submeshes - 1));
                    parts++;
                    counts.TryGetValue(what, out int n);
                    counts[what] = n + 1;
                }
            }
            var sb = new System.Text.StringBuilder();
            foreach (KeyValuePair<string, int> e in counts)
                sb.Append(sb.Length > 0 ? "，" : "").Append(e.Key).Append(' ').Append(e.Value);
            string summary = parts + " 处：" + sb;
            if (summary != ViewSummary)
                _log.LogInfo("Creator: highlight view " + view + ": " + parts + " parts (" + sb + ")");
            ViewSummary = summary;
            ViewParts = parts;
        }

        // what a material is in this view (null: not shown) and its colour
        private string Classify(CreatorView view, Material m, bool overlay, bool inRays, out Color colour)
        {
            colour = Color.clear;
            switch (view)
            {
                case CreatorView.NotTakenOver:
                {
                    if (Ours(m.shader))
                        return null;
                    bool layer = overlay || !Leftovers.Lit(m) || Leftovers.Additive(m);
                    colour = layer ? new Color(1f, 0.55f, 0f, 0.6f) : new Color(1f, 0f, 1f, 0.6f);
                    return layer ? "没接管的叠加层" : "没接管的表面";
                }
                case CreatorView.Emitters:
                {
                    if (m.HasProperty("_EmissionIntensity") && m.HasProperty("_EmissionColor"))
                    {
                        Texture mask = m.HasProperty("_EmissionMask") ? m.GetTexture("_EmissionMask") : null;
                        if (mask == null || m.GetFloat("_EmissionIntensity") <= 0f || m.GetColor("_EmissionColor").maxColorComponent <= 0.001f)
                            return null;
                        colour = new Color(1f, 0.75f, 0.1f, 0.65f);
                        return "人物自发光";
                    }
                    if (m.HasProperty("_EmissionColor") && m.IsKeywordEnabled("_EMISSION") && m.GetColor("_EmissionColor").maxColorComponent > 0.001f)
                    {
                        bool fake = RtBridgePlugin.GlowLegit.TryGetValue(m.GetInstanceID(), out bool legit) && !legit;
                        colour = fake ? new Color(0.55f, 0.6f, 0.15f, 0.5f) : new Color(1f, 0.95f, 0.1f, 0.7f);
                        return fake ? "假发光" : "真发光";
                    }
                    if (!Ours(m.shader) && (!Leftovers.Lit(m) || Leftovers.Additive(m)))
                    {
                        colour = new Color(1f, 0.5f, 0f, 0.55f);
                        return "不受光";
                    }
                    return null;
                }
                case CreatorView.SeeThrough:
                {
                    RayNotes.TryGet(m.GetInstanceID(), out RayNotes.Note note);
                    if (note.HasSurface && note.Transmission > 0f && inRays)
                    {
                        colour = new Color(0.5f, 0.7f, 1f, 0.55f);
                        return "光线里透光";
                    }
                    if (m.renderQueue > 2500 && !Leftovers.SolidSurface(m))
                    {
                        colour = new Color(0f, 0.9f, 1f, 0.55f);
                        return "混合半透明";
                    }
                    if ((note.HasCutout && note.Cutoff >= 0f) || m.IsKeywordEnabled("_ALPHATEST_ON") || (m.renderQueue >= 2450 && m.renderQueue <= 2500))
                    {
                        colour = new Color(0.2f, 1f, 0.3f, 0.5f);
                        return "镂空";
                    }
                    return null;
                }
                case CreatorView.BlocksLight:
                {
                    if (!inRays)
                    {
                        colour = new Color(0.2f, 0.4f, 1f, 0.45f);
                        return "不在光线里";
                    }
                    RayNotes.TryGet(m.GetInstanceID(), out RayNotes.Note note);
                    if (note.HasSurface && note.Transmission > 0f)
                    {
                        colour = new Color(1f, 1f, 0.2f, Mathf.Lerp(0.6f, 0.2f, note.Transmission));
                        return "透过一部分光";
                    }
                    if (note.HasCutout && note.Cutoff >= 0f)
                    {
                        colour = new Color(1f, 0.6f, 0f, 0.5f);
                        return "镂空挡光";
                    }
                    colour = new Color(1f, 0.15f, 0.1f, 0.5f);
                    return "实心挡光";
                }
                case CreatorView.ByClass:
                {
                    if (m.HasProperty("_KKSU_Class") && Ours(m.shader) && !m.shader.name.StartsWith("KKSUnified/Room", StringComparison.Ordinal))
                    {
                        int c = Mathf.Clamp(Mathf.RoundToInt(m.GetFloat("_KKSU_Class")), 0, ClassColours.Length - 1);
                        colour = ClassColours[c];
                        return PartFacts.ClassesZh[c];
                    }
                    if (RtBridgePlugin.OpticClass.TryGetValue(m.GetInstanceID(), out string optic))
                    {
                        colour = Color.HSVToRGB((Hash(optic) % 360) / 360f, 0.7f, 0.95f);
                        colour.a = 0.5f;
                        return "地图 " + optic;
                    }
                    if (m.HasProperty("_KKSU_Optics"))
                    {
                        colour = new Color(0.5f, 0.5f, 0.5f, 0.45f);
                        return "地图（规则不认识）";
                    }
                    return null;
                }
            }
            return null;
        }

        internal static uint Hash(string s)
        {
            uint h = 2166136261u;
            foreach (char ch in s)
            {
                h ^= ch;
                h *= 16777619u;
            }
            return h;
        }

        private void DetachView()
        {
            if (_viewCamera != null && _view != null)
                _viewCamera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _view);
            _viewCamera = null;
        }

        // ---- the selection's outline (rebuilt every frame just before the camera renders: it follows the camera's matrices)

        private static readonly Vector2[] Directions =
        {
            new Vector2(1f, 0f), new Vector2(-1f, 0f), new Vector2(0f, 1f), new Vector2(0f, -1f),
            new Vector2(0.7071f, 0.7071f), new Vector2(-0.7071f, 0.7071f), new Vector2(0.7071f, -0.7071f), new Vector2(-0.7071f, -0.7071f),
        };

        internal void UpdateOutline(Camera camera, Renderer renderer, int slot, Color colour, float pixels)
        {
            if (camera == null || renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
            {
                DetachOutline();
                return;
            }
            if (_outlineCamera != camera)
            {
                DetachOutline();
                if (_outline == null)
                    _outline = new CommandBuffer { name = "KKS RT Bridge: creator selection" };
                camera.AddCommandBuffer(CameraEvent.AfterForwardAlpha, _outline);
                _outlineCamera = camera;
            }
            _outline.Clear();
            int submeshes = Submeshes(renderer);
            if (submeshes == 0)
                return;
            int sub = Mathf.Clamp(slot, 0, submeshes - 1);
            Material[] materials = renderer.sharedMaterials;
            Material own = slot < materials.Length ? materials[slot] : null;
            bool solid = own != null && own.renderQueue <= 2500;
            // the fill and the see-through-other-things hint on the part's front faces only: its own back faces (the inside of a
            // garment) would add up behind its front (the first trials: a solid green block)
            Material hidden = Flat(new Color(colour.r, colour.g, colour.b, 0.12f), CompareFunction.Greater, 0f, CullMode.Back);
            Material fill = Flat(new Color(colour.r, colour.g, colour.b, solid ? 0.08f : 0.22f), CompareFunction.LessEqual, 0f, CullMode.Back);
            Material ring = Flat(new Color(colour.r, colour.g, colour.b, 1f), CompareFunction.LessEqual, 4f);
            if (hidden == null || fill == null || ring == null)
                return;
            _outline.DrawRenderer(renderer, hidden, sub);
            _outline.DrawRenderer(renderer, fill, sub);
            if (!solid)
                return; // a see-through part is not in the depth buffer: the shifted copies would cover it whole
            Matrix4x4 view = camera.worldToCameraMatrix, projection = camera.projectionMatrix;
            float w = Mathf.Max(1, camera.pixelWidth), h = Mathf.Max(1, camera.pixelHeight);
            foreach (Vector2 d in Directions)
            {
                // a shift of the picture by (dx, dy) pixels: NDC x += 2 dx / width, i.e. clip x += that times clip w
                Matrix4x4 shifted = Matrix4x4.Translate(new Vector3(2f * d.x * pixels / w, 2f * d.y * pixels / h, 0f)) * projection;
                _outline.SetViewProjectionMatrices(view, shifted);
                _outline.DrawRenderer(renderer, ring, sub);
            }
            _outline.SetViewProjectionMatrices(view, projection);
        }

        internal void DetachOutline()
        {
            if (_outlineCamera != null && _outline != null)
                _outlineCamera.RemoveCommandBuffer(CameraEvent.AfterForwardAlpha, _outline);
            _outlineCamera = null;
        }

        internal void Dispose()
        {
            DetachView();
            DetachOutline();
            foreach (Material m in _flat.Values)
                if (m != null)
                    UnityEngine.Object.Destroy(m);
            _flat.Clear();
        }
    }
}
