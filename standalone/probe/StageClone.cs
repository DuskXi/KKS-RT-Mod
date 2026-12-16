// KKSR Stage: the unit cache's feasibility test (2026-11-17, choice 1; docs/standalone/进度.md "方案 A"). Only on
// request ({"clone": true}), only in a session. The first female is rebuilt the way a character restored from our cache would be
// - plain GameObjects with her names, layers and current (held) pose, her skinned and plain renderers sharing her meshes and
// materials, her hair and accessory components copied - and a ChaControl added to the new root (AddComponent: not loaded by
// the game, not registered with Manager.Character), its fields filled by reflection from hers: a reference into her hierarchy
// becomes the rebuilt object at the same path, anything else (her card data, textures, materials) is taken as it is; then
// visibleAll on and the reference info built on the new hierarchy. Her own object is turned off. What the bridge then renders
// is compared with her picture before; every exception in the log is listed by the test script.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KKSR.Probe
{
    public sealed partial class StagePlugin
    {
        private const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        private static readonly string[] CopiedComponents = { "ChaCustomHairComponent", "ChaAccessoryComponent", "ChaClothesComponent" };

        private static Transform _cloneRoot; // the original's root while its fields are copied
        private ChaControl _cloneOriginal;
        private GameObject _clone;

        private Dictionary<string, object> CloneCharacter()
        {
            ChaControl src = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.objBody != null).OrderByDescending(c => c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).FirstOrDefault()
                             ?? throw new InvalidOperationException("no female with a body");
            // 11-18: the shown one (the save brings a hidden heroine of the same kind: the first by name was her, and every
            // earlier clone / restore test rebuilt that hidden one - its pictures compared the untouched shown character)
            Logger.LogInfo("KKSR Stage: clone source " + src.name + " (body shown " + src.objBody.activeInHierarchy + ", visibleAll " + src.visibleAll + ")");
            var map = new Dictionary<UnityEngine.Object, UnityEngine.Object>();
            _cloneRoot = src.transform;
            int renderers = 0, comps = 0;
            GameObject root = CopyTree(src.transform, null, map, ref renderers);
            // the skinned renderers' bones and root bones, mapped now that every transform has its copy
            foreach (SkinnedMeshRenderer s in src.GetComponentsInChildren<SkinnedMeshRenderer>(true))
            {
                if (!map.TryGetValue(s, out UnityEngine.Object o) || !(o is SkinnedMeshRenderer d))
                    continue;
                d.bones = s.bones.Select(b => b != null && map.TryGetValue(b, out UnityEngine.Object m) ? (Transform)m : null).ToArray();
                d.rootBone = s.rootBone != null && map.TryGetValue(s.rootBone, out UnityEngine.Object r) ? (Transform)r : null;
            }
            // hair / accessory / clothes components: added on the copies, fields mapped
            foreach (MonoBehaviour m in src.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (m == null || !CopiedComponents.Contains(m.GetType().Name) || !map.TryGetValue(m.gameObject, out UnityEngine.Object go))
                    continue;
                Component copy = ((GameObject)go).AddComponent(m.GetType());
                map[m] = copy;
                comps++;
            }
            foreach (MonoBehaviour m in src.GetComponentsInChildren<MonoBehaviour>(true))
                if (m != null && map.TryGetValue(m, out UnityEngine.Object copy) && copy is MonoBehaviour cm && cm.GetType() == m.GetType())
                    CopyFields(m, cm, m.GetType(), map);
            // the ChaControl: added (Awake runs on empty fields), then filled from hers through every base class
            ChaControl cha = root.AddComponent<ChaControl>();
            map[src] = cha;
            int filled = 0;
            for (Type t = typeof(ChaControl); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                filled += CopyFields(src, cha, t, map);
            typeof(ChaInfo).GetProperty("visibleAll", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.SetValue(cha, true, null);
            var refs = new List<string> { "dictRefObj mapped with the other fields (CreateReferenceInfo not called: its flags unknown)" };
            _cloneOriginal = src;
            _clone = root;
            src.gameObject.SetActive(false);
            Logger.LogInfo("KKSR Stage: clone of " + src.name + ": " + map.Count + " objects mapped, " + renderers + " renderers, " + comps + " components, " +
                           filled + " ChaControl fields filled; reference info " + string.Join(", ", refs.ToArray()) + "; the original turned off");
            return new Dictionary<string, object>
            {
                { "original", src.name }, { "mapped", map.Count }, { "renderers", renderers }, { "components", comps }, { "fields", filled },
                { "references", string.Join(", ", refs.ToArray()) },
            };
        }

        // 2026-11-18 (choice a, the cache's first piece: read only): what a character's cache entry would hold - its meshes
        // (readable or not, vertices, bytes), the textures its materials use by kind (a readable Texture2D: its bytes can be
        // stored; a render texture: read back; a Texture2D without CPU data: only its source can be stored, e.g. a bundle asset),
        // and its materials (taken over by the bridge or not)
        private Dictionary<string, object> Inventory()
        {
            ChaControl src = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.objBody != null).OrderByDescending(c => c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).FirstOrDefault()
                             ?? throw new InvalidOperationException("no female with a body");
            var meshes = new HashSet<Mesh>();
            var materials = new HashSet<Material>();
            foreach (Renderer r in src.GetComponentsInChildren<Renderer>(true))
            {
                if (r is SkinnedMeshRenderer s && s.sharedMesh != null)
                    meshes.Add(s.sharedMesh);
                else if (r.GetComponent<MeshFilter>() is MeshFilter f && f.sharedMesh != null)
                    meshes.Add(f.sharedMesh);
                foreach (Material m in r.sharedMaterials)
                    if (m != null)
                        materials.Add(m);
            }
            var textures = new HashSet<Texture>();
            foreach (Material m in materials)
            {
                if (m.shader == null)
                    continue;
                foreach (string p in m.GetTexturePropertyNames())
                    try
                    {
                        if (m.GetTexture(p) is Texture t && t != null)
                            textures.Add(t);
                    }
                    catch (Exception)
                    {
                    }
            }
            long meshBytes = 0, readableTex = 0, rtTex = 0, gpuOnlyTex = 0;
            int readableN = 0, rtN = 0, gpuOnlyN = 0, unreadableMeshes = 0, verts = 0;
            var gpuOnlyFormats = new Dictionary<string, int>();
            var prov = new Dictionary<string, int>(); // the GPU-only ones by where they came from (way 1)
            foreach (Mesh m in meshes)
            {
                if (!m.isReadable)
                {
                    unreadableMeshes++;
                    Count(prov, m);
                    continue;
                }
                verts += m.vertexCount;
                meshBytes += (long)m.vertexCount * (12 + 12 + 16 + 8 + 16 + 16) + (long)m.triangles.Length * 4 + (long)m.blendShapeCount * m.vertexCount * 36;
            }
            foreach (Texture t in textures)
            {
                long bytes = UnityEngine.Profiling.Profiler.GetRuntimeMemorySizeLong(t);
                if (t is RenderTexture)
                {
                    rtN++;
                    rtTex += bytes;
                }
                else if (t is Texture2D t2 && t2.isReadable)
                {
                    readableN++;
                    readableTex += bytes;
                }
                else
                {
                    gpuOnlyN++;
                    gpuOnlyTex += bytes;
                    string k = t is Texture2D g ? g.format.ToString() : t.GetType().Name;
                    gpuOnlyFormats[k] = gpuOnlyFormats.TryGetValue(k, out int c) ? c + 1 : 1;
                    Count(prov, t);
                }
            }
            int swapped = materials.Count(m => m.shader != null && m.shader.name.StartsWith("KKSUnified", StringComparison.Ordinal)); // taken over: on our shaders
            double mb = 1.0 / (1024 * 1024);
            var result = new Dictionary<string, object>
            {
                { "character", src.name }, { "meshes", meshes.Count }, { "unreadableMeshes", unreadableMeshes }, { "vertices", verts },
                { "meshMB", Math.Round(meshBytes * mb, 1) }, { "materials", materials.Count }, { "takenOverByBridge", swapped },
                { "textures", textures.Count }, { "readableTexture2D", readableN }, { "readableMB", Math.Round(readableTex * mb, 1) },
                { "renderTextures", rtN }, { "renderTextureMB", Math.Round(rtTex * mb, 1) }, { "gpuOnlyTextures", gpuOnlyN },
                { "gpuOnlyMB", Math.Round(gpuOnlyTex * mb, 1) },
                { "gpuOnlySources", string.Join(", ", prov.OrderByDescending(p => p.Value).Select(p => p.Value + " x " + p.Key).ToArray()) },
                { "gpuOnlyFormats", string.Join(", ", gpuOnlyFormats.OrderByDescending(p => p.Value).Select(p => p.Value + " x " + p.Key).ToArray()) },
            };
            Logger.LogInfo("KKSR Stage: inventory " + string.Join("; ", result.Select(p => p.Key + " " + p.Value).ToArray()));
            return result;
        }

        // a GPU-only asset's source kind: loaded by its own name from a bundle, inside something a bundle handed out, or unknown
        private static void Count(Dictionary<string, int> prov, UnityEngine.Object o)
        {
            string how;
            lock (TextureLedger.Gate)
                how = TextureLedger.Provenance.TryGetValue(o.GetInstanceID(), out string v) ? (v.EndsWith("|self") ? (v.StartsWith("async|") ? "self (async, bundle unknown)" : "self") : "inside a bundle asset") : "unknown";
            string kind = (o is Mesh ? "mesh " : "texture ") + how;
            prov[kind] = prov.TryGetValue(kind, out int n) ? n + 1 : 1;
        }

        private static GameObject CopyTree(Transform from, Transform parent, Dictionary<UnityEngine.Object, UnityEngine.Object> map, ref int renderers)
        {
            var go = new GameObject(from.name) { layer = from.gameObject.layer };
            go.SetActive(false);
            Transform t = go.transform;
            t.SetParent(parent, false);
            if (parent == null)
                t.SetPositionAndRotation(from.position, from.rotation);
            else
            {
                t.localPosition = from.localPosition;
                t.localRotation = from.localRotation;
            }
            t.localScale = from.localScale;
            map[from] = t;
            map[from.gameObject] = go;
            if (from.GetComponent<SkinnedMeshRenderer>() is SkinnedMeshRenderer s)
            {
                var d = go.AddComponent<SkinnedMeshRenderer>();
                d.sharedMesh = s.sharedMesh;
                d.sharedMaterials = s.sharedMaterials;
                d.localBounds = s.localBounds;
                d.updateWhenOffscreen = s.updateWhenOffscreen;
                d.quality = s.quality;
                d.shadowCastingMode = s.shadowCastingMode;
                d.receiveShadows = s.receiveShadows;
                d.enabled = s.enabled;
                if (s.sharedMesh != null)
                    for (int i = 0; i < s.sharedMesh.blendShapeCount; i++)
                        d.SetBlendShapeWeight(i, s.GetBlendShapeWeight(i));
                map[s] = d;
                renderers++;
            }
            else if (from.GetComponent<MeshRenderer>() is MeshRenderer r)
            {
                var f = from.GetComponent<MeshFilter>();
                if (f != null)
                {
                    var df = go.AddComponent<MeshFilter>();
                    df.sharedMesh = f.sharedMesh;
                    map[f] = df;
                }
                var dr = go.AddComponent<MeshRenderer>();
                dr.sharedMaterials = r.sharedMaterials;
                dr.shadowCastingMode = r.shadowCastingMode;
                dr.receiveShadows = r.receiveShadows;
                dr.enabled = r.enabled;
                map[r] = dr;
                renderers++;
            }
            foreach (Transform child in from)
                CopyTree(child, t, map, ref renderers);
            go.SetActive(from.gameObject.activeSelf);
            return go;
        }

        // one type's own fields: a reference into the copied hierarchy becomes its copy; arrays and lists of such, element-wise; a
        // dictionary's values likewise; anything else as it is. Returns how many fields were set.
        private static int CopyFields(object from, object to, Type type, Dictionary<UnityEngine.Object, UnityEngine.Object> map)
        {
            int n = 0;
            foreach (FieldInfo f in type.GetFields(AnyInstance))
            {
                if (f.IsLiteral)
                    continue;
                object v;
                try
                {
                    v = f.GetValue(from);
                    f.SetValue(to, MapValue(v, map));
                    n++;
                }
                catch (Exception)
                {
                }
            }
            return n;
        }

        private static object MapValue(object v, Dictionary<UnityEngine.Object, UnityEngine.Object> map)
        {
            if (v == null)
                return null;
            if (v is UnityEngine.Object u)
            {
                if (u != null && map.TryGetValue(u, out UnityEngine.Object m))
                    return m;
                // a part of her hierarchy with no copy (her animator, a collider ...): none, never her own (turned off)
                Transform at = u is Component c ? c.transform : u is GameObject g ? g.transform : null;
                return at != null && _cloneRoot != null && at.IsChildOf(_cloneRoot) ? null : v;
            }
            if (v is Array a && typeof(UnityEngine.Object).IsAssignableFrom(a.GetType().GetElementType()))
            {
                Array copy = Array.CreateInstance(a.GetType().GetElementType(), a.Length);
                for (int i = 0; i < a.Length; i++)
                    copy.SetValue(MapValue(a.GetValue(i), map), i);
                return copy;
            }
            Type vt = v.GetType();
            if (vt.IsGenericType && v is IList list && vt.GetGenericArguments().Length == 1 && typeof(UnityEngine.Object).IsAssignableFrom(vt.GetGenericArguments()[0]))
            {
                var copy = (IList)Activator.CreateInstance(vt);
                foreach (object o in list)
                    copy.Add(MapValue(o, map));
                return copy;
            }
            if (vt.IsGenericType && v is IDictionary dict && vt.GetGenericArguments().Length == 2 && typeof(UnityEngine.Object).IsAssignableFrom(vt.GetGenericArguments()[1]))
            {
                var copy = (IDictionary)Activator.CreateInstance(vt);
                foreach (DictionaryEntry e in dict)
                    copy[e.Key] = MapValue(e.Value, map);
                return copy;
            }
            return v;
        }
    }
}
