// KKS RT Bridge, the skin line (2026-11-04): the scene as it stands now, for the liquid line's offline simulation. The plan: export
// the scene's models, their uv and PBR values (no textures) and hand them to the liquid line, which first reproduces real semen on
// them in its own simulation and renders, before Unity takes part.
//
// [Skin] Export the scene for the liquid line: set it on (the render bot: set=Skin|Export the scene for the liquid line|true) and
// the next frame, before culling (the H scene's bones at their final pose: KKS H bones read in Update are the pre-animation pose),
// writes UserData\kks_rt\scene_export_<time>\, then turns itself off:
//   scene.json  the meshes (renderer, owner, kind), their materials (shader, the rule packs' class, wetting profile, roughness,
//               metallic, index; base colour: the main texture's mean over the mesh's own uvs times _Color, as stored and
//               linear), the heroine's bones, the lights, the camera; each mesh's place in scene.bin
//   scene.bin   per mesh in order: positions (float32 x3, world: the game's left-handed metres, y up), normals (float32 x3),
//               uv0 (float32 x2), colours (uint8 x4: the main texture times _Color at the vertex's uv, as stored), then per submesh
//               its triangles (uint32 x3, the game's winding: clockwise seen from the front, as the bridge hands them to the rays
//               and the liquid)
// The heroine: the first female with a body; her renderers that are on (her clothes as the scene has them). The room: renderers of
// no character whose bounds come within RoomMargin of hers (the floor, the futon). No other character (the heroine alone).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class SceneExport
    {
        internal static ConfigEntry<bool> Export;
        private static ManualLogSource _log;
        // the room's renderers taken: their bounds within this of the heroine's (m)
        private const float RoomMargin = 0.6f;
        // the main texture read back at this size to sample its colour at the vertices' uvs
        private const int ReadSize = 512;
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        internal static void Init(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            Export = config.Bind(SkinScattering.Section, "Export the scene for the liquid line", false,
                "Once (it turns itself off): the heroine as posed now (her meshes baked, her clothes as the scene has them), the room " +
                "round her, their materials (base colour, roughness, class, wetting profile), her bones, the lights and the camera, to " +
                "UserData/kks_rt/scene_export_<time> (scene.json, scene.bin): the liquid line's offline simulation of the scene.");
        }

        // from the skin's frame (before culling, the bones posed)
        internal static void Frame(ChaControl[] characters, Camera camera)
        {
            if (Export == null || !Export.Value)
                return;
            Export.Value = false;
            try
            {
                Write(characters, camera);
            }
            catch (Exception e)
            {
                _log?.LogError("Scene export failed: " + e);
            }
        }

        private sealed class Part
        {
            internal Renderer Renderer;
            internal string Owner; // heroine, room
            internal Vector3[] Positions, Normals;
            internal Vector2[] Uvs;
            internal Color32[] Colours;
            internal List<int[]> Triangles = new List<int[]>();
            internal List<int> MaterialIndex = new List<int>();
        }

        private static void Write(ChaControl[] characters, Camera camera)
        {
            ChaControl heroine = null;
            if (characters != null)
                foreach (ChaControl c in characters)
                    if (c != null && c.sex == 1 && c.objBody != null && c.objBody.activeInHierarchy)
                    {
                        heroine = c;
                        break;
                    }
            if (heroine == null)
            {
                _log?.LogWarning("Scene export: no heroine in the scene");
                return;
            }
            var others = new HashSet<Transform>();
            foreach (ChaControl c in characters)
                if (c != null && c != heroine)
                    others.Add(c.transform);

            _skipped.Clear();
            var parts = new List<Part>();
            var materials = new List<Material>();
            var materialIds = new Dictionary<Material, int>();
            Bounds her = new Bounds();
            bool any = false;
            foreach (Renderer r in heroine.GetComponentsInChildren<Renderer>(false))
            {
                Part p = Bake(r, "heroine", materials, materialIds);
                if (p == null)
                    continue;
                parts.Add(p);
                if (any)
                    her.Encapsulate(r.bounds);
                else
                {
                    her = r.bounds;
                    any = true;
                }
            }
            if (!any)
            {
                _log?.LogWarning("Scene export: the heroine has no renderer on");
                return;
            }
            Bounds near = her;
            near.Expand(2f * RoomMargin);
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                if (r == null || r.transform.IsChildOf(heroine.transform) || !near.Intersects(r.bounds) || UnderAny(r.transform, others))
                    continue;
                Part p = Bake(r, "room", materials, materialIds);
                if (p != null)
                    parts.Add(p);
            }

            string folder = Path.Combine(Path.Combine(Path.Combine(BepInEx.Paths.GameRootPath, "UserData"), "kks_rt"),
                                         "scene_export_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv));
            Directory.CreateDirectory(folder);
            var json = new StringBuilder();
            json.Append("{\n  \"format\": \"kks_rt scene export 1\",\n");
            json.Append("  \"space\": \"Unity world: left-handed, metres, y up; triangles clockwise seen from the front\",\n");
            json.Append("  \"heroine\": {\"name\": ").Append(Str(heroine.fileParam != null ? heroine.fileParam.fullname : heroine.name))
                .Append(", \"card\": ").Append(Str(heroine.chaFile != null ? heroine.chaFile.charaFileName : ""))
                .Append(", \"root\": ").Append(Vec(heroine.transform.position)).Append(", \"rootRotation\": ").Append(Quat(heroine.transform.rotation))
                .Append(", \"bounds\": {\"min\": ").Append(Vec(her.min)).Append(", \"max\": ").Append(Vec(her.max)).Append("}},\n");
            long offset = 0;
            using (var bin = new BinaryWriter(File.Create(Path.Combine(folder, "scene.bin"))))
            {
                json.Append("  \"meshes\": [\n");
                for (int k = 0; k < parts.Count; k++)
                {
                    Part p = parts[k];
                    int n = p.Positions.Length;
                    json.Append("    {\"name\": ").Append(Str(p.Renderer.name)).Append(", \"path\": ").Append(Str(PathOf(p.Renderer.transform)))
                        .Append(", \"owner\": ").Append(Str(p.Owner)).Append(", \"skinned\": ").Append(p.Renderer is SkinnedMeshRenderer ? "true" : "false")
                        .Append(", \"vertices\": ").Append(n.ToString(Inv)).Append(", \"offset\": ").Append(offset.ToString(Inv)).Append(", \"submeshes\": [");
                    foreach (Vector3 v in p.Positions) { bin.Write(v.x); bin.Write(v.y); bin.Write(v.z); }
                    foreach (Vector3 v in p.Normals) { bin.Write(v.x); bin.Write(v.y); bin.Write(v.z); }
                    foreach (Vector2 v in p.Uvs) { bin.Write(v.x); bin.Write(v.y); }
                    foreach (Color32 c in p.Colours) { bin.Write(c.r); bin.Write(c.g); bin.Write(c.b); bin.Write(c.a); }
                    offset += n * (12L + 12L + 8L + 4L);
                    for (int s = 0; s < p.Triangles.Count; s++)
                    {
                        int[] t = p.Triangles[s];
                        json.Append(s > 0 ? ", " : "").Append("{\"material\": ").Append(p.MaterialIndex[s].ToString(Inv))
                            .Append(", \"triangles\": ").Append((t.Length / 3).ToString(Inv)).Append(", \"offset\": ").Append(offset.ToString(Inv)).Append("}");
                        foreach (int i in t)
                            bin.Write((uint)i);
                        offset += t.Length * 4L;
                    }
                    json.Append("]}").Append(k + 1 < parts.Count ? ",\n" : "\n");
                }
                json.Append("  ],\n");
            }
            json.Append("  \"materials\": [\n");
            for (int m = 0; m < materials.Count; m++)
                json.Append("    ").Append(MaterialJson(materials[m], parts, m)).Append(m + 1 < materials.Count ? ",\n" : "\n");
            json.Append("  ],\n");
            json.Append("  \"bones\": [\n");
            var bones = new List<Transform>();
            foreach (Transform t in heroine.GetComponentsInChildren<Transform>(true))
                if (t.name.StartsWith("cf_", StringComparison.Ordinal))
                    bones.Add(t);
            for (int b = 0; b < bones.Count; b++)
                json.Append("    {\"name\": ").Append(Str(bones[b].name)).Append(", \"parent\": ").Append(Str(bones[b].parent != null ? bones[b].parent.name : ""))
                    .Append(", \"position\": ").Append(Vec(bones[b].position)).Append(", \"rotation\": ").Append(Quat(bones[b].rotation))
                    .Append(", \"forward\": ").Append(Vec(bones[b].forward)).Append(", \"up\": ").Append(Vec(bones[b].up)).Append("}")
                    .Append(b + 1 < bones.Count ? ",\n" : "\n");
            json.Append("  ],\n");
            json.Append("  \"lights\": [\n");
            Light[] lights = UnityEngine.Object.FindObjectsOfType<Light>();
            var on = new List<Light>();
            foreach (Light l in lights)
                if (l != null && l.enabled && l.gameObject.activeInHierarchy)
                    on.Add(l);
            for (int i = 0; i < on.Count; i++)
            {
                Light l = on[i];
                json.Append("    {\"name\": ").Append(Str(l.name)).Append(", \"type\": ").Append(Str(l.type.ToString()))
                    .Append(", \"position\": ").Append(Vec(l.transform.position)).Append(", \"direction\": ").Append(Vec(l.transform.forward))
                    .Append(", \"colour\": ").Append(Vec(new Vector3(l.color.r, l.color.g, l.color.b))).Append(", \"intensity\": ").Append(Num(l.intensity))
                    .Append(", \"range\": ").Append(Num(l.range)).Append(", \"spotAngle\": ").Append(Num(l.spotAngle))
                    .Append(", \"shadows\": ").Append(Str(l.shadows.ToString())).Append("}").Append(i + 1 < on.Count ? ",\n" : "\n");
            }
            json.Append("  ],\n");
            if (camera != null)
                json.Append("  \"camera\": {\"position\": ").Append(Vec(camera.transform.position)).Append(", \"rotation\": ").Append(Quat(camera.transform.rotation))
                    .Append(", \"forward\": ").Append(Vec(camera.transform.forward)).Append(", \"fov\": ").Append(Num(camera.fieldOfView))
                    .Append(", \"near\": ").Append(Num(camera.nearClipPlane)).Append(", \"far\": ").Append(Num(camera.farClipPlane)).Append("},\n");
            json.Append("  \"skipped\": [").Append(string.Join(", ", _skipped.ToArray())).Append("],\n");
            json.Append("  \"binaryBytes\": ").Append(offset.ToString(Inv)).Append("\n}\n");
            File.WriteAllText(Path.Combine(folder, "scene.json"), json.ToString(), new UTF8Encoding(false));
            int triangles = 0;
            foreach (Part p in parts)
                foreach (int[] t in p.Triangles)
                    triangles += t.Length / 3;
            _log?.LogInfo("Scene export: " + parts.Count + " meshes, " + triangles + " triangles, " + materials.Count + " materials, " + bones.Count +
                          " bones -> " + folder);
        }

        private static bool UnderAny(Transform t, HashSet<Transform> roots)
        {
            for (Transform x = t; x != null; x = x.parent)
                if (roots.Contains(x))
                    return true;
            return false;
        }

        // a renderer's mesh as posed now, in world space, with its submeshes' triangles and each one's material
        private static Part Bake(Renderer r, string owner, List<Material> materials, Dictionary<Material, int> ids)
        {
            if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                return null;
            // a shadow caster (the body's o_shadowcaster: a coarser copy inside it, drawn into the shadow map only) and the game's
            // config scene's shader samples are not things the liquid meets
            if (r.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly)
                return null;
            if (PathOf(r.transform).IndexOf("ConfigScene", StringComparison.Ordinal) >= 0)
                return null;
            Mesh mesh = null;
            bool baked = false;
            if (r is SkinnedMeshRenderer skinned)
            {
                if (skinned.sharedMesh == null)
                    return null;
                mesh = new Mesh();
                skinned.BakeMesh(mesh);
                baked = true;
            }
            else if (r is MeshRenderer)
            {
                // a static batch's combined mesh, or a mesh without its data on the CPU: reading its vertices crashed the game
                // (Mesh.get_vertices, native; the missionary scene's room, 2026-11-04): left out, its box noted
                if (r.isPartOfStaticBatch)
                {
                    Skip(r, "static batch");
                    return null;
                }
                MeshFilter filter = r.GetComponent<MeshFilter>();
                mesh = filter != null ? filter.sharedMesh : null;
                if (mesh != null && !mesh.isReadable)
                {
                    Skip(r, "not readable");
                    return null;
                }
            }
            if (mesh == null)
                return null;
            try
            {
                Vector3[] vertices = mesh.vertices;
                if (vertices.Length == 0)
                    return null;
                Transform t = r.transform;
                Matrix4x4 scaled = t.localToWorldMatrix, unscaled = Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
                // BakeMesh applies the scale in some Unity versions, not in others: whichever matches the renderer's bounds
                Matrix4x4 m = baked && BoundsMiss(vertices, unscaled, r.bounds) < BoundsMiss(vertices, scaled, r.bounds) ? unscaled : scaled;
                Matrix4x4 nm = m.inverse.transpose;
                var p = new Part { Renderer = r, Owner = owner, Positions = new Vector3[vertices.Length], Normals = new Vector3[vertices.Length] };
                Vector3[] normals = mesh.normals;
                for (int i = 0; i < vertices.Length; i++)
                {
                    p.Positions[i] = m.MultiplyPoint3x4(vertices[i]);
                    Vector3 n = normals != null && normals.Length == vertices.Length ? nm.MultiplyVector(normals[i]) : Vector3.zero;
                    p.Normals[i] = n.sqrMagnitude > 1e-20f ? n.normalized : Vector3.zero;
                }
                Vector2[] uv = mesh.uv;
                p.Uvs = uv != null && uv.Length == vertices.Length ? uv : new Vector2[vertices.Length];
                Material[] shared = r.sharedMaterials;
                p.Colours = new Color32[vertices.Length];
                for (int i = 0; i < p.Colours.Length; i++)
                    p.Colours[i] = new Color32(255, 255, 255, 255);
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    if (mesh.GetTopology(s) != MeshTopology.Triangles)
                        continue;
                    Material material = shared.Length > 0 ? shared[Mathf.Min(s, shared.Length - 1)] : null;
                    if (material == null)
                        continue;
                    if (!ids.TryGetValue(material, out int id))
                    {
                        id = materials.Count;
                        materials.Add(material);
                        ids[material] = id;
                    }
                    int[] tri = mesh.GetTriangles(s);
                    p.Triangles.Add(tri);
                    p.MaterialIndex.Add(id);
                    SampleColours(material, p.Uvs, tri, p.Colours);
                }
                return p.Triangles.Count > 0 ? p : null;
            }
            finally
            {
                if (baked)
                    UnityEngine.Object.Destroy(mesh);
            }
        }

        // renderers left out (their name, why, their box), written to scene.json
        private static readonly List<string> _skipped = new List<string>();

        private static void Skip(Renderer r, string why)
        {
            Bounds b = r.bounds;
            _skipped.Add("{\"name\": " + Str(r.name) + ", \"path\": " + Str(PathOf(r.transform)) + ", \"why\": " + Str(why) +
                         ", \"boundsMin\": " + Vec(b.min) + ", \"boundsMax\": " + Vec(b.max) + "}");
        }

        private static float BoundsMiss(Vector3[] vertices, Matrix4x4 m, Bounds b)
        {
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            foreach (Vector3 v in vertices)
            {
                Vector3 w = m.MultiplyPoint3x4(v);
                lo = Vector3.Min(lo, w);
                hi = Vector3.Max(hi, w);
            }
            return ((lo + hi) * 0.5f - b.center).magnitude + ((hi - lo) - b.size).magnitude;
        }

        // the material's main texture (read back once, any texture: the GPU copies it) times its _Color, at the uvs of this submesh's
        // vertices (the texture's tiling and offset applied), as stored
        private static readonly Dictionary<Material, Color32[]> _read = new Dictionary<Material, Color32[]>();

        private static void SampleColours(Material material, Vector2[] uvs, int[] triangles, Color32[] colours)
        {
            Color tint = material.HasProperty("_Color") ? material.GetColor("_Color") : Color.white;
            Color32[] texels = ReadMain(material);
            Vector4 st = material.HasProperty("_MainTex_ST") ? material.GetVector("_MainTex_ST") : new Vector4(1f, 1f, 0f, 0f);
            foreach (int i in triangles)
            {
                Color c = tint;
                if (texels != null)
                {
                    Vector2 uv = new Vector2(uvs[i].x * st.x + st.z, uvs[i].y * st.y + st.w);
                    int x = Mathf.Clamp((int)((uv.x - Mathf.Floor(uv.x)) * ReadSize), 0, ReadSize - 1);
                    int y = Mathf.Clamp((int)((uv.y - Mathf.Floor(uv.y)) * ReadSize), 0, ReadSize - 1);
                    Color t = texels[y * ReadSize + x];
                    c = new Color(t.r * tint.r, t.g * tint.g, t.b * tint.b, t.a * tint.a);
                }
                colours[i] = c;
            }
        }

        private static Color32[] ReadMain(Material material)
        {
            if (_read.TryGetValue(material, out Color32[] cached))
                return cached;
            Color32[] texels = null;
            Texture main = material.HasProperty("_MainTex") ? material.GetTexture("_MainTex") : null;
            if (main != null)
            {
                RenderTexture rt = RenderTexture.GetTemporary(ReadSize, ReadSize, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture before = RenderTexture.active;
                try
                {
                    Graphics.Blit(main, rt);
                    RenderTexture.active = rt;
                    var copy = new Texture2D(ReadSize, ReadSize, TextureFormat.RGBA32, false, false);
                    copy.ReadPixels(new Rect(0, 0, ReadSize, ReadSize), 0, 0, false);
                    copy.Apply(false);
                    texels = copy.GetPixels32();
                    UnityEngine.Object.Destroy(copy);
                }
                finally
                {
                    RenderTexture.active = before;
                    RenderTexture.ReleaseTemporary(rt);
                }
            }
            _read[material] = texels;
            return texels;
        }

        private static string MaterialJson(Material material, List<Part> parts, int id)
        {
            // the mean colour over the vertices that use it (as stored, 0..1) and its linear value
            double r = 0, g = 0, b = 0, a = 0;
            long count = 0;
            foreach (Part p in parts)
                for (int s = 0; s < p.Triangles.Count; s++)
                {
                    if (p.MaterialIndex[s] != id)
                        continue;
                    foreach (int i in p.Triangles[s])
                    {
                        Color32 c = p.Colours[i];
                        r += c.r; g += c.g; b += c.b; a += c.a;
                        count++;
                    }
                }
            Vector3 stored = count > 0 ? new Vector3((float)(r / count / 255.0), (float)(g / count / 255.0), (float)(b / count / 255.0)) : Vector3.one;
            float alpha = count > 0 ? (float)(a / count / 255.0) : 1f;
            Vector3 linear = new Vector3(Mathf.GammaToLinearSpace(stored.x), Mathf.GammaToLinearSpace(stored.y), Mathf.GammaToLinearSpace(stored.z));
            var json = new StringBuilder();
            json.Append("{\"id\": ").Append(id.ToString(Inv)).Append(", \"name\": ").Append(Str(material.name))
                .Append(", \"shader\": ").Append(Str(material.shader != null ? material.shader.name : ""))
                .Append(", \"baseColourStored\": ").Append(Vec(stored)).Append(", \"baseColourLinear\": ").Append(Vec(linear))
                .Append(", \"alpha\": ").Append(Num(alpha));
            ResolvedMaterial resolved = null;
            try
            {
                resolved = MaterialHooks.Describe(material);
            }
            catch (Exception)
            {
            }
            if (resolved != null)
            {
                foreach (string key in new[] { Params.Class, Params.Wetting, Params.BodyRegion, Params.SubsurfaceProfile })
                {
                    string text = resolved.GetText(key);
                    if (text != null)
                        json.Append(", ").Append(Str(key)).Append(": ").Append(Str(text));
                }
                foreach (string key in new[] { Params.Roughness, Params.Metallic, Params.Ior, Params.Transmission, Params.Clearcoat,
                                               Params.ClearcoatRoughness, Params.SubsurfaceThickness })
                    if (resolved.TryGetNumber(key, out double value))
                        json.Append(", ").Append(Str(key)).Append(": ").Append(Num((float)value));
            }
            json.Append("}");
            return json.ToString();
        }

        private static string PathOf(Transform t)
        {
            var names = new List<string>();
            for (Transform x = t; x != null && names.Count < 12; x = x.parent)
                names.Add(x.name);
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        private static string Num(float v) => float.IsNaN(v) || float.IsInfinity(v) ? "null" : v.ToString("R", Inv);
        private static string Vec(Vector3 v) => "[" + Num(v.x) + ", " + Num(v.y) + ", " + Num(v.z) + "]";
        private static string Quat(Quaternion q) => "[" + Num(q.x) + ", " + Num(q.y) + ", " + Num(q.z) + ", " + Num(q.w) + "]";

        private static string Str(string s)
        {
            if (s == null)
                return "null";
            var b = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\')
                    b.Append('\\').Append(c);
                else if (c < 0x20)
                    b.Append("\\u").Append(((int)c).ToString("x4", Inv));
                else
                    b.Append(c);
            }
            return b.Append('"').ToString();
        }
    }
}
