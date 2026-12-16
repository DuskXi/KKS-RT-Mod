// KKS RT Bridge, 2026-11-12 (creator tools): the parts under a point of the screen, nearest first. One CPU ray cast per pick,
// never per frame, as the material inspector does it (managed/Materials/MaterialInspector.cs, whose PickMath this uses): the
// renderers' world bounds first, then the triangles of the candidates, nearest bounds first, per submesh (the submesh is the
// material slot; materials past the submeshes are overlays drawn again over the last one). Skinned renderers are baked into
// one reused mesh. Meshes the CPU cannot read (most map meshes, static batches without CPU data) are never read - that crashes
// the game (docs: KKS unreadable meshes) - and are hit by their bounds, marked approximate; since 2026-11-13 a character's
// clothes or accessory without a CPU copy is hit exactly by the copy the rays read from the GPU (UnreadableMeshes).

using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Creator
{
    internal sealed class PartHit
    {
        internal Renderer Renderer;
        internal float Distance;
        internal int Submesh = -1, Slot;
        internal bool Approximate, Inside, Skinned, Batched;
        internal int OverlayFirst = -1, OverlayCount;
        internal Vector3 Point;
    }

    internal sealed class PartPick
    {
        private const int MaxExact = 5, MaxApproximate = 3;

        private struct Candidate
        {
            internal Renderer Renderer;
            internal float Enter;
            internal bool Inside;
        }

        private readonly List<Candidate> _candidates = new List<Candidate>();
        private readonly List<PartHit> _found = new List<PartHit>();
        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<int> _indices = new List<int>();
        private readonly HashSet<int> _warned = new HashSet<int>();
        private Mesh _baked;
        private Action<string> _warn;
        internal int Crossed, Tested;
        internal float Milliseconds;

        internal void Dispose()
        {
            if (_baked != null)
                UnityEngine.Object.Destroy(_baked);
            _baked = null;
        }

        /// <summary>The parts under a screen point (pixels, origin bottom left as Input.mousePosition), nearest first:
        /// at most five exact hits and three approximate ones.</summary>
        internal List<PartHit> Pick(Camera camera, Vector2 screen, Action<string> warn)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var hits = new List<PartHit>();
            _warn = warn;
            _candidates.Clear();
            _found.Clear();
            Crossed = Tested = 0;
            Ray ray = camera.ScreenPointToRay(new Vector3(screen.x, screen.y, 0f));
            float along = Vector3.Dot(ray.direction, camera.transform.forward);
            float maxDistance = along > 1e-4f ? (camera.farClipPlane - camera.nearClipPlane) / along : float.MaxValue;
            int mask = camera.cullingMask;
            foreach (Renderer r in UnityEngine.Object.FindObjectsOfType<Renderer>())
            {
                // meshes and skinned meshes drawn by this camera; not shadow-only, not hidden (the bridge's proxies, [Debug] Hide parts)
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff)
                    continue;
                if (!(r is MeshRenderer) && !(r is SkinnedMeshRenderer))
                    continue;
                if ((mask & (1 << r.gameObject.layer)) == 0 || r.shadowCastingMode == ShadowCastingMode.ShadowsOnly)
                    continue;
                Bounds bounds = r.bounds;
                bounds.Expand(0.02f);
                if (!bounds.IntersectRay(ray, out float enter) || enter > maxDistance)
                    continue;
                _candidates.Add(new Candidate { Renderer = r, Enter = Mathf.Max(0f, enter), Inside = bounds.Contains(ray.origin) });
            }
            Crossed = _candidates.Count;
            _candidates.Sort((a, b) => a.Enter.CompareTo(b.Enter));
            var nearest = new List<float>();
            foreach (Candidate c in _candidates)
            {
                // a renderer's bounds are entered before any of its triangles: past the fifth exact hit nothing nearer can come
                if (nearest.Count >= MaxExact && c.Enter > nearest[MaxExact - 1])
                    break;
                Tested++;
                try
                {
                    Test(c, ray, maxDistance);
                }
                catch (Exception e)
                {
                    if (_warned.Add(c.Renderer.GetInstanceID()))
                        warn?.Invoke("could not ray-test " + c.Renderer.name + ": " + e.Message);
                    _found.Add(Approximate(c));
                }
                foreach (PartHit h in _found)
                    if (!h.Approximate && !nearest.Contains(h.Distance))
                        nearest.Add(h.Distance);
                nearest.Sort();
            }
            if (_baked != null)
                _baked.Clear(false);
            _found.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            int exact = 0, approximate = 0;
            foreach (PartHit h in _found)
            {
                if (h.Approximate ? approximate++ >= MaxApproximate : exact++ >= MaxExact)
                    continue;
                h.Point = ray.origin + ray.direction * h.Distance;
                hits.Add(h);
            }
            _found.Clear();
            _candidates.Clear();
            Milliseconds = (float)watch.Elapsed.TotalMilliseconds;
            return hits;
        }

        private static PartHit Approximate(Candidate c) => new PartHit
        {
            Renderer = c.Renderer, Distance = c.Enter, Slot = 0, Approximate = true, Inside = c.Inside, Skinned = c.Renderer is SkinnedMeshRenderer,
        };

        private void Test(Candidate c, Ray ray, float maxDistance)
        {
            Renderer r = c.Renderer;
            Material[] materials = r.sharedMaterials;
            if (materials.Length == 0)
                return;
            if (r is SkinnedMeshRenderer skinned)
            {
                Mesh shared = skinned.sharedMesh;
                if (shared == null)
                {
                    _found.Add(Approximate(c));
                    return;
                }
                if (_baked == null)
                    _baked = new Mesh { name = "KKS RT creator bake", hideFlags = HideFlags.HideAndDontSave };
                if (!shared.isReadable)
                {
                    // 2026-11-13: no CPU copy: its copy read from the GPU (managed/Geometry/UnreadableMeshes.cs, asked by the rays
                    // already), posed by the renderer's bones on the CPU; bounds only until it is there
                    Mesh copy = UnreadableMeshes.CopyOf(shared);
                    if (copy == null || !UnreadableMeshes.Pose(skinned, copy, _baked))
                    {
                        _found.Add(Approximate(c));
                        return;
                    }
                }
                else
                    // Unity 2019.4's BakeMesh: posed vertices relative to the transform's position and rotation, its scale already in
                    // them (baked -> world = TRS(position, rotation, 1)); the ray goes into that space (a rigid move keeps t)
                    skinned.BakeMesh(_baked);
                Transform t = skinned.transform;
                Vector3 p = t.position;
                Quaternion q = t.rotation;
                // 2026-11-13: where the CPU posed it against where Unity draws it (its bounds): a pose read at the wrong moment, or
                // a skin read wrong from the GPU, shows here
                Bounds drawn = r.bounds;
                _baked.RecalculateBounds();
                Vector3 posedCentre = p + q * _baked.bounds.center;
                float off = Vector3.Distance(posedCentre, drawn.center);
                if (off > 0.2f && off > 0.25f * drawn.size.magnitude)
                    _warn?.Invoke("'" + r.name + "' posed on the CPU lies " + off.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                                  " m from where it is drawn (its bounds' centre " + drawn.center.ToString("F2") + ", posed " + posedCentre.ToString("F2") + ")");
                float ox = ray.origin.x, oy = ray.origin.y, oz = ray.origin.z, dx = ray.direction.x, dy = ray.direction.y, dz = ray.direction.z;
                PickMath.WorldToBaked(p.x, p.y, p.z, q.x, q.y, q.z, q.w, ref ox, ref oy, ref oz);
                PickMath.InverseRotate(q.x, q.y, q.z, q.w, ref dx, ref dy, ref dz);
                Triangles(c, _baked, new Vector3(ox, oy, oz), new Vector3(dx, dy, dz), 0, _baked.subMeshCount, materials.Length, maxDistance, false, true);
                return;
            }
            MeshFilter filter = r.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            // a statically batched renderer draws its own submeshes of the combined mesh, in the batch root's space
            bool batched = r.isPartOfStaticBatch;
            // 2026-11-13: no CPU copy: its copy read from the GPU if there is one (a character's accessory: the rays asked for it;
            // a map's combined batch is never read whole for a click)
            if (mesh != null && !mesh.isReadable && !batched)
                mesh = UnreadableMeshes.ReadyCopyOf(mesh);
            if (mesh == null || !mesh.isReadable)
            {
                _found.Add(Approximate(c));
                return;
            }
            Matrix4x4 toWorld = batched ? r.localToWorldMatrix : r.transform.localToWorldMatrix;
            if (Mathf.Abs(toWorld.determinant) < 1e-15f)
            {
                _found.Add(Approximate(c));
                return;
            }
            Matrix4x4 toLocal = toWorld.inverse; // an affine map keeps the ray parameter: t stays the world distance
            Vector3 origin = toLocal.MultiplyPoint3x4(ray.origin), direction = toLocal.MultiplyVector(ray.direction);
            int first = batched ? ((MeshRenderer)r).subMeshStartIndex : 0;
            int count = batched ? Mathf.Min(materials.Length, mesh.subMeshCount - first) : mesh.subMeshCount;
            Triangles(c, mesh, origin, direction, first, count, materials.Length, maxDistance, batched, false);
        }

        private void Triangles(Candidate c, Mesh mesh, Vector3 o, Vector3 d, int first, int count, int materialCount, float maxDistance,
                               bool batched, bool skinned)
        {
            mesh.GetVertices(_vertices);
            int vertexCount = _vertices.Count;
            for (int s = 0; s < count; s++)
            {
                if (s >= materialCount)
                    break; // a submesh without a material is not drawn
                int sub = first + s;
                MeshTopology topology = mesh.GetTopology(sub);
                if (topology != MeshTopology.Triangles && topology != MeshTopology.Quads)
                    continue;
                mesh.GetIndices(_indices, sub);
                int step = topology == MeshTopology.Quads ? 4 : 3;
                float best = float.MaxValue;
                for (int i = 0; i + step <= _indices.Count; i += step)
                {
                    int ia = _indices[i], ib = _indices[i + 1], ic = _indices[i + 2];
                    if (ia >= vertexCount || ib >= vertexCount || ic >= vertexCount)
                        continue;
                    Vector3 a = _vertices[ia], b = _vertices[ib], v = _vertices[ic];
                    if (PickMath.RayTriangle(o.x, o.y, o.z, d.x, d.y, d.z, a.x, a.y, a.z, b.x, b.y, b.z, v.x, v.y, v.z, 0f, out float t) && t < best)
                        best = t;
                    if (step == 4 && _indices[i + 3] < vertexCount)
                    {
                        Vector3 e = _vertices[_indices[i + 3]];
                        if (PickMath.RayTriangle(o.x, o.y, o.z, d.x, d.y, d.z, a.x, a.y, a.z, v.x, v.y, v.z, e.x, e.y, e.z, 0f, out t) && t < best)
                            best = t;
                    }
                }
                if (best > maxDistance)
                    continue;
                var hit = new PartHit { Renderer = c.Renderer, Distance = best, Submesh = sub, Slot = s, Skinned = skinned, Batched = batched };
                if (!batched && s == count - 1 && materialCount > count)
                {
                    hit.OverlayFirst = count;
                    hit.OverlayCount = materialCount - count;
                }
                _found.Add(hit);
            }
            _indices.Clear();
            _vertices.Clear();
        }
    }
}
