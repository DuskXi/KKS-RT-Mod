// 脸部起伏（[Skin] Face: relief from the mesh shape，默认 0.5：2026-12-14 对比 0 / 0.5 / 1 后定的；0 = 关）。
//
// KKS 的脸部网格（cf_O_face）存的法线被抹平过：与三角形的真实朝向相比，夹角中位数约 9 度，五分之一的顶点超过 20 度，
// 而身体只有 1-2 度（2026-12-14 量的，绑定姿势）。直射光下抹平的脸仍有亮面和暗面，只有环境光时就什么起伏都没有了：
// 弱光里脸不如躯体显轮廓。这里按比例把存的法线换回由三角形算出的法线（同一位置的顶点合并后按面积加权），
// 写在脸部网格的一份副本上；量为 0 时用回原网格，什么都不改。
//
// 不动着色器：副本的法线对所有光照项都生效（直射光下也会多出一点鼻子和脸颊的明暗）。
// 只对二次元风格按这个量生效；写实 / 拟真另有自己的量，默认 0（那两种风格的画面是定下来的）。
// 切线没有重算：用了法线贴图的脸会略偏，量小，先记着。
// 光追一侧不受这个开关影响：桥不收网格的法线，native 自己按位置和索引算平滑法线（MeshNormals.h），
// 一直相当于这里的 1 档；这个开关只动光栅画面（2026-12-14 用视图 13 核对过；native 不改）。
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge
{
    internal sealed class FaceRelief
    {
        private sealed class State
        {
            public SkinnedMeshRenderer Renderer;
            public Mesh Original, Ours;
            public float Amount;
        }

        private readonly ManualLogSource _log;
        private readonly Dictionary<int, State> _states = new Dictionary<int, State>();
        private readonly HashSet<int> _failed = new HashSet<int>(); // 网格读不了的：不再每帧重试
        private readonly List<int> _gone = new List<int>();

        private readonly Action<int> _forget; // 副本销毁前：按网格实例 id 记了东西的地方（光追那边的索引缓存）把它那一条去掉

        internal FaceRelief(ManualLogSource log, Action<int> forget = null)
        {
            _log = log;
            _forget = forget;
        }

        private void Drop(Mesh ours)
        {
            if (ours == null)
                return;
            _forget?.Invoke(ours.GetInstanceID());
            UnityEngine.Object.Destroy(ours);
        }

        // 每帧一次：amount 0..1，0 = 原网格
        internal void Frame(ChaControl[] characters, float amount)
        {
            amount = Mathf.Clamp01(amount);
            if (amount <= 0f && _states.Count == 0)
                return;
            // 人物没了的：副本销毁
            _gone.Clear();
            foreach (KeyValuePair<int, State> p in _states)
                if (p.Value.Renderer == null)
                    _gone.Add(p.Key);
            foreach (int id in _gone)
            {
                Drop(_states[id].Ours);
                _states.Remove(id);
            }
            if (characters == null)
                return;
            foreach (ChaControl character in characters)
            {
                SkinnedMeshRenderer face = character != null ? character.rendFace as SkinnedMeshRenderer : null;
                if (face == null || face.sharedMesh == null)
                    continue;
                int id = face.GetInstanceID();
                _states.TryGetValue(id, out State state);
                if (amount <= 0f)
                {
                    if (state != null)
                    {
                        if (face.sharedMesh == state.Ours && state.Original != null)
                            face.sharedMesh = state.Original;
                        Drop(state.Ours);
                        _states.Remove(id);
                    }
                    continue;
                }
                // 游戏换了脸的网格（换头型、换卡）：从新的网格重新做
                Mesh source = state != null && face.sharedMesh == state.Ours ? state.Original : face.sharedMesh;
                if (state != null && face.sharedMesh == state.Ours && Mathf.Abs(state.Amount - amount) < 0.005f)
                    continue;
                if (source == null || !source.isReadable)
                {
                    if (source != null && _failed.Add(source.GetInstanceID()))
                        _log.LogWarning("Face relief: " + source.name + " is not readable, left as it is");
                    continue;
                }
                try
                {
                    Mesh ours = Build(source, amount);
                    if (state != null)
                        Drop(state.Ours);
                    face.sharedMesh = ours;
                    _states[id] = new State { Renderer = face, Original = source, Ours = ours, Amount = amount };
                }
                catch (Exception e)
                {
                    if (_failed.Add(source.GetInstanceID()))
                        _log.LogWarning("Face relief: " + source.name + " failed: " + e.Message);
                }
            }
        }

        // 脸是开口的网格：开口边上的顶点只有脸这一侧的三角形，算出的法线和隔壁网格（脖子在身体网格上，另有发际线、耳后）
        // 存的法线对不上，弱光下会出一圈明暗接缝。所以开口边上的顶点保留存的法线（0），往里按拓扑距离过渡：
        // 第一圈 1/3，第二圈 2/3，第三圈起 1。按合并后的顶点组算。
        private const int FadeRings = 3;

        private static float[] BoundaryFade(Mesh source, int[] group, int groups)
        {
            var edgeUses = new Dictionary<long, int>();
            var neighbours = new List<int>[groups];
            for (int sub = 0; sub < source.subMeshCount; sub++)
            {
                if (source.GetTopology(sub) != MeshTopology.Triangles)
                    continue;
                int[] t = source.GetTriangles(sub);
                for (int i = 0; i + 2 < t.Length; i += 3)
                    for (int e = 0; e < 3; e++)
                    {
                        int a = group[t[i + e]], b = group[t[i + (e + 1) % 3]];
                        if (a == b)
                            continue;
                        long key = a < b ? ((long)a << 32) | (uint)b : ((long)b << 32) | (uint)a;
                        edgeUses.TryGetValue(key, out int uses);
                        edgeUses[key] = uses + 1;
                        if (uses == 0)
                        {
                            (neighbours[a] ?? (neighbours[a] = new List<int>(6))).Add(b);
                            (neighbours[b] ?? (neighbours[b] = new List<int>(6))).Add(a);
                        }
                    }
            }
            int[] ring = new int[groups];
            for (int i = 0; i < groups; i++)
                ring[i] = FadeRings;
            var queue = new Queue<int>();
            foreach (KeyValuePair<long, int> edge in edgeUses)
            {
                if (edge.Value != 1)
                    continue; // 只属于一个三角形的边 = 开口边
                int a = (int)(edge.Key >> 32), b = (int)(edge.Key & 0xffffffffL);
                if (ring[a] != 0) { ring[a] = 0; queue.Enqueue(a); }
                if (ring[b] != 0) { ring[b] = 0; queue.Enqueue(b); }
            }
            while (queue.Count > 0)
            {
                int g = queue.Dequeue();
                if (ring[g] + 1 >= FadeRings || neighbours[g] == null)
                    continue;
                foreach (int n in neighbours[g])
                    if (ring[n] > ring[g] + 1)
                    {
                        ring[n] = ring[g] + 1;
                        queue.Enqueue(n);
                    }
            }
            float[] fade = new float[groups];
            for (int i = 0; i < groups; i++)
                fade[i] = ring[i] / (float)FadeRings;
            return fade;
        }

        // 原网格的副本，法线 = normalize(lerp(存的, 三角形算出的, amount * 到开口边的过渡))
        private static Mesh Build(Mesh source, float amount)
        {
            Vector3[] v = source.vertices;
            Vector3[] stored = source.normals;
            if (stored == null || stored.Length != v.Length)
                throw new InvalidOperationException("no normals");
            // 同一位置的顶点（贴图接缝处拆开的）合并成一组，法线一起算，接缝两侧才不会各朝各的
            var groupOf = new Dictionary<Vector3Int, int>(v.Length);
            int[] group = new int[v.Length];
            int groups = 0;
            for (int i = 0; i < v.Length; i++)
            {
                var key = new Vector3Int(Mathf.RoundToInt(v[i].x * 100000f), Mathf.RoundToInt(v[i].y * 100000f), Mathf.RoundToInt(v[i].z * 100000f));
                if (!groupOf.TryGetValue(key, out int g))
                {
                    g = groups++;
                    groupOf[key] = g;
                }
                group[i] = g;
            }
            Vector3[] sum = new Vector3[groups];
            for (int sub = 0; sub < source.subMeshCount; sub++)
            {
                if (source.GetTopology(sub) != MeshTopology.Triangles)
                    continue;
                int[] t = source.GetTriangles(sub);
                for (int i = 0; i + 2 < t.Length; i += 3)
                {
                    // 叉积的长度 = 两倍面积：直接累加就是面积加权
                    Vector3 n = Vector3.Cross(v[t[i + 1]] - v[t[i]], v[t[i + 2]] - v[t[i]]);
                    sum[group[t[i]]] += n;
                    sum[group[t[i + 1]]] += n;
                    sum[group[t[i + 2]]] += n;
                }
            }
            float[] inward = BoundaryFade(source, group, groups);
            Vector3[] result = new Vector3[v.Length];
            for (int i = 0; i < v.Length; i++)
            {
                Vector3 geometric = sum[group[i]];
                Vector3 n = stored[i];
                // 退化的顶点、或算出来与存的法线反向的（双面、内侧的面）：保留存的
                if (geometric.sqrMagnitude > 1e-20f)
                {
                    geometric.Normalize();
                    if (Vector3.Dot(geometric, n) > 0f)
                        n = Vector3.Lerp(n, geometric, amount * inward[group[i]]);
                }
                result[i] = n.sqrMagnitude > 1e-12f ? n.normalized : stored[i];
            }
            Mesh ours = UnityEngine.Object.Instantiate(source);
            ours.name = source.name; // 按网格名字认脸的地方（皮肤部位图）照旧
            ours.normals = result;
            return ours;
        }
    }
}
