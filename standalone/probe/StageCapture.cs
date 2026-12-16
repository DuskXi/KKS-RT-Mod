// KKSR Stage: the unit cache, way 1, step 1 - capture (2026-11-18; docs/standalone/进度.md "方案 A"). Only on request
// ({"capture": "<folder>"}), only in a session, after a hold. The first female written to the folder as a character restored
// from our cache would need her:
//   tree.json   her nodes (index path, name, layer, active, local pose; the root's world pose), renderers (node, mesh, materials,
//               bones, root bone, bounds, blend shape weights), materials as they were before the bridge took them over (the
//               original shader's name and queue, keywords, every float / color / vector / texture property; the properties the
//               bridge added left out, its replaced face mask put back), textures (kind, file or source, size, format, the
//               fingerprint: an FNV-1a 64 of the texture blitted to ARGB32 and read back), meshes (file or source), card file
//   mesh_<n>.bin   a readable mesh: vertices, normals, tangents, uv0-uv3, colours, bone weights, bind poses, sub-mesh triangles,
//                  blend shape frames (little-endian; layout in WriteMesh)
//   tex_<n>.raw    a readable Texture2D's raw data, or a render texture read back (RGBAHalf or RGBA32 as it was)
// A texture or mesh with no CPU data is recorded by its source (TextureLedger.Provenance: bundle | asset | self / inside).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Probe
{
    public sealed partial class StagePlugin
    {
        private Dictionary<string, object> Capture(string folder, string cardPath)
        {
            var sw = Stopwatch.StartNew();
            ChaControl src = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.objBody != null).OrderByDescending(c => c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).FirstOrDefault()
                             ?? throw new InvalidOperationException("no female with a body");
            Directory.CreateDirectory(folder);
            var nodes = new List<Transform>();
            var index = new Dictionary<Transform, int>();
            Walk(src.transform, nodes, index);
            var meshIds = new Dictionary<Mesh, int>();
            var matIds = new Dictionary<Material, int>();
            var texIds = new Dictionary<Texture, int>();
            var jNodes = new List<object>();
            for (int i = 0; i < nodes.Count; i++)
            {
                Transform t = nodes[i];
                jNodes.Add(new JObj
                {
                    { "parent", t.parent != null && index.TryGetValue(t.parent, out int p) ? p : -1 }, { "name", t.name }, { "layer", t.gameObject.layer },
                    { "active", t.gameObject.activeSelf }, { "p", V(i == 0 ? t.position : t.localPosition) }, { "r", Q(i == 0 ? t.rotation : t.localRotation) },
                    { "s", V(t.localScale) },
                });
            }
            // 11-18: the Graphics port (our KKS_GraphicsPort) changes characters' materials and renderers once when it sees them
            // and keeps the values from before (KKSCharaLighting._tweaks, _shadowFlags; its shadow proxy material it adds itself):
            // the capture records those values from before, so that plugin's change on the restored character comes out the same
            // instead of applied twice (the first restores: shadow colours 0.6 -> 0.4, rim x 0.3, a second proxy)
            Type gp = AccessTools.TypeByName("Graphics.KKSCharaLighting");
            _gpTweaks = gp?.GetField("_tweaks", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            IDictionary gpFlags = gp?.GetField("_shadowFlags", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as IDictionary;
            Material gpProxy = gp?.GetField("_proxy", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as Material;
            int gpRenderers = 0, bridgeRenderers = 0;
            _gpMaterials = 0;
            IDictionary bridgeHeld = null;
            if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo bridgeInfo) && bridgeInfo.Instance != null)
                bridgeHeld = bridgeInfo.Instance.GetType().GetField("_heldCasters", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(bridgeInfo.Instance) as IDictionary;
            var jRenderers = new List<object>();
            foreach (Renderer r in src.GetComponentsInChildren<Renderer>(true))
            {
                Mesh mesh = r is SkinnedMeshRenderer s0 ? s0.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
                if (!(r is SkinnedMeshRenderer) && !(r is MeshRenderer))
                    continue;
                var jr = new JObj
                {
                    { "node", index[r.transform] }, { "skinned", r is SkinnedMeshRenderer }, { "enabled", r.enabled },
                    { "mesh", mesh != null ? Id(meshIds, mesh) : -1 },
                    { "materials", r.sharedMaterials.Where(m => m == null || m != gpProxy).Select(m => (object)(m != null ? Id(matIds, m) : -1)).ToList() },
                };
                // 11-18: shadow casting / receiving as the game left them (the Graphics port changes them per character and
                // keeps what they were: it changes them again on the restored one)
                UnityEngine.Rendering.ShadowCastingMode cast = r.shadowCastingMode;
                bool receive = r.receiveShadows;
                // 11-18: the bridge holds a traced character's casters out of Unity's shadow maps (casting Off, the value kept in
                // its _heldCasters) and leaves a renderer that casts Off out of the rays: recorded as Off, the restored face, body
                // and clothes were not in the rays at all (no shadow on themselves, the teeth through the lips, grey skin)
                // The bridge's record wins for the casting: the Graphics port may have recorded it after the bridge held it (Off),
                // and a renderer the port made cast is left as it had it (the port changes only those casting Off)
                bool held = bridgeHeld != null && bridgeHeld.Contains(r) && bridgeHeld[r] is UnityEngine.Rendering.ShadowCastingMode;
                if (held)
                {
                    cast = (UnityEngine.Rendering.ShadowCastingMode)bridgeHeld[r];
                    bridgeRenderers++;
                }
                if (gpFlags != null && gpFlags.Contains(r) && gpFlags[r] is KeyValuePair<UnityEngine.Rendering.ShadowCastingMode, bool> was)
                {
                    if (!held)
                        cast = was.Key;
                    receive = was.Value;
                    gpRenderers++;
                }
                jr["cast"] = (int)cast;
                jr["receive"] = receive;
                if (r is SkinnedMeshRenderer s)
                {
                    jr["bones"] = s.bones.Select(b => (object)(b != null && index.TryGetValue(b, out int bi) ? bi : -1)).ToList();
                    jr["rootBone"] = s.rootBone != null && index.TryGetValue(s.rootBone, out int rb) ? rb : -1;
                    jr["bounds"] = new List<object> { V(s.localBounds.center), V(s.localBounds.extents) };
                    jr["blend"] = mesh != null ? Enumerable.Range(0, mesh.blendShapeCount).Select(i => (object)s.GetBlendShapeWeight(i)).ToList() : new List<object>();
                }
                jRenderers.Add(jr);
            }
            // materials as before the takeover
            IDictionary swaps = Swaps();
            var jMats = new List<object>();
            foreach (KeyValuePair<Material, int> pair in matIds.OrderBy(p => p.Value))
                jMats.Add(MaterialRecord(pair.Key, swaps, texIds));
            // meshes
            var jMeshes = new List<object>();
            long meshBytes = 0;
            foreach (KeyValuePair<Mesh, int> pair in meshIds.OrderBy(p => p.Value))
            {
                Mesh m = pair.Key;
                var jm = new JObj { { "name", m.name }, { "vertices", m.vertexCount }, { "index32", m.indexFormat == UnityEngine.Rendering.IndexFormat.UInt32 } }; // 11-18: the rays read the index buffer as it was
                if (m.isReadable)
                {
                    string file = "mesh_" + pair.Value + ".bin";
                    meshBytes += WriteMesh(m, Path.Combine(folder, file));
                    jm["file"] = file;
                }
                else
                    jm["source"] = Source(m);
                jMeshes.Add(jm);
            }
            // textures
            var jTex = new List<object>();
            long texBytes = 0;
            int bySource = 0, readBack = 0;
            foreach (KeyValuePair<Texture, int> pair in texIds.OrderBy(p => p.Value))
            {
                Texture t = pair.Key;
                string print = Fingerprint(t);
                var jt = new JObj
                {
                    { "name", t.name }, { "width", t.width }, { "height", t.height }, { "filter", (int)t.filterMode }, { "wrapU", (int)t.wrapModeU },
                    { "wrapV", (int)t.wrapModeV }, { "aniso", t.anisoLevel }, { "bias", t.mipMapBias }, { "fingerprint", print },
                };
                string file = "tex_" + pair.Value + ".raw";
                // 11-18: a readable Texture2D whose CPU copy is not what the GPU has (the bridge's card textures: BC7 made on the
                // graphics card and handed to Unity as an external texture - isReadable, but its raw data is not the picture):
                // checked by rebuilding it from the raw data and comparing the fingerprints; those are read back like a render
                // texture (RGBA32, mips made again at restore)
                bool rawTrue = false;
                if (t is Texture2D t2 && t2.isReadable)
                {
                    byte[] raw = t2.GetRawTextureData();
                    bool srgb = UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(t2.graphicsFormat);
                    var again = new Texture2D(t2.width, t2.height, t2.format, t2.mipmapCount > 1, !srgb);
                    try
                    {
                        again.LoadRawTextureData(raw);
                        again.Apply(false, false);
                        rawTrue = Fingerprint(again) == print;
                    }
                    catch (Exception)
                    {
                    }
                    Destroy(again);
                    if (rawTrue)
                    {
                        File.WriteAllBytes(Path.Combine(folder, file), raw);
                        texBytes += raw.Length;
                        jt["kind"] = "readable";
                        jt["file"] = file;
                        jt["format"] = (int)t2.format;
                        jt["mips"] = t2.mipmapCount;
                        jt["srgb"] = srgb; // 11-18: built as it was
                    }
                    else
                        readBack++;
                }
                if (rawTrue)
                {
                }
                else if (t is RenderTexture || t is Texture2D t3 && t3.isReadable)
                {
                    var rt = t as RenderTexture;
                    bool half = rt != null && (rt.format == RenderTextureFormat.ARGBHalf || rt.format == RenderTextureFormat.DefaultHDR);
                    bool srgb = rt != null ? rt.sRGB : UnityEngine.Experimental.Rendering.GraphicsFormatUtility.IsSRGBFormat(((Texture2D)t).graphicsFormat);
                    // 11-18: every mip level read back too (a Texture2D's): made again at restore they differed from the bridge's
                    // (averaged in linear light) - fine patterns such as fishnet stockings showed it
                    int levels = rt == null && !half ? ((Texture2D)t).mipmapCount : 1;
                    byte[] raw = levels > 1 ? ReadBackMips(t, srgb, levels) : ReadBack(t, half, srgb);
                    File.WriteAllBytes(Path.Combine(folder, file), raw);
                    texBytes += raw.Length;
                    jt["kind"] = "render";
                    jt["file"] = file;
                    jt["format"] = (int)(half ? TextureFormat.RGBAHalf : TextureFormat.RGBA32);
                    jt["linear"] = !srgb;
                    jt["mips"] = rt != null ? (rt.useMipMap ? 2 : 1) : ((Texture2D)t).mipmapCount;
                    jt["mipsRead"] = levels > 1;
                    if (rt != null)
                    {
                        jt["renderTexture"] = true; // 11-18: rebuilt as one (the bridge's copies for the rays may take the two kinds apart)
                        jt["rtFormat"] = (int)rt.format;
                        jt["rtMips"] = rt.useMipMap;
                        jt["rtAutoMips"] = rt.autoGenerateMips;
                    }
                }
                else
                {
                    jt["kind"] = "source";
                    jt["source"] = Source(t);
                    jt["format"] = t is Texture2D g ? (int)g.format : -1;
                    bySource++;
                }
                jTex.Add(jt);
            }
            // the card
            string card = null;
            try
            {
                if (src.chaFile != null && !string.IsNullOrEmpty(src.chaFile.charaFileName))
                    card = src.chaFile.charaFileName;
            }
            catch (Exception)
            {
            }
            // 11-18: the card file itself (the restore reads it into a ChaFileControl), and the references of her ChaControl and
            // her hair / accessory / clothes components recorded by node (StageRestore applies them without her)
            if (!string.IsNullOrEmpty(cardPath) && File.Exists(cardPath))
            {
                File.Copy(cardPath, Path.Combine(folder, "card.png"), true);
                card = cardPath;
            }
            // 11-18: her card data as the game's own blocks (MessagePack, as a card holds them: custom, coordinates, parameter,
            // status, about) from her live ChaFile: the restore sets them into a new ChaFileControl without reading the card file
            // (reading it took 4.6 s - the plugins hooked on card loads decode its extended data)
            int chaBlocks = 0;
            try
            {
                ChaFile cf = src.chaFile;
                File.WriteAllBytes(Path.Combine(folder, "cf_custom.bin"), cf.GetCustomBytes());
                File.WriteAllBytes(Path.Combine(folder, "cf_coordinate.bin"), cf.GetCoordinateBytes());
                File.WriteAllBytes(Path.Combine(folder, "cf_parameter.bin"), cf.GetParameterBytes());
                File.WriteAllBytes(Path.Combine(folder, "cf_status.bin"), cf.GetStatusBytes());
                File.WriteAllBytes(Path.Combine(folder, "cf_about.bin"), cf.GetAboutBytes());
                chaBlocks = 5;
            }
            catch (Exception e)
            {
                Logger.LogWarning("KKSR Stage: capture: card blocks not written: " + e.Message);
            }
            _capMats = matIds;
            _capTexs = texIds;
            var chaRefs = new JObj();
            for (Type t = typeof(ChaControl); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                RecordRefs(src, t, index, chaRefs);
            var comps = new List<object>();
            foreach (MonoBehaviour m in src.GetComponentsInChildren<MonoBehaviour>(true))
                if (m != null && CopiedComponents.Contains(m.GetType().Name) && index.TryGetValue(m.transform, out int ni))
                {
                    var refs = new JObj();
                    RecordRefs(m, m.GetType(), index, refs);
                    comps.Add(new JObj { { "type", m.GetType().FullName }, { "node", ni }, { "refs", refs } });
                }
            var tree = new JObj
            {
                { "sex", (int)src.sex }, { "chaRefs", chaRefs }, { "components", comps },
                { "character", src.name }, { "card", card }, { "nodes", jNodes }, { "renderers", jRenderers }, { "materials", jMats },
                { "meshes", jMeshes }, { "textures", jTex },
            };
            Json.Write(Path.Combine(folder, "tree.json"), tree);
            var result = new Dictionary<string, object>
            {
                { "folder", folder }, { "nodes", nodes.Count }, { "renderers", jRenderers.Count }, { "materials", jMats.Count }, { "meshes", jMeshes.Count },
                { "meshMB", Math.Round(meshBytes / 1048576.0, 1) }, { "textures", jTex.Count }, { "textureMB", Math.Round(texBytes / 1048576.0, 1) },
                { "texturesBySource", bySource }, { "graphicsPortMaterials", _gpMaterials }, { "graphicsPortRenderers", gpRenderers }, { "bridgeHeldCasters", bridgeRenderers }, { "cardBlocks", chaBlocks }, { "texturesReadBack", readBack }, { "seconds", Math.Round(sw.Elapsed.TotalSeconds, 2) },
            };
            Logger.LogInfo("KKSR Stage: capture " + string.Join("; ", result.Select(p => p.Key + " " + p.Value).ToArray()));
            return result;
        }

        // a field pointing into the hierarchy -> {"node", "type"}; an array / list of such -> {"list": [...]}; a dictionary with
        // such values -> {"dict": [[key, ref]]}; anything else is not recorded (the restore leaves it as the new component has it)
        private static void RecordRefs(object o, Type type, Dictionary<Transform, int> index, JObj into)
        {
            foreach (FieldInfo f in type.GetFields(AnyInstance))
            {
                if (f.IsLiteral)
                    continue;
                object v;
                try
                {
                    v = f.GetValue(o);
                }
                catch (Exception)
                {
                    continue;
                }
                object r = RefOf(v, index);
                if (r != null)
                    into[type.FullName + "|" + f.Name] = r;
            }
        }

        private static IDictionary _gpTweaks;
        private static int _gpMaterials;
        private static Dictionary<Material, int> _capMats;
        private static Dictionary<Texture, int> _capTexs;

        private static object RefOf(object v, Dictionary<Transform, int> index)
        {
            if (v == null)
                return null;
            // 11-18: plain values too (the game's per-frame update of this ChaControl reads flags such as its load state: without
            // them it turned the whole body off)
            if (v is bool || v is string || v is float || v is double || v is int || v is byte || v is short || v is long || v is uint || v.GetType().IsEnum)
                return new JObj { { "value", v.GetType().IsEnum ? (object)Convert.ToInt64(v) : v is float fv ? (object)(double)fv : v } };
            if (v is UnityEngine.Object u)
            {
                if (u == null)
                    return null;
                // 11-18: a material / texture of the capture by its id (the bridge finds the face and body by the ChaControl's own)
                if (u is Material um)
                    return _capMats != null && _capMats.TryGetValue(um, out int mi) ? new JObj { { "material", mi } } : null;
                if (u is Texture ut)
                    return _capTexs != null && _capTexs.TryGetValue(ut, out int ti) ? new JObj { { "texture", ti } } : null;
                Transform t = u is Component c ? c.transform : u is GameObject g ? g.transform : null;
                return t != null && index.TryGetValue(t, out int i) ? new JObj { { "node", i }, { "type", u.GetType().FullName } } : null;
            }
            if (v is IDictionary d)
            {
                var pairs = new List<object>();
                foreach (DictionaryEntry e in d)
                {
                    object r = RefOf(e.Value, index);
                    if (r != null)
                        pairs.Add(new List<object> { Convert.ToInt64(e.Key), r });
                }
                return pairs.Count > 0 ? new JObj { { "dict", pairs } } : null;
            }
            if (v is IList list && !(v is string))
            {
                Type et = v.GetType().IsArray ? v.GetType().GetElementType() : v.GetType().IsGenericType ? v.GetType().GetGenericArguments()[0] : null;
                // 11-18: arrays / lists of plain values too (flags per clothes part, levels...: the game's update and release read them)
                if (et != null && (et.IsPrimitive || et.IsEnum))
                {
                    var vals = new List<object>();
                    foreach (object x in list)
                        vals.Add(et.IsEnum ? (object)Convert.ToInt64(x) : x is float xf ? (object)(double)xf : x);
                    return new JObj { { "values", vals } };
                }
                if (et == null || !typeof(UnityEngine.Object).IsAssignableFrom(et))
                    return null;
                var items = new List<object>();
                bool any = false;
                foreach (object x in list)
                {
                    object r = RefOf(x, index);
                    any |= r != null;
                    items.Add(r);
                }
                return any ? new JObj { { "list", items } } : null;
            }
            return null;
        }

        private static void Walk(Transform t, List<Transform> nodes, Dictionary<Transform, int> index)
        {
            index[t] = nodes.Count;
            nodes.Add(t);
            foreach (Transform c in t)
                Walk(c, nodes, index);
        }

        private static int Id<T>(Dictionary<T, int> ids, T o)
        {
            if (!ids.TryGetValue(o, out int id))
                ids[o] = id = ids.Count;
            return id;
        }

        private static List<object> V(Vector3 v) => new List<object> { v.x, v.y, v.z };

        private static List<object> Q(Quaternion q) => new List<object> { q.x, q.y, q.z, q.w };

        private static List<object> V4(Vector4 v) => new List<object> { v.x, v.y, v.z, v.w };

        private static string Source(UnityEngine.Object o)
        {
            lock (TextureLedger.Gate)
                return TextureLedger.Provenance.TryGetValue(o.GetInstanceID(), out string s) ? s : null;
        }

        // the bridge's takeover records (RtBridgePlugin._unified._swaps), or null
        private static IDictionary Swaps()
        {
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) || info.Instance == null)
                return null;
            object unified = info.Instance.GetType().GetField("_unified", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(info.Instance);
            return unified?.GetType().GetField("_swaps", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(unified) as IDictionary;
        }

        private static JObj MaterialRecord(Material m, IDictionary swaps, Dictionary<Texture, int> texIds)
        {
            Shader shader = m.shader;
            int queue = m.renderQueue;
            var added = new HashSet<string>();
            Texture faceMask = null;
            bool faceMaskReplaced = false;
            JObj swapRecord = null;
            object swap = swaps != null && swaps.Contains(m) ? swaps[m] : null;
            if (swap != null)
            {
                Type st = swap.GetType();
                if (st.GetField("Unified", AnyInstance)?.GetValue(swap) as Shader == m.shader)
                {
                    shader = st.GetField("Original", AnyInstance)?.GetValue(swap) as Shader ?? shader;
                    queue = st.GetField("Queue", AnyInstance)?.GetValue(swap) is int q ? q : queue;
                    faceMaskReplaced = st.GetField("FaceMaskReplaced", AnyInstance)?.GetValue(swap) is bool b && b;
                    faceMask = st.GetField("FaceMask", AnyInstance)?.GetValue(swap) as Texture;
                    // 11-18: the bridge's record itself, put back at restore (it writes the head's direction only on materials it
                    // has a record of: the restored eyes and brows were lit as by no head)
                    swapRecord = new JObj
                    {
                        { "face", st.GetField("Face", AnyInstance)?.GetValue(swap) is bool fb && fb }, { "faceMaskReplaced", faceMaskReplaced },
                        { "faceMask", faceMask != null ? Id(texIds, faceMask) : -1 },
                        { "cutoff", st.GetField("Cutoff", AnyInstance)?.GetValue(swap) is float cf ? (object)cf : null },
                        { "route", st.GetField("Route", AnyInstance)?.GetValue(swap) as string },
                    };
                    if (st.GetField("Added", AnyInstance)?.GetValue(swap) is Array a)
                        foreach (object x in a)
                            if (x?.GetType().GetField("Name", AnyInstance)?.GetValue(x) is string n)
                                added.Add(n);
                }
            }
            var floats = new JObj();
            var vectors = new JObj();
            var textures = new JObj();
            Shader current = m.shader;
            for (int i = 0; i < current.GetPropertyCount(); i++)
            {
                string name = current.GetPropertyName(i);
                switch (current.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Float:
                    case UnityEngine.Rendering.ShaderPropertyType.Range:
                        floats[name] = m.GetFloat(name);
                        break;
                    case UnityEngine.Rendering.ShaderPropertyType.Color:
                    case UnityEngine.Rendering.ShaderPropertyType.Vector:
                        vectors[name] = V4(m.GetVector(name));
                        break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture:
                        Texture t = m.GetTexture(name);
                        textures[name] = new List<object> { t != null ? Id(texIds, t) : -1, V(m.GetTextureOffset(name)), V(m.GetTextureScale(name)) };
                        break;
                }
            }
            if (_gpTweaks != null && _gpTweaks.Contains(m) && _gpTweaks[m] is IDictionary tw && tw.Count > 0)
            {
                _gpMaterials++;
                for (int i = 0; i < current.GetPropertyCount(); i++)
                {
                    string name = current.GetPropertyName(i);
                    int pid = Shader.PropertyToID(name);
                    if (!tw.Contains(pid))
                        continue;
                    object t = tw[pid];
                    Type tt = t.GetType();
                    if (tt.GetField("IsColor", AnyInstance)?.GetValue(t) is bool isColor && isColor)
                    {
                        if (tt.GetField("OriginalColor", AnyInstance)?.GetValue(t) is Color oc)
                            vectors[name] = V4(oc);
                    }
                    else if (tt.GetField("OriginalFloat", AnyInstance)?.GetValue(t) is float of)
                        floats[name] = of;
                }
            }
            return new JObj
            {
                // 11-18: also the state in use (the bridge's shader, its queue, and the values of the properties its shader brought in
                // - Material Editor and the game set some of them after the takeover): the restore puts that back and the bridge
                // adopts it, instead of taking the original over again by another route (the first restores: shadow colours, rim,
                // emission and queues not as the original had them)
                { "shaderNow", m.shader.name }, { "queueNow", m.renderQueue }, { "added", added.Cast<object>().ToList() }, { "swap", swapRecord },
                { "name", m.name }, { "shader", shader != null ? shader.name : null }, { "takenOver", swap != null }, { "queue", queue },
                { "keywords", m.shaderKeywords.Cast<object>().ToList() }, { "floats", floats }, { "vectors", vectors }, { "textures", textures },
            };
        }

        // FNV-1a 64 of the texture blitted to an ARGB32 render texture of its size and read back: the same for the same texels
        // whatever its format (compressed ones included), so a restored texture can be checked against the original
        // the picture of a texture as the GPU has it (top level): drawn into a render texture of the same colour space, read
        // back as RGBA32 (RGBAHalf for a half-float one); sRGB stays sRGB-encoded, so a Texture2D built from it samples the same
        // every mip level of a texture as RGBA32, level after level (LoadRawTextureData's layout): level k drawn into a render
        // texture of that level's size, where the GPU samples exactly level k (one texel per pixel at its centres; no bias, no
        // anisotropy while reading)
        private static byte[] ReadBackMips(Texture t, bool srgb, int levels)
        {
            float bias = t.mipMapBias;
            int aniso = t.anisoLevel;
            FilterMode filter = t.filterMode;
            t.mipMapBias = 0f;
            t.anisoLevel = 0;
            if (filter == FilterMode.Point)
                t.filterMode = FilterMode.Bilinear;
            var all = new List<byte>();
            RenderTexture before = RenderTexture.active;
            try
            {
                for (int k = 0; k < levels; k++)
                {
                    int w = Math.Max(1, t.width >> k), h = Math.Max(1, t.height >> k);
                    RenderTexture tmp = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                    var read = new Texture2D(w, h, TextureFormat.RGBA32, false, !srgb);
                    try
                    {
                        Graphics.Blit(t, tmp);
                        RenderTexture.active = tmp;
                        read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                        all.AddRange(read.GetRawTextureData());
                    }
                    finally
                    {
                        RenderTexture.active = before;
                        RenderTexture.ReleaseTemporary(tmp);
                        Destroy(read);
                    }
                }
            }
            finally
            {
                t.mipMapBias = bias;
                t.anisoLevel = aniso;
                t.filterMode = filter;
            }
            return all.ToArray();
        }

        private static byte[] ReadBack(Texture t, bool half, bool srgb)
        {
            RenderTexture rt = t as RenderTexture;
            RenderTexture tmp = null;
            if (rt == null || rt.antiAliasing > 1)
            {
                tmp = RenderTexture.GetTemporary(t.width, t.height, 0, half ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32,
                                                 srgb ? RenderTextureReadWrite.sRGB : RenderTextureReadWrite.Linear);
                Graphics.Blit(t, tmp);
                rt = tmp;
            }
            var read = new Texture2D(t.width, t.height, half ? TextureFormat.RGBAHalf : TextureFormat.RGBA32, false, !srgb);
            RenderTexture before = RenderTexture.active;
            try
            {
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0, false);
                return read.GetRawTextureData();
            }
            finally
            {
                RenderTexture.active = before;
                if (tmp != null)
                    RenderTexture.ReleaseTemporary(tmp);
                Destroy(read);
            }
        }

        private static string Fingerprint(Texture t)
        {
            RenderTexture rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            RenderTexture before = RenderTexture.active;
            var read = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0, false);
                byte[] b = read.GetRawTextureData();
                ulong h = 14695981039346656037UL;
                for (int i = 0; i < b.Length; i++)
                    h = (h ^ b[i]) * 1099511628211UL;
                return h.ToString("x16");
            }
            finally
            {
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(read);
            }
        }

        // little-endian: int vertexCount, then per stream (int count, then the data): vertices (3f), normals (3f), tangents (4f),
        // uv0..uv3 (2f each), colors32 (4b), bone weights (4i + 4f), bind poses (16f each); int subMeshCount, per sub-mesh
        // (int count, int indices); int blendShapeCount, per shape (string name, int frames, per frame: float weight, deltas
        // vertices / normals / tangents 3f each x vertexCount)
        private static long WriteMesh(Mesh m, string path)
        {
            using (var w = new BinaryWriter(File.Create(path)))
            {
                int n = m.vertexCount;
                w.Write(n);
                void Vec3(Vector3[] a) { w.Write(a.Length); foreach (Vector3 v in a) { w.Write(v.x); w.Write(v.y); w.Write(v.z); } }
                Vec3(m.vertices);
                Vec3(m.normals);
                Vector4[] tan = m.tangents;
                w.Write(tan.Length);
                foreach (Vector4 v in tan) { w.Write(v.x); w.Write(v.y); w.Write(v.z); w.Write(v.w); }
                for (int ch = 0; ch < 4; ch++)
                {
                    var uv = new List<Vector2>();
                    m.GetUVs(ch, uv);
                    w.Write(uv.Count);
                    foreach (Vector2 v in uv) { w.Write(v.x); w.Write(v.y); }
                }
                Color32[] col = m.colors32;
                w.Write(col.Length);
                foreach (Color32 c in col) { w.Write(c.r); w.Write(c.g); w.Write(c.b); w.Write(c.a); }
                BoneWeight[] bw = m.boneWeights;
                w.Write(bw.Length);
                foreach (BoneWeight b in bw)
                {
                    w.Write(b.boneIndex0); w.Write(b.boneIndex1); w.Write(b.boneIndex2); w.Write(b.boneIndex3);
                    w.Write(b.weight0); w.Write(b.weight1); w.Write(b.weight2); w.Write(b.weight3);
                }
                Matrix4x4[] bp = m.bindposes;
                w.Write(bp.Length);
                foreach (Matrix4x4 b in bp)
                    for (int i = 0; i < 16; i++)
                        w.Write(b[i]);
                w.Write(m.subMeshCount);
                for (int s = 0; s < m.subMeshCount; s++)
                {
                    int[] tri = m.GetTriangles(s);
                    w.Write(tri.Length);
                    foreach (int i in tri)
                        w.Write(i);
                }
                w.Write(m.blendShapeCount);
                var dv = new Vector3[n];
                var dn = new Vector3[n];
                var dt = new Vector3[n];
                for (int s = 0; s < m.blendShapeCount; s++)
                {
                    w.Write(m.GetBlendShapeName(s));
                    int frames = m.GetBlendShapeFrameCount(s);
                    w.Write(frames);
                    for (int f = 0; f < frames; f++)
                    {
                        w.Write(m.GetBlendShapeFrameWeight(s, f));
                        m.GetBlendShapeFrameVertices(s, f, dv, dn, dt);
                        Vec3(dv);
                        Vec3(dn);
                        Vec3(dt);
                    }
                }
                w.Flush();
                return w.BaseStream.Length;
            }
        }
    }
}
