// KKS RT render bot, 2026-12-12 (the studio's water surfaces were not recognised, and a studio scene's props were without their
// colours): every renderer of the open scene - map, studio items, characters, particles - with its materials as they are now and
// the shader each had before the bridge took it over, one JSON line a material slot. The bridge's own lists (_roomSwaps,
// _waterSwaps) are read by reflection; without the bridge (the vanilla side) the lines are the game's own state, so two runs
// compare property by property.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private static object BridgeField(string name)
        {
            Type type = HarmonyLib.AccessTools.TypeByName("KKSRTBridge.RtBridgePlugin");
            UnityEngine.Object plugin = type != null ? FindObjectOfType(type) : null;
            return plugin != null ? type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(plugin) : null;
        }

        private static string PathOf(Transform t)
        {
            var parts = new List<string>();
            for (; t != null; t = t.parent)
                parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static List<object> Numbers(Vector4 v, int count = 4)
        {
            var list = new List<object>();
            for (int i = 0; i < count; i++)
                list.Add(Math.Round(v[i], 4));
            return list;
        }

        [BotCommand("scenematerials", Doc = "Every renderer of the open scene (map, studio items, characters, particles) with its materials as " +
                                            "they are now, one JSON line a material slot: path, renderer type, layer, shown, bounds, the shader, " +
                                            "the shader before the bridge took it over (own) and by what (by: room / water), queue, RenderType, " +
                                            "light modes, keywords, every property the shader declares (textures as name, size and id; tilings), " +
                                            "a property block's values.")]
        [BotParam("file", "string", Default = "scene_materials.jsonl", Doc = "the file's name in the session folder")]
        [BotParam("hidden", "int", Default = "0", Doc = "1: the disabled and inactive renderers too")]
        private IEnumerator CmdSceneMaterials(BotCall call)
        {
            string file = call.Str("file", "scene_materials.jsonl");
            bool hidden = call.Num("hidden", 0) > 0.5;
            var rooms = BridgeField("_roomSwaps") as Dictionary<Material, Shader>;
            var waters = BridgeField("_waterSwaps") as Dictionary<Material, Shader>;
            int renderers = 0, slots = 0;
            using (var writer = new StreamWriter(Path.Combine(_outDir, file), false, new UTF8Encoding(false)))
            {
                var all = hidden ? Resources.FindObjectsOfTypeAll<Renderer>().Where(r => r != null && r.gameObject.scene.IsValid()).ToArray() : FindObjectsOfType<Renderer>();
                foreach (Renderer r in all)
                {
                    if (r == null || (!hidden && (!r.enabled || !r.gameObject.activeInHierarchy)))
                        continue;
                    renderers++;
                    slots += WriteMaterials(r, writer, rooms, waters, null);
                }
            }
            call.Result["file"] = file;
            call.Result["renderers"] = renderers;
            call.Result["materials"] = slots;
            yield break;
        }

        // one JSON line a material slot of a renderer; more: the line's further entries (a studio item's numbers and name)
        private static int WriteMaterials(Renderer r, StreamWriter writer, Dictionary<Material, Shader> rooms, Dictionary<Material, Shader> waters,
                                          Dictionary<string, object> more)
        {
            object Value(Shader s, int i, Func<string, Vector4> vec, Func<string, float> num, Func<string, Texture> tex)
            {
                string n = s.GetPropertyName(i);
                switch (s.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        return Numbers(vec(n));
                    case ShaderPropertyType.Texture:
                        Texture t = tex(n);
                        return t == null ? null : t.name + " " + t.width + "x" + t.height + " #" + t.GetInstanceID() + " " + t.GetType().Name;
                    default:
                        return Math.Round(num(n), 4);
                }
            }
            int slots = 0;
            Material[] materials = r.sharedMaterials;
            MaterialPropertyBlock block = null;
            if (r.HasPropertyBlock())
                r.GetPropertyBlock(block = new MaterialPropertyBlock());
            for (int k = 0; k < materials.Length; k++)
            {
                Material m = materials[k];
                if (m == null || m.shader == null)
                    continue;
                Shader s = m.shader;
                Shader own = null;
                string by = null;
                if (waters != null && waters.TryGetValue(m, out own))
                    by = "water";
                else if (rooms != null && rooms.TryGetValue(m, out own))
                    by = "room";
                var properties = new Dictionary<string, object>();
                var kinds = new Dictionary<string, object>();
                for (int i = 0; i < s.GetPropertyCount(); i++)
                {
                    string n = s.GetPropertyName(i);
                    properties[n] = Value(s, i, m.GetVector, m.GetFloat, m.GetTexture);
                    // a colour is converted to linear by Unity, a vector only with [Gamma]: which each is, for a shader of ours
                    // that takes the same property over
                    if (s.GetPropertyType(i) == ShaderPropertyType.Vector || s.GetPropertyType(i) == ShaderPropertyType.Color)
                        kinds[n] = s.GetPropertyType(i) + (s.GetPropertyFlags(i) != ShaderPropertyFlags.None ? " " + s.GetPropertyFlags(i) : "");
                    if (s.GetPropertyType(i) == ShaderPropertyType.Texture && m.GetTexture(n) != null)
                    {
                        Vector2 scale = m.GetTextureScale(n), offset = m.GetTextureOffset(n);
                        if (scale != Vector2.one || offset != Vector2.zero)
                            properties[n + "_ST"] = Numbers(new Vector4(scale.x, scale.y, offset.x, offset.y));
                    }
                }
                var modes = new List<object>();
                for (int pass = 0; pass < s.passCount; pass++)
                    modes.Add(s.FindPassTagValue(pass, new ShaderTagId("LightMode")).name);
                var line = new Dictionary<string, object>
                {
                    { "path", PathOf(r.transform) }, { "renderer", r.name }, { "type", r.GetType().Name }, { "layer", r.gameObject.layer },
                    { "shown", r.enabled && r.gameObject.activeInHierarchy }, { "center", Numbers(r.bounds.center, 3) }, { "size", Numbers(r.bounds.size, 3) },
                    { "slot", k }, { "material", m.name }, { "id", m.GetInstanceID() }, { "shader", s.name }, { "own", own != null ? own.name : null }, { "by", by },
                    { "queue", m.renderQueue }, { "renderType", m.GetTag("RenderType", false, "") }, { "modes", modes },
                    { "keywords", string.Join(" ", m.shaderKeywords ?? new string[0]) }, { "properties", properties }, { "kinds", kinds },
                };
                if (more != null)
                    foreach (KeyValuePair<string, object> e in more)
                        line[e.Key] = e.Value;
                if (block != null && !block.isEmpty)
                {
                    var values = new Dictionary<string, object>();
                    for (int i = 0; i < s.GetPropertyCount(); i++)
                        values[s.GetPropertyName(i)] = Value(s, i, block.GetVector, block.GetFloat, block.GetTexture);
                    line["block"] = values;
                }
                writer.WriteLine(MiniJson.Write(line));
                slots++;
            }
            return slots;
        }

        // ---- the studio's items (2026-12-12): what there is to add, and one added

        private static Studio.Studio StudioUp()
        {
            var studio = FindObjectOfType<Studio.Studio>();
            if (!InStudio || studio == null)
                throw new InvalidOperationException("the studio is not up (Session(studio=True))");
            return studio;
        }

        [BotCommand("studioitems", Doc = "The studio only: the items that can be added (the game's and the mods'), one JSON line each: group, " +
                                         "category and no (what studioitem takes), their names, the bundle and the file in it.")]
        [BotParam("match", "string", Doc = "a regular expression the item's, category's, file's or bundle's name must match (no case); none: all")]
        [BotParam("file", "string", Default = "studio_items.jsonl", Doc = "the file's name in the session folder")]
        private IEnumerator CmdStudioItems(BotCall call)
        {
            StudioUp();
            var info = Singleton<Studio.Info>.Instance;
            string match = call.Str("match", ""), file = call.Str("file", "studio_items.jsonl");
            var pattern = match.Length > 0 ? new System.Text.RegularExpressions.Regex(match, System.Text.RegularExpressions.RegexOptions.IgnoreCase) : null;
            int all = 0, written = 0;
            using (var writer = new StreamWriter(Path.Combine(_outDir, file), false, new UTF8Encoding(false)))
                foreach (var group in info.dicItemLoadInfo)
                {
                    info.dicItemGroupCategory.TryGetValue(group.Key, out Studio.Info.GroupInfo names);
                    foreach (var category in group.Value)
                        foreach (var item in category.Value)
                        {
                            all++;
                            string categoryName = CategoryName(names, category.Key);
                            Studio.Info.ItemLoadInfo i = item.Value;
                            if (pattern != null && !pattern.IsMatch(i.name + "|" + categoryName + "|" + i.fileName + "|" + i.bundlePath))
                                continue;
                            writer.WriteLine(MiniJson.Write(new Dictionary<string, object> {
                                { "group", group.Key }, { "groupName", names != null ? names.name : null }, { "category", category.Key }, { "categoryName", categoryName },
                                { "no", item.Key }, { "name", i.name }, { "bundle", i.bundlePath }, { "file", i.fileName } }));
                            written++;
                        }
                }
            call.Result["file"] = file;
            call.Result["items"] = all;
            call.Result["written"] = written;
            yield break;
        }

        // the category's name (its table's type differs between the game's versions: read by reflection)
        private static string CategoryName(Studio.Info.GroupInfo group, int category)
        {
            if (group == null)
                return null;
            foreach (FieldInfo f in group.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                if (f.GetValue(group) is IDictionary table && table.Contains(category))
                {
                    object value = table[category];
                    return value is string s ? s : value.GetType().GetField("name")?.GetValue(value) as string ?? value.ToString();
                }
            return null;
        }

        [BotCommand("studioitem", Doc = "The studio only: adds an item to the open scene, as its add list does. Result: its key in the scene and " +
                                        "its renderers' bounds; with materials=<file> its materials as the game made them (before the bridge takes " +
                                        "them over) are appended to that JSON lines file. keep=0: taken away again in the same call.")]
        [BotParam("group", "int")]
        [BotParam("category", "int")]
        [BotParam("no", "int")]
        [BotParam("pos", "string", Doc = "x,y,z in the scene (m); none: where the studio puts it")]
        [BotParam("rot", "string", Doc = "x,y,z degrees")]
        [BotParam("scale", "string", Doc = "x,y,z")]
        [BotParam("keep", "int", Default = "1")]
        [BotParam("materials", "string", Doc = "a file in the session folder")]
        private IEnumerator CmdStudioItem(BotCall call)
        {
            Studio.Studio studio = StudioUp();
            int group = (int)call.Num("group", -1), category = (int)call.Num("category", -1), no = (int)call.Num("no", -1);
            var before = new HashSet<int>(studio.dicObjectCtrl.Keys);
            studio.AddItem(group, category, no);
            Studio.OCIItem item = studio.dicObjectCtrl.Where(e => !before.Contains(e.Key)).Select(e => e.Value).OfType<Studio.OCIItem>().FirstOrDefault();
            if (item == null || item.objectItem == null)
                throw new InvalidOperationException("the studio added nothing for " + group + "/" + category + "/" + no);
            Vector3? Triple(string name)
            {
                string text = call.Str(name, "");
                if (text.Length == 0)
                    return null;
                float[] v = text.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                return new Vector3(v[0], v[1], v[2]);
            }
            if (Triple("pos") is Vector3 pos)
                item.itemInfo.changeAmount.pos = pos;
            if (Triple("rot") is Vector3 rot)
                item.itemInfo.changeAmount.rot = rot;
            if (Triple("scale") is Vector3 scale)
                item.itemInfo.changeAmount.scale = scale;
            Renderer[] renderers = item.objectItem.GetComponentsInChildren<Renderer>(true);
            Bounds? bounds = null;
            foreach (Renderer r in renderers)
                if (bounds is Bounds b)
                {
                    b.Encapsulate(r.bounds);
                    bounds = b;
                }
                else
                    bounds = r.bounds;
            string file = call.Str("materials", "");
            if (file.Length > 0)
                using (var writer = new StreamWriter(Path.Combine(_outDir, file), true, new UTF8Encoding(false)))
                    foreach (Renderer r in renderers)
                        WriteMaterials(r, writer, null, null, new Dictionary<string, object> { { "item", new List<object> { group, category, no } }, { "itemObject", item.objectItem.name } });
            call.Result["key"] = item.itemInfo.dicKey;
            call.Result["renderers"] = renderers.Length;
            if (bounds is Bounds all)
            {
                call.Result["center"] = Numbers(all.center, 3);
                call.Result["size"] = Numbers(all.size, 3);
            }
            if (call.Num("keep", 1) < 0.5)
                studio.treeNodeCtrl.DeleteNode(item.treeNodeObject);
            yield break;
        }

        // ---- one material drawn alone (2026-12-12): what its own shader does with a property, measured instead of guessed

        private static Texture2D _probeBlack, _probeWhite;

        [BotCommand("materialprobe", Doc = "Draws a material of the open scene alone on a quad facing a camera (one white light from the camera, " +
                                           "intensity light) and returns the picture's mean colour (linear), with properties set on a copy of it: " +
                                           "what its shader does with them. textures=1 also saves every texture the material holds, as a shader " +
                                           "samples it (sRGB-encoded PNG).")]
        [BotParam("material", "string", Doc = "a part of the material's name (the first that has it)")]
        [BotParam("set", "string", Doc = "name=value;... a number, r,g,b,a, or for a texture white / black / none / u / v (a ramp of that coordinate) / " +
                                          "red / green / blue / alpha (that channel alone)")]
        [BotParam("light", "number", Default = "1")]
        [BotParam("who", "int", Default = "-1", Doc = "2026-12-15: a kept scene's character whose renderers are searched (0 the heroine ...); -1: every " +
                                                     "renderer of the scene, the first match (another character's material of the same name may come first)")]
        [BotParam("backdrop", "number", Default = "0", Doc = "the grey behind it (linear)")]
        [BotParam("save", "string", Doc = "a PNG of the picture, 256 x 256, in the session folder")]
        [BotParam("textures", "int", Default = "0")]
        private IEnumerator CmdMaterialProbe(BotCall call)
        {
            string part = call.Need("material");
            Material found = null;
            int who = (int)call.Num("who", -1);
            Renderer[] searched = who >= 0 ? SceneCharacter(who).GetComponentsInChildren<Renderer>(true) : FindObjectsOfType<Renderer>();
            foreach (Renderer r in searched)
                foreach (Material m in r.sharedMaterials)
                    if (found == null && m != null && m.name.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0)
                        found = m;
            if (found == null)
                throw new InvalidOperationException("no material named like " + part);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            if (_probeBlack == null)
            {
                Texture2D Solid(Color c)
                {
                    var t = new Texture2D(2, 2, TextureFormat.RGBA32, false, true);
                    t.SetPixels(new[] { c, c, c, c });
                    t.Apply();
                    return t;
                }
                _probeBlack = Solid(Color.black);
                _probeWhite = Solid(Color.white);
            }
            var copy = new Material(found);
            foreach (string pair in call.Str("set", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string name = pair.Substring(0, pair.IndexOf('=')).Trim(), value = pair.Substring(pair.IndexOf('=') + 1).Trim();
                if (value == "white" || value == "black" || value == "none")
                    copy.SetTexture(name, value == "white" ? _probeWhite : value == "black" ? _probeBlack : null);
                else if (value == "u" || value == "v" || value == "red" || value == "green" || value == "blue" || value == "alpha")
                {
                    // where a shader samples a texture (u, v: a ramp of the coordinate, as grey), and by which of its channels
                    var t = new Texture2D(64, 64, TextureFormat.RGBAHalf, false, true) { wrapMode = TextureWrapMode.Repeat };
                    for (int y = 0; y < 64; y++)
                        for (int x = 0; x < 64; x++)
                        {
                            float ramp = value == "u" ? (x + 0.5f) / 64f : (y + 0.5f) / 64f;
                            t.SetPixel(x, y, value.Length == 1 ? new Color(ramp, ramp, ramp, 1f) :
                                             new Color(value == "red" ? 1f : 0f, value == "green" ? 1f : 0f, value == "blue" ? 1f : 0f, value == "alpha" ? 1f : 0f));
                        }
                    t.Apply();
                    copy.SetTexture(name, t);
                }
                else if (value.IndexOf(',') >= 0)
                {
                    float[] v = value.Split(',').Select(x => float.Parse(x, inv)).ToArray();
                    int index = copy.shader.FindPropertyIndex(name);
                    if (index >= 0 && copy.shader.GetPropertyType(index) == ShaderPropertyType.Color)
                        copy.SetColor(name, new Color(v[0], v[1], v[2], v.Length > 3 ? v[3] : 1f));
                    else
                        copy.SetVector(name, new Vector4(v[0], v[1], v[2], v.Length > 3 ? v[3] : 1f));
                }
                else
                    copy.SetFloat(name, float.Parse(value, inv));
            }
            GameObject quad = GameObject.CreatePrimitive(PrimitiveType.Quad), cameraObject = new GameObject("bot probe camera"), lightObject = new GameObject("bot probe light");
            RenderTexture target = null, before = RenderTexture.active;
            try
            {
                int layer = 31;
                while (layer > 8 && Camera.main != null && (Camera.main.cullingMask & (1 << layer)) != 0)
                    layer--;
                var at = new Vector3(0f, -5400f, 0f);
                DestroyImmediate(quad.GetComponent<Collider>());
                quad.layer = layer;
                quad.transform.position = at;
                quad.GetComponent<MeshRenderer>().sharedMaterial = copy;
                var light = lightObject.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = (float)call.Num("light", 1);
                light.shadows = LightShadows.None;
                light.renderMode = LightRenderMode.ForcePixel;
                light.cullingMask = 1 << layer;
                lightObject.transform.rotation = Quaternion.LookRotation(Vector3.forward);
                var camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.orthographic = true;
                camera.orthographicSize = 0.5f;
                camera.nearClipPlane = 0.1f;
                camera.farClipPlane = 5f;
                camera.clearFlags = CameraClearFlags.SolidColor;
                float grey = (float)call.Num("backdrop", 0);
                camera.backgroundColor = new Color(Mathf.LinearToGammaSpace(grey), Mathf.LinearToGammaSpace(grey), Mathf.LinearToGammaSpace(grey), 1f);
                camera.allowHDR = true;
                camera.allowMSAA = false;
                camera.cullingMask = 1 << layer;
                camera.depthTextureMode = DepthTextureMode.Depth;
                cameraObject.transform.position = at + new Vector3(0f, 0f, -1f);
                target = RenderTexture.GetTemporary(256, 256, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                camera.targetTexture = target;
                camera.Render();
                RenderTexture.active = target;
                var read = new Texture2D(256, 256, TextureFormat.RGBAHalf, false, true);
                read.ReadPixels(new Rect(0f, 0f, 256f, 256f), 0, 0, false);
                read.Apply(false);
                Color[] pixels = read.GetPixels();
                Color sum = Color.clear;
                foreach (Color c in pixels)
                    sum += c;
                call.Result["mean"] = Numbers(sum / pixels.Length);
                string save = call.Str("save", "");
                if (save.Length > 0)
                    File.WriteAllBytes(Path.Combine(_outDir, save), Encoded(pixels, 256, 256));
                Destroy(read);
            }
            finally
            {
                RenderTexture.active = before;
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);
                DestroyImmediate(quad);
                DestroyImmediate(cameraObject);
                DestroyImmediate(lightObject);
                Destroy(copy);
            }
            if (call.Num("textures", 0) > 0.5)
            {
                var saved = new Dictionary<string, object>();
                foreach (string name in found.GetTexturePropertyNames())
                {
                    Texture t = found.GetTexture(name);
                    if (t == null || t.dimension != TextureDimension.Tex2D)
                        continue;
                    int w = Mathf.Min(t.width, 1024), h = Mathf.Min(t.height, 1024);
                    RenderTexture copyTarget = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                    Graphics.Blit(t, copyTarget);
                    RenderTexture.active = copyTarget;
                    var read = new Texture2D(w, h, TextureFormat.RGBAHalf, false, true);
                    read.ReadPixels(new Rect(0f, 0f, w, h), 0, 0, false);
                    read.Apply(false);
                    RenderTexture.active = before;
                    RenderTexture.ReleaseTemporary(copyTarget);
                    Color[] pixels = read.GetPixels();
                    string file = "tex_" + part + name + ".png";
                    File.WriteAllBytes(Path.Combine(_outDir, file), Encoded(pixels, w, h));
                    Color sum = Color.clear;
                    foreach (Color c in pixels)
                        sum += c;
                    saved[name] = new Dictionary<string, object> { { "texture", t.name }, { "file", file }, { "mean", Numbers(sum / pixels.Length) } };
                    Destroy(read);
                }
                call.Result["textures"] = saved;
            }
            call.Result["found"] = found.name;
            call.Result["shader"] = found.shader.name;
            yield break;
        }

        // linear pixels as an sRGB-encoded PNG (alpha as it is)
        private static byte[] Encoded(Color[] pixels, int w, int h)
        {
            var png = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            for (int i = 0; i < pixels.Length; i++)
                pixels[i] = new Color(Mathf.LinearToGammaSpace(Mathf.Clamp01(pixels[i].r)), Mathf.LinearToGammaSpace(Mathf.Clamp01(pixels[i].g)),
                                      Mathf.LinearToGammaSpace(Mathf.Clamp01(pixels[i].b)), Mathf.Clamp01(pixels[i].a));
            png.SetPixels(pixels);
            byte[] bytes = png.EncodeToPNG();
            Destroy(png);
            return bytes;
        }
    }
}
