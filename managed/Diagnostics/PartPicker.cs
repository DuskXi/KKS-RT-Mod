// KKS RT Bridge, 2026-11-12 (黍's solid white ball that no log line named): the parts under a point of the picture. Set
// [Debug] Pick parts at screen point to "x,y" (0 - 1, x from the left, y from the top, as in a screenshot; several points
// separated by ";"): every visible
// renderer whose bounds the camera's ray through that point crosses is logged nearest first, with its path, layer, and each
// material's shader and queue. Logged once per setting; empty: off. The first step towards picking a part on the character.

using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Diagnostics
{
    internal sealed class PartPicker
    {
        private readonly ConfigEntry<string> _point;
        private readonly ManualLogSource _log;
        private string _done = "";
        private readonly List<Material> _materials = new List<Material>();

        internal PartPicker(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _point = config.Bind("Debug", "Pick parts at screen point", "",
                "x,y between 0 and 1 (from the top left, as in a screenshot): the visible parts whose bounds the camera's ray through " +
                "that point crosses are logged nearest first, with their materials and shaders. Logged once per value; empty: off.");
        }

        // 2026-11-12: [Debug] Hide parts (name part): renderers whose name holds one of the ";"-separated parts are not drawn
        // (forceRenderingOff, put back when the value changes) - to tell which part draws a patch
        private ConfigEntry<string> _hide;
        private readonly Dictionary<Renderer, bool> _hidden = new Dictionary<Renderer, bool>();
        private float _hideNext;
        private string _hideDone = "";

        internal void BindHide(ConfigFile config)
        {
            _hide = config.Bind("Debug", "Hide parts (name part)", "",
                "A test switch: renderers whose name or path (up to six levels: ca_slot15/N_hairOFH) holds one of these parts (separated by ;) are not drawn. Empty: none.");
        }

        private void UpdateHide()
        {
            string value = _hide != null ? _hide.Value ?? "" : "";
            if (value != _hideDone)
            {
                foreach (KeyValuePair<Renderer, bool> e in _hidden)
                    if (e.Key != null)
                        e.Key.forceRenderingOff = e.Value;
                _hidden.Clear();
                _hideDone = value;
                _hideNext = 0f;
            }
            if (value.Length == 0 || Time.unscaledTime < _hideNext)
                return;
            _hideNext = Time.unscaledTime + 1f;
            string[] parts = value.Split(';').Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
            int count = 0;
            foreach (Renderer renderer in Object.FindObjectsOfType<Renderer>())
            {
                if (renderer == null || _hidden.ContainsKey(renderer))
                    continue;
                string path = Path(renderer.transform); // the name, or its parents' too (ca_slot15/N_hairOFH)
                foreach (string part in parts)
                    if (path.IndexOf(part, System.StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _hidden[renderer] = renderer.forceRenderingOff;
                        renderer.forceRenderingOff = true;
                        count++;
                        break;
                    }
            }
            if (count > 0)
                _log.LogInfo("Hide parts: " + count + " more renderers hidden ('" + value + "', " + _hidden.Count + " in all)");
        }

        internal void Update(Camera camera)
        {
            UpdateHide();
            string value = _point.Value ?? "";
            if (value.Length == 0 || value == _done || camera == null)
                return;
            _done = value;
            foreach (string point in value.Split(';'))
                if (point.Trim().Length > 0)
                    Pick(camera, point.Trim());
        }

        private void Pick(Camera camera, string value)
        {
            string[] parts = value.Split(',');
            if (parts.Length != 2 || !float.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float x) ||
                !float.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float y))
            {
                _log.LogWarning("Pick parts: '" + value + "' is not x,y");
                return;
            }
            Ray ray = camera.ViewportPointToRay(new Vector3(x, 1f - y, 0f));
            var hits = new List<KeyValuePair<float, Renderer>>();
            foreach (Renderer renderer in Object.FindObjectsOfType<Renderer>())
            {
                if (renderer == null || !renderer.enabled || renderer.forceRenderingOff || !renderer.gameObject.activeInHierarchy ||
                    (camera.cullingMask & (1 << renderer.gameObject.layer)) == 0 || renderer is ParticleSystemRenderer)
                    continue;
                if (renderer.bounds.IntersectRay(ray, out float distance))
                    hits.Add(new KeyValuePair<float, Renderer>(distance, renderer));
            }
            var sb = new StringBuilder("Pick parts at (" + x.ToString("0.###", CultureInfo.InvariantCulture) + ", " +
                                       y.ToString("0.###", CultureInfo.InvariantCulture) + "): " + hits.Count + " crossed");
            // the triangles themselves where the mesh can be read: which submesh (so which material) the ray meets, and where
            var surfaceHits = new List<string>();
            foreach (KeyValuePair<float, Renderer> hit in hits.OrderBy(h => h.Key).Take(40))
                surfaceHits.AddRange(TriangleHits(hit.Value, ray));
            sb.Append("\n surfaces met (nearest first):");
            foreach (string line in surfaceHits.OrderBy(l => l).Take(16))
                sb.Append("\n  ").Append(line);
            sb.Append("\n bounds crossed:");
            foreach (KeyValuePair<float, Renderer> hit in hits.OrderBy(h => h.Key).Take(24))
            {
                Renderer r = hit.Value;
                Bounds b = r.bounds;
                sb.Append("\n  ").Append(hit.Key.ToString("0.000", CultureInfo.InvariantCulture)).Append(" m '").Append(Path(r.transform))
                  .Append("' layer ").Append(r.gameObject.layer).Append(" size ").Append(b.size.ToString("0.000")).Append(" casting ")
                  .Append(r.shadowCastingMode).Append(':');
                r.GetSharedMaterials(_materials);
                foreach (Material m in _materials)
                    sb.Append(" [").Append(m != null ? m.name : "-").Append(" | ").Append(m != null && m.shader != null ? m.shader.name : "-")
                      .Append(" | ").Append(m != null ? m.renderQueue : 0).Append(']');
            }
            _log.LogInfo(sb.ToString());
        }

        private Mesh _baked;
        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<int> _triangles = new List<int>();

        // each submesh the ray meets: "distance m 'path' submesh i (material | shader | queue)", nearest hit of each submesh
        private IEnumerable<string> TriangleHits(Renderer renderer, Ray ray)
        {
            var found = new List<string>();
            Mesh mesh = null;
            Matrix4x4 toWorld = renderer.transform.localToWorldMatrix;
            try
            {
                if (renderer is SkinnedMeshRenderer skinned)
                {
                    if (_baked == null)
                        _baked = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                    skinned.BakeMesh(_baked);
                    mesh = _baked;
                    // a baked mesh is in the renderer's space without its scale
                    toWorld = Matrix4x4.TRS(renderer.transform.position, renderer.transform.rotation, Vector3.one);
                }
                else
                {
                    MeshFilter filter = renderer.GetComponent<MeshFilter>();
                    mesh = filter != null ? filter.sharedMesh : null;
                    if (mesh != null && !mesh.isReadable)
                        mesh = null;
                }
                if (mesh == null)
                    return found;
                mesh.GetVertices(_vertices);
                for (int i = 0; i < _vertices.Count; i++)
                    _vertices[i] = toWorld.MultiplyPoint3x4(_vertices[i]);
                renderer.GetSharedMaterials(_materials);
                for (int sub = 0; sub < mesh.subMeshCount; sub++)
                {
                    if (mesh.GetTopology(sub) != MeshTopology.Triangles)
                        continue;
                    mesh.GetTriangles(_triangles, sub);
                    float nearest = float.MaxValue;
                    int count = 0;
                    for (int t = 0; t + 2 < _triangles.Count; t += 3)
                        if (Intersect(ray, _vertices[_triangles[t]], _vertices[_triangles[t + 1]], _vertices[_triangles[t + 2]], out float d))
                        {
                            count++;
                            nearest = Mathf.Min(nearest, d);
                        }
                    if (count == 0)
                        continue;
                    Material m = sub < _materials.Count ? _materials[sub] : null;
                    found.Add(nearest.ToString("000.000", CultureInfo.InvariantCulture) + " m '" + Path(renderer.transform) + "' submesh " + sub +
                              " (" + count + " crossings): " + (m != null ? m.name : "-") + " | " + (m != null && m.shader != null ? m.shader.name : "-") +
                              " | " + (m != null ? m.renderQueue : 0));
                }
            }
            catch (System.Exception e)
            {
                found.Add("(" + renderer.name + ": " + e.GetType().Name + ")");
            }
            return found;
        }

        // Moller-Trumbore, both faces
        private static bool Intersect(Ray ray, Vector3 a, Vector3 b, Vector3 c, out float distance)
        {
            distance = 0f;
            Vector3 e1 = b - a, e2 = c - a;
            Vector3 p = Vector3.Cross(ray.direction, e2);
            float det = Vector3.Dot(e1, p);
            if (Mathf.Abs(det) < 1e-12f)
                return false;
            float inv = 1f / det;
            Vector3 s = ray.origin - a;
            float u = Vector3.Dot(s, p) * inv;
            if (u < 0f || u > 1f)
                return false;
            Vector3 q = Vector3.Cross(s, e1);
            float v = Vector3.Dot(ray.direction, q) * inv;
            if (v < 0f || u + v > 1f)
                return false;
            distance = Vector3.Dot(e2, q) * inv;
            return distance > 0f;
        }

        private static string Path(Transform t)
        {
            var names = new List<string>();
            for (int i = 0; t != null && i < 6; i++, t = t.parent)
                names.Add(t.name);
            names.Reverse();
            return string.Join("/", names.ToArray());
        }
    }
}
