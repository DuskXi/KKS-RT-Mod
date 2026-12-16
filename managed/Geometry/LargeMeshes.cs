// KKS RT Bridge, 2026-11-13 (the review of 20df6a1, which put the map's meshes over 100 m into the rays): which of them the rays
// hold, judged at each room scan (every 2 s) by shape and use only - never by a map's, an object's, a shader's or a plugin's
// name, so a modded map whose sea, sky or hills are called anything at all is judged the same way as the game's own.
//
// A large mesh the room takeover lit (its materials on the room's shaders: an unlit sky dome or a backdrop made for the screen
// keeps its own shader and never enters) is traced unless one of these holds:
//
// 1. It lies under water. Water, by use and shape: a surface the room scan takes as lit and see-through (drawn in the
//    transparent queue, not solid, not a glow), thin and level (its bounds no taller than 0.5 m + 2 % of its shorter side),
//    seen from above (below the camera), whose level is over the large mesh's top by 0.1 m or more. The mesh is under water
//    when such surfaces cover half or more of its footprint, sampled on an 8 x 8 grid over the part the rays reach (its
//    footprint within [Ambient occlusion] Trace distance of the camera). Why each part:
//    - see-through and lit: the sea and a pool are drawn over what lies under them and take the light; a glow, a lens flare,
//      a fog card are not lit, and a solid floor is not see-through;
//    - below the camera: a glass roof, a skylight or a cloud deck is the same kind of surface but over the camera; under
//      water (the camera dipped in a pool) the answer changes only after the hold below;
//    - 0.1 m over the top: a decal or a wet patch laid over the ground sits within centimetres of it;
//    - half of the footprint, not its centre: a glass table over the middle of a street plane covers a few square metres of
//      it, the sea covers its bed; a mesh mostly outside the water (dry land below the water's level) stays in.
//    Independent of [Reflections] Water by the rays (which finds the water it draws by its own rules).
//
// 2. It is round the camera and over it, not under it. Only a mesh whose footprint holds the camera and which rises above the
//    camera's eye is looked at (a ground plane below the eye, a hill beside the camera: never). Its triangles (read from the
//    GPU when it has no CPU copy, once) are probed from the camera:
//    - straight down from the camera (25 m) and from the characters' feet (3 m): something of it there = stood on;
//    - straight up from both: the nearest part of it overhead;
//    - round the camera: in which of 16 directions some triangle of it rises above the eye (all 16 when it is overhead).
//    Then: something of it overhead within 30 m is a roof (a hall's, a canopy, a tree's crown: in); overhead further up and in
//    14 or more of the 16 directions is a closed shell over and round the camera - a sky dome, also one with a floor - (out);
//    stood on is ground (terrain round a valley: in); in 14 or more directions without being stood on is a ring or a shell
//    round the camera - a backdrop, a cloud deck (out); anything else is beside the camera (in). Why: a room's ceiling and a
//    canopy are well under 30 m; a sky dome or cloud deck large enough to be here is higher. Known weak points: a hall over
//    30 m tall whose roof is its own mesh comes out as a dome; hills round a valley town cut open where the town's own ground
//    mesh lies are taken as a ring (the camera stands on the town's mesh, not on them). A probe is taken again once the camera
//    or the characters moved 5 m; the probes of one scan stop starting after 8 ms (a large terrain's triangles take a few), the
//    rest wait for the next scan with their last answer. The probe itself: managed/Geometry/LargeShapeProbe.cs (no Unity
//    types), tested on made shapes by test/LargeShapeProbeTest.cs - no map of the game has a sky dome, cloud mesh or ring
//    lit as the room (they keep their own shaders), so the "out" answers are checked there.
//
// 3. It is past the triangle budget ([Room lighting] Large meshes in the rays: triangle budget): the large meshes the two rules
//    above keep are taken nearest first (by the distance from the camera to their bounds) while their triangles fit.
//
// A change of answer takes effect only once it has held for 4 s (two scans after the first that saw it): a mesh that leaves the
// rays is forgotten by them and, coming back, is read from the GPU and built again, so an answer flipping with every step of
// the camera cost that over and over. The first answer for a mesh takes effect at once; an answer that cannot be given yet (its
// shape still being read) keeps the one in effect. Turned off, hidden, or no longer lit as the room: at once. (While a swap at the
// budget's edge waits out its hold, the meshes in the rays can be over the budget by one mesh for those seconds.)

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSRTBridge
{
    public partial class RtBridgePlugin
    {
        private ConfigEntry<int> _largeBudget;

        private enum LargeShape { Unknown, Beside, StoodOn, Roof, Shell, Ring, Open, Unread }

        private sealed class LargeState
        {
            internal bool Known, Traced, Pending; // an answer in effect; which; a different one seen since PendingSince
            internal float PendingSince;
            internal string Why = "";
            internal int Raw; // this scan's answer: 1 in, 0 out, -1 not known yet, -2 shut out at once (off, hidden, not lit as the room)
            internal string RawWhy = "";
            internal int Triangles;
            internal float Distance;
            internal LargeShape Shape;
            internal string ShapeWhy = "";
            internal Vector3 ProbeEye, ProbeFeet;
            internal Matrix4x4 GeometryMatrix;
            internal float[] World; // its vertices in world space (x, y, z) while GeometryMatrix holds
            internal int[] Indices;
            internal float GeometryAskedAt = -1f;
            internal string GeometryFailed;
        }

        private readonly Dictionary<MeshRenderer, LargeState> _largeStates = new Dictionary<MeshRenderer, LargeState>();
        private readonly List<MeshRenderer> _largeGone = new List<MeshRenderer>();
        private readonly List<LargeState> _largeOrder = new List<LargeState>();
        private readonly List<Material> _waterScratch = new List<Material>();
        private readonly List<Vector4> _waterOver = new List<Vector4>(); // (min x, min z, max x, max z)
        private readonly List<float> _waterOverLevel = new List<float>();
        private readonly List<Vector3> _largeVertices = new List<Vector3>();
        private readonly List<int> _largeIndexList = new List<int>(), _largeSubIndices = new List<int>();
        private const float LargeHoldSeconds = 4f, LargeReprobeMetres = 5f;

        // UpdateRoom, every frame: the answer in effect (the scan below gives it)
        private bool TracedLarge(MeshRenderer renderer)
        {
            return renderer != null && _largeTraced.Value && _roomShader != null && renderer.enabled && renderer.gameObject.activeInHierarchy &&
                   _largeStates.TryGetValue(renderer, out LargeState s) && s.Known && s.Traced;
        }

        private bool _largeJudgeFailed;

        // ScanRoom, every 2 s, after the room's materials were taken over
        private void JudgeLargeMeshes(Camera camera)
        {
            try
            {
                JudgeLargeMeshesNow(camera);
            }
            catch (Exception e)
            {
                // the answers in effect stay; said once (the room's update goes on)
                if (!_largeJudgeFailed)
                    Logger.LogWarning("Large meshes: judging them failed (the answers in effect kept): " + e);
                _largeJudgeFailed = true;
            }
        }

        private void JudgeLargeMeshesNow(Camera camera)
        {
            _largeGone.Clear();
            foreach (MeshRenderer r in _largeStates.Keys)
                if (r == null)
                    _largeGone.Add(r);
            foreach (MeshRenderer r in _largeGone)
                _largeStates.Remove(r);
            if (_largeRenderers.Count == 0)
                return;
            Vector3 eye = camera.transform.position, feet = SubjectPosition(camera);
            float now = Time.unscaledTime;
            CollectWaterSurfaces(eye);
            double probeMs = 0.0; // the shape probes' time this scan: more start only while under LargeProbeMs (one always may)
            foreach (MeshRenderer r in _largeRenderers)
            {
                if (r == null)
                    continue;
                if (!_largeStates.TryGetValue(r, out LargeState s))
                    _largeStates[r] = s = new LargeState();
                Bounds b = r.bounds;
                s.Distance = Mathf.Sqrt(b.SqrDistance(eye));
                s.Triangles = TriangleCount(r);
                string gate = LargeGate(r);
                if (gate != null)
                {
                    s.Raw = -2;
                    s.Known = s.Traced = s.Pending = false;
                    s.Why = s.RawWhy = gate;
                    continue;
                }
                float water = WaterOver(b, eye);
                if (water >= 0.5f)
                {
                    s.Raw = 0;
                    s.RawWhy = "under water (" + (water * 100f).ToString("0") + " % of it below a see-through level surface)";
                    continue;
                }
                LargeShape shape = ShapeOf(r, s, b, eye, feet, ref probeMs);
                s.Raw = shape == LargeShape.Unknown ? -1 : shape == LargeShape.Shell || shape == LargeShape.Ring || shape == LargeShape.Unread ? 0 : 1;
                s.RawWhy = s.ShapeWhy;
            }
            // the budget: those still in, nearest first (each renderer is in the list once: the room scan's _roomKnown)
            _largeOrder.Clear();
            foreach (MeshRenderer r in _largeRenderers)
                if (r != null && _largeStates.TryGetValue(r, out LargeState s) && s.Raw == 1)
                    _largeOrder.Add(s);
            _largeOrder.Sort((a, c) => a.Distance != c.Distance ? a.Distance.CompareTo(c.Distance) : a.Triangles.CompareTo(c.Triangles));
            long budget = Math.Max(_largeBudget.Value, 0), taken = 0;
            foreach (LargeState s in _largeOrder)
            {
                if (taken + s.Triangles > budget)
                {
                    s.Raw = 0;
                    s.RawWhy = "over the triangle budget (" + taken + " of " + budget + " taken by nearer ones)";
                    continue;
                }
                taken += s.Triangles;
            }
            // the answers into effect: a new mesh's first at once, a change once it has held LargeHoldSeconds
            foreach (KeyValuePair<MeshRenderer, LargeState> e in _largeStates)
            {
                LargeState s = e.Value;
                if (e.Key == null || s.Raw == -2)
                    continue;
                if (s.Raw == -1)
                {
                    if (!s.Known)
                        s.Why = s.RawWhy;
                    continue;
                }
                bool want = s.Raw == 1;
                if (!s.Known)
                {
                    s.Known = true;
                    s.Traced = want;
                    s.Why = s.RawWhy;
                    s.Pending = false;
                    continue;
                }
                if (want == s.Traced)
                {
                    s.Pending = false;
                    if (Category(s.Why) != Category(s.RawWhy))
                        s.Why = s.RawWhy;
                    continue;
                }
                if (!s.Pending)
                {
                    s.Pending = true;
                    s.PendingSince = now;
                }
                if (now - s.PendingSince < LargeHoldSeconds)
                    continue;
                Logger.LogInfo("Large mesh '" + e.Key.name + "': " + (want ? "into" : "out of") + " the rays, the answer held " +
                               (now - s.PendingSince).ToString("0") + " s: " + s.RawWhy + " (was: " + s.Why + ")");
                s.Traced = want;
                s.Why = s.RawWhy;
                s.Pending = false;
            }
            long traced = 0;
            foreach (LargeState s in _largeStates.Values)
                if (s.Known && s.Traced)
                    traced += s.Triangles;
            var sb = new StringBuilder("Large meshes (over 100 m; ").Append(traced).Append(" triangles of a budget of ").Append(budget).Append(" traced):");
            foreach (MeshRenderer r in _largeRenderers)
            {
                if (r == null || !_largeStates.TryGetValue(r, out LargeState s))
                    continue;
                Material m = r.sharedMaterial;
                Bounds b = r.bounds;
                sb.Append(' ').Append(r.name).Append(" (").Append(m != null && m.shader != null ? m.shader.name : "-").Append(", ").Append(b.size.ToString("F0"))
                  .Append(", y ").Append(b.min.y.ToString("0.00")).Append(" - ").Append(b.max.y.ToString("0.00")).Append(", ").Append(s.Triangles)
                  .Append(" tri: ").Append(s.Known && s.Traced ? "traced" : "not traced").Append(s.Why.Length > 0 ? ", " + s.Why : "").Append(')');
            }
            string text = sb.ToString();
            if (text != _largeLog)
            {
                _largeLog = text;
                Logger.LogInfo(text);
            }
        }

        // what a reason says without its numbers (in brackets): a reason whose numbers alone changed is not logged again
        private static string Category(string why)
        {
            int bracket = why.IndexOf('(');
            return bracket < 0 ? why : why.Substring(0, bracket);
        }

        // what shuts a large mesh out at once (null: nothing)
        private string LargeGate(MeshRenderer r)
        {
            if (!_largeTraced.Value)
                return "off";
            if (!r.enabled || !r.gameObject.activeInHierarchy)
                return "hidden";
            if (_roomShader == null)
                return "no room shader";
            r.GetSharedMaterials(_largeScratch);
            bool any = false;
            foreach (Material m in _largeScratch)
            {
                if (m == null)
                    continue;
                if (!_roomSwaps.ContainsKey(m) || (m.shader != _roomShader && (_foliageShader == null || m.shader != _foliageShader)))
                    return "not lit as the room";
                any = true;
            }
            return any ? null : "no material";
        }

        private static int TriangleCount(MeshRenderer r)
        {
            MeshFilter filter = r.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null)
                return 0;
            long n = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                n += mesh.GetIndexCount(i) / 3;
            return (int)Math.Min(n, int.MaxValue);
        }

        // ---- 1. water: thin, level, lit see-through surfaces below the camera (the room scan's lists: what it takes as lit)

        private void CollectWaterSurfaces(Vector3 eye)
        {
            _waterOver.Clear();
            _waterOverLevel.Clear();
            AddWaterSurfaces(_roomRenderers, eye);
            AddWaterSurfaces(_largeRenderers, eye);
        }

        private void AddWaterSurfaces(List<MeshRenderer> renderers, Vector3 eye)
        {
            foreach (MeshRenderer r in renderers)
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                    continue;
                Bounds b = r.bounds;
                float side = Mathf.Min(b.size.x, b.size.z);
                if (side < 1f || b.size.y > 0.5f + 0.02f * side || b.center.y >= eye.y)
                    continue;
                r.GetSharedMaterials(_waterScratch);
                bool any = false, seeThrough = true;
                foreach (Material m in _waterScratch)
                {
                    if (m == null)
                        continue;
                    any = true;
                    // the transparent queue, not a solid surface by what it declares or how it draws (Leftovers.SolidSurface)
                    if (m.renderQueue <= 2500 || m.renderQueue >= 5000 || Leftovers.SolidSurface(m))
                    {
                        seeThrough = false;
                        break;
                    }
                }
                if (!any || !seeThrough)
                    continue;
                _waterOver.Add(new Vector4(b.min.x, b.min.z, b.max.x, b.max.z));
                _waterOverLevel.Add(b.center.y);
            }
        }

        // the share of the mesh's footprint (as far as the rays reach from the camera) under such a surface 0.1 m or more over its top
        private float WaterOver(Bounds b, Vector3 eye)
        {
            if (_waterOver.Count == 0)
                return 0f;
            float reach = Mathf.Max(_traceDistance.Value, 1f);
            float x0 = Mathf.Max(b.min.x, eye.x - reach), x1 = Mathf.Min(b.max.x, eye.x + reach);
            float z0 = Mathf.Max(b.min.z, eye.z - reach), z1 = Mathf.Min(b.max.z, eye.z + reach);
            if (x1 < x0 || z1 < z0)
                return 0f;
            const int n = 8;
            int covered = 0;
            for (int i = 0; i < n; i++)
                for (int j = 0; j < n; j++)
                {
                    float x = x0 + (i + 0.5f) / n * (x1 - x0), z = z0 + (j + 0.5f) / n * (z1 - z0);
                    for (int k = 0; k < _waterOver.Count; k++)
                    {
                        Vector4 rect = _waterOver[k];
                        if (_waterOverLevel[k] >= b.max.y + 0.1f && x >= rect.x && x <= rect.z && z >= rect.y && z <= rect.w)
                        {
                            covered++;
                            break;
                        }
                    }
                }
            return covered / (float)(n * n);
        }

        // ---- 2. round the camera: its triangles probed from the camera and the characters' feet

        private const double LargeProbeMs = 8.0;

        private LargeShape ShapeOf(MeshRenderer r, LargeState s, Bounds b, Vector3 eye, Vector3 feet, ref double probeMs)
        {
            if (b.max.y < eye.y + 0.5f)
            {
                s.Shape = LargeShape.Beside;
                s.ShapeWhy = "below the eye";
                return s.Shape;
            }
            if (eye.x <= b.min.x || eye.x >= b.max.x || eye.z <= b.min.z || eye.z >= b.max.z)
            {
                s.Shape = LargeShape.Beside;
                s.ShapeWhy = "beside the camera (its footprint does not hold it)";
                return s.Shape;
            }
            Matrix4x4 matrix = r.transform.localToWorldMatrix;
            bool same = s.World != null && matrix == s.GeometryMatrix;
            if (s.Shape != LargeShape.Unknown && s.Shape != LargeShape.Beside && (s.Shape == LargeShape.Unread || same) &&
                (eye - s.ProbeEye).sqrMagnitude < LargeReprobeMetres * LargeReprobeMetres &&
                (feet - s.ProbeFeet).sqrMagnitude < LargeReprobeMetres * LargeReprobeMetres)
                return s.Shape;
            if (probeMs >= LargeProbeMs)
            {
                // the next scan's turn: the last answer meanwhile (none yet: not known)
                if (s.Shape == LargeShape.Beside || s.Shape == LargeShape.Unknown)
                {
                    s.ShapeWhy = "its shape to be probed";
                    return LargeShape.Unknown;
                }
                return s.Shape;
            }
            string failed = LargeGeometry(r, s, matrix);
            if (failed != null)
            {
                s.Shape = LargeShape.Unread;
                s.ShapeWhy = "over the camera, its shape not read (" + failed + ")";
                s.ProbeEye = eye;
                s.ProbeFeet = feet;
                return s.Shape;
            }
            if (s.World == null)
            {
                // being read from the GPU: the last answer meanwhile (none yet: not known)
                if (s.Shape == LargeShape.Beside || s.Shape == LargeShape.Unknown)
                {
                    s.ShapeWhy = "its shape being read from the GPU";
                    return LargeShape.Unknown;
                }
                return s.Shape;
            }
            var watch = Stopwatch.StartNew();
            int[] idx = s.Indices;
            LargeShapeProbe.Kind kind = LargeShapeProbe.Probe(s.World, idx, eye.x, eye.y, eye.z, feet.x, feet.y, feet.z, out string why);
            s.Shape = kind == LargeShapeProbe.Kind.Roof ? LargeShape.Roof : kind == LargeShapeProbe.Kind.Shell ? LargeShape.Shell :
                      kind == LargeShapeProbe.Kind.StoodOn ? LargeShape.StoodOn : kind == LargeShapeProbe.Kind.Ring ? LargeShape.Ring : LargeShape.Open;
            s.ShapeWhy = why;
            s.ProbeEye = eye;
            s.ProbeFeet = feet;
            double ms = watch.Elapsed.TotalMilliseconds;
            probeMs += ms;
            if (ms > 2.0)
                Logger.LogInfo("Large mesh '" + r.name + "': its shape probed in " + ms.ToString("0.0") + " ms (" + idx.Length / 3 + " triangles): " + s.ShapeWhy);
            return s.Shape;
        }

        // the mesh's vertices in world space and its triangles, once (again if it moved); null when ready or being read, else why not
        private string LargeGeometry(MeshRenderer r, LargeState s, Matrix4x4 matrix)
        {
            if (s.GeometryFailed != null)
                return s.GeometryFailed;
            if (s.World != null && matrix == s.GeometryMatrix)
                return null;
            s.World = null; // moved (or never read): its old positions are no answer
            MeshFilter filter = r.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null)
                return s.GeometryFailed = "no mesh";
            // a statically batched renderer's mesh is the batch (docs: never read a channel of it)
            if (r.isPartOfStaticBatch)
                return s.GeometryFailed = "statically batched";
            Mesh source = mesh;
            if (!mesh.isReadable)
            {
                if (s.GeometryAskedAt < 0f)
                    s.GeometryAskedAt = Time.unscaledTime;
                source = ReadableCopyOf(mesh); // read once from the GPU (managed/Geometry/UnreadableMeshes.cs), null while it is read
                if (source == null)
                {
                    if (_readUnreadable != null && !_readUnreadable.Value)
                        return s.GeometryFailed = "no CPU copy, reading from the GPU off";
                    if (Time.unscaledTime - s.GeometryAskedAt > 30f)
                        return s.GeometryFailed = "no CPU copy, none read from the GPU in 30 s";
                    return null;
                }
            }
            source.GetVertices(_largeVertices);
            var world = new float[_largeVertices.Count * 3];
            for (int i = 0; i < _largeVertices.Count; i++)
            {
                Vector3 p = matrix.MultiplyPoint3x4(_largeVertices[i]);
                world[i * 3] = p.x;
                world[i * 3 + 1] = p.y;
                world[i * 3 + 2] = p.z;
            }
            _largeIndexList.Clear();
            for (int sub = 0; sub < source.subMeshCount; sub++)
            {
                if (source.GetTopology(sub) != MeshTopology.Triangles)
                    continue;
                source.GetTriangles(_largeSubIndices, sub);
                int count = _largeSubIndices.Count / 3 * 3;
                for (int i = 0; i < count; i++)
                    _largeIndexList.Add(_largeSubIndices[i]);
            }
            s.World = world;
            s.Indices = _largeIndexList.ToArray();
            s.GeometryMatrix = matrix;
            return null;
        }
    }
}
