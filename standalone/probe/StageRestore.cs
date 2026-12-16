// KKSR Stage: the unit cache, way 1, step 2 - restore (2026-11-18; docs/standalone/进度.md "方案 A"). Only on request
// ({"restore": "<folder>"}), only in a session. The character captured in <folder> (StageCapture.cs) rebuilt from the folder
// alone - nodes, renderers, meshes (the file; or, with no CPU data at capture, reloaded from its asset bundle by name),
// textures (the raw file; a render texture's read-back as a Texture2D; or reloaded from its bundle), materials on their
// original shaders - then an added ChaControl filled from the first female's (her card data; the references mapped by node
// path, as StageClone.cs does), and that female turned off. Every texture's fingerprint is checked against the capture's.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Probe
{
    public sealed partial class StagePlugin
    {
        private Dictionary<string, object> Restore(string folder, bool turnOff, bool sourceMeshes = false)
        {
            var sw = Stopwatch.StartNew();
            var tree = (Dictionary<string, object>)MiniJson.Parse(File.ReadAllText(Path.Combine(folder, "tree.json")));
            long tParse = sw.ElapsedMilliseconds;
            var bundleCache = new Dictionary<string, UnityEngine.Object>();
            int fromBundle = 0, bundleMiss = 0;
            var misses = new List<string>();
            bool fingerprints = !File.Exists(Path.Combine(folder, "no_fingerprints")); // 11-18: a timing run leaves them out
            UnityEngine.Object FromSource(string source, string name, Type want)
            {
                if (string.IsNullOrEmpty(source))
                    return null;
                string[] p = source.Split('|');
                string key = p[0] + "|" + p[1];
                if (!bundleCache.TryGetValue(key, out UnityEngine.Object asset))
                {
                    try
                    {
                        MethodInfo load = TypeNamed("CommonLib")?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                            .FirstOrDefault(m => m.Name == "LoadAsset" && m.IsGenericMethodDefinition && m.GetParameters().Length == 5);
                        asset = load?.MakeGenericMethod(typeof(UnityEngine.Object)).Invoke(null, new object[] { p[0], p[1], false, "", false }) as UnityEngine.Object;
                    }
                    catch (Exception)
                    {
                        asset = null;
                    }
                    // 11-18: the recorded bundle may be the wrong one (a load the redirectors answered from another): any loaded
                    // bundle that has an asset of that name
                    if (asset == null)
                        foreach (AssetBundle ab in AssetBundle.GetAllLoadedAssetBundles())
                        {
                            try
                            {
                                if (ab != null && ab.Contains(p[1]) && (asset = ab.LoadAsset(p[1])) != null)
                                    break;
                            }
                            catch (Exception)
                            {
                            }
                        }
                    bundleCache[key] = asset;
                }
                UnityEngine.Object found = null;
                if (asset != null && want.IsInstanceOfType(asset) && asset.name == name)
                    found = asset;
                else if (asset is GameObject g)
                {
                    if (want == typeof(Mesh))
                        found = g.GetComponentsInChildren<Renderer>(true).Select(r => r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh)
                                 .FirstOrDefault(m => m != null && m.name == name);
                    else
                        found = g.GetComponentsInChildren<Renderer>(true).SelectMany(r => r.sharedMaterials).Where(m => m != null && m.shader != null)
                                 .SelectMany(m => m.GetTexturePropertyNames().Select(n => m.GetTexture(n))).FirstOrDefault(t => t != null && t.name == name);
                }
                else if (asset is Material mat && want == typeof(Texture))
                    found = mat.GetTexturePropertyNames().Select(n => mat.GetTexture(n)).FirstOrDefault(t => t != null && t.name == name);
                if (found != null)
                    fromBundle++;
                else
                {
                    bundleMiss++;
                    if (misses.Count < 20)
                        misses.Add(name + " <- " + source + (asset == null ? " (asset not loaded)" : " (in " + asset.GetType().Name + ")"));
                }
                return found;
            }
            // textures
            var textures = new List<Texture>();
            int fpSame = 0, fpDiffer = 0, asRenderTexture = 0;
            var differ = new List<string>();
            foreach (Dictionary<string, object> jt in ((List<object>)tree["textures"]).Cast<Dictionary<string, object>>())
            {
                string kind = (string)jt["kind"], name = (string)jt["name"];
                Texture t = null;
                if (kind == "readable" || kind == "render")
                {
                    int w = I(jt["width"]), h = I(jt["height"]);
                    var fmt = (TextureFormat)I(jt["format"]);
                    bool mips = jt.TryGetValue("mips", out object mo) && I(mo) > 1; // a read-back one: mips made again below
                    bool linear = kind == "render" ? jt.TryGetValue("linear", out object lo) && lo is bool lb && lb
                                                   : jt.TryGetValue("srgb", out object so) && so is bool sb && !sb;
                    var t2 = new Texture2D(w, h, fmt, mips, linear) { name = name };
                    byte[] raw = File.ReadAllBytes(Path.Combine(folder, (string)jt["file"]));
                    bool mipsRead = jt.TryGetValue("mipsRead", out object mr0) && mr0 is bool mrb && mrb;
                    bool makeMips = kind == "render" && mips && !mipsRead;
                    if (makeMips)
                        t2.SetPixelData(raw, 0); // the top level; Apply makes the rest
                    else
                        t2.LoadRawTextureData(raw);
                    t2.Apply(makeMips, false);
                    t = t2;
                    if (jt.TryGetValue("renderTexture", out object rto) && rto is bool rtb && rtb)
                    {
                        // a render texture at capture: one again, the read-back drawn into it (its mips made by the GPU as the
                        // game's were)
                        var rt = new RenderTexture(w, h, 0, (RenderTextureFormat)I(jt["rtFormat"]), linear ? RenderTextureReadWrite.Linear : RenderTextureReadWrite.sRGB)
                        {
                            name = name, useMipMap = jt["rtMips"] is bool um && um, autoGenerateMips = jt["rtAutoMips"] is bool am && am,
                        };
                        rt.Create();
                        Graphics.Blit(t2, rt);
                        if (rt.useMipMap && !rt.autoGenerateMips)
                            rt.GenerateMips();
                        Destroy(t2);
                        t = rt;
                        asRenderTexture++;
                    }
                }
                else
                    t = FromSource(jt["source"] as string, name, typeof(Texture)) as Texture;
                if (t != null)
                {
                    t.filterMode = (FilterMode)I(jt["filter"]);
                    t.wrapModeU = (TextureWrapMode)I(jt["wrapU"]);
                    t.wrapModeV = (TextureWrapMode)I(jt["wrapV"]);
                    t.anisoLevel = I(jt["aniso"]);
                    t.mipMapBias = F(jt["bias"]);
                    if (!fingerprints)
                    {
                    }
                    else if (Fingerprint(t) == (string)jt["fingerprint"])
                        fpSame++;
                    else
                    {
                        fpDiffer++;
                        if (differ.Count < 10)
                            differ.Add(kind + " '" + name + "' " + t.width + "x" + t.height + " " + (t is Texture2D q ? q.format.ToString() : ""));
                    }
                }
                textures.Add(t);
            }
            long tTex = sw.ElapsedMilliseconds;
            // meshes
            var meshes = new List<Mesh>();
            foreach (Dictionary<string, object> jm in ((List<object>)tree["meshes"]).Cast<Dictionary<string, object>>())
                meshes.Add(jm.TryGetValue("file", out object f) && f is string meshFile ? ReadMesh(Path.Combine(folder, meshFile), (string)jm["name"], !jm.TryGetValue("index32", out object i32) || i32 is bool ib && ib)
                           : FromSource(jm.TryGetValue("source", out object s) ? s as string : null, (string)jm["name"], typeof(Mesh)) as Mesh);
            long tMesh = sw.ElapsedMilliseconds;
            // materials
            var materials = new List<Material>();
            int noShader = 0, asInUse = 0, swapsPut = 0;
            // 11-18: by default the order of events replayed, not the end state copied: the materials as before the bridge's takeover
            // (their own shaders, values and queues), the bridge takes them over by its own scan (writing what it writes - the
            // class, the face flag, the head's direction: values no shader declares, which a copy of the declared ones missed:
            // class 0, grey skin), then the values in use (less the Graphics port's change) and the queue in use are put back
            // over them as Material Editor's edits were (ReplayAfterTakeover). A marker file "as_in_use" restores the state in use
            // directly instead (the bridge's record put in its _swaps)
            bool useNow = File.Exists(Path.Combine(folder, "as_in_use"));
            var replay = new List<KeyValuePair<Material, Dictionary<string, object>>>();
            foreach (Dictionary<string, object> jmat in ((List<object>)tree["materials"]).Cast<Dictionary<string, object>>())
            {
                // 11-18: the state in use when its shader is here (the bridge's: it adopts the material as it is), else the
                // original shader with the original queue and without the values the bridge's shader brought in
                string now = jmat.TryGetValue("shaderNow", out object sno) ? sno as string : null;
                Shader shader = useNow && now != null ? FindShader(now) : null;
                bool inUse = shader != null;
                string sn = jmat["shader"] as string;
                if (shader == null)
                    shader = sn != null ? FindShader(sn) : null;
                if (shader == null)
                {
                    noShader++;
                    materials.Add(null);
                    continue;
                }
                if (inUse)
                    asInUse++;
                var skip = new HashSet<string>(!inUse && jmat.TryGetValue("added", out object ad) && ad is List<object> adl ? adl.Cast<string>() : Enumerable.Empty<string>());
                var m = new Material(shader) { name = (string)jmat["name"], renderQueue = I(inUse ? jmat["queueNow"] : jmat["queue"]) };
                m.shaderKeywords = ((List<object>)jmat["keywords"]).Cast<string>().ToArray();
                foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)jmat["floats"])
                    if (!skip.Contains(p.Key))
                        m.SetFloat(p.Key, F(p.Value));
                foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)jmat["vectors"])
                {
                    if (skip.Contains(p.Key))
                        continue;
                    var v = (List<object>)p.Value;
                    m.SetVector(p.Key, new Vector4(F(v[0]), F(v[1]), F(v[2]), F(v[3])));
                }
                foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)jmat["textures"])
                {
                    if (skip.Contains(p.Key))
                        continue;
                    var v = (List<object>)p.Value;
                    int ti = I(v[0]);
                    m.SetTexture(p.Key, ti >= 0 && ti < textures.Count ? textures[ti] : null);
                    var off = (List<object>)v[1];
                    var sc = (List<object>)v[2];
                    m.SetTextureOffset(p.Key, new Vector2(F(off[0]), F(off[1])));
                    m.SetTextureScale(p.Key, new Vector2(F(sc[0]), F(sc[1])));
                }
                materials.Add(m);
                if (!inUse && jmat.TryGetValue("shaderNow", out object sNow) && sNow is string sNowName && sNowName != sn)
                    replay.Add(new KeyValuePair<Material, Dictionary<string, object>>(m, jmat));
                if (inUse && jmat.TryGetValue("swap", out object swo) && swo is Dictionary<string, object> swr && PutSwap(m, FindShader(sn), swr, textures, I(jmat["queue"])))
                    swapsPut++;
            }
            long tMat = sw.ElapsedMilliseconds;
            _resMaterials = materials;
            _resTextures = textures;
            // nodes and renderers
            var jNodes = ((List<object>)tree["nodes"]).Cast<Dictionary<string, object>>().ToList();
            var nodes = new Transform[jNodes.Count];
            for (int i = 0; i < jNodes.Count; i++)
            {
                Dictionary<string, object> jn = jNodes[i];
                var go = new GameObject((string)jn["name"]) { layer = I(jn["layer"]) };
                go.SetActive(false);
                Transform t = go.transform;
                int parent = I(jn["parent"]);
                var p = (List<object>)jn["p"];
                var r = (List<object>)jn["r"];
                var s = (List<object>)jn["s"];
                if (parent >= 0)
                {
                    t.SetParent(nodes[parent], false);
                    t.localPosition = new Vector3(F(p[0]), F(p[1]), F(p[2]));
                    t.localRotation = new Quaternion(F(r[0]), F(r[1]), F(r[2]), F(r[3]));
                }
                else
                    t.SetPositionAndRotation(new Vector3(F(p[0]), F(p[1]), F(p[2])), new Quaternion(F(r[0]), F(r[1]), F(r[2]), F(r[3])));
                t.localScale = new Vector3(F(s[0]), F(s[1]), F(s[2]));
                nodes[i] = t;
            }
            foreach (Dictionary<string, object> jr in ((List<object>)tree["renderers"]).Cast<Dictionary<string, object>>())
            {
                GameObject go = nodes[I(jr["node"])].gameObject;
                int mi = I(jr["mesh"]);
                Mesh mesh = mi >= 0 && mi < meshes.Count ? meshes[mi] : null;
                Material[] mats = ((List<object>)jr["materials"]).Select(x => I(x) >= 0 && I(x) < materials.Count ? materials[I(x)] : null).ToArray();
                if (jr["skinned"] is bool sk && sk)
                {
                    var smr = go.AddComponent<SkinnedMeshRenderer>();
                    smr.sharedMesh = mesh;
                    smr.sharedMaterials = mats;
                    smr.bones = ((List<object>)jr["bones"]).Select(x => I(x) >= 0 ? nodes[I(x)] : null).ToArray();
                    int rb = I(jr["rootBone"]);
                    smr.rootBone = rb >= 0 ? nodes[rb] : null;
                    var b = (List<object>)jr["bounds"];
                    var c = (List<object>)b[0];
                    var e = (List<object>)b[1];
                    smr.localBounds = new Bounds(new Vector3(F(c[0]), F(c[1]), F(c[2])), 2f * new Vector3(F(e[0]), F(e[1]), F(e[2])));
                    var blend = (List<object>)jr["blend"];
                    for (int i = 0; i < blend.Count && mesh != null && i < mesh.blendShapeCount; i++)
                        smr.SetBlendShapeWeight(i, F(blend[i]));
                    smr.enabled = jr["enabled"] is bool en && en;
                }
                else
                {
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    mr.sharedMaterials = mats;
                    mr.enabled = jr["enabled"] is bool en && en;
                }
                Renderer rr = go.GetComponent<Renderer>();
                if (jr.TryGetValue("cast", out object cast))
                    rr.shadowCastingMode = (UnityEngine.Rendering.ShadowCastingMode)I(cast);
                if (jr.TryGetValue("receive", out object recv) && recv is bool rb2)
                    rr.receiveShadows = rb2;
            }
            for (int i = jNodes.Count - 1; i >= 0; i--)
                nodes[i].gameObject.SetActive(jNodes[i]["active"] is bool a && a);
            long tTree = sw.ElapsedMilliseconds;
            // 11-18: the ChaControl and the hair / accessory / clothes components from the records alone (no other character
            // needed): the card read from card.png into a ChaFileControl, references by node, visibleAll on
            int filled = 0, compsAdded = 0;
            var split = new List<string>(); // 11-18: where the ChaControl step's time goes
            long splitAt = sw.ElapsedMilliseconds;
            foreach (Dictionary<string, object> jc in ((List<object>)tree["components"]).Cast<Dictionary<string, object>>())
            {
                Type ct = TypeNamed((string)jc["type"]);
                if (ct == null)
                    continue;
                Component comp = nodes[I(jc["node"])].gameObject.AddComponent(ct);
                compsAdded++;
                filled += ApplyRefs(comp, (Dictionary<string, object>)jc["refs"], nodes);
            }
            split.Add("comps " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            ChaControl cha = nodes[0].gameObject.AddComponent<ChaControl>();
            split.Add("addCha " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            string cardFile = Path.Combine(folder, "card.png");
            string cardRead = "no";
            ChaFileControl file = null;
            if (File.Exists(Path.Combine(folder, "cf_custom.bin")))
            {
                // 11-18: the card's blocks as captured (StageCapture.cs), set as the game's card load sets them, without the file
                file = new ChaFileControl();
                file.SetCustomBytes(File.ReadAllBytes(Path.Combine(folder, "cf_custom.bin")), ChaFileDefine.ChaFileCustomVersion);
                file.SetCoordinateBytes(File.ReadAllBytes(Path.Combine(folder, "cf_coordinate.bin")), ChaFileDefine.ChaFileCoordinateVersion);
                file.SetParameterBytes(File.ReadAllBytes(Path.Combine(folder, "cf_parameter.bin")));
                file.SetStatusBytes(File.ReadAllBytes(Path.Combine(folder, "cf_status.bin")));
                file.SetAboutBytes(File.ReadAllBytes(Path.Combine(folder, "cf_about.bin")));
                cardRead = "blocks";
            }
            else if (File.Exists(cardFile))
            {
                file = new ChaFileControl();
                cardRead = file.LoadCharaFile(cardFile, (byte)I(tree["sex"]), true, false) ? "card" : "card failed"; // with its status: the game updates this ChaControl each frame and hides what the status hides
            }
            if (file != null)
            {
                PropertyInfo cf = typeof(ChaInfo).GetProperty("chaFile", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (cf != null && cf.CanWrite)
                    cf.SetValue(cha, file, null);
                else
                    typeof(ChaInfo).GetField("<chaFile>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(cha, file);
            }
            split.Add("card " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            filled += ApplyRefs(cha, (Dictionary<string, object>)tree["chaRefs"], nodes);
            split.Add("chaRefs " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            int emptied = EmptyCollections(cha); // 11-18: e.g. its bust normals' dictionary, which ReleaseAll walks at unload
            typeof(ChaInfo).GetProperty("visibleAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(cha, true, null);
            split.Add("empty+visible " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            _restored = nodes[0].gameObject;
            _restoredSnap = new Dictionary<Material, Dictionary<string, Vector4>>();
            foreach (Material m in materials)
                if (m != null && !_restoredSnap.ContainsKey(m))
                    _restoredSnap[m] = Snap(m);
            int turnedOff = 0;
            if (turnOff)
            {
                // the one shown, as the capture picks it (kept for CompareRestored)
                ChaControl shown = FindObjectsOfType<ChaControl>().Where(c => c != null && c != cha && c.sex == 1)
                    .OrderByDescending(c => c.objBody != null && c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).FirstOrDefault();
                _restoredFrom = shown != null ? shown.gameObject : null;
            }
            // 11-18, an A/B for the rays' wrong normals: {"sourceMeshes": true} puts the source character's own mesh objects on the
            // restored renderers (same path), everything else as restored
            int swappedMeshes = 0;
            if (sourceMeshes && _restoredFrom != null)
            {
                var srcByPath = new Dictionary<string, Renderer>();
                foreach (Renderer r0 in _restoredFrom.GetComponentsInChildren<Renderer>(true))
                    srcByPath[PathOf(r0.transform, _restoredFrom.transform)] = r0;
                foreach (Renderer r1 in nodes[0].GetComponentsInChildren<Renderer>(true))
                    if (srcByPath.TryGetValue(PathOf(r1.transform, nodes[0]), out Renderer r0))
                    {
                        if (r1 is SkinnedMeshRenderer a1 && r0 is SkinnedMeshRenderer a0 && a0.sharedMesh != null)
                        {
                            a1.sharedMesh = a0.sharedMesh;
                            swappedMeshes++;
                        }
                        else if (r1.GetComponent<MeshFilter>() is MeshFilter f1 && r0.GetComponent<MeshFilter>() is MeshFilter f0 && f0.sharedMesh != null)
                        {
                            f1.sharedMesh = f0.sharedMesh;
                            swappedMeshes++;
                        }
                    }
            }
            if (turnOff)
                foreach (ChaControl other in FindObjectsOfType<ChaControl>())
                    if (other != null && other != cha && other.sex == 1)
                    {
                        if (other.gameObject.activeSelf)
                            _turnedOff.Add(other.gameObject);
                        other.gameObject.SetActive(false);
                        turnedOff++;
                    }
            split.Add("turnOff " + (sw.ElapsedMilliseconds - splitAt)); splitAt = sw.ElapsedMilliseconds;
            long tCha = sw.ElapsedMilliseconds;
            if (replay.Count > 0)
                StartCoroutine(ReplayAfterTakeover(replay));
            var result = new Dictionary<string, object>
            {
                { "nodes", nodes.Length }, { "textures", textures.Count }, { "fingerprintsSame", fpSame }, { "asRenderTexture", asRenderTexture }, { "fingerprintsDiffer", fpDiffer },
                { "differ", string.Join("; ", differ.ToArray()) }, { "misses", string.Join("; ", misses.ToArray()) }, { "fromBundle", fromBundle }, { "bundleMisses", bundleMiss },
                { "materialsWithoutShader", noShader }, { "materialsAsInUse", asInUse }, { "toReplay", replay.Count }, { "bridgeRecords", swapsPut }, { "refsApplied", filled }, { "components", compsAdded }, { "cardRead", cardRead }, { "emptyCollections", emptied },
                { "othersTurnedOff", turnedOff }, { "sourceMeshes", swappedMeshes }, { "chaSplit", string.Join(", ", split.ToArray()) },
                { "ms", string.Format(CultureInfo.InvariantCulture, "parse {0}, textures {1} (fingerprints included), meshes {2}, materials {3}, tree {4}, ChaControl {5}, total {6}",
                                      tParse, tTex - tParse, tMesh - tTex, tMat - tMesh, tTree - tMat, tCha - tTree, tCha) },
            };
            Logger.LogInfo("KKSR Stage: restore " + string.Join("; ", result.Select(p => p.Key + " " + p.Value).ToArray()));
            return result;
        }

        // the ChaControl's dictionary / list fields still null after the records (their values are not the hierarchy's, so not
        // recorded): an empty one each, as its own initialisation leaves them before a load
        private static int EmptyCollections(ChaControl cha)
        {
            int n = 0;
            for (Type t = typeof(ChaControl); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(AnyInstance | BindingFlags.DeclaredOnly))
                {
                    Type ft = f.FieldType;
                    if (f.IsLiteral || f.IsInitOnly || !ft.IsGenericType || ft.IsInterface || ft.IsAbstract ||
                        !(typeof(IDictionary).IsAssignableFrom(ft) || typeof(IList).IsAssignableFrom(ft)) || ft.GetConstructor(Type.EmptyTypes) == null)
                        continue;
                    try
                    {
                        if (f.GetValue(cha) == null)
                        {
                            f.SetValue(cha, Activator.CreateInstance(ft));
                            n++;
                        }
                    }
                    catch (Exception)
                    {
                    }
                }
            return n;
        }

        private static int ApplyRefs(object target, Dictionary<string, object> refs, Transform[] nodes)
        {
            int n = 0;
            foreach (KeyValuePair<string, object> r in refs)
            {
                string[] k = r.Key.Split('|');
                Type t = TypeNamed(k[0]);
                FieldInfo f = t?.GetField(k[1], AnyInstance);
                if (f == null)
                    continue;
                try
                {
                    f.SetValue(target, Resolve(r.Value as Dictionary<string, object>, f.FieldType, nodes));
                    n++;
                }
                catch (Exception)
                {
                }
            }
            return n;
        }

        private static object Resolve(Dictionary<string, object> r, Type want, Transform[] nodes)
        {
            if (r == null)
                return null;
            if (r.TryGetValue("value", out object val))
                return want.IsEnum ? Enum.ToObject(want, Convert.ToInt64(val)) : val == null ? null : Convert.ChangeType(val, want, CultureInfo.InvariantCulture);
            if (r.TryGetValue("material", out object rm))
                return _resMaterials != null && I(rm) < _resMaterials.Count ? _resMaterials[I(rm)] : null;
            if (r.TryGetValue("texture", out object rt))
                return _resTextures != null && I(rt) < _resTextures.Count ? _resTextures[I(rt)] : null;
            if (r.TryGetValue("node", out object node))
            {
                GameObject go = nodes[I(node)].gameObject;
                Type t = TypeNamed((string)r["type"]);
                if (t == typeof(GameObject))
                    return go;
                if (t == typeof(Transform))
                    return go.transform;
                return t != null ? go.GetComponent(t) : null;
            }
            if (r.TryGetValue("values", out object vv))
            {
                var vals = (List<object>)vv;
                Type et = want.IsArray ? want.GetElementType() : want.GetGenericArguments()[0];
                object One(object x) => et.IsEnum ? Enum.ToObject(et, Convert.ToInt64(x)) : Convert.ChangeType(x, et, CultureInfo.InvariantCulture);
                if (want.IsArray)
                {
                    Array a = Array.CreateInstance(et, vals.Count);
                    for (int i = 0; i < vals.Count; i++)
                        a.SetValue(One(vals[i]), i);
                    return a;
                }
                var l = (IList)Activator.CreateInstance(want);
                foreach (object x in vals)
                    l.Add(One(x));
                return l;
            }
            if (r.TryGetValue("list", out object lv))
            {
                var items = (List<object>)lv;
                Type et = want.IsArray ? want.GetElementType() : want.GetGenericArguments()[0];
                if (want.IsArray)
                {
                    Array a = Array.CreateInstance(et, items.Count);
                    for (int i = 0; i < items.Count; i++)
                        a.SetValue(Resolve(items[i] as Dictionary<string, object>, et, nodes), i);
                    return a;
                }
                var l = (IList)Activator.CreateInstance(want);
                foreach (object x in items)
                    l.Add(Resolve(x as Dictionary<string, object>, et, nodes));
                return l;
            }
            if (r.TryGetValue("dict", out object dv))
            {
                var d = (IDictionary)Activator.CreateInstance(want);
                Type[] ga = want.GetGenericArguments();
                foreach (List<object> pair in ((List<object>)dv).Cast<List<object>>())
                {
                    object key = ga[0].IsEnum ? Enum.ToObject(ga[0], Convert.ToInt64(pair[0])) : Convert.ChangeType(pair[0], ga[0], CultureInfo.InvariantCulture);
                    d[key] = Resolve(pair[1] as Dictionary<string, object>, ga[1], nodes);
                }
                return d;
            }
            return null;
        }

        private GameObject _restored;
        private readonly List<GameObject> _turnedOff = new List<GameObject>();

        // diagnostic (11-18): the restored character's state now - is it on, how many of its renderers are on and visible
        private Dictionary<string, object> RestoredState()
        {
            if (_restored == null)
                return new Dictionary<string, object> { { "restored", "none" } };
            Renderer[] rs = _restored.GetComponentsInChildren<Renderer>(true);
            ChaControl cha = _restored.GetComponent<ChaControl>();
            bool visibleAll = false;
            try
            {
                visibleAll = cha != null && cha.visibleAll;
            }
            catch (Exception)
            {
            }
            return new Dictionary<string, object>
            {
                { "rootActive", _restored.activeInHierarchy }, { "renderers", rs.Length }, { "enabled", rs.Count(r => r.enabled) },
                { "activeObjects", rs.Count(r => r.gameObject.activeInHierarchy) }, { "visible", rs.Count(r => r.isVisible) },
                { "chaEnabled", cha != null && cha.enabled }, { "visibleAll", visibleAll },
                { "offSelf", string.Join(", ", rs.Where(r => !r.gameObject.activeInHierarchy).SelectMany(r => r.GetComponentsInParent<Transform>(true)).Where(t => !t.gameObject.activeSelf).Select(t => t.name).Distinct().Take(10).ToArray()) },
                { "inactiveParents", string.Join(", ", rs.Where(r => !r.gameObject.activeInHierarchy).Select(r => r.transform.parent != null ? r.transform.parent.name : "-").Distinct().Take(8).ToArray()) },
            };
        }

        // the bridge's takeover record of a material, as captured (UnifiedShading.Swap in its _swaps): the bridge treats the
        // restored material as one it took over (the head's direction on the face's layers, its clean-up, its census)
        private static bool PutSwap(Material m, Shader original, Dictionary<string, object> r, List<Texture> textures, int queue)
        {
            if (original == null || !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) || info.Instance == null)
                return false;
            object unified = info.Instance.GetType().GetField("_unified", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(info.Instance);
            if (unified == null || !(unified.GetType().GetField("_swaps", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(unified) is IDictionary swaps))
                return false;
            Type st = unified.GetType().GetNestedType("Swap", BindingFlags.NonPublic);
            if (st == null)
                return false;
            object swap = Activator.CreateInstance(st, true);
            void Set(string f, object v) => st.GetField(f, AnyInstance)?.SetValue(swap, v);
            Set("Original", original);
            Set("Unified", m.shader);
            Set("Queue", queue);
            Set("Face", r["face"] is bool fb && fb);
            Set("FaceMaskReplaced", r["faceMaskReplaced"] is bool fr && fr);
            int fm = r["faceMask"] != null ? I(r["faceMask"]) : -1;
            Set("FaceMask", fm >= 0 && fm < textures.Count ? textures[fm] : null);
            Set("Cutoff", r["cutoff"] != null ? (float?)F(r["cutoff"]) : null);
            Set("Route", r["route"] as string);
            MethodInfo addedBy = unified.GetType().GetMethod("AddedBy", BindingFlags.Instance | BindingFlags.NonPublic);
            try
            {
                Set("Added", addedBy?.Invoke(unified, new object[] { original, m.shader }));
            }
            catch (Exception)
            {
            }
            swaps[m] = swap;
            return true;
        }

        // each material taken over by the bridge again (its shader now the one it had in use at capture): the captured values
        // (declared properties, the Graphics port's ones at their originals) and the queue in use put back once; 10 s at most
        private System.Collections.IEnumerator ReplayAfterTakeover(List<KeyValuePair<Material, Dictionary<string, object>>> pending)
        {
            float until = Time.unscaledTime + 10f;
            int applied = 0, total = pending.Count;
            while (pending.Count > 0 && Time.unscaledTime < until)
            {
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    Material m = pending[i].Key;
                    Dictionary<string, object> jmat = pending[i].Value;
                    if (m == null)
                    {
                        pending.RemoveAt(i);
                        continue;
                    }
                    if (m.shader == null || m.shader.name != (string)jmat["shaderNow"])
                        continue;
                    foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)jmat["floats"])
                        if (m.HasProperty(p.Key))
                            m.SetFloat(p.Key, F(p.Value));
                    foreach (KeyValuePair<string, object> p in (Dictionary<string, object>)jmat["vectors"])
                        if (m.HasProperty(p.Key))
                        {
                            var v = (List<object>)p.Value;
                            m.SetVector(p.Key, new Vector4(F(v[0]), F(v[1]), F(v[2]), F(v[3])));
                        }
                    m.renderQueue = I(jmat["queueNow"]);
                    applied++;
                    pending.RemoveAt(i);
                }
                yield return null;
            }
            Logger.LogInfo("KKSR Stage: restore replay: " + applied + " of " + total + " materials taken over by the bridge got the values in use" +
                           (pending.Count > 0 ? "; not taken over in 10 s: " + string.Join(", ", pending.Take(8).Select(x => x.Key != null ? x.Key.name + " (" + x.Key.shader?.name + ")" : "-").ToArray()) : ""));
        }

        private static List<Material> _resMaterials;
        private static List<Texture> _resTextures;

        private static Shader FindShader(string name) => Shader.Find(name) ?? Resources.FindObjectsOfTypeAll<Shader>().FirstOrDefault(x => x.name == name);

        // 11-18: AccessTools.TypeByName walks every assembly each call: 2.7 s of the restore's 4.1 s went into the references
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>();

        private static Type TypeNamed(string name)
        {
            if (name == null)
                return null;
            if (!TypeCache.TryGetValue(name, out Type t))
                TypeCache[name] = t = AccessTools.TypeByName(name);
            return t;
        }

        private static int I(object o) => Convert.ToInt32(o, CultureInfo.InvariantCulture);

        private static float F(object o) => Convert.ToSingle(o, CultureInfo.InvariantCulture);

        private static Mesh ReadMesh(string path, string name, bool index32)
        {
            using (var r = new BinaryReader(File.OpenRead(path)))
            {
                var m = new Mesh { name = name, indexFormat = index32 ? UnityEngine.Rendering.IndexFormat.UInt32 : UnityEngine.Rendering.IndexFormat.UInt16 }; // 11-18: as the game had it (the rays read the index buffer by it)
                int n = r.ReadInt32();
                Vector3[] Vec3() { var a = new Vector3[r.ReadInt32()]; for (int i = 0; i < a.Length; i++) a[i] = new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); return a; }
                m.vertices = Vec3();
                Vector3[] normals = Vec3();
                if (normals.Length == n) m.normals = normals;
                var tan = new Vector4[r.ReadInt32()];
                for (int i = 0; i < tan.Length; i++) tan[i] = new Vector4(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
                if (tan.Length == n) m.tangents = tan;
                for (int ch = 0; ch < 4; ch++)
                {
                    var uv = new List<Vector2>(r.ReadInt32());
                    for (int i = 0; i < uv.Capacity; i++) uv.Add(new Vector2(r.ReadSingle(), r.ReadSingle()));
                    if (uv.Count == n) m.SetUVs(ch, uv);
                }
                var col = new Color32[r.ReadInt32()];
                for (int i = 0; i < col.Length; i++) col[i] = new Color32(r.ReadByte(), r.ReadByte(), r.ReadByte(), r.ReadByte());
                if (col.Length == n) m.colors32 = col;
                var bw = new BoneWeight[r.ReadInt32()];
                for (int i = 0; i < bw.Length; i++)
                    bw[i] = new BoneWeight
                    {
                        boneIndex0 = r.ReadInt32(), boneIndex1 = r.ReadInt32(), boneIndex2 = r.ReadInt32(), boneIndex3 = r.ReadInt32(),
                        weight0 = r.ReadSingle(), weight1 = r.ReadSingle(), weight2 = r.ReadSingle(), weight3 = r.ReadSingle(),
                    };
                if (bw.Length == n) m.boneWeights = bw;
                var bp = new Matrix4x4[r.ReadInt32()];
                for (int i = 0; i < bp.Length; i++) { var x = new Matrix4x4(); for (int k = 0; k < 16; k++) x[k] = r.ReadSingle(); bp[i] = x; }
                m.bindposes = bp;
                m.subMeshCount = r.ReadInt32();
                for (int s = 0; s < m.subMeshCount; s++)
                {
                    var tri = new int[r.ReadInt32()];
                    for (int i = 0; i < tri.Length; i++) tri[i] = r.ReadInt32();
                    m.SetTriangles(tri, s, false);
                }
                int shapes = r.ReadInt32();
                for (int s = 0; s < shapes; s++)
                {
                    string sn = r.ReadString();
                    int frames = r.ReadInt32();
                    for (int f = 0; f < frames; f++)
                    {
                        float wgt = r.ReadSingle();
                        Vector3[] dv = Vec3(), dn = Vec3(), dt = Vec3();
                        m.AddBlendShapeFrame(sn, wgt, dv, dn, dt);
                    }
                }
                m.RecalculateBounds();
                return m;
            }
        }
    }

    // a small JSON reader (objects -> Dictionary<string, object>, arrays -> List<object>, numbers -> double, true / false / null)
    internal static class MiniJson
    {
        internal static object Parse(string s)
        {
            int i = 0;
            return Value(s, ref i);
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Skip(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Skip(s, ref i);
                    string k = Str(s, ref i);
                    Skip(s, ref i);
                    i++; // ':'
                    d[k] = Value(s, ref i);
                    Skip(s, ref i);
                    if (s[i++] == '}') return d;
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Skip(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Skip(s, ref i);
                    if (s[i++] == ']') return l;
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            return double.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture);
        }

        private static string Str(string s, ref int i)
        {
            var b = new StringBuilder();
            i++; // '"'
            while (s[i] != '"')
            {
                if (s[i] == '\\')
                {
                    i++;
                    char e = s[i];
                    if (e == 'u') { b.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; }
                    else b.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e == 'r' ? '\r' : e == 'b' ? '\b' : e == 'f' ? '\f' : e);
                }
                else
                    b.Append(s[i]);
                i++;
            }
            i++;
            return b.ToString();
        }
    }
}
