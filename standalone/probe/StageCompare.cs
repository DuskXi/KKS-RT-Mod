// KKSR Stage: the unit cache, way 1 - a diagnostic (2026-11-18). Only on request ({"compareRestored": true}), only in a session,
// after a restore with turnOff. Each renderer of the restored character against the renderer at the same path under the character
// it was captured from (turned off by the restore, still alive): enabled, materials in use (shader, keywords, render queue, every
// shader property: floats, colours / vectors, textures by fingerprint) and the renderer's property block. Lists what differs.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSR.Probe
{
    public sealed partial class StagePlugin
    {
        private GameObject _restoredFrom;
        private Dictionary<Material, Dictionary<string, Vector4>> _restoredSnap;

        // every float / colour / vector of a material as a Vector4 (a float in x), and its queue as "queue"
        private static Dictionary<string, Vector4> Snap(Material m)
        {
            var d = new Dictionary<string, Vector4> { { "queue", new Vector4(m.renderQueue, 0, 0, 0) } };
            Shader sh = m.shader;
            for (int i = 0; i < sh.GetPropertyCount(); i++)
            {
                string n = sh.GetPropertyName(i);
                ShaderPropertyType t = sh.GetPropertyType(i);
                if (t == ShaderPropertyType.Float || t == ShaderPropertyType.Range)
                    d[n] = new Vector4(m.GetFloat(n), 0, 0, 0);
                else if (t == ShaderPropertyType.Color || t == ShaderPropertyType.Vector)
                    d[n] = m.GetVector(n);
            }
            return d;
        }

        // 11-18: the texture drawn at 1/div of its size with its own sampler (mips included): two textures with the same top level
        // but other mips differ here
        private static string SmallPrint(Texture t, int div)
        {
            int w = Math.Max(1, t.width / div), h = Math.Max(1, t.height / div);
            RenderTexture rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            RenderTexture before = RenderTexture.active;
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, true);
            try
            {
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                byte[] b = read.GetRawTextureData();
                ulong x = 14695981039346656037UL;
                for (int i = 0; i < b.Length; i++)
                    x = (x ^ b[i]) * 1099511628211UL;
                return x.ToString("x16").Substring(0, 8);
            }
            finally
            {
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(read);
            }
        }

        private static string PathOf(Transform t, Transform root)
        {
            var parts = new List<string>();
            for (; t != null && t != root; t = t.parent)
                parts.Add(t.name);
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        // 11-18: what of two readable meshes differs (the restore's mesh from its file against the game's)
        private static string MeshDiff(Mesh a, Mesh b)
        {
            var d = new List<string>();
            bool Same<T>(T[] x, T[] y, Func<T, T, bool> eq)
            {
                if (x.Length != y.Length)
                    return false;
                for (int i = 0; i < x.Length; i++)
                    if (!eq(x[i], y[i]))
                        return false;
                return true;
            }
            bool V3(Vector3 x, Vector3 y) => (x - y).sqrMagnitude < 1e-10f;
            bool V4(Vector4 x, Vector4 y) => (x - y).sqrMagnitude < 1e-10f;
            if (!Same(a.vertices, b.vertices, V3)) d.Add("vertices");
            if (!Same(a.normals, b.normals, V3)) d.Add("normals");
            if (!Same(a.tangents, b.tangents, V4)) d.Add("tangents");
            for (int ch = 0; ch < 8; ch++)
            {
                var ua = new List<Vector4>();
                var ub = new List<Vector4>();
                a.GetUVs(ch, ua);
                b.GetUVs(ch, ub);
                if (!Same(ua.ToArray(), ub.ToArray(), V4))
                    d.Add("uv" + ch + " (" + ua.Count + "/" + ub.Count + (ub.Count > 0 && ub.Any(u => Math.Abs(u.z) > 1e-6f || Math.Abs(u.w) > 1e-6f) ? ", the game's has z / w" : "") + ")");
            }
            if (!Same(a.colors, b.colors, (x, y) => ((Vector4)x - (Vector4)y).sqrMagnitude < 1e-8f)) d.Add("colours");
            var wa = a.GetAllBoneWeights();
            var wb = b.GetAllBoneWeights();
            if (wa.Length != wb.Length) d.Add("bone weights " + wa.Length + "/" + wb.Length);
            if (!Same(a.bindposes, b.bindposes, (x, y) => x == y)) d.Add("bind poses");
            if (a.subMeshCount != b.subMeshCount) d.Add("submeshes " + a.subMeshCount + "/" + b.subMeshCount);
            else
                for (int sm = 0; sm < a.subMeshCount; sm++)
                    if (!Same(a.GetTriangles(sm), b.GetTriangles(sm), (x, y) => x == y))
                        d.Add("triangles " + sm);
            if (a.blendShapeCount != b.blendShapeCount) d.Add("blend shapes " + a.blendShapeCount + "/" + b.blendShapeCount);
            else
            {
                int n = a.vertexCount;
                var da = new Vector3[n]; var na = new Vector3[n]; var ta = new Vector3[n];
                var db = new Vector3[n]; var nb = new Vector3[n]; var tb = new Vector3[n];
                int bad = 0;
                for (int i = 0; i < a.blendShapeCount && n == b.vertexCount; i++)
                {
                    if (a.GetBlendShapeFrameCount(i) != b.GetBlendShapeFrameCount(i)) { bad++; continue; }
                    for (int f = 0; f < a.GetBlendShapeFrameCount(i); f++)
                    {
                        a.GetBlendShapeFrameVertices(i, f, da, na, ta);
                        b.GetBlendShapeFrameVertices(i, f, db, nb, tb);
                        if (!Same(da, db, V3) || !Same(na, nb, V3) || !Same(ta, tb, V3) ||
                            Math.Abs(a.GetBlendShapeFrameWeight(i, f) - b.GetBlendShapeFrameWeight(i, f)) > 1e-4f)
                        { bad++; break; }
                    }
                }
                if (bad > 0) d.Add(bad + " blend shapes' frames");
            }
            if (a.indexFormat != b.indexFormat) d.Add("index format " + a.indexFormat + "/" + b.indexFormat);
            return string.Join(", ", d.ToArray());
        }

        private static string Describe(object v, Transform root)
        {
            if (v == null)
                return "null";
            if (v is UnityEngine.Object u)
            {
                if (u == null)
                    return "null (destroyed)";
                Transform t = u is Component c ? c.transform : u is GameObject g ? g.transform : null;
                if (t != null)
                    return (t == root || t.IsChildOf(root) ? "@" + PathOf(t, root) : "outside:" + t.name) + ":" + u.GetType().Name;
                return u.GetType().Name + ":" + u.name;
            }
            if (v is string str)
                return "'" + str + "'";
            if (v is bool || v is Enum || v.GetType().IsPrimitive)
                return Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture);
            if (v is Vector3 || v is Vector4 || v is Quaternion || v is Color)
                return v.ToString();
            if (v is System.Collections.ICollection col)
            {
                if (v is Array arr && arr.Length <= 16)
                {
                    var parts = new List<string>();
                    foreach (object x in arr)
                        parts.Add(Describe(x, root));
                    return "[" + string.Join(",", parts.ToArray()) + "]";
                }
                return "count " + col.Count;
            }
            return v.GetType().Name; // another object: only that it is there
        }

        // 11-18: what the bridge's ray tracing holds of each renderer of a character (its _tracked by renderer id): sent, refused,
        // posed on the GPU, vertices; and the renderer's casting now and the bridge's held value
        private Dictionary<string, object> RtState(GameObject root)
        {
            var o = new Dictionary<string, object>();
            if (root == null || !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) || info.Instance == null)
                return o;
            object plugin = info.Instance;
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var tracked = plugin.GetType().GetField("_tracked", flags)?.GetValue(plugin) as System.Collections.IDictionary;
            var held = plugin.GetType().GetField("_heldCasters", flags)?.GetValue(plugin) as System.Collections.IDictionary;
            var chars = plugin.GetType().GetField("_characters", flags)?.GetValue(plugin) as ChaControl[];
            ChaControl cha = root.GetComponent<ChaControl>();
            o["inCharacters"] = chars != null && cha != null && Array.IndexOf(chars, cha) >= 0;
            var lines = new List<string>();
            int inRays = 0, total = 0;
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!r.gameObject.activeInHierarchy || !r.enabled)
                    continue;
                total++;
                string state = "not tracked";
                if (tracked != null && tracked.Contains(r.GetInstanceID()))
                {
                    object t = tracked[r.GetInstanceID()];
                    Type tt = t.GetType();
                    object F(string n) => tt.GetField(n, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(t);
                    state = "sent " + F("Sent") + " refused " + F("Rejected") + " gpu " + F("Gpu") + " vertices " + F("VertexCount");
                    if (F("Sent") is bool sb && sb)
                        inRays++;
                }
                lines.Add(r.name + ": cast " + r.shadowCastingMode + (held != null && held.Contains(r) ? " (held " + held[r] + ")" : "") + ", " + state);
            }
            o["inRays"] = inRays;
            o["active"] = total;
            o["renderers"] = string.Join(" | ", lines.ToArray());
            return o;
        }

        private static System.Collections.IEnumerator OnAgain(GameObject go)
        {
            for (int i = 0; i < 3; i++)
                yield return null;
            go.SetActive(true);
        }

        private Dictionary<string, object> CompareRestored(List<string> extra = null)
        {
            extra = extra ?? new List<string>();
            // reading names a material never had logs an error each (thousands a compare): Unity's log off meanwhile
            bool logWas = UnityEngine.Debug.unityLogger.logEnabled;
            UnityEngine.Debug.unityLogger.logEnabled = false;
            try
            {
                return CompareRestoredInner(extra);
            }
            finally
            {
                UnityEngine.Debug.unityLogger.logEnabled = logWas;
            }
        }

        private Dictionary<string, object> CompareRestoredInner(List<string> extra)
        {
            if (_restored == null || _restoredFrom == null)
                return new Dictionary<string, object> { { "compare", "nothing restored (or no source kept)" } };
            var theirs = new Dictionary<string, List<Renderer>>();
            foreach (Renderer r in _restoredFrom.GetComponentsInChildren<Renderer>(true))
            {
                string p = PathOf(r.transform, _restoredFrom.transform);
                if (!theirs.TryGetValue(p, out List<Renderer> l))
                    theirs[p] = l = new List<Renderer>();
                l.Add(r);
            }
            var used = new Dictionary<string, int>();
            var diffs = new List<string>();
            int compared = 0, unmatched = 0;
            var fpCache = new Dictionary<Texture, string>();
            string Fp(Texture t)
            {
                if (t == null)
                    return "null";
                if (!fpCache.TryGetValue(t, out string f))
                    fpCache[t] = f = t.width + "x" + t.height + ":" + Fingerprint(t) + " /8:" + SmallPrint(t, 8);
                return f;
            }
            foreach (Renderer mine in _restored.GetComponentsInChildren<Renderer>(true))
            {
                string p = PathOf(mine.transform, _restored.transform);
                used.TryGetValue(p, out int k);
                used[p] = k + 1;
                if (!theirs.TryGetValue(p, out List<Renderer> l) || k >= l.Count)
                {
                    unmatched++;
                    continue;
                }
                Renderer other = l[k];
                compared++;
                var d = new List<string>();
                if (mine.enabled != other.enabled)
                    d.Add("enabled " + mine.enabled + "/" + other.enabled);
                // 11-18: the renderer's own state (what the rays and the shadows take from it)
                if (mine.shadowCastingMode != other.shadowCastingMode)
                    d.Add("cast " + mine.shadowCastingMode + "/" + other.shadowCastingMode);
                if (mine.receiveShadows != other.receiveShadows)
                    d.Add("receive " + mine.receiveShadows + "/" + other.receiveShadows);
                if (mine.gameObject.layer != other.gameObject.layer)
                    d.Add("layer " + mine.gameObject.layer + "/" + other.gameObject.layer);
                if (mine.sortingOrder != other.sortingOrder || mine.rendererPriority != other.rendererPriority)
                    d.Add("order " + mine.sortingOrder + "," + mine.rendererPriority + "/" + other.sortingOrder + "," + other.rendererPriority);
                if (mine is SkinnedMeshRenderer s1 && other is SkinnedMeshRenderer s2)
                {
                    if (s1.updateWhenOffscreen != s2.updateWhenOffscreen || s1.quality != s2.quality)
                        d.Add("skin " + s1.updateWhenOffscreen + "," + s1.quality + "/" + s2.updateWhenOffscreen + "," + s2.quality);
                    if (s1.sharedMesh != null && s2.sharedMesh != null && (s1.sharedMesh.vertexCount != s2.sharedMesh.vertexCount || s1.sharedMesh.isReadable != s2.sharedMesh.isReadable ||
                                                                            s1.sharedMesh.name != s2.sharedMesh.name))
                        d.Add("mesh " + s1.sharedMesh.name + " " + s1.sharedMesh.vertexCount + (s1.sharedMesh.isReadable ? " r" : "") + "/" +
                              s2.sharedMesh.name + " " + s2.sharedMesh.vertexCount + (s2.sharedMesh.isReadable ? " r" : ""));
                    if (s1.sharedMesh != null && s2.sharedMesh != null && s1.sharedMesh.isReadable && s2.sharedMesh.isReadable)
                    {
                        string md = MeshDiff(s1.sharedMesh, s2.sharedMesh);
                        if (md.Length > 0)
                            d.Add("mesh data: " + md);
                    }
                    if ((s1.localBounds.center - s2.localBounds.center).sqrMagnitude > 1e-6f || (s1.localBounds.extents - s2.localBounds.extents).sqrMagnitude > 1e-6f)
                        d.Add("bounds " + s1.localBounds + "/" + s2.localBounds);
                }
                if (mine.gameObject.activeInHierarchy != other.gameObject.activeSelf && mine.gameObject.activeSelf != other.gameObject.activeSelf)
                    d.Add("activeSelf " + mine.gameObject.activeSelf + "/" + other.gameObject.activeSelf);
                Material[] a = mine.sharedMaterials, b = other.sharedMaterials;
                if (a.Length != b.Length)
                    d.Add("materials " + a.Length + "/" + b.Length);
                for (int i = 0; i < Math.Min(a.Length, b.Length); i++)
                {
                    Material x = a[i], y = b[i];
                    if (x == null || y == null)
                    {
                        if ((x == null) != (y == null))
                            d.Add("mat" + i + " null " + (x == null) + "/" + (y == null));
                        continue;
                    }
                    if (x.shader != y.shader)
                        d.Add("mat" + i + " shader " + x.shader.name + "/" + y.shader.name);
                    if (x.renderQueue != y.renderQueue)
                        d.Add("mat" + i + " queue " + x.renderQueue + "/" + y.renderQueue);
                    string ka = string.Join(" ", x.shaderKeywords.OrderBy(s => s).ToArray()), kb = string.Join(" ", y.shaderKeywords.OrderBy(s => s).ToArray());
                    if (ka != kb)
                        d.Add("mat" + i + " keywords [" + ka + "]/[" + kb + "]");
                    Shader sh = x.shader;
                    foreach (string n in extra)
                    {
                        // only where the shader has it as a texture (GetTexture logs an error for every other name)
                        if (!x.HasProperty(n) && !y.HasProperty(n))
                            continue; // a name the shader does not declare: reading it logs a native warning each time
                        Texture xt = x.HasProperty(n) ? x.GetTexture(n) : null, yt = y.HasProperty(n) ? y.GetTexture(n) : null;
                        if ((xt == null) != (yt == null) || xt != null && Fp(xt) != Fp(yt))
                            d.Add("mat" + i + " extra " + n + " tex " + (xt?.name ?? "null") + "/" + (yt?.name ?? "null"));
                        else if (xt == null && (x.GetVector(n) - y.GetVector(n)).sqrMagnitude > 1e-6f)
                            d.Add("mat" + i + " extra " + n + " " + x.GetVector(n) + "/" + y.GetVector(n));
                    }
                    for (int pi = 0; pi < sh.GetPropertyCount(); pi++)
                    {
                        string n = sh.GetPropertyName(pi);
                        if (!y.HasProperty(n))
                            continue;
                        switch (sh.GetPropertyType(pi))
                        {
                            case ShaderPropertyType.Float:
                            case ShaderPropertyType.Range:
                                if (Math.Abs(x.GetFloat(n) - y.GetFloat(n)) > 1e-4f)
                                    d.Add("mat" + i + " " + n + " " + x.GetFloat(n).ToString("0.###", CultureInfo.InvariantCulture) + "/" + y.GetFloat(n).ToString("0.###", CultureInfo.InvariantCulture));
                                break;
                            case ShaderPropertyType.Color:
                            case ShaderPropertyType.Vector:
                                if ((x.GetVector(n) - y.GetVector(n)).sqrMagnitude > 1e-8f)
                                    d.Add("mat" + i + " " + n + " " + x.GetVector(n) + "/" + y.GetVector(n));
                                break;
                            case ShaderPropertyType.Texture:
                                string fa = Fp(x.GetTexture(n)), fb = Fp(y.GetTexture(n));
                                if (fa != fb)
                                    d.Add("mat" + i + " " + n + " tex " + (x.GetTexture(n)?.name ?? "null") + " " + fa + " / " + (y.GetTexture(n)?.name ?? "null") + " " + fb);
                                if (x.GetTextureScale(n) != y.GetTextureScale(n) || x.GetTextureOffset(n) != y.GetTextureOffset(n))
                                    d.Add("mat" + i + " " + n + " st " + x.GetTextureScale(n) + x.GetTextureOffset(n) + "/" + y.GetTextureScale(n) + y.GetTextureOffset(n));
                                break;
                        }
                    }
                }
                // what changed on the restored materials after the restore (someone else wrote them), and whether the renderer
                // still has the restored materials at all
                foreach (Material x in a)
                {
                    if (x == null)
                        continue;
                    if (_restoredSnap == null || !_restoredSnap.TryGetValue(x, out Dictionary<string, Vector4> was))
                    {
                        d.Add("material '" + x.name + "' not one the restore made");
                        continue;
                    }
                    Dictionary<string, Vector4> nowSnap = Snap(x);
                    var changed = nowSnap.Where(kv => was.TryGetValue(kv.Key, out Vector4 w) && (w - kv.Value).sqrMagnitude > 1e-8f)
                                         .Select(kv => kv.Key + " " + was[kv.Key] + "->" + kv.Value).ToArray();
                    if (changed.Length > 0)
                        d.Add("changed after restore: " + string.Join(", ", changed.Take(6).ToArray()));
                }
                if (mine is SkinnedMeshRenderer sm && other is SkinnedMeshRenderer so && sm.sharedMesh != null && so.sharedMesh != null)
                {
                    var bs = new List<string>();
                    for (int bi = 0; bi < Math.Min(sm.sharedMesh.blendShapeCount, so.sharedMesh.blendShapeCount); bi++)
                        if (Math.Abs(sm.GetBlendShapeWeight(bi) - so.GetBlendShapeWeight(bi)) > 0.5f)
                            bs.Add(sm.sharedMesh.GetBlendShapeName(bi) + " " + sm.GetBlendShapeWeight(bi).ToString("0") + "/" + so.GetBlendShapeWeight(bi).ToString("0"));
                    if (bs.Count > 0)
                        d.Add("blend shapes (" + bs.Count + "): " + string.Join(", ", bs.Take(8).ToArray()));
                }
                bool ba = mine.HasPropertyBlock(), bb = other.HasPropertyBlock();
                if (ba != bb)
                    d.Add("propertyBlock " + ba + "/" + bb);
                // 11-18: the blocks' values, by the names of the materials' shader properties
                if (ba || bb)
                {
                    var pa = new MaterialPropertyBlock();
                    var pb = new MaterialPropertyBlock();
                    mine.GetPropertyBlock(pa);
                    other.GetPropertyBlock(pb);
                    var names = new HashSet<string>(extra.Select(n => n + "|" + (int)ShaderPropertyType.Vector));
                    foreach (string n in extra)
                        names.Add(n + "|" + (int)ShaderPropertyType.Texture);
                    foreach (Material x in a.Concat(b))
                        if (x != null && x.shader != null)
                            for (int pi = 0; pi < x.shader.GetPropertyCount(); pi++)
                                names.Add(x.shader.GetPropertyName(pi) + "|" + (int)x.shader.GetPropertyType(pi));
                    var bd = new List<string>();
                    foreach (string nt in names)
                    {
                        string n = nt.Split('|')[0];
                        var type = (ShaderPropertyType)int.Parse(nt.Split('|')[1]);
                        if (type == ShaderPropertyType.Texture)
                        {
                            Texture ta = pa.GetTexture(n), tb = pb.GetTexture(n);
                            if ((ta == null) != (tb == null) || ta != null && Fp(ta) != Fp(tb))
                                bd.Add(n + " tex " + (ta?.name ?? "null") + "/" + (tb?.name ?? "null"));
                        }
                        else if ((pa.GetVector(n) - pb.GetVector(n)).sqrMagnitude > 1e-6f)
                            bd.Add(n + " " + pa.GetVector(n) + "/" + pb.GetVector(n));
                    }
                    if (bd.Count > 0)
                        d.Add("block (" + bd.Count + "): " + string.Join(", ", bd.Take(8).ToArray()));
                }
                if (d.Count > 0)
                    diffs.Add(p + ": " + string.Join("; ", d.ToArray()));
            }
            // 11-18: the ChaControl's own fields, the restored one's against the source's: a reference by its path under the
            // character (or its name when outside), a plain value by value, a collection by its count
            var chaDiffs = new List<string>();
            ChaControl mineCha = _restored.GetComponent<ChaControl>(), theirCha = _restoredFrom.GetComponent<ChaControl>();
            if (mineCha != null && theirCha != null)
                for (Type t = typeof(ChaControl); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    foreach (System.Reflection.FieldInfo f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                                          System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                    {
                        string a1, b1;
                        try
                        {
                            a1 = Describe(f.GetValue(mineCha), _restored.transform);
                            b1 = Describe(f.GetValue(theirCha), _restoredFrom.transform);
                        }
                        catch (Exception)
                        {
                            continue;
                        }
                        if (a1 != b1)
                            chaDiffs.Add(f.Name + " " + a1 + " / " + b1);
                    }
            Logger.LogInfo("KKSR Stage: compare restored, the ChaControl: " + chaDiffs.Count + " fields differ\n  " + string.Join("\n  ", chaDiffs.ToArray()));
            Logger.LogInfo("KKSR Stage: compare restored: " + compared + " renderers compared, " + unmatched + " unmatched, " + diffs.Count + " differ\n  " +
                           string.Join("\n  ", diffs.ToArray()));
            return new Dictionary<string, object>
            {
                { "compared", compared }, { "unmatched", unmatched }, { "differ", diffs.Count }, { "chaFieldsDiffer", chaDiffs.Count },
                { "chaDetails", string.Join(" || ", chaDiffs.Take(60).ToArray()) }, { "details", string.Join(" || ", diffs.Take(40).ToArray()) },
            };
        }
    }
}
