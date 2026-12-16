// KKS RT Bridge, 2026-11-13 (the creator line): meshes the game loaded
// without a CPU copy - Studio's sample scene's yukata (o_cf_top_yukata00 - 02) and kanzashi, any card's clothes or accessory
// built that way - were left out of the ray tracing altogether (MeshDataOf: "is not readable"): drawn on the screen, but no
// shadow, no blocked light, nothing in a reflection; the creator tools could pick them by their bounds only.
//
// Read once from the GPU instead, into a readable copy that the rays and the pick use in their place:
// - the layout from GetVertexAttributes (each attribute's stream, offset in it, format and dimension; a stream's stride its
//   attributes one after another, as the room meshes' read SendRoomFromGpu has it), nothing assumed;
// - each stream used (positions, uv0, uv1, bone weights and indices) and the index buffer read back whole by the room meshes'
//   read-back (native ProcessGpuMeshReads: copied on the render thread in one frame, read in a later one, never waiting;
//   RTB_ReadBufferBegin / RTB_ReadBufferTake);
// - the copy: the positions, uv0 / uv1, every submesh's triangles with its base vertex (non-triangle submeshes empty, the
//   material slots kept), the bounds, and for a skinned mesh its bone weights (up to four a vertex, as the readable path
//   sends them, SendSkin) and the bindposes (Unity keeps them on the CPU for the skinning matrices whatever the mesh's
//   readability - read once in a try).
// Never a channel read on the game's mesh (Mesh.vertices, boneWeights, GetVertices...: KKS crashes natively on a mesh without
// CPU data, docs: the minsyuku room's floor). Positions that are no mesh (not finite, far outside the mesh's bounds: its asset
// still uploading) are read again up to three times, 30 frames apart. One copy per mesh (its instance id), dropped with the
// mesh. A mesh that cannot be read is logged once with the reason and stays out of the rays, as before. [Characters] Read
// meshes without a CPU copy from the GPU (on) turns it off: left out as before (a switch for a mod whose mesh reads wrong, and
// the before / after of one session).
// Lifetimes (after a map change hung the GPU while room meshes were still being read): the native side holds its
// own reference on Unity's buffer from the ask until the copy into its staging buffer is issued on the render thread (D3D11 then
// keeps the source until the queued copy is done); nothing enters the rays before the copy is built, and then as CPU arrays like
// any readable mesh (no Unity buffer behind it); a read whose mesh is destroyed, or that nobody asks for in 10 s (its renderer
// gone: an outfit change, a character leaving, a studio scene change), is dropped on the native side too and logged.
// Hooks: RtBridgePlugin.SendRenderer (the copy in place of the mesh: MeshDataOf, CanSkinOnGpu, SendSkin and the rest pose read
// the copy), Creator/PartPick (exact triangles; a skinned copy posed on the CPU from the renderer's bones).

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    public partial class RtBridgePlugin
    {
        private ConfigEntry<bool> _readUnreadable;
        private readonly HashSet<int> _unreadableLeftOut = new HashSet<int>();

        // SendRenderer's hook: the readable copy of a mesh without a CPU copy; null while it is read, when it cannot be, or with
        // the switch off (then left out as before, with the old warning)
        private Mesh ReadableCopyOf(Mesh source)
        {
            if (_readUnreadable == null)
                _readUnreadable = Config.Bind("Characters", "Read meshes without a CPU copy from the GPU", true, new ConfigDescription(
                    "2026-11-13: a character's clothes or accessory the game loaded without a CPU copy (Studio's sample yukata, a " +
                    "kanzashi) read once from the GPU into a copy the rays trace and the creator tools pick. Off: left out of the ray " +
                    "tracing (no shadow, no blocked light, not in reflections), as before."));
            UnreadableMeshes.Enabled = _readUnreadable.Value; // the pick follows the switch too
            if (!_readUnreadable.Value)
            {
                if (_unreadableLeftOut.Add(source.GetInstanceID()))
                    Logger.LogWarning("Mesh '" + source.name + "' is not readable: left out of the ray tracing (reading from the GPU is off)");
                return null;
            }
            if (UnreadableMeshes.Log == null)
                UnreadableMeshes.Log = Logger;
            return UnreadableMeshes.CopyOf(source);
        }

        private readonly HashSet<int> _copiesNotGpuSkinned = new HashSet<int>();

        // SendRenderer's hook on the CPU bake: a copy is posed on the GPU only (BakeMesh reads the renderer's own mesh, which has
        // no CPU copy). Refused like a mesh the bridge refused (kept, not tried again for this mesh), logged once a mesh
        private bool CopyNotGpuSkinned(Renderer renderer, Mesh copy, Tracked tracked, int id)
        {
            if (_copiesNotGpuSkinned.Add(copy.GetInstanceID()))
                Logger.LogWarning("Mesh '" + copy.name + "' of " + renderer.name + ": read from the GPU but not skinned on the GPU (" +
                                  (_gpuSkinning.Value ? "not a character's, or its bones do not match" : "GPU skinning off") + "): left out of the ray tracing");
            tracked.Rejected = true;
            tracked.MeshId = copy.GetInstanceID();
            _seen.Add(id);
            return true;
        }
    }

    internal static class UnreadableMeshes
    {
        internal static ManualLogSource Log;
        // the switch as the bridge last read it (RtBridgePlugin.ReadableCopyOf): off, no copy for anyone (the pick as before)
        internal static bool Enabled = true;

        private const string Dll = "KKS_RTBridgeNative";
        [DllImport(Dll)] private static extern int RTB_ReadBufferBegin(IntPtr buffer);
        [DllImport(Dll)] private static extern int RTB_ReadBufferSize(int handle);
        [DllImport(Dll)] private static extern int RTB_ReadBufferTake(int handle, byte[] output, int capacity);
        [DllImport(Dll)] private static extern void RTB_ReadBufferDrop(int handle);

        private const int MaxStreams = 4, MaxTries = 3, RetryFrames = 30, MaxVertices = 1 << 22;

        private sealed class Channel
        {
            internal int Stream = -1, Offset, Dimension;
            internal VertexAttributeFormat Format;
            internal bool Present => Stream >= 0;
        }

        private sealed class Layout
        {
            internal readonly int[] Strides = new int[MaxStreams];
            internal readonly Channel Position = new Channel(), Uv0 = new Channel(), Uv1 = new Channel(), Weights = new Channel(), Bones = new Channel();
            internal bool Skinned => Bones.Present;

            internal bool Uses(int stream) => Position.Stream == stream || Uv0.Stream == stream || Uv1.Stream == stream || Weights.Stream == stream ||
                                              Bones.Stream == stream;
        }

        private enum Stage { Waiting, Reading, Ready, Failed }

        private sealed class Entry
        {
            internal Mesh Source, Copy;
            internal string Name;
            internal Stage Stage;
            internal Layout Layout;
            internal readonly int[] Handles = new int[MaxStreams];
            internal readonly byte[][] Bytes = new byte[MaxStreams][];
            internal int IndexHandle;
            internal byte[] IndexBytes;
            internal int Tries, NotBefore, AskedFrame;
            internal float LastAsked; // unscaled time: a read nobody asks for any more is dropped, an unused copy freed
        }

        private const float DropUnaskedRead = 10f, FreeUnusedCopy = 60f;
        internal static int ReadsDropped; // reads dropped before they finished (the mesh gone or not asked for)

        private static readonly Dictionary<int, Entry> Entries = new Dictionary<int, Entry>();
        private static readonly List<int> Gone = new List<int>();
        private static float _sweepAt;
        private static Sweeper _sweeper;

        private sealed class Sweeper : MonoBehaviour
        {
            private void Update() => Sweep();
        }

        /// <summary>The readable copy of a mesh without a CPU copy: null while it is being read (asked the first time) or when it
        /// cannot be (logged once). A readable mesh is returned as it is.</summary>
        internal static Mesh CopyOf(Mesh source)
        {
            if (source == null)
                return null;
            if (source.isReadable)
                return source;
            if (!Enabled)
                return null;
            if (_sweeper == null)
            {
                // the sweep every frame from now on, also when no mesh without a CPU copy is asked for any more (the scene changed
                // while reads were pending)
                var holder = new GameObject("KKS RT unreadable meshes") { hideFlags = HideFlags.HideAndDontSave };
                UnityEngine.Object.DontDestroyOnLoad(holder);
                _sweeper = holder.AddComponent<Sweeper>();
            }
            int id = source.GetInstanceID();
            if (!Entries.TryGetValue(id, out Entry e))
                Entries[id] = e = new Entry { Source = source, Name = source.name, Stage = Stage.Waiting };
            e.LastAsked = Time.unscaledTime;
            switch (e.Stage)
            {
                case Stage.Ready:
                    return e.Copy;
                case Stage.Failed:
                    return null;
                case Stage.Waiting:
                    if (Time.frameCount >= e.NotBefore)
                        Begin(e);
                    return null;
                default:
                    Poll(e);
                    return e.Stage == Stage.Ready ? e.Copy : null;
            }
        }

        /// <summary>The copy if it is there already, without asking for one (null otherwise).</summary>
        internal static Mesh ReadyCopyOf(Mesh source)
        {
            if (source == null)
                return null;
            if (source.isReadable)
                return source;
            if (!Enabled || !Entries.TryGetValue(source.GetInstanceID(), out Entry e) || e.Stage != Stage.Ready)
                return null;
            e.LastAsked = Time.unscaledTime;
            return e.Copy;
        }

        internal static int CopiesReady
        {
            get
            {
                int n = 0;
                foreach (Entry e in Entries.Values)
                    if (e.Stage == Stage.Ready)
                        n++;
                return n;
            }
        }

        // ---- reading

        private static void Begin(Entry e)
        {
            Mesh mesh = e.Source;
            string why = ReadLayout(mesh, out Layout layout);
            if (why == null && (mesh.vertexCount <= 0 || mesh.vertexCount > MaxVertices))
                why = mesh.vertexCount + " vertices";
            if (why != null)
            {
                Fail(e, why);
                return;
            }
            e.Layout = layout;
            for (int s = 0; s < MaxStreams; s++)
            {
                if (!layout.Uses(s))
                    continue;
                IntPtr buffer = mesh.GetNativeVertexBufferPtr(s);
                e.Handles[s] = buffer != IntPtr.Zero ? RTB_ReadBufferBegin(buffer) : 0;
                if (e.Handles[s] == 0)
                {
                    DropHandles(e);
                    Retry(e, buffer == IntPtr.Zero ? "no GPU buffer for vertex stream " + s : "the read of vertex stream " + s + " refused");
                    return;
                }
            }
            IntPtr indices = mesh.GetNativeIndexBufferPtr();
            e.IndexHandle = indices != IntPtr.Zero ? RTB_ReadBufferBegin(indices) : 0;
            if (e.IndexHandle == 0)
            {
                DropHandles(e);
                Retry(e, indices == IntPtr.Zero ? "no GPU index buffer" : "the read of the index buffer refused");
                return;
            }
            e.Stage = Stage.Reading;
            e.AskedFrame = Time.frameCount;
        }

        private static void Poll(Entry e)
        {
            for (int s = 0; s < MaxStreams; s++)
                if (e.Handles[s] != 0 && !Take(ref e.Handles[s], ref e.Bytes[s], out bool failed))
                {
                    if (failed)
                    {
                        DropHandles(e);
                        Retry(e, "vertex stream " + s + " could not be read back");
                    }
                    return;
                }
            if (e.IndexHandle != 0 && !Take(ref e.IndexHandle, ref e.IndexBytes, out bool indexFailed))
            {
                if (indexFailed)
                {
                    DropHandles(e);
                    Retry(e, "the index buffer could not be read back");
                }
                return;
            }
            string why = Build(e, out bool implausible);
            for (int s = 0; s < MaxStreams; s++)
                e.Bytes[s] = null;
            e.IndexBytes = null;
            if (why == null)
                return;
            if (implausible)
                Retry(e, why);
            else
                Fail(e, why);
        }

        // true once the bytes are in (or the read failed: failed set)
        private static bool Take(ref int handle, ref byte[] bytes, out bool failed)
        {
            failed = false;
            int size = RTB_ReadBufferSize(handle);
            if (size == 0)
                return false;
            if (size < 0)
            {
                handle = 0;
                failed = true;
                return false;
            }
            bytes = new byte[size];
            int got = RTB_ReadBufferTake(handle, bytes, size);
            handle = 0;
            if (got != size)
            {
                bytes = null;
                failed = true;
                return false;
            }
            return true;
        }

        private static void DropHandles(Entry e)
        {
            for (int s = 0; s < MaxStreams; s++)
            {
                if (e.Handles[s] != 0)
                    RTB_ReadBufferDrop(e.Handles[s]);
                e.Handles[s] = 0;
                e.Bytes[s] = null;
            }
            if (e.IndexHandle != 0)
                RTB_ReadBufferDrop(e.IndexHandle);
            e.IndexHandle = 0;
            e.IndexBytes = null;
        }

        private static void Retry(Entry e, string why)
        {
            e.Tries++;
            if (e.Tries >= MaxTries)
            {
                Fail(e, why + " (" + e.Tries + " tries)");
                return;
            }
            e.Stage = Stage.Waiting;
            e.NotBefore = Time.frameCount + RetryFrames;
        }

        private static void Fail(Entry e, string why)
        {
            e.Stage = Stage.Failed;
            Log?.LogWarning("Mesh '" + e.Name + "' is not readable and could not be read from the GPU (" + why + "): left out of the ray tracing");
        }

        // the attributes' places: each stream's attributes one after another in Unity's order (GetVertexAttributes' order)
        private static string ReadLayout(Mesh mesh, out Layout layout)
        {
            layout = new Layout();
            foreach (VertexAttributeDescriptor a in mesh.GetVertexAttributes())
            {
                if (a.stream < 0 || a.stream >= MaxStreams)
                    return "vertex stream " + a.stream;
                int size = FormatSize(a.format) * a.dimension;
                if (size <= 0)
                    return "vertex format " + a.format;
                Channel c = a.attribute == VertexAttribute.Position ? layout.Position :
                            a.attribute == VertexAttribute.TexCoord0 ? layout.Uv0 :
                            a.attribute == VertexAttribute.TexCoord1 ? layout.Uv1 :
                            a.attribute == VertexAttribute.BlendWeight ? layout.Weights :
                            a.attribute == VertexAttribute.BlendIndices ? layout.Bones : null;
                if (c != null)
                {
                    c.Stream = a.stream;
                    c.Offset = layout.Strides[a.stream];
                    c.Dimension = a.dimension;
                    c.Format = a.format;
                }
                layout.Strides[a.stream] += size;
            }
            if (!layout.Position.Present || layout.Position.Dimension < 3 || !IsFloat(layout.Position.Format))
                return "positions " + (layout.Position.Present ? layout.Position.Format + " x" + layout.Position.Dimension : "missing");
            if (layout.Uv0.Present && (layout.Uv0.Dimension < 2 || !IsFloat(layout.Uv0.Format)))
                layout.Uv0.Stream = -1; // without uv0 (MeshDataOf: no texture alpha for the see-through parts)
            if (layout.Uv1.Present && (layout.Uv1.Dimension < 2 || !IsFloat(layout.Uv1.Format)))
                layout.Uv1.Stream = -1;
            if (layout.Bones.Present)
            {
                if (layout.Bones.Dimension > 4)
                    return "bone indices x" + layout.Bones.Dimension;
                if (layout.Weights.Present && layout.Weights.Dimension != layout.Bones.Dimension)
                    return "bone weights x" + layout.Weights.Dimension + " for indices x" + layout.Bones.Dimension;
            }
            return null;
        }

        private static bool IsFloat(VertexAttributeFormat f) => f == VertexAttributeFormat.Float32 || f == VertexAttributeFormat.Float16;

        private static int FormatSize(VertexAttributeFormat f)
        {
            switch (f)
            {
                case VertexAttributeFormat.Float32:
                case VertexAttributeFormat.UInt32:
                case VertexAttributeFormat.SInt32:
                    return 4;
                case VertexAttributeFormat.Float16:
                case VertexAttributeFormat.UNorm16:
                case VertexAttributeFormat.SNorm16:
                case VertexAttributeFormat.UInt16:
                case VertexAttributeFormat.SInt16:
                    return 2;
                case VertexAttributeFormat.UNorm8:
                case VertexAttributeFormat.SNorm8:
                case VertexAttributeFormat.UInt8:
                case VertexAttributeFormat.SInt8:
                    return 1;
                default:
                    return 0;
            }
        }

        private static float Component(byte[] b, int at, VertexAttributeFormat f)
        {
            switch (f)
            {
                case VertexAttributeFormat.Float32: return BitConverter.ToSingle(b, at);
                case VertexAttributeFormat.Float16: return Mathf.HalfToFloat(BitConverter.ToUInt16(b, at));
                case VertexAttributeFormat.UNorm16: return BitConverter.ToUInt16(b, at) / 65535f;
                case VertexAttributeFormat.SNorm16: return Mathf.Max(BitConverter.ToInt16(b, at) / 32767f, -1f);
                case VertexAttributeFormat.UNorm8: return b[at] / 255f;
                case VertexAttributeFormat.SNorm8: return Mathf.Max((sbyte)b[at] / 127f, -1f);
                case VertexAttributeFormat.UInt8: return b[at];
                case VertexAttributeFormat.SInt8: return (sbyte)b[at];
                case VertexAttributeFormat.UInt16: return BitConverter.ToUInt16(b, at);
                case VertexAttributeFormat.SInt16: return BitConverter.ToInt16(b, at);
                case VertexAttributeFormat.UInt32: return BitConverter.ToUInt32(b, at);
                case VertexAttributeFormat.SInt32: return BitConverter.ToInt32(b, at);
                default: return 0f;
            }
        }

        // ---- the copy

        // null when built (e.Copy, Ready); else why not (implausible: the positions were no mesh - read again)
        private static string Build(Entry e, out bool implausible)
        {
            implausible = false;
            Mesh mesh = e.Source;
            if (mesh == null)
                return "the mesh was destroyed";
            Layout L = e.Layout;
            int n = mesh.vertexCount;
            for (int s = 0; s < MaxStreams; s++)
                if (L.Uses(s) && (e.Bytes[s] == null || e.Bytes[s].Length < L.Strides[s] * n))
                    return "vertex stream " + s + ": " + (e.Bytes[s]?.Length ?? 0) + " bytes for " + n + " vertices of " + L.Strides[s];
            // positions, checked against the mesh's own bounds (its asset may still be uploading: zeros or garbage)
            var positions = new Vector3[n];
            Bounds bounds = mesh.bounds;
            Bounds around = bounds;
            around.Expand(Mathf.Max(bounds.size.magnitude, 0.5f));
            int outside = 0;
            byte[] pb = e.Bytes[L.Position.Stream];
            int ps = L.Strides[L.Position.Stream], pc = FormatSize(L.Position.Format);
            for (int v = 0; v < n; v++)
            {
                int at = v * ps + L.Position.Offset;
                var p = new Vector3(Component(pb, at, L.Position.Format), Component(pb, at + pc, L.Position.Format), Component(pb, at + 2 * pc, L.Position.Format));
                if (float.IsNaN(p.x) || float.IsNaN(p.y) || float.IsNaN(p.z) || float.IsInfinity(p.x) || float.IsInfinity(p.y) || float.IsInfinity(p.z))
                {
                    implausible = true;
                    return "positions not a number";
                }
                if (!around.Contains(p))
                    outside++;
                positions[v] = p;
            }
            if (outside > n / 100)
            {
                implausible = true;
                return outside + " of " + n + " positions far outside the mesh's bounds " + bounds;
            }
            // the triangles, submesh by submesh
            bool index32 = mesh.indexFormat == IndexFormat.UInt32;
            int indexSize = index32 ? 4 : 2;
            int subs = mesh.subMeshCount;
            var triangles = new int[subs][];
            var bases = new int[subs];
            for (int sub = 0; sub < subs; sub++)
            {
                if (mesh.GetTopology(sub) != MeshTopology.Triangles)
                {
                    triangles[sub] = new int[0];
                    continue;
                }
                int start = (int)mesh.GetIndexStart(sub), count = (int)mesh.GetIndexCount(sub) / 3 * 3, baseVertex = (int)mesh.GetBaseVertex(sub);
                if (start < 0 || count < 0 || (long)(start + count) * indexSize > e.IndexBytes.Length)
                    return "submesh " + sub + ": indices " + start + " + " + count + " past the index buffer (" + e.IndexBytes.Length + " bytes)";
                var t = new int[count];
                for (int i = 0; i < count; i++)
                {
                    int at = (start + i) * indexSize;
                    int index = index32 ? (int)BitConverter.ToUInt32(e.IndexBytes, at) : BitConverter.ToUInt16(e.IndexBytes, at);
                    if (index + baseVertex < 0 || index + baseVertex >= n)
                        return "submesh " + sub + ": index " + index + " + base " + baseVertex + " past " + n + " vertices";
                    t[i] = index;
                }
                triangles[sub] = t;
                bases[sub] = baseVertex;
            }
            // the skin: up to four bones a vertex (as SendSkin sends them), the bindposes kept on the CPU
            BoneWeight[] weights = null;
            Matrix4x4[] bindposes = null;
            string skin = "";
            if (L.Skinned)
            {
                try
                {
                    bindposes = mesh.bindposes;
                }
                catch (Exception x)
                {
                    return "its bindposes: " + x.Message;
                }
                if (bindposes == null || bindposes.Length == 0)
                    return "a skinned layout without bindposes";
                weights = new BoneWeight[n];
                byte[] bb = e.Bytes[L.Bones.Stream];
                int bs = L.Strides[L.Bones.Stream], bc = FormatSize(L.Bones.Format), d = L.Bones.Dimension;
                byte[] wb = L.Weights.Present ? e.Bytes[L.Weights.Stream] : null;
                int ws = L.Weights.Present ? L.Strides[L.Weights.Stream] : 0, wc = L.Weights.Present ? FormatSize(L.Weights.Format) : 0;
                var bone = new int[4];
                var weight = new float[4];
                for (int v = 0; v < n; v++)
                {
                    for (int k = 0; k < 4; k++)
                    {
                        bone[k] = 0;
                        weight[k] = 0f;
                        if (k >= d)
                            continue;
                        bone[k] = (int)Component(bb, v * bs + L.Bones.Offset + k * bc, L.Bones.Format);
                        weight[k] = wb != null ? Component(wb, v * ws + L.Weights.Offset + k * wc, L.Weights.Format) : (k == 0 ? 1f : 0f);
                        if (bone[k] < 0 || bone[k] >= bindposes.Length)
                        {
                            if (weight[k] > 0f)
                                return "vertex " + v + ": bone " + bone[k] + " of " + bindposes.Length;
                            bone[k] = 0;
                        }
                    }
                    weights[v] = new BoneWeight
                    {
                        boneIndex0 = bone[0], boneIndex1 = bone[1], boneIndex2 = bone[2], boneIndex3 = bone[3],
                        weight0 = weight[0], weight1 = weight[1], weight2 = weight[2], weight3 = weight[3]
                    };
                }
                skin = ", skinned (" + d + " bone" + (d > 1 ? "s" : "") + " a vertex, " + bindposes.Length + " bindposes)";
            }
            var copy = new Mesh { name = mesh.name + " (KKS RT readable copy)", hideFlags = HideFlags.HideAndDontSave };
            if (index32 || n > 65535)
                copy.indexFormat = IndexFormat.UInt32;
            copy.vertices = positions;
            if (L.Uv0.Present)
                copy.uv = Uvs(e, L.Uv0, L, n);
            if (L.Uv1.Present)
                copy.uv2 = Uvs(e, L.Uv1, L, n);
            copy.subMeshCount = subs;
            for (int sub = 0; sub < subs; sub++)
                copy.SetTriangles(triangles[sub], sub, false, bases[sub]);
            if (weights != null)
            {
                copy.boneWeights = weights;
                copy.bindposes = bindposes;
            }
            copy.bounds = bounds;
            e.Copy = copy;
            e.Stage = Stage.Ready;
            Log?.LogInfo("Mesh '" + e.Name + "' (no CPU copy) read from the GPU: " + n + " vertices, " + subs + " submesh" + (subs != 1 ? "es" : "") +
                         skin + (L.Uv0.Present ? ", uv0" : "") + (L.Uv1.Present ? ", uv1" : "") + "; " + (Time.frameCount - e.AskedFrame) +
                         " frames, try " + (e.Tries + 1) + "; now in the ray tracing");
            return null;
        }

        private static Vector2[] Uvs(Entry e, Channel c, Layout L, int n)
        {
            var uv = new Vector2[n];
            byte[] b = e.Bytes[c.Stream];
            int stride = L.Strides[c.Stream], size = FormatSize(c.Format);
            for (int v = 0; v < n; v++)
            {
                int at = v * stride + c.Offset;
                uv[v] = new Vector2(Component(b, at, c.Format), Component(b, at + size, c.Format));
            }
            return uv;
        }

        // once a second: a mesh destroyed meanwhile (Unity's null), a read nobody asked for in 10 s (its renderer gone: an outfit
        // change, a character leaving, a studio scene change), a copy unused for 60 s - dropped with their reads. A read dropped
        // before it finished is only bytes the bridge stops waiting for: nothing of it was in the rays (a copy enters them only
        // once built), and the native side held its own reference on Unity's buffer until the copy was issued (D3D11 keeps a
        // resource a queued copy reads until the copy is done)
        private static void Sweep()
        {
            float now = Time.unscaledTime;
            if (now < _sweepAt)
                return;
            _sweepAt = now + 1f;
            Gone.Clear();
            foreach (KeyValuePair<int, Entry> kv in Entries)
            {
                Entry e = kv.Value;
                if (e.Source == null || (e.Stage != Stage.Ready && e.Stage != Stage.Failed && now - e.LastAsked > DropUnaskedRead) ||
                    (e.Stage == Stage.Ready && now - e.LastAsked > FreeUnusedCopy))
                    Gone.Add(kv.Key);
            }
            foreach (int id in Gone)
            {
                Entry e = Entries[id];
                if (e.Stage == Stage.Reading || e.Stage == Stage.Waiting)
                {
                    ReadsDropped++;
                    Log?.LogInfo("Mesh '" + e.Name + "': its read from the GPU dropped before it finished (" +
                                 (e.Source == null ? "the mesh was destroyed" : "not asked for in " + DropUnaskedRead.ToString("0") + " s: its renderer gone") +
                                 "; " + ReadsDropped + " so far)");
                }
                DropHandles(e);
                if (e.Copy != null)
                    UnityEngine.Object.Destroy(e.Copy);
                Entries.Remove(id);
            }
        }

        // ---- the creator tools' pick: a skinned copy posed as the renderer draws it now

        /// <summary>The copy's vertices posed by the renderer's bones, relative to its transform's position and rotation (as
        /// SkinnedMeshRenderer.BakeMesh gives them), into target (triangles as the copy's). False when the bones do not match.</summary>
        internal static bool Pose(SkinnedMeshRenderer skinned, Mesh copy, Mesh target)
        {
            Transform[] bones = skinned.bones;
            Matrix4x4[] bind = copy.bindposes;
            BoneWeight[] weights = copy.boneWeights;
            Vector3[] rest = copy.vertices;
            if (bones == null || bones.Length != bind.Length || weights.Length != rest.Length)
                return false;
            Transform t = skinned.transform;
            Matrix4x4 toBaked = Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;
            var m = new Matrix4x4[bones.Length];
            for (int i = 0; i < bones.Length; i++)
                m[i] = bones[i] != null ? toBaked * bones[i].localToWorldMatrix * bind[i] : Matrix4x4.zero;
            var posed = new Vector3[rest.Length];
            for (int v = 0; v < rest.Length; v++)
            {
                BoneWeight w = weights[v];
                Vector3 p = rest[v];
                posed[v] = m[w.boneIndex0].MultiplyPoint3x4(p) * w.weight0 + m[w.boneIndex1].MultiplyPoint3x4(p) * w.weight1 +
                           m[w.boneIndex2].MultiplyPoint3x4(p) * w.weight2 + m[w.boneIndex3].MultiplyPoint3x4(p) * w.weight3;
            }
            target.Clear();
            target.indexFormat = copy.indexFormat;
            target.vertices = posed;
            target.subMeshCount = copy.subMeshCount;
            for (int sub = 0; sub < copy.subMeshCount; sub++)
                target.SetTriangles(copy.GetTriangles(sub), sub, false);
            return true;
        }
    }
}
