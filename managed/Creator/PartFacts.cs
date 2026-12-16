// KKS RT Bridge, 2026-11-12 (creator tools): what a picked part is and how the bridge draws it, as rows for the panel and the
// log: the renderer, the mesh, the material, the shader it had and the one it has now, the way it was taken over (a rule by
// the shader's name, a protocol by its properties, the room's own path, or not at all and why), its class, what the rays were
// given (smoothness, metalness, how much light passes, the cut-out: RayNotes, noted where the bridge sends them) and its glow.
// Built when the selection changes and twice a second while the panel is open, never per frame.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge.Creator
{
    internal sealed class FactRow
    {
        internal string Label, Value;
        internal int Kind; // 0 plain, 1 warning, 2 good, 3 dim
    }

    internal sealed class PartInfo
    {
        internal Renderer Renderer;
        internal Material Material;
        internal int Slot;
        internal string Kind = "";        // map | character | "" (not handled by the material system)
        internal string MaterialName = ""; // as the rules see it (the facts' material: no " (Instance)")
        internal string Card;             // characters: the card's key (rules' card:)
        internal string Owner = "";       // a character's name, or ""
        internal bool Ours, Handled, InRays;
        internal bool MakerOnly; // the maker's character: not taken over there, edits only into the card
        internal string ClassName;        // characters: kksrt.class
        internal float Smoothness = -1f, Metallic = -1f;
        internal Color BaseColour = Color.white; // sRGB, as Unity shows _Color
        internal bool HasColour;
        internal float Emission = -1f;   // emissiveStrength now (1 = the material's own glow), -1: no glow property
        internal readonly List<FactRow> Rows = new List<FactRow>();
        internal readonly List<string> RuleHits = new List<string>();

        internal void Add(string label, string value, int kind = 0) => Rows.Add(new FactRow { Label = label, Value = value, Kind = kind });
    }

    internal static class PartFacts
    {
        internal static readonly string[] ClassesZh = { "布", "皮肤", "脸", "头发", "皮革", "金属", "宝石", "薄纱" };

        internal static string ClassZh(string name)
        {
            int i = Array.IndexOf(Params.Classes, name ?? "");
            return i >= 0 && i < ClassesZh.Length ? ClassesZh[i] + "（" + name + "）" : name ?? "?";
        }

        private static string N(float v) => v.ToString("0.00", CultureInfo.InvariantCulture);

        internal static string Path(Transform t, int maxParts)
        {
            var parts = new List<string>();
            for (Transform p = t; p != null; p = p.parent)
            {
                if (parts.Count >= maxParts)
                {
                    parts.Add("…");
                    break;
                }
                parts.Add(p.name);
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        internal static string OwnerOf(Renderer r)
        {
            ChaControl owner = r != null ? r.GetComponentInParent<ChaControl>() : null;
            if (owner == null)
                return "";
            return owner.fileParam != null && !string.IsNullOrEmpty(owner.fileParam.fullname) ? owner.fileParam.fullname : owner.name;
        }

        // the census's route names (UnifiedShading.SwitchToUnified and the eye / face layer switches) in words
        internal static string RouteZh(string route)
        {
            switch (route)
            {
                case "name rule": return "名字规则：着色器族表（shader-families.yaml）认识这个着色器名";
                case "PBR rule": return "名字规则：着色器族表里的 PBR 着色器（读它的金属度、光滑度）";
                case "KKUTS / KKUSS skin": return "名字规则：KKUTS / KKUSS 的皮肤";
                case "Unity Standard's protocol": return "协议：Unity Standard（按它声明的属性：主贴图、光滑度、金属度）";
                case "Unity-Chan Toon Shader's protocol": return "协议：Unity-Chan Toon Shader（按它声明的属性：底色、第一层阴影色）";
                case "its properties' protocol": return "协议：它的属性对上了统一着色器（覆盖六成以上）";
                case "face layer rule": return "名字规则：脸上的叠加层（眉、眼线）";
                case "face layer protocol": return "协议：脸上叠加层的属性";
                case "eye rule": return "名字规则：眼睛";
                case "eye protocol": return "协议：眼睛的属性";
                case "copy taken in": return "接收：别的插件（MaterialEditor）复制来的、已经在统一着色器上的材质";
                default: return route ?? "?";
            }
        }

        internal static PartInfo Describe(Bridge bridge, PartHit hit, int slot)
        {
            var info = new PartInfo { Renderer = hit.Renderer, Slot = slot };
            Renderer r = hit.Renderer;
            if (r == null)
            {
                info.Add("部件", "这个物体已经不在了（换场景了？）。再点一次。", 1);
                return info;
            }
            info.Owner = OwnerOf(r);
            string studioObject = Link.OwnerName(r); // the studio: the workspace's object holding it
            info.Add("部件", Path(r.transform, 8) + (info.Owner.Length > 0 ? "（人物：" + info.Owner + "）" : "（场景）") +
                           (studioObject != null ? " · 工作区：" + studioObject : ""));
            Material[] materials = r.sharedMaterials;
            Mesh mesh = r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>() != null ? r.GetComponent<MeshFilter>().sharedMesh : null;
            int subCount = mesh != null ? mesh.subMeshCount : 0;
            var meshLine = new StringBuilder();
            meshLine.Append(mesh != null ? mesh.name : "（无网格）").Append(" · ");
            meshLine.Append(hit.Approximate ? "子网格 ?（网格 CPU 不可读，按包围盒近似点中）" : "子网格 " + hit.Submesh + " / " + subCount);
            meshLine.Append(" · 材质槽 ").Append(slot).Append(" / ").Append(materials.Length);
            if (hit.Skinned)
                meshLine.Append(" · 蒙皮网格");
            // 2026-11-13: no CPU copy, read from the GPU for the rays and the pick (managed/Geometry/UnreadableMeshes.cs)
            if (mesh != null && !mesh.isReadable && !hit.Approximate)
                meshLine.Append(" · 网格没有 CPU 副本，从 GPU 读回（光追和点选用它）");
            if (hit.Batched)
                meshLine.Append(" · 静态合批");
            if (slot >= subCount && subCount > 0 && !hit.Batched)
                meshLine.Append(" · 叠加层（画在最后一个子网格上面）");
            meshLine.Append(r.isVisible ? "" : " · Unity 这一帧没画它（被剔除或藏起来了）");
            meshLine.Append(" · 距离 ").Append(hit.Distance.ToString("0.00", CultureInfo.InvariantCulture)).Append(" m").Append(hit.Approximate && hit.Inside ? "（相机在它的包围盒里，距离不准）" : "");
            info.Add("网格", meshLine.ToString());
            Material m = slot < materials.Length ? materials[slot] : null;
            info.Material = m;
            if (m == null)
            {
                info.Add("材质", "这个槽是空的。", 1);
                return info;
            }
            Shader shader = m.shader;
            string shaderName = shader != null ? shader.name : "（无）";
            info.Ours = shaderName.StartsWith("KKSUnified/", StringComparison.Ordinal);
            info.Add("材质", m.name + " #" + m.GetInstanceID() + " · 渲染队列 " + m.renderQueue + " · " + m.GetTag("RenderType", false, "无 RenderType"));

            // the shader before and now, and the way in
            string route = bridge.Unified != null ? bridge.Unified.RouteOf(m) : null;
            Shader roomOriginal = bridge.RoomOriginal != null ? bridge.RoomOriginal(m) : null;
            string original = bridge.Unified != null ? bridge.Unified.OriginalShaderOf(m) : null;
            if (original == null && roomOriginal != null)
                original = roomOriginal.name;
            if (info.Ours)
            {
                bool room = shaderName.StartsWith("KKSUnified/Room", StringComparison.Ordinal);
                info.Add("原来的着色器", original ?? "（不知道：它一来就在统一着色器上）");
                info.Add("现在的着色器", shaderName + (room ? "（房间着色：场景的物理光照）" : "（统一着色：人物和房间同一套物理光照）"), 2);
                if (route != null)
                    info.Add("接管路线", RouteZh(route));
                else if (roomOriginal != null)
                {
                    string o = roomOriginal.name;
                    info.Add("接管路线", o.IndexOf("SpeedTree", StringComparison.OrdinalIgnoreCase) >= 0 ? "房间：SpeedTree 植被（按着色器名）" :
                                          o == "Standard" || o == "Standard (Specular setup)" ? "房间：Unity Standard（按着色器名）" :
                                          "房间：按属性的协议（Unity Standard / 恋活颜色遮罩，RoomStandard 画得了它用到的每张贴图）");
                }
                else
                    info.Add("接管路线", "（这一局里没记下：桥换着色器之前就在统一着色器上了）", 3);
            }
            else
            {
                info.Add("现在的着色器", shaderName + "（留在它自己的着色器上：没被接管）", 1);
                info.Add("没接管的原因", Leftover(m, hit, slot, subCount), 1);
            }

            // the material system: what it resolved for this material (class, surface) and its rules
            MaterialEngine engine = MaterialHooks.Engine;
            ResolvedMaterial res = null;
            try
            {
                if (engine != null && engine.EntryFor(m, false) != null)
                    res = MaterialHooks.Describe(m);
            }
            catch (Exception e)
            {
                info.Add("材质系统", "解析出错：" + e.Message, 1);
            }
            info.Handled = res != null;
            if (res != null)
            {
                info.Kind = res.Facts.Text(MaterialFacts.Kind) ?? "";
                // without Unity's " (Instance)" / "(Clone)" suffixes: how many there are changes from one load to the next
                info.MaterialName = BaseName(res.Facts.Text(MaterialFacts.Material) ?? m.name);
                info.Card = res.Facts.Text(MaterialFacts.Card);
                if (info.Kind == "character")
                    info.ClassName = res.GetText(Params.Class);
                foreach (RuleHit h in res.Hits)
                    info.RuleHits.Add(h.GroupId + "：" + h.RuleId + (string.IsNullOrEmpty(h.PackId) ? "" : "（包 " + h.PackId + "）") +
                                      (h.MatchedKey != null ? " · 按 '" + h.MatchedKey + "' 在" + h.MatchedSource : ""));
            }
            else
            {
                info.MaterialName = BaseName(m.name);
                // the maker: the bridge takes nothing over there (the card's materials stay as its author set them, the card is
                // saved with them), so the material system has not seen them; edits still go into the card's own rule pack and
                // apply where the card is shown (the main game, the studio)
                ChaControl made = Link.InMaker() ? Link.MakerCharacter() : null;
                if (made != null && r.transform.IsChildOf(made.transform))
                {
                    info.MakerOnly = true;
                    info.Kind = "character";
                    info.Card = MaterialHooks.CardKeyOf(made);
                }
            }

            // its class
            if (info.Kind == "character" || m.HasProperty("_KKSU_Class"))
            {
                string cls = info.ClassName;
                if (cls == null && m.HasProperty("_KKSU_Class"))
                {
                    int i = Mathf.RoundToInt(m.GetFloat("_KKSU_Class"));
                    cls = i >= 0 && i < Params.Classes.Length ? Params.Classes[i] : i.ToString(CultureInfo.InvariantCulture);
                }
                info.ClassName = cls;
                info.Add("材质类别", cls != null ? ClassZh(cls) + "：决定用光照预设里的哪一行" : "（没有类别）");
            }
            else if (RtBridgePlugin.OpticClass.TryGetValue(m.GetInstanceID(), out string optic))
                info.Add("材质类别", "地图材质「" + optic + "」（规则包 map-optics 认出的）");
            else if (info.Kind == "map")
                info.Add("材质类别", "地图材质，规则包不认识：用它自己的光滑度、金属度", 3);

            // the surface: what the rays were given, and what the picture uses
            bool inRays = bridge.InRays != null && bridge.InRays(r);
            info.InRays = inRays;
            RayNotes.TryGet(m.GetInstanceID(), out RayNotes.Note note);
            if (note.HasSurface)
            {
                info.Smoothness = note.Smoothness;
                info.Metallic = note.Metallic;
            }
            else if (m.HasProperty("_Glossiness"))
            {
                info.Smoothness = m.GetFloat("_Glossiness");
                info.Metallic = m.HasProperty("_Metallic") ? m.GetFloat("_Metallic") : 0f;
            }
            if (!inRays)
                info.Add("光线里", "不在光线里：不投影、不挡光，反射和间接光里也没有它（粒子、界面、被隐藏的、光追不收的物体）", 1);
            else
            {
                string light;
                if (note.HasCutout && note.Cutoff >= 0f)
                    light = "按贴图透明度镂空：透明度低于 " + N(note.Cutoff) + " 的地方透光，其余挡光";
                else
                    light = "实心：挡光、投影";
                if (note.HasSurface && note.Transmission > 0f)
                    light += (info.ClassName == "hair" ? "；头发：每层透过 " : "；透过 ") + (note.Transmission * 100f).ToString("0", CultureInfo.InvariantCulture) + "% 的光" +
                             (info.ClassName == "hair" ? "（发丝之间的缝隙和发丝本身，越浅的头发越多）" : "（玻璃、叶子这类）");
                info.Add("光线里", light);
                info.Add("光线里的表面", note.HasSurface
                    ? "光滑度 " + N(note.Smoothness) + " · 金属度 " + N(note.Metallic) + "（反射、高光用；" + Ago(note.At) + "发给光追的）"
                    : "还没发过（下一秒内会发）", note.HasSurface ? 0 : 3);
            }
            if (info.Ours)
                info.Add("画面上的表面", Raster(m, info));

            // the main colour and the glow (what the creator panel edits)
            // the colour: the unified shaders' multiplier (a rule's baseColor), on whatever the material draws (2026-11-12: Koikatsu's
            // plain clothes have their dye baked into the texture and no _Color: the multiplier is the one colour every part has)
            info.HasColour = ExtraParams.Tintable(m) || info.MakerOnly;
            bool tinted = ExtraParams.TryTint(m, out Color tint);
            info.BaseColour = tinted ? tint.gamma : Color.white;
            info.Add("颜色", (tinted ? "乘数 #" + ColorUtility.ToHtmlStringRGB(tint.gamma) + "（规则的 baseColor，乘在画出来的颜色上，光追里也是）" : "没有乘数") +
                           (m.HasProperty("_Color") ? " · 材质自己的 _Color = (" + N(m.GetColor("_Color").r) + ", " + N(m.GetColor("_Color").g) + ", " +
                                                      N(m.GetColor("_Color").b) + ")" : "") +
                           (info.HasColour ? "" : " · 不在统一着色器上，改不了"), info.HasColour ? 0 : 3);
            info.Add("自发光", Glow(m, out float strength), strength > 0f ? 2 : 3);
            // the glow factor only where there is a glow to scale (or one was scaled already: to 0, say)
            float factor = ExtraParams.StrengthNow(m);
            info.Emission = factor >= 0f && (strength > 0f || Mathf.Abs(factor - 1f) > 1e-4f) ? factor : -1f;

            // the rules
            if (res == null && info.MakerOnly)
                info.Add("材质系统", "角色编辑器里桥不接管材质（卡保持作者设的样子）：这里的修改写进卡后，在主游戏和 Studio 里生效，编辑器里看不到效果", 3);
            else if (res == null)
                info.Add("材质系统", "没处理过这个材质：规则改不了它（只有被统一着色或房间光照接管的材质才经过规则）", 1);
            else
                info.Add("材质系统", "种类 " + (info.Kind == "character" ? "人物" : info.Kind == "map" ? "地图" : info.Kind) + (info.Card != null ? " · 卡 " + info.Card : "") +
                                     " · 命中 " + res.Hits.Count + " 条规则（材质检查器 " + MaterialInspector.KeyText(engine.InspectorKey.Value) + " 看每个参数的来历）");
            return info;
        }

        private static string Ago(float at)
        {
            float s = Time.unscaledTime - at;
            return s < 1.5f ? "刚刚" : s.ToString("0", CultureInfo.InvariantCulture) + " 秒前";
        }

        private static string Raster(Material m, PartInfo info)
        {
            if (m.HasProperty("_KKSU_Optics"))
            {
                Vector4 o = m.GetVector("_KKSU_Optics");
                if (o.w > 0.5f)
                    return "光滑度 " + N(o.x) + (o.y >= 0f ? " · 金属度 " + N(o.y) : "") + (o.z > 0f ? " · 透光 " + N(o.z) : "") + "（规则定的，房间着色器读它）";
                return "用材质自己的光滑度" + (m.HasProperty("_Glossiness") ? " " + N(m.GetFloat("_Glossiness")) : "") + "（规则没定）";
            }
            if (m.HasProperty("_KKSU_Surface") && m.GetVector("_KKSU_Surface").x > 0.5f)
                return "用它自己的光滑度 " + N(m.GetVector("_KKSU_Surface").y) + "（规则开了 kksrt.surfaceForShading）";
            if (info.ClassName != null)
                return "用类别「" + ClassZh(info.ClassName) + "」在光照预设里的那一行";
            return "（统一着色器自己的值）";
        }

        internal static string Glow(Material m, out float strength)
        {
            strength = 0f;
            if (m.HasProperty("_EmissionIntensity") && m.HasProperty("_EmissionColor"))
            {
                Color c = m.GetColor("_EmissionColor");
                float k = m.GetFloat("_EmissionIntensity");
                Texture mask = m.HasProperty("_EmissionMask") ? m.GetTexture("_EmissionMask") : null;
                strength = mask != null ? c.maxColorComponent * k : 0f;
                return mask == null ? "没有（没有自发光遮罩贴图）" :
                       "颜色 (" + N(c.r) + ", " + N(c.g) + ", " + N(c.b) + ") × 强度 " + N(k) + " · 遮罩 " + mask.name + "（只在画面上，光追不把人物当光源）";
            }
            if (m.HasProperty("_EmissionColor"))
            {
                bool on = m.IsKeywordEnabled("_EMISSION");
                Color c = m.GetColor("_EmissionColor");
                strength = on ? c.maxColorComponent : 0f;
                if (!on || c.maxColorComponent <= 0.001f)
                    return "没有（_EMISSION 关着或颜色是黑的）";
                bool fake = RtBridgePlugin.GlowLegit.TryGetValue(m.GetInstanceID(), out bool legit) && !legit;
                return "颜色 (" + N(c.r) + ", " + N(c.g) + ", " + N(c.b) + ")" + (fake ? "：地图为了提亮画的假发光，桥不把它当光源" : "：光追里也是发光面，照亮周围");
            }
            if (!Leftovers.Lit(m) && !Leftovers.DrawsNothing(m))
            {
                strength = 1f;
                return "不受光的着色器：画的就是它自己的亮度（特效、发光贴片）";
            }
            return "没有";
        }

        private static string Leftover(Material m, PartHit hit, int slot, int subCount)
        {
            var why = new List<string>();
            if (Leftovers.DrawsNothing(m))
                why.Add("它什么也不画（全透明或者关掉了）");
            else
            {
                if (slot >= subCount && subCount > 0 && !hit.Batched)
                    why.Add("它是叠加层：画在下面那层上的贴花、光泽层，按作者的样子留着");
                if (Leftovers.Additive(m))
                    why.Add("它是加法混合（往画面上加光：镜头光晕、发光特效）");
                if (!Leftovers.Lit(m))
                    why.Add("它的着色器不受光（不读场景的灯：特效、界面类）");
                if (Leftovers.Multiplies(m))
                    why.Add("它是乘法层（把下面变暗：阴影贴片）");
            }
            if (why.Count == 0)
                why.Add("没有规则认识这个着色器，它的属性也没对上任何统一着色器的协议（见 docs/materials/着色器协议.md）");
            if (Leftovers.IsOverlay(m))
                why.Add("桥把这个叠加层的颜色换到场景的亮度尺度上（Materials/Leftovers），测光时不算它");
            return string.Join("；", why.ToArray());
        }

        internal static string BaseName(string name)
        {
            string result = name ?? "";
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (string suffix in new[] { " (Instance)", "(Clone)", " (Clone)" })
                    if (result.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        result = result.Substring(0, result.Length - suffix.Length);
                        changed = true;
                    }
            }
            return result;
        }
    }
}
