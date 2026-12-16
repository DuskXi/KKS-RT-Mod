// KKS RT Bridge 0.11: the material inspector ([Materials] Material inspector, Ctrl+Shift+I by default). Click a surface in
// the game and see what the material system made of it: every parameter with its final value, the layer and the rule
// (pack, file:line) or code stage it came from, every other value that was offered and overruled, the rules that matched,
// the notes and the material properties the result depends on. For rule pack authors ("why does my rule not apply?") and
// for players (copy the material as a rule, change a number, reload).
//
// Picking is one CPU ray cast per click, never per frame: the renderers' world bounds first, then the triangles of the
// candidates (nearest bounds first), per submesh; the submesh is the material slot, and materials beyond the submeshes are
// overlays drawn again over the last one. Skinned renderers are baked (BakeMesh) into one reused mesh. Meshes the CPU cannot
// read are hit by their bounds and marked approximate. Closed, the inspector does nothing per frame but test its key.
//
// [Materials] Inspector self-test (for the render bot, which neither sees IMGUI nor clicks): once per scene (scene name +
// map number), 5 s after it settled, the inspector picks at the screen's centre and at a quarter from either side through
// the very path a click takes, writes everything the window would show to the log ("Materials inspector self-test:"
// lines), draws the window for one frame (every section open) and closes it again.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx.Configuration;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal sealed class MaterialInspector : MonoBehaviour
    {
        private const int WindowId = 0x4B4B4D49; // "KKMI"
        private const float WindowWidth = 640f;
        private const int MaxExact = 5, MaxApproximate = 3;
        private const float ClickSlop = 5f;      // pixels: a press that moves further is a drag, left to the game's camera
        private const float SlowPickMs = 30f;
        private const int MaxProblems = 50;
        private const string EffectiveFile = "_effective_rules.json";

        // ---- state

        private bool _open, _picking = true, _showEmpty, _placed;
        private Rect _rect = new Rect(80f, 60f, WindowWidth, 0f);
        private Vector2 _scroll;
        private float _scale = 1f, _nextCheck;
        private string _title = "", _status = "", _pickStatus = "", _snippet;
        private GUI.WindowFunction _windowFunction;

        // a left press on the game view: it picks on release when it did not move (a drag stays the game camera's)
        private bool _press, _pressTaken;
        private Vector2 _pressAt;

        // things clicked in the window are done at the next layout pass, so a layout and its event see the same controls
        private enum Act { SelectHit, SelectSlot, ToggleRow, TogglePack, Fold, ShowEmpty, Picking, Reload, CopyRule, Export, Refresh }

        private struct Pending
        {
            internal Act Act;
            internal int Arg;
        }

        private readonly List<Pending> _pending = new List<Pending>();

        // ---- the self-test ([Materials] Inspector self-test)

        private const string SelfTestPrefix = "Materials inspector self-test: ";
        private const float SelfTestSettle = 5f, SelfTestDrawWait = 3f;
        private ConfigEntry<bool> _selfTest;
        private bool _selfTestBound;
        private float _selfTestNextCheck, _lastPickMs;
        private readonly SceneSettle _settle = new SceneSettle(SelfTestSettle);
        // the one frame the window is drawn: the state before, and the passes seen
        private bool _drawing, _drawWasOpen;
        private float _drawDeadline;
        private int _drawLayouts, _drawRepaints, _drawErrorsBefore;
        private bool[] _drawFolds, _drawPacks;
        private List<string> _drawExpanded;
        private string _drawSnippet;
        private readonly HashSet<string> _guiErrors = new HashSet<string>();
        private int _guiErrorCount;

        // ---- picking

        private struct Candidate
        {
            internal Renderer Renderer;
            internal float Enter;   // where the ray enters the renderer's bounds (0 when it starts inside)
            internal bool Inside;
        }

        private sealed class Hit
        {
            internal Renderer Renderer;
            internal float Distance;
            internal int Submesh = -1, Slot;
            internal bool Approximate, Inside, Skinned, Batched;
            internal int OverlayFirst = -1, OverlayCount;
            internal string Label = "";
        }

        private static readonly Comparison<Candidate> ByEnter = (a, b) => a.Enter.CompareTo(b.Enter);
        private static readonly Comparison<Hit> ByDistance = (a, b) => a.Distance.CompareTo(b.Distance);
        private readonly List<Candidate> _candidates = new List<Candidate>();
        private readonly List<Hit> _found = new List<Hit>();
        private readonly List<Hit> _hits = new List<Hit>();
        private readonly List<Vector3> _vertices = new List<Vector3>();
        private readonly List<int> _indices = new List<int>();
        private readonly float[] _nearest = new float[MaxExact]; // the nearest exact hits so far, ascending (stop early)
        private int _nearestCount;
        private readonly HashSet<int> _warned = new HashSet<int>();
        private Mesh _baked;
        private int _selected = -1, _slot;

        // ---- what the window shows (rebuilt when the selection or the rules change, never per frame)

        private sealed class Fold
        {
            internal bool Open;
            private string _closed = "", _opened = "";

            internal Fold(bool open)
            {
                Open = open;
            }

            internal string Label = "";

            internal void Text(string text)
            {
                Label = text;
                _closed = "[+] " + text;
                _opened = "[-] " + text;
            }

            internal string Shown => Open ? _opened : _closed;
        }

        private const int FoldPacks = 0, FoldProblems = 1, FoldRuleNotes = 2, FoldFacts = 3, FoldHits = 4, FoldNotes = 5, FoldDepends = 6,
                          FoldSnippet = 7, FoldCount = 8;
        private readonly Fold[] _folds =
        {
            new Fold(true), new Fold(false), new Fold(false), new Fold(true), new Fold(true), new Fold(true), new Fold(false), new Fold(false),
        };

        private sealed class PackView
        {
            internal string Line = "";
            internal bool Open, Troubled;
            internal readonly List<string> Lines = new List<string>();
            internal readonly List<int> Kinds = new List<int>(); // 0 plain, 1 warning, 2 error
        }

        private MaterialEngine _engineSeen;
        private object _rulesSeen;
        private int _buildsSeen = -1;
        private string _ovRules = "", _ovCache = "", _ovParity;
        private bool _ovParityBad;
        private int _statResolves = -1, _statHits = -1, _statRevalidations = -1, _statEntries = -1, _statChecked = -1, _statDiffers = -1;
        private readonly List<PackView> _packs = new List<PackView>();
        private readonly List<string> _problems = new List<string>();
        private readonly List<bool> _problemErrors = new List<bool>();
        private readonly List<string> _ruleNotes = new List<string>();

        private sealed class Detail
        {
            internal Material Material;
            internal ResolvedMaterial Resolved;
            internal bool Seen;
            internal string Kind;
            internal readonly List<string> Header = new List<string>();
            internal GUIContent[] Slots;
            internal string Unseen; // the "not handled by the material system" message, or null
            internal readonly List<string> FactKeys = new List<string>(), FactValues = new List<string>();
            internal List<ParamRow> Rows = new List<ParamRow>();
            internal List<string> Hits = new List<string>(), Notes = new List<string>(), Depends = new List<string>();
            internal string Timing = "";
        }

        private Detail _detail;
        private readonly HashSet<string> _expanded = new HashSet<string>(StringComparer.Ordinal);

        // ---- styles and layout options (made once)

        private GUIStyle _wrap, _dim, _red, _yellow, _green, _bold, _link, _hitButton;
        private GUILayoutOption[] _wWindow, _wFold, _wName, _wValue, _wLayer, _wSource, _wFactKey, _wFactValue, _wButton, _wSmallButton, _hScroll;
        private float _hScrollFor = -1f;
        private static readonly Rect DragArea = new Rect(0f, 0f, 10000f, 22f);

        // ---- lifetime

        private void Awake()
        {
            _windowFunction = Window;
            useGUILayout = false; // closed: no layout pass
            if (MaterialHooks.Engine != null)
                BindSelfTest(MaterialHooks.Engine);
        }

        private void OnDestroy()
        {
            if (_baked != null)
                Destroy(_baked);
            _baked = null;
        }

        private void Update()
        {
            MaterialEngine engine = MaterialHooks.Engine;
            if (engine == null)
                return;
            if (!_selfTestBound)
                BindSelfTest(engine);
            if (engine.InspectorKey.Value.IsDown())
            {
                if (_open)
                    Close();
                else
                    Open(engine);
            }
            if (_drawing)
                SelfTestDrawn();
            else if (_selfTest != null && _selfTest.Value)
                SelfTestTick(engine);
            if (!_open)
                return;
            // the self-test's one frame of window takes no input from the game
            if (!(_drawing && !_drawWasOpen))
                HandleMouse();
            if (Time.unscaledTime >= _nextCheck)
            {
                _nextCheck = Time.unscaledTime + 0.5f;
                Refresh(engine, false);
            }
        }

        private void Open(MaterialEngine engine)
        {
            Show(engine);
            if (_hits.Count == 0)
                _pickStatus = "拾取模式开着：在游戏画面上点一下表面（按住拖动不算，留给相机）。";
            Refresh(engine, true);
        }

        private void Show(MaterialEngine engine)
        {
            _open = true;
            useGUILayout = true;
            if (!_placed)
            {
                // the first time at the right edge (the RT panel opens at the left)
                _placed = true;
                float scale = Mathf.Max(1f, Screen.height / 1080f);
                _rect.x = Mathf.Max(0f, Screen.width / scale - WindowWidth - 40f);
            }
            _title = "KKS RT 材质检查器（" + KeyText(engine.InspectorKey.Value) + " 开 / 关）";
        }

        private void Close()
        {
            _open = false;
            useGUILayout = false;
            _press = false;
            _pending.Clear();
            if (_baked != null)
                _baked.Clear(false);
        }

        // ---- input: the window keeps the mouse to itself; a click on the game view picks

        private bool MouseOver(Vector2 mouse)
        {
            var screen = new Rect(_rect.x * _scale, _rect.y * _scale, _rect.width * _scale, _rect.height * _scale);
            return screen.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
        }

        private void HandleMouse()
        {
            Vector2 mouse = Input.mousePosition;
            bool down = Input.GetMouseButtonDown(0), up = Input.GetMouseButtonUp(0), held = Input.GetMouseButton(0);
            bool over = MouseOver(mouse);
            // as the RT panel does: while a button is held or the wheel turns over the window, the game gets no input
            bool reset = over && (held || down || up || Input.GetMouseButton(1) || Input.GetMouseButton(2) || Input.mouseScrollDelta.y != 0f);
            if (!_picking)
                _press = false;
            else
            {
                if (down && !over)
                {
                    _press = true;
                    _pressTaken = false;
                    _pressAt = mouse;
                    reset = true; // the game does not see the press that may become a pick
                }
                if (_press && (up || !held))
                {
                    _press = false;
                    if (!_pressTaken && (mouse - _pressAt).sqrMagnitude <= ClickSlop * ClickSlop)
                    {
                        Pick(_pressAt);
                        reset = true;
                    }
                }
            }
            if (reset)
                Input.ResetInputAxes();
        }

        // ---- picking

        private static Camera PickCamera()
        {
            Camera main = Camera.main;
            if (main != null && main.isActiveAndEnabled)
                return main;
            Camera best = null;
            foreach (Camera c in Camera.allCameras)
                if (c != null && c.isActiveAndEnabled && c.targetTexture == null && (best == null || c.depth > best.depth))
                    best = c;
            return best;
        }

        private void Pick(Vector2 screen)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _hits.Clear();
            _found.Clear();
            _candidates.Clear();
            _nearestCount = 0;
            _selected = -1;
            _detail = null;
            _lastPickMs = 0f;
            Camera camera = PickCamera();
            if (camera == null)
            {
                _pickStatus = "找不到相机，没法拾取。";
                return;
            }
            Ray ray = camera.ScreenPointToRay(new Vector3(screen.x, screen.y, 0f)); // starts on the near plane
            float along = Vector3.Dot(ray.direction, camera.transform.forward);
            float maxDistance = along > 1e-4f ? (camera.farClipPlane - camera.nearClipPlane) / along : float.MaxValue;
            int mask = camera.cullingMask;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                // meshes and skinned meshes only (no particles, lines, trails, sprites); drawn by this camera; not shadow-only;
                // not the bridge's own hidden proxies (forceRenderingOff)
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
            _candidates.Sort(ByEnter);
            int tested = 0;
            foreach (Candidate c in _candidates)
            {
                // the bounds are entered before any triangle in them: once five hits are nearer, nothing further can be
                if (_nearestCount >= MaxExact && c.Enter > _nearest[MaxExact - 1])
                    break;
                tested++;
                try
                {
                    Test(c, ray, maxDistance);
                }
                catch (Exception e)
                {
                    if (_warned.Add(c.Renderer.GetInstanceID()))
                        MaterialHooks.Log.LogWarning("Material inspector: could not ray-test " + c.Renderer.name + ": " + e.Message);
                    AddApproximate(c);
                }
            }
            if (_baked != null)
                _baked.Clear(false);
            _found.Sort(ByDistance);
            int exact = 0, approximate = 0;
            foreach (Hit h in _found)
            {
                if (h.Approximate ? approximate++ >= MaxApproximate : exact++ >= MaxExact)
                    continue;
                _hits.Add(h);
            }
            _found.Clear();
            for (int i = 0; i < _hits.Count; i++)
                _hits[i].Label = HitLabel(i, _hits[i]);
            float ms = (float)watch.Elapsed.TotalMilliseconds;
            _lastPickMs = ms;
            string time = ms > SlowPickMs ? "；这次拾取用了 " + ms.ToString("0.0", CultureInfo.InvariantCulture) + " ms" : "";
            if (_hits.Count == 0)
            {
                _pickStatus = "这里什么也没点中（只看启用的网格和蒙皮网格；粒子、界面不算；射线穿过 " + _candidates.Count + " 个物体的包围盒）" + time + "。";
                _candidates.Clear();
                return;
            }
            _pickStatus = "沿射线点中 " + _hits.Count + " 处（最多列 " + MaxExact + " 处精确命中、" + MaxApproximate + " 处近似），射线穿过 " +
                          _candidates.Count + " 个包围盒、测了 " + tested + " 个" + time + "。";
            _candidates.Clear();
            int first = 0;
            for (int i = 0; i < _hits.Count; i++)
                if (!_hits[i].Approximate)
                {
                    first = i;
                    break;
                }
            Select(first, -1);
        }

        private void Test(Candidate c, Ray ray, float maxDistance)
        {
            Renderer r = c.Renderer;
            Material[] materials = r.sharedMaterials;
            if (materials.Length == 0)
                return;
            var skinned = r as SkinnedMeshRenderer;
            if (skinned != null)
            {
                Mesh shared = skinned.sharedMesh;
                if (shared == null || !shared.isReadable)
                {
                    AddApproximate(c);
                    return;
                }
                if (_baked == null)
                    _baked = new Mesh { name = "KKS RT inspector bake", hideFlags = HideFlags.HideAndDontSave };
                // Unity 2019.4's BakeMesh(Mesh) (the useScale overload came in 2020.2) writes the posed vertices relative to
                // the renderer's transform position and rotation, with the transform's scale already in them. Baked -> world
                // is therefore TRS(position, rotation, 1), i.e. localToWorldMatrix with lossyScale divided out; multiplying
                // by localToWorldMatrix would scale twice (a character at 1.1 picked 10 % too large about its pivot).
                // RtBridgePlugin's skinned proxies and tracked bakes use the same convention (checked there with the
                // Ctrl+Shift+F10 alignment log). The ray goes into the baked space instead of the vertices out of it; a rigid
                // move keeps the ray parameter, so t is still the world distance.
                skinned.BakeMesh(_baked);
                Transform t = skinned.transform;
                Vector3 p = t.position;
                Quaternion q = t.rotation;
                float ox = ray.origin.x, oy = ray.origin.y, oz = ray.origin.z, dx = ray.direction.x, dy = ray.direction.y, dz = ray.direction.z;
                PickMath.WorldToBaked(p.x, p.y, p.z, q.x, q.y, q.z, q.w, ref ox, ref oy, ref oz);
                PickMath.InverseRotate(q.x, q.y, q.z, q.w, ref dx, ref dy, ref dz);
                TestTriangles(c, _baked, new Vector3(ox, oy, oz), new Vector3(dx, dy, dz), 0, _baked.subMeshCount, materials.Length, maxDistance, false, true);
                return;
            }
            MeshFilter filter = r.GetComponent<MeshFilter>();
            Mesh mesh = filter != null ? filter.sharedMesh : null;
            if (mesh == null || !mesh.isReadable)
            {
                AddApproximate(c);
                return;
            }
            // a statically batched renderer draws its own submeshes of the combined mesh, whose vertices are in the batch
            // root's space (Renderer.localToWorldMatrix is that root's matrix, identity without one)
            bool batched = r.isPartOfStaticBatch;
            Matrix4x4 toWorld = batched ? r.localToWorldMatrix : r.transform.localToWorldMatrix;
            if (Mathf.Abs(toWorld.determinant) < 1e-15f)
            {
                AddApproximate(c);
                return;
            }
            // the ray into the mesh's own space (an affine map keeps the ray parameter: t stays the world distance)
            Matrix4x4 toLocal = toWorld.inverse;
            Vector3 origin = toLocal.MultiplyPoint3x4(ray.origin), direction = toLocal.MultiplyVector(ray.direction);
            int first = batched ? ((MeshRenderer)r).subMeshStartIndex : 0;
            int count = batched ? Mathf.Min(materials.Length, mesh.subMeshCount - first) : mesh.subMeshCount;
            TestTriangles(c, mesh, origin, direction, first, count, materials.Length, maxDistance, batched, false);
        }

        private void TestTriangles(Candidate c, Mesh mesh, Vector3 o, Vector3 d, int first, int count, int materialCount, float maxDistance,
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
                    if (step == 4)
                    {
                        int id = _indices[i + 3];
                        if (id >= vertexCount)
                            continue;
                        Vector3 e = _vertices[id];
                        if (PickMath.RayTriangle(o.x, o.y, o.z, d.x, d.y, d.z, a.x, a.y, a.z, v.x, v.y, v.z, e.x, e.y, e.z, 0f, out t) && t < best)
                            best = t;
                    }
                }
                if (best > maxDistance)
                    continue;
                var hit = new Hit { Renderer = c.Renderer, Distance = best, Submesh = sub, Slot = s, Skinned = skinned, Batched = batched };
                // materials beyond the submeshes are drawn again over the last submesh (overlays)
                if (!batched && s == count - 1 && materialCount > count)
                {
                    hit.OverlayFirst = count;
                    hit.OverlayCount = materialCount - count;
                }
                Add(hit);
            }
            _indices.Clear();
            _vertices.Clear();
        }

        private void AddApproximate(Candidate c)
        {
            Add(new Hit
            {
                Renderer = c.Renderer, Distance = c.Enter, Slot = 0, Approximate = true, Inside = c.Inside, Skinned = c.Renderer is SkinnedMeshRenderer,
            });
        }

        private void Add(Hit hit)
        {
            _found.Add(hit);
            if (hit.Approximate)
                return;
            // keep the nearest exact distances, ascending
            int at;
            if (_nearestCount < MaxExact)
                at = _nearestCount++;
            else if (hit.Distance < _nearest[MaxExact - 1])
                at = MaxExact - 1;
            else
                return;
            _nearest[at] = hit.Distance;
            for (int i = at; i > 0 && _nearest[i] < _nearest[i - 1]; i--)
            {
                float swap = _nearest[i];
                _nearest[i] = _nearest[i - 1];
                _nearest[i - 1] = swap;
            }
        }

        private static string PathOf(Transform t, int maxParts)
        {
            var parts = new List<string>();
            for (Transform p = t; p != null; p = p.parent)
            {
                if (parts.Count >= maxParts)
                {
                    parts.Add("...");
                    break;
                }
                parts.Add(p.name);
            }
            parts.Reverse();
            return string.Join("/", parts.ToArray());
        }

        private static string HitLabel(int index, Hit h)
        {
            var sb = new StringBuilder();
            sb.Append(index + 1).Append(". ").Append(h.Distance.ToString("0.00", CultureInfo.InvariantCulture)).Append(" m  ");
            Renderer r = h.Renderer;
            if (r == null)
                return sb.Append("（物体已经不在了）").ToString();
            sb.Append(PathOf(r.transform, 4));
            Material[] materials = r.sharedMaterials;
            if (h.Approximate)
                sb.Append(" · 子网格 ?");
            else
                sb.Append(" · 子网格 ").Append(h.Submesh).Append(h.Batched ? "（静态合批）" : "");
            sb.Append(" · ").Append(h.Slot < materials.Length && materials[h.Slot] != null ? materials[h.Slot].name : "（空槽）");
            if (h.Approximate)
                sb.Append(materials.Length > 1 ? " 等 " + materials.Length + " 个材质" : "")
                  .Append(h.Inside ? " · 近似（网格不可读，按包围盒；相机在包围盒里，距离不准）" : " · 近似（网格不可读，按包围盒）");
            if (h.OverlayCount > 0)
            {
                sb.Append(" · 叠加层：");
                for (int i = h.OverlayFirst; i < h.OverlayFirst + h.OverlayCount && i < materials.Length; i++)
                    sb.Append(i > h.OverlayFirst ? "、" : "").Append(materials[i] != null ? materials[i].name : "（空槽）").Append("（槽 ").Append(i).Append("）");
            }
            return sb.ToString();
        }

        // ---- the selection

        private void Select(int index, int slot)
        {
            if (index < 0 || index >= _hits.Count)
                return;
            _selected = index;
            _slot = slot >= 0 ? slot : _hits[index].Slot;
            _snippet = null;
            _folds[FoldSnippet].Open = false;
            BuildDetail();
        }

        private void BuildDetail()
        {
            _detail = null;
            if (_selected < 0 || _selected >= _hits.Count)
                return;
            Hit hit = _hits[_selected];
            var d = new Detail();
            _detail = d;
            Renderer r = hit.Renderer;
            if (r == null)
            {
                d.Unseen = "这个物体已经不在了（换场景了？）。再点一次画面。";
                return;
            }
            Material[] materials = r.sharedMaterials;
            _slot = Mathf.Clamp(_slot, 0, Mathf.Max(0, materials.Length - 1));
            Mesh mesh = hit.Skinned ? ((SkinnedMeshRenderer)r).sharedMesh : (r.GetComponent<MeshFilter>() != null ? r.GetComponent<MeshFilter>().sharedMesh : null);
            int subCount = mesh != null ? mesh.subMeshCount : 0;
            d.Header.Add("渲染器：" + PathOf(r.transform, 16) + (hit.Skinned ? "（蒙皮网格）" : "") + " · 层 " + r.gameObject.layer + " " +
                         LayerMask.LayerToName(r.gameObject.layer));
            if (mesh != null)
                d.Header.Add("网格：" + mesh.name + (mesh.isReadable ? "" : "（CPU 不可读）") + " · " + subCount + " 个子网格 · " + materials.Length + " 个材质槽" +
                             (hit.Batched ? " · 静态合批" : ""));
            if (materials.Length > 1)
            {
                d.Slots = new GUIContent[materials.Length];
                for (int i = 0; i < materials.Length; i++)
                    d.Slots[i] = new GUIContent("槽 " + i + "：" + (materials[i] != null ? materials[i].name : "（空）") +
                                                (!hit.Batched && subCount > 0 && i >= subCount ? "（叠加层）" : "") + (i == hit.Slot && !hit.Approximate ? "（点中）" : ""));
            }
            Material m = _slot < materials.Length ? materials[_slot] : null;
            d.Material = m;
            if (m == null)
            {
                d.Unseen = "这个材质槽是空的。";
                return;
            }
            Shader shader = m.shader;
            d.Header.Add("材质：" + m.name + " · 实例 id " + m.GetInstanceID());
            d.Header.Add("着色器：" + (shader != null ? shader.name : "（无）") + " · 渲染队列 " + m.renderQueue);
            MaterialEngine engine = MaterialHooks.Engine;
            MaterialEngine.Entry entry = engine != null ? engine.EntryFor(m, false) : null;
            ResolvedMaterial res = null;
            if (entry != null)
                try
                {
                    res = MaterialHooks.Describe(m);
                }
                catch (Exception e)
                {
                    d.Unseen = "材质系统解析这个材质时出错：" + e.GetType().Name + ": " + e.Message;
                    return;
                }
            d.Seen = entry != null && res != null;
            d.Resolved = res;
            if (!d.Seen)
            {
                d.Unseen = "材质系统没处理过这个材质（不是被统一着色或房间光照接管的材质）。着色器 " + (shader != null ? shader.name : "（无）") + "，名字 " + m.name + "。";
                return;
            }
            d.Kind = res.Facts.Text(MaterialFacts.Kind) ?? entry.Kind;
            string original = res.Facts.Text(MaterialFacts.OriginalShader);
            if (!string.IsNullOrEmpty(original))
                d.Header.Add("原来的着色器：" + original);
            d.Header.Add("种类：" + InspectorText.KindZh(d.Kind) + " · 材质系统 " + (Time.unscaledTime - entry.At).ToString("0", CultureInfo.InvariantCulture) + " 秒前解析");
            InspectorText.Facts(res.Facts, d.FactKeys, d.FactValues);
            d.Rows = InspectorText.Rows(res, _showEmpty);
            d.Hits = InspectorText.HitLines(res);
            d.Notes = new List<string>(res.Notes);
            d.Depends = InspectorText.Depends(res);
            d.Timing = "解析耗时 " + res.ResolveMilliseconds.ToString("0.000", CultureInfo.InvariantCulture) + " ms · 规则集 " + (res.RuleSetVersion ?? "?") +
                       " · 读了 " + res.PropertiesRead.Count + " 个材质属性、" + res.TexturesRead.Count + " 个贴图槽";
            _folds[FoldFacts].Text("事实（" + d.FactKeys.Count + "）：规则的 when: 能用的东西");
            _folds[FoldHits].Text("命中的规则（" + d.Hits.Count + "）");
            _folds[FoldNotes].Text("备注（" + d.Notes.Count + "）");
            _folds[FoldDepends].Text("依赖：读过的材质属性（" + d.Depends.Count + "，它们变了就重新解析）");
        }

        // the rules were rebuilt, the material was resolved again, the counters moved: what is shown follows (twice a second)
        private void Refresh(MaterialEngine engine, bool force)
        {
            if (force || engine != _engineSeen || engine.Rules != _rulesSeen || engine.Builds != _buildsSeen)
            {
                _engineSeen = engine;
                _rulesSeen = engine.Rules;
                _buildsSeen = engine.Builds;
                BuildOverview(engine);
                force = true;
            }
            BuildStats(engine);
            if (_detail == null || _selected < 0)
                return;
            if (force)
            {
                BuildDetail();
                return;
            }
            Material m = _detail.Material;
            if (m == null)
                return;
            MaterialEngine.Entry e = engine.EntryFor(m, false);
            if ((e != null) != _detail.Seen || (e != null && e.Resolved != null && e.Resolved != _detail.Resolved))
                BuildDetail();
        }

        private void BuildOverview(MaterialEngine engine)
        {
            _packs.Clear();
            _problems.Clear();
            _problemErrors.Clear();
            _ruleNotes.Clear();
            var rules = engine.Rules;
            if (rules == null)
            {
                _ovRules = "规则集还没建好。";
                _folds[FoldPacks].Text("规则包（0）");
                _folds[FoldProblems].Text("问题（0）");
                _folds[FoldRuleNotes].Text("规则集说明（0）");
                return;
            }
            _ovRules = "规则集 " + rules.Fingerprint + " · 第 " + engine.Builds + " 次构建，用时 " +
                       engine.BuildMilliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms（" + engine.BuiltAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                       "）· " + rules.Groups.Count + " 组 " + rules.RuleCount + " 条规则 · " + rules.Shaders.Count + " 个着色器条目";
            int errors = 0, warnings = 0;
            foreach (DataError e in rules.Problems)
            {
                if (e.IsWarning)
                    warnings++;
                else
                    errors++;
                if (_problems.Count < MaxProblems)
                {
                    _problems.Add(e.ToString());
                    _problemErrors.Add(!e.IsWarning);
                }
            }
            foreach (var p in rules.Packs)
            {
                var view = new PackView { Troubled = p.Errors > 0 || !p.Loaded };
                view.Line = (p.Loaded ? "" : "【没载入】") + p.Id + " · " + InspectorText.OriginZh(p.Origin) + " · 优先级 " + p.Priority + " · " + p.Rules + " 条规则" +
                            " · 错误 " + p.Errors + " / 警告 " + p.Warnings;
                view.Lines.Add("位置 " + p.Location + (string.IsNullOrEmpty(p.Version) ? "" : " · 版本 " + p.Version) + (p.Name != null && p.Name != p.Id ? " · " + p.Name : ""));
                view.Kinds.Add(0);
                var files = new HashSet<string>(p.Files, StringComparer.OrdinalIgnoreCase);
                foreach (string f in p.Files)
                {
                    view.Lines.Add("文件 " + f);
                    view.Kinds.Add(0);
                }
                int shown = 0;
                foreach (DataError e in rules.Problems)
                {
                    if (e.Source == null || e.Source.File == null || !files.Contains(e.Source.File))
                        continue;
                    if (shown++ >= MaxProblems)
                        break;
                    view.Lines.Add(e.ToString());
                    view.Kinds.Add(e.IsWarning ? 1 : 2);
                }
                if (shown == 0 && (p.Errors > 0 || p.Warnings > 0))
                {
                    view.Lines.Add("（这个包的问题没有记下文件位置，见下面的全部问题）");
                    view.Kinds.Add(0);
                }
                _packs.Add(view);
            }
            _ruleNotes.AddRange(rules.Notes);
            foreach (string s in engine.SourceLines)
                _ruleNotes.Add("来源：" + s);
            _folds[FoldPacks].Text("规则包（" + rules.Packs.Count + "）：点开看位置、文件和问题");
            _folds[FoldProblems].Text("全部问题：错误 " + errors + " · 警告 " + warnings + (rules.Problems.Count > MaxProblems ? "（列前 " + MaxProblems + " 条）" : ""));
            _folds[FoldRuleNotes].Text("规则集说明和来源（" + _ruleNotes.Count + "）");
        }

        private void BuildStats(MaterialEngine engine)
        {
            if (engine.Resolves == _statResolves && engine.Hits == _statHits && engine.Revalidations == _statRevalidations &&
                engine.Entries.Count == _statEntries && MaterialHooks.ParityChecked == _statChecked && MaterialHooks.ParityDiffers == _statDiffers &&
                (_ovParity != null) == engine.Check.Value)
                return;
            _statResolves = engine.Resolves;
            _statHits = engine.Hits;
            _statRevalidations = engine.Revalidations;
            _statEntries = engine.Entries.Count;
            _statChecked = MaterialHooks.ParityChecked;
            _statDiffers = MaterialHooks.ParityDiffers;
            _ovCache = "缓存：解析 " + _statResolves + " 次 · 用了缓存 " + _statHits + " 次 · 依赖变了重新解析 " + _statRevalidations + " 次 · 记着 " + _statEntries + " 个材质";
            _ovParity = engine.Check.Value ? "对照 0.10.29 旧表：比较了 " + _statChecked + " 项，不同 " + _statDiffers + " 项" + (_statDiffers > 0 ? "（详见日志 Materials parity）" : "") : null;
            _ovParityBad = _statDiffers > 0;
        }

        // ---- buttons

        private void Apply(Pending p)
        {
            MaterialEngine engine = MaterialHooks.Engine;
            switch (p.Act)
            {
                case Act.SelectHit:
                    Select(p.Arg, -1);
                    break;
                case Act.SelectSlot:
                    _slot = p.Arg;
                    _snippet = null;
                    BuildDetail();
                    break;
                case Act.ToggleRow:
                    if (_detail != null && p.Arg >= 0 && p.Arg < _detail.Rows.Count)
                    {
                        string name = _detail.Rows[p.Arg].Name;
                        if (!_expanded.Remove(name))
                            _expanded.Add(name);
                    }
                    break;
                case Act.TogglePack:
                    if (p.Arg >= 0 && p.Arg < _packs.Count)
                        _packs[p.Arg].Open = !_packs[p.Arg].Open;
                    break;
                case Act.Fold:
                    _folds[p.Arg].Open = !_folds[p.Arg].Open;
                    break;
                case Act.ShowEmpty:
                    _showEmpty = !_showEmpty;
                    BuildDetail();
                    break;
                case Act.Picking:
                    _picking = p.Arg != 0;
                    _press = false;
                    break;
                case Act.Refresh:
                    if (engine != null)
                        Refresh(engine, true);
                    break;
                case Act.Reload:
                    if (engine == null)
                        break;
                    engine.MarkDirty();
                    _status = "已要求重新读取规则包，下一帧生效（游戏里按 " + KeyText(engine.ReloadKey.Value) + " 也一样）。";
                    break;
                case Act.CopyRule:
                    CopyRule(engine);
                    break;
                case Act.Export:
                    Export(engine);
                    break;
            }
        }

        private void CopyRule(MaterialEngine engine)
        {
            if (engine == null || _detail == null || !_detail.Seen || _detail.Resolved == null)
            {
                _status = "先点中一个材质系统处理过的材质。";
                return;
            }
            try
            {
                _snippet = RuleSnippet.Build(_detail.Resolved, MaterialEngine.UserFolder, KeyText(engine.ReloadKey.Value),
                                             DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), engine.Rules != null ? engine.Rules.Fingerprint : "?");
                GUIUtility.systemCopyBuffer = _snippet;
                _folds[FoldSnippet].Text("刚复制的规则（" + _snippet.Split('\n').Length + " 行）");
                _status = "已复制为规则（剪贴板）。改好数值存到 " + Path.Combine(MaterialEngine.UserFolder, RuleSnippet.FileName) + "，按 " +
                          KeyText(engine.ReloadKey.Value) + " 重新读取。";
            }
            catch (Exception e)
            {
                _snippet = null;
                _status = "复制失败：" + e.Message;
            }
        }

        private void Export(MaterialEngine engine)
        {
            if (engine == null || engine.Rules == null)
            {
                _status = "规则集还没建好，没法导出。";
                return;
            }
            string path = Path.Combine(MaterialEngine.UserFolder, EffectiveFile);
            try
            {
                Directory.CreateDirectory(MaterialEngine.UserFolder);
                File.WriteAllText(path, engine.Rules.Effective().ToJson(), new UTF8Encoding(false));
                _status = "合并后的规则已导出到 " + path;
            }
            catch (Exception e)
            {
                _status = "导出失败（" + path + "）：" + e.Message;
            }
        }

        // ---- the self-test for the render bot

        private void BindSelfTest(MaterialEngine engine)
        {
            _selfTestBound = true;
            try
            {
                if (engine.Config != null)
                    _selfTest = engine.Config.Bind("Materials", "Inspector self-test", false,
                        "0.11: 供渲染机器人用：开着时每当场景换了并稳定 5 秒后，在画面中心和左右 1/4 处各自动拾取一次，把检查器会显示的全部内容写进日志" +
                        "（每行以 Materials inspector self-test: 开头），并把检查器窗口画一帧再关上。");
            }
            catch (Exception e)
            {
                MaterialHooks.Log.LogWarning("Material inspector: the self-test setting could not be bound: " + e.Message);
            }
        }

        private static void TestLog(string line) => MaterialHooks.Log.LogInfo(SelfTestPrefix + line);

        // once a second: the scene (name + map number); 5 s after it settled, once per scene
        private void SelfTestTick(MaterialEngine engine)
        {
            float now = Time.unscaledTime;
            if (now < _selfTestNextCheck)
                return;
            _selfTestNextCheck = now + 1f;
            string key;
            try
            {
                key = SceneKey();
            }
            catch (Exception e)
            {
                key = "? (" + e.GetType().Name + ")";
            }
            if (_settle.Due(key, now))
                RunSelfTest(engine, key);
        }

        private static string SceneKey()
        {
            int no = -1;
            BaseMap map = FindObjectOfType<BaseMap>();
            if (map != null)
                no = map.no;
            return UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + " map " + no;
        }

        private void RunSelfTest(MaterialEngine engine, string key)
        {
            try
            {
                TestLog("start: scene " + key + ", screen " + Screen.width + " x " + Screen.height + ", camera " +
                        (PickCamera() != null ? PickCamera().name : "none"));
                Refresh(engine, true);
                BuildStats(engine);
                LogOverview();
                // the centre last: it is the one the window is drawn with
                float[] at = { 0.25f, 0.75f, 0.5f };
                string[] names = { "left quarter", "right quarter", "centre" };
                string yaml = null;
                for (int i = 0; i < at.Length; i++)
                {
                    var point = new Vector2(Mathf.Round(Screen.width * at[i]), Mathf.Round(Screen.height * 0.5f));
                    TestLog("pick at the " + names[i] + " (" + point.x.ToString("0", CultureInfo.InvariantCulture) + ", " +
                            point.y.ToString("0", CultureInfo.InvariantCulture) + " px)");
                    try
                    {
                        Pick(point); // as a click does: the hits, the first exact one selected, its description built
                        LogPick();
                        yaml = LogDetail(engine);
                    }
                    catch (Exception e)
                    {
                        TestLog("the pick at the " + names[i] + " failed: " + e);
                    }
                }
                StartDraw(engine, yaml);
            }
            catch (Exception e)
            {
                TestLog("failed: " + e);
                _drawing = false;
            }
        }

        private void LogOverview()
        {
            TestLog("overview: " + _ovRules);
            foreach (PackView p in _packs)
            {
                TestLog("pack: " + p.Line);
                foreach (string line in p.Lines)
                    TestLog("pack:   " + line);
            }
            TestLog("overview: " + _folds[FoldProblems].Label);
            foreach (string line in _problems)
                TestLog("problem: " + line);
            foreach (string line in _ruleNotes)
                TestLog("rule set note: " + line);
            TestLog("overview: " + _ovCache);
            if (_ovParity != null)
                TestLog("overview: " + _ovParity);
        }

        private void LogPick()
        {
            TestLog("pick: " + _pickStatus + " (" + _lastPickMs.ToString("0.0", CultureInfo.InvariantCulture) + " ms)");
            for (int i = 0; i < _hits.Count; i++)
            {
                Hit h = _hits[i];
                var sb = new StringBuilder("hit ").Append(i + 1).Append(": ").Append(h.Distance.ToString("0.000", CultureInfo.InvariantCulture)).Append(" m | ");
                Renderer r = h.Renderer;
                Material[] materials = r != null ? r.sharedMaterials : new Material[0];
                sb.Append(r != null ? PathOf(r.transform, 16) : "(gone)").Append(" | submesh ").Append(h.Approximate ? "?" : h.Submesh.ToString(CultureInfo.InvariantCulture))
                  .Append(" | slot ").Append(h.Slot).Append(" | material ")
                  .Append(h.Slot < materials.Length && materials[h.Slot] != null ? materials[h.Slot].name : "(empty)")
                  .Append(h.Approximate ? " | approximate (bounds" + (h.Inside ? ", camera inside them" : "") + ")" : " | exact")
                  .Append(h.Skinned ? " | skinned" : "").Append(h.Batched ? " | static batch" : "");
                if (h.OverlayCount > 0)
                    sb.Append(" | overlay slots ").Append(h.OverlayFirst).Append('-').Append(h.OverlayFirst + h.OverlayCount - 1);
                if (i == _selected)
                    sb.Append(" | selected");
                TestLog(sb.ToString());
                TestLog("hit " + (i + 1) + " as shown: " + h.Label);
            }
        }

        // everything the detail shows, and the rule "copy as rule" would make (returned)
        private string LogDetail(MaterialEngine engine)
        {
            Detail d = _detail;
            if (d == null)
            {
                TestLog("selected: nothing");
                return null;
            }
            foreach (string line in d.Header)
                TestLog("selected: " + line);
            if (d.Slots != null)
                foreach (GUIContent slot in d.Slots)
                    TestLog("slot: " + slot.text);
            if (d.Unseen != null)
            {
                TestLog("selected: " + d.Unseen);
                return null;
            }
            for (int i = 0; i < d.FactKeys.Count; i++)
                TestLog("fact: " + d.FactKeys[i] + " = " + d.FactValues[i]);
            var lines = new List<string>();
            foreach (ParamRow row in d.Rows)
                InspectorText.RowLog(row, lines);
            foreach (string line in lines)
                TestLog(line);
            foreach (string line in d.Hits)
                TestLog("rule hit: " + line);
            foreach (string line in d.Notes)
                TestLog("note: " + line);
            foreach (string line in d.Depends)
                TestLog("depends: " + line);
            TestLog("timing: " + d.Timing);
            string yaml = RuleSnippet.Build(d.Resolved, MaterialEngine.UserFolder, KeyText(engine.ReloadKey.Value),
                                            DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), engine.Rules != null ? engine.Rules.Fingerprint : "?");
            foreach (string line in yaml.TrimEnd('\n').Split('\n'))
                TestLog("copy as rule | " + line);
            return yaml;
        }

        // the window for one frame, every section open, so the layout code really runs (checked next Update)
        private void StartDraw(MaterialEngine engine, string yaml)
        {
            _drawWasOpen = _open;
            _drawFolds = new bool[FoldCount];
            for (int i = 0; i < FoldCount; i++)
            {
                _drawFolds[i] = _folds[i].Open;
                _folds[i].Open = true;
            }
            _drawPacks = new bool[_packs.Count];
            for (int i = 0; i < _packs.Count; i++)
            {
                _drawPacks[i] = _packs[i].Open;
                _packs[i].Open = true;
            }
            _drawExpanded = new List<string>(_expanded);
            if (_detail != null)
                foreach (ParamRow row in _detail.Rows)
                    _expanded.Add(row.Name);
            _drawSnippet = _snippet;
            if (yaml != null)
            {
                _snippet = yaml; // shown, not copied: the clipboard stays the player's
                _folds[FoldSnippet].Text("刚复制的规则（" + yaml.Split('\n').Length + " 行）");
            }
            _drawLayouts = _drawRepaints = 0;
            _drawErrorsBefore = _guiErrorCount;
            _drawDeadline = Time.unscaledTime + SelfTestDrawWait;
            _drawing = true;
            if (!_open)
                Show(engine);
        }

        private void SelfTestDrawn()
        {
            bool drawn = _drawLayouts > 0 && _drawRepaints > 0;
            if (!drawn && _open && Time.unscaledTime < _drawDeadline)
                return;
            _drawing = false;
            int errors = _guiErrorCount - _drawErrorsBefore;
            if (drawn)
                TestLog("window drawn: " + _drawLayouts + " layout and " + _drawRepaints + " repaint passes, " +
                        _rect.width.ToString("0", CultureInfo.InvariantCulture) + " x " + _rect.height.ToString("0", CultureInfo.InvariantCulture) +
                        ", " + (errors == 0 ? "no drawing errors" : errors + " drawing errors (logged above)"));
            else
                TestLog(_open ? "the window was not drawn within " + SelfTestDrawWait + " s (no OnGUI: the game minimised?)" : "the window was closed before it was drawn");
            try
            {
                for (int i = 0; i < FoldCount && _drawFolds != null; i++)
                    _folds[i].Open = _drawFolds[i];
                for (int i = 0; i < _packs.Count && _drawPacks != null && i < _drawPacks.Length; i++)
                    _packs[i].Open = _drawPacks[i];
                if (_drawExpanded != null)
                {
                    _expanded.Clear();
                    foreach (string name in _drawExpanded)
                        _expanded.Add(name);
                }
                _snippet = _drawSnippet;
            }
            catch (Exception e)
            {
                TestLog("restoring the window failed: " + e.Message);
            }
            if (!_drawWasOpen && _open)
                Close();
            TestLog("done");
        }

        // ---- drawing

        private void MakeStyles()
        {
            _wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
            _dim = new GUIStyle(_wrap);
            _dim.normal.textColor = new Color(0.7f, 0.7f, 0.7f);
            _red = new GUIStyle(_wrap);
            _red.normal.textColor = new Color(1f, 0.42f, 0.38f);
            _yellow = new GUIStyle(_wrap);
            _yellow.normal.textColor = new Color(1f, 0.84f, 0.4f);
            _green = new GUIStyle(_wrap);
            _green.normal.textColor = new Color(0.55f, 0.95f, 0.55f);
            _bold = new GUIStyle(_wrap) { fontStyle = FontStyle.Bold };
            _link = new GUIStyle(GUI.skin.label) { wordWrap = true };
            _link.normal.textColor = new Color(0.6f, 0.8f, 1f);
            _link.hover.textColor = Color.white;
            _hitButton = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, wordWrap = true };
            _wWindow = new[] { GUILayout.Width(WindowWidth) };
            _wFold = new[] { GUILayout.Width(26f) };
            _wName = new[] { GUILayout.Width(128f) };
            _wValue = new[] { GUILayout.Width(104f) };
            _wLayer = new[] { GUILayout.Width(104f) };
            _wSource = new[] { GUILayout.Width(214f) };
            _wFactKey = new[] { GUILayout.Width(170f) };
            _wFactValue = new[] { GUILayout.Width(410f) };
            _wButton = new[] { GUILayout.Width(150f) };
            _wSmallButton = new[] { GUILayout.Width(90f) };
        }

        private void OnGUI()
        {
            if (!_open || MaterialHooks.Engine == null)
                return;
            try
            {
                DrawGui();
            }
            catch (ExitGUIException)
            {
                throw; // IMGUI's own way out of a pass
            }
            catch (Exception e)
            {
                GuiError("OnGUI", e);
            }
        }

        // a drawing error is logged (once per kind), never thrown at the game
        private void GuiError(string where, Exception e)
        {
            _guiErrorCount++;
            if (_guiErrors.Add(where + "|" + e.GetType().Name + "|" + e.Message))
                MaterialHooks.Log.LogError((_drawing ? SelfTestPrefix : "Material inspector: ") + "drawing failed in " + where + " (" +
                                           Event.current?.type + "): " + e);
        }

        private void DrawGui()
        {
            if (_wrap == null)
                MakeStyles();
            Event current = Event.current;
            if (current.type == EventType.Layout && _pending.Count > 0)
            {
                // copied first, so an action that queued another would run it at the next layout
                Pending[] todo = _pending.ToArray();
                _pending.Clear();
                foreach (Pending p in todo)
                    Apply(p);
            }
            // a control of another IMGUI window (the RT panel) took the press: it is not a pick
            if (current.type == EventType.Repaint && _press && GUIUtility.hotControl != 0)
                _pressTaken = true;
            _scale = Mathf.Max(1f, Screen.height / 1080f);
            float height = Mathf.Min(860f, Screen.height / _scale - 150f);
            if (height != _hScrollFor)
            {
                _hScrollFor = height;
                _hScroll = new[] { GUILayout.Height(Mathf.Max(200f, height)) };
            }
            Matrix4x4 matrix = GUI.matrix;
            GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f));
            _rect = GUILayout.Window(WindowId, _rect, _windowFunction, _title, _wWindow);
            float w = Screen.width / _scale, h = Screen.height / _scale;
            _rect.x = Mathf.Clamp(_rect.x, 0f, Mathf.Max(0f, w - 120f));
            _rect.y = Mathf.Clamp(_rect.y, 0f, Mathf.Max(0f, h - 60f));
            GUI.matrix = matrix;
            if (!(_drawing && !_drawWasOpen) && (Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2) || Input.mouseScrollDelta.y != 0f))
                if (MouseOver(Input.mousePosition))
                    Input.ResetInputAxes();
        }

        private void Do(Act act, int arg = 0)
        {
            _pending.Add(new Pending { Act = act, Arg = arg });
        }

        private bool FoldHeader(int fold)
        {
            if (GUILayout.Button(_folds[fold].Shown, _link))
                Do(Act.Fold, fold);
            return _folds[fold].Open;
        }

        private void Window(int id)
        {
            if (_drawing)
            {
                if (Event.current.type == EventType.Layout)
                    _drawLayouts++;
                else if (Event.current.type == EventType.Repaint)
                    _drawRepaints++;
            }
            try
            {
                WindowBody();
            }
            catch (ExitGUIException)
            {
                throw;
            }
            catch (Exception e)
            {
                GuiError("the window", e);
            }
        }

        private void WindowBody()
        {
            GUILayout.BeginHorizontal();
            bool picking = GUILayout.Toggle(_picking, " 拾取模式（点画面上的表面）");
            if (picking != _picking)
                Do(Act.Picking, picking ? 1 : 0);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("重新读取规则包", _wButton))
                Do(Act.Reload);
            if (GUILayout.Button("导出合并后的规则", _wButton))
                Do(Act.Export);
            GUILayout.EndHorizontal();
            if (_status.Length > 0)
                GUILayout.Label(_status, _yellow);
            _scroll = GUILayout.BeginScrollView(_scroll, false, false, GUIStyle.none, GUI.skin.verticalScrollbar, _hScroll);
            DrawOverview();
            GUILayout.Space(6f);
            DrawHits();
            GUILayout.Space(6f);
            DrawDetail();
            GUILayout.EndScrollView();
            GUI.DragWindow(DragArea);
        }

        private void DrawOverview()
        {
            GUILayout.Label(_ovRules, _wrap);
            if (FoldHeader(FoldPacks))
                for (int i = 0; i < _packs.Count; i++)
                {
                    PackView p = _packs[i];
                    GUILayout.BeginHorizontal();
                    if (GUILayout.Button(p.Open ? "[-]" : "[+]", _link, _wFold))
                        Do(Act.TogglePack, i);
                    GUILayout.Label(p.Line, p.Troubled ? _red : _wrap);
                    GUILayout.EndHorizontal();
                    if (!p.Open)
                        continue;
                    for (int k = 0; k < p.Lines.Count; k++)
                        GUILayout.Label(p.Lines[k], p.Kinds[k] == 2 ? _red : p.Kinds[k] == 1 ? _yellow : _dim);
                }
            if (FoldHeader(FoldProblems))
                for (int i = 0; i < _problems.Count; i++)
                    GUILayout.Label(_problems[i], _problemErrors[i] ? _red : _yellow);
            if (FoldHeader(FoldRuleNotes))
                foreach (string n in _ruleNotes)
                    GUILayout.Label(n, _dim);
            GUILayout.Label(_ovCache, _dim);
            if (_ovParity != null)
                GUILayout.Label(_ovParity, _ovParityBad ? _red : _green);
        }

        private void DrawHits()
        {
            GUILayout.Label(_pickStatus, _wrap);
            for (int i = 0; i < _hits.Count; i++)
            {
                bool on = GUILayout.Toggle(i == _selected, _hits[i].Label, _hitButton);
                if (on && i != _selected)
                    Do(Act.SelectHit, i);
            }
        }

        private void DrawDetail()
        {
            Detail d = _detail;
            if (d == null)
                return;
            foreach (string line in d.Header)
                GUILayout.Label(line, _wrap);
            if (d.Slots != null)
            {
                GUILayout.Label("材质槽（点一个看它）：", _dim);
                int slot = GUILayout.SelectionGrid(_slot, d.Slots, 2, _hitButton);
                if (slot != _slot)
                    Do(Act.SelectSlot, slot);
            }
            if (d.Unseen != null)
            {
                GUILayout.Label(d.Unseen, _yellow);
                return;
            }
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("复制为规则", _wButton))
                Do(Act.CopyRule);
            if (GUILayout.Button("刷新", _wSmallButton))
                Do(Act.Refresh);
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
            if (_snippet != null && FoldHeader(FoldSnippet))
                GUILayout.Label(_snippet, _dim);

            if (FoldHeader(FoldFacts))
                for (int i = 0; i < d.FactKeys.Count; i++)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(d.FactKeys[i], _dim, _wFactKey);
                    GUILayout.Label(d.FactValues[i], _wrap, _wFactValue);
                    GUILayout.EndHorizontal();
                }

            GUILayout.Space(4f);
            GUILayout.Label("参数（[+] 看所有被提出过的值，被盖过的也在）", _bold);
            GUILayout.BeginHorizontal();
            GUILayout.Label("", _dim, _wFold);
            GUILayout.Label("参数", _dim, _wName);
            GUILayout.Label("最终值", _dim, _wValue);
            GUILayout.Label("来自哪层", _dim, _wLayer);
            GUILayout.Label("来源", _dim, _wSource);
            GUILayout.EndHorizontal();
            for (int i = 0; i < d.Rows.Count; i++)
            {
                ParamRow row = d.Rows[i];
                bool open = _expanded.Contains(row.Name);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button(open ? "[-]" : "[+]", _link, _wFold))
                    Do(Act.ToggleRow, i);
                GUILayout.Label(row.Label, row.Reserved ? _dim : _wrap, _wName);
                GUILayout.Label(row.Value, row.Empty ? _dim : _wrap, _wValue);
                GUILayout.Label(row.LayerText, _wrap, _wLayer);
                GUILayout.Label(row.Source, _dim, _wSource);
                GUILayout.EndHorizontal();
                if (!open)
                    continue;
                GUILayout.Label(row.Doc, _dim);
                for (int k = 0; k < row.Offers.Count; k++)
                    GUILayout.Label(row.Offers[k], row.Wins[k] ? _green : _wrap);
            }
            bool showEmpty = GUILayout.Toggle(_showEmpty, " 也列出没有值的预留参数");
            if (showEmpty != _showEmpty)
                Do(Act.ShowEmpty);

            GUILayout.Space(4f);
            if (FoldHeader(FoldHits))
            {
                GUILayout.Label("（select: first 的组里只有排在最前、条件成立的那条规则生效；你的包优先级高，新规则排在前面）", _dim);
                foreach (string s in d.Hits)
                    GUILayout.Label(s, _wrap);
            }
            if (d.Notes.Count > 0 && FoldHeader(FoldNotes))
                foreach (string s in d.Notes)
                    GUILayout.Label(s, _yellow);
            if (FoldHeader(FoldDepends))
                foreach (string s in d.Depends)
                    GUILayout.Label(s, _dim);
            GUILayout.Label(d.Timing, _dim);
        }

        // "Ctrl+Shift+I"
        internal static string KeyText(KeyboardShortcut key)
        {
            if (key.MainKey == KeyCode.None)
                return "（没设）";
            var sb = new StringBuilder();
            foreach (KeyCode m in key.Modifiers)
            {
                string name;
                switch (m)
                {
                    case KeyCode.LeftControl:
                    case KeyCode.RightControl: name = "Ctrl"; break;
                    case KeyCode.LeftShift:
                    case KeyCode.RightShift: name = "Shift"; break;
                    case KeyCode.LeftAlt:
                    case KeyCode.RightAlt: name = "Alt"; break;
                    default: name = m.ToString(); break;
                }
                sb.Append(name).Append('+');
            }
            return sb.Append(key.MainKey).ToString();
        }
    }

    // ---- BEGIN UNITY-FREE: PickMath, SceneSettle, ParamRow, InspectorText, RuleSnippet use no Unity or BepInEx types, so they compile and
    // are tested outside the game (the inspector's offline test extracts this block)

    /// <summary>The pick's geometry, in plain floats.</summary>
    internal static class PickMath
    {
        // slack on the barycentric bounds, so a ray through a shared edge hits one of the two triangles
        private const float EdgeSlack = 1e-6f;

        /// <summary>Möller–Trumbore ray / triangle test, both faces (a surface is picked from either side). The ray is o + t·d;
        /// d need not be unit length (t is in units of d). True when the ray meets the triangle at t ≥ tMin.</summary>
        internal static bool RayTriangle(float ox, float oy, float oz, float dx, float dy, float dz,
                                         float ax, float ay, float az, float bx, float by, float bz, float cx, float cy, float cz,
                                         float tMin, out float t)
        {
            t = 0f;
            float e1x = bx - ax, e1y = by - ay, e1z = bz - az;
            float e2x = cx - ax, e2y = cy - ay, e2z = cz - az;
            float px = dy * e2z - dz * e2y, py = dz * e2x - dx * e2z, pz = dx * e2y - dy * e2x; // d × e2
            float det = e1x * px + e1y * py + e1z * pz;
            // parallel to the plane or degenerate; relative to the sizes involved, so millimetre triangles still count
            float size = (Math.Abs(e1x) + Math.Abs(e1y) + Math.Abs(e1z)) * (Math.Abs(px) + Math.Abs(py) + Math.Abs(pz));
            if (size <= 0f || Math.Abs(det) <= size * 1e-7f)
                return false;
            float inv = 1f / det;
            float sx = ox - ax, sy = oy - ay, sz = oz - az;
            float u = (sx * px + sy * py + sz * pz) * inv;
            if (u < -EdgeSlack || u > 1f + EdgeSlack)
                return false;
            float qx = sy * e1z - sz * e1y, qy = sz * e1x - sx * e1z, qz = sx * e1y - sy * e1x; // s × e1
            float v = (dx * qx + dy * qy + dz * qz) * inv;
            if (v < -EdgeSlack || u + v > 1f + EdgeSlack)
                return false;
            t = (e2x * qx + e2y * qy + e2z * qz) * inv;
            return t >= tMin;
        }

        /// <summary>(x, y, z) rotated by the unit quaternion (qx, qy, qz, qw), as Unity's q * v.</summary>
        internal static void Rotate(float qx, float qy, float qz, float qw, ref float x, ref float y, ref float z)
        {
            // v' = v + w·t + q × t, t = 2 (q × v)
            float tx = 2f * (qy * z - qz * y), ty = 2f * (qz * x - qx * z), tz = 2f * (qx * y - qy * x);
            float rx = x + qw * tx + (qy * tz - qz * ty);
            float ry = y + qw * ty + (qz * tx - qx * tz);
            float rz = z + qw * tz + (qx * ty - qy * tx);
            x = rx;
            y = ry;
            z = rz;
        }

        /// <summary>(x, y, z) rotated by the inverse of the unit quaternion (Unity's Quaternion.Inverse(q) * v).</summary>
        internal static void InverseRotate(float qx, float qy, float qz, float qw, ref float x, ref float y, ref float z) =>
            Rotate(-qx, -qy, -qz, qw, ref x, ref y, ref z);

        /// <summary>A world point into the space of SkinnedMeshRenderer.BakeMesh's output (Unity 2019): relative to the
        /// renderer's position and rotation, scale not undone (the bake already has it): TRS(position, rotation, 1)⁻¹ · p.</summary>
        internal static void WorldToBaked(float px, float py, float pz, float qx, float qy, float qz, float qw, ref float x, ref float y, ref float z)
        {
            x -= px;
            y -= py;
            z -= pz;
            InverseRotate(qx, qy, qz, qw, ref x, ref y, ref z);
        }

        /// <summary>A baked vertex into the world: TRS(position, rotation, 1) · v (localToWorldMatrix without lossyScale).</summary>
        internal static void BakedToWorld(float px, float py, float pz, float qx, float qy, float qz, float qw, ref float x, ref float y, ref float z)
        {
            Rotate(qx, qy, qz, qw, ref x, ref y, ref z);
            x += px;
            y += py;
            z += pz;
        }
    }

    /// <summary>When the self-test runs: once per scene key (scene name + map number), after the key has stayed the same for
    /// a while (a scene that is still loading changes it). A key that comes back after another is tested again.</summary>
    internal sealed class SceneSettle
    {
        private readonly float _settle;
        private string _key, _done;
        private float _since;

        internal SceneSettle(float settle)
        {
            _settle = settle;
        }

        /// <summary>Called now and then with the current key; true once when it is due.</summary>
        internal bool Due(string key, float now)
        {
            if (key != _key)
            {
                _key = key;
                _since = now;
                return false;
            }
            if (key == _done || now - _since < _settle)
                return false;
            _done = key;
            return true;
        }
    }

    /// <summary>One row of the inspector's parameter table.</summary>
    internal sealed class ParamRow
    {
        internal string Name = "", Label = "", Value = "", LayerText = "", Source = "", Doc = "";
        internal bool Reserved, Empty;
        /// <summary>Every value offered for the parameter, highest layer first (the winner marked), as shown.</summary>
        internal readonly List<string> Offers = new List<string>();
        internal readonly List<bool> Wins = new List<bool>();
    }

    /// <summary>The inspector's words for what the resolution recorded.</summary>
    internal static class InspectorText
    {
        private static readonly Comparison<Contribution> HighestFirst =
            (a, b) => a.Layer != b.Layer ? b.Layer.CompareTo(a.Layer) : b.Sequence.CompareTo(a.Sequence);

        // what the renderer reads per kind (MaterialHooks: ToMapOptic and AtlasPartsFor; CharacterClass and CharacterSurface)
        private static readonly string[] MapReads =
        {
            Params.Roughness, Params.Metallic, Params.Transmission, Params.DiffuseTransmission, Params.Clearcoat, Params.ClearcoatRoughness,
            Params.SheenColor, Params.SheenRoughness, Params.AtlasParts, Params.BaseColor, Params.EmissiveStrength,
        };
        private static readonly string[] CharacterReads = { Params.Roughness, Params.Metallic, Params.Class, Params.BaseColor, Params.EmissiveStrength };

        internal static bool RendererReads(string kind, string param) => Array.IndexOf(kind == "character" ? CharacterReads : MapReads, param) >= 0;

        internal static string Num(double v)
        {
            if (double.IsNaN(v))
                return "NaN";
            if (double.IsInfinity(v))
                return v > 0 ? "∞" : "-∞";
            return DataNode.FormatNumber(Math.Round(v, 6));
        }

        /// <summary>"map-optics.yaml:85" (the file's name and the line), or null when unknown.</summary>
        internal static string FileLine(SourceSpan s)
        {
            if (s == null || s.Line <= 0)
                return null;
            string file = s.File ?? "(text)";
            int slash = Math.Max(file.LastIndexOf('/'), file.LastIndexOf('\\'));
            return (slash >= 0 ? file.Substring(slash + 1) : file) + ":" + s.Line;
        }

        internal static string NameSourceZh(string source)
        {
            switch (source)
            {
                case MaterialFacts.Material: return "材质名";
                case MaterialFacts.Texture: return "贴图名";
                case MaterialFacts.Renderer: return "网格物体名";
                case MaterialFacts.Map: return "地图名";
                default: return source ?? "?";
            }
        }

        internal static string KindZh(string kind)
        {
            switch (kind)
            {
                case "map": return "地图材质 (map)";
                case "character": return "人物材质 (character)";
                case "item": return "道具材质 (item)";
                default: return kind ?? "?";
            }
        }

        internal static string OriginZh(string origin)
        {
            if (origin == null)
                return "?";
            if (origin.StartsWith("plugin:", StringComparison.Ordinal))
                return "插件 " + origin.Substring(7);
            switch (origin)
            {
                case "builtin": return "内置";
                case "folder": return "你的规则文件夹";
                case "mod": return "模组";
                case "file": return "文件";
                default: return origin;
            }
        }

        /// <summary>The names condition's detail ("by 'kabe' in the material") in Chinese; other notes as they are.</summary>
        internal static string NoteZh(string note)
        {
            if (note != null && note.StartsWith("by '", StringComparison.Ordinal))
            {
                int end = note.IndexOf("' in the ", 4, StringComparison.Ordinal);
                if (end > 4)
                    return "按关键字 '" + note.Substring(4, end - 4) + "'（在" + NameSourceZh(note.Substring(end + 9)) + "里）";
            }
            return note;
        }

        /// <summary>Who offered a value: rule, pack and file:line, or the code stage, and the note.</summary>
        internal static string Origin(Contribution c)
        {
            var sb = new StringBuilder();
            if (c.RuleId != null)
            {
                sb.Append("规则 ").Append(c.RuleId);
                if (c.PackId != null)
                    sb.Append(" · 包 ").Append(c.PackId);
                string at = FileLine(c.Source);
                if (at != null)
                    sb.Append(" · ").Append(at);
            }
            else if (c.StageId != null)
                sb.Append("代码阶段 ").Append(c.StageId);
            string note = NoteZh(c.Note);
            if (!string.IsNullOrEmpty(note))
                sb.Append(sb.Length > 0 ? " · " : "").Append(note);
            if (sb.Length == 0)
                sb.Append("（来源没有记下）");
            return sb.ToString();
        }

        private static bool PhysicalUnit(string unit) => unit == "m" || unit == "mm" || unit == "nm" || unit == "rad" || unit == "cd/m²";

        internal static string ValueText(ParamInfo p, ParamValue v, bool full)
        {
            if (v == null)
                return "—";
            if (v.Type == ParamType.Data)
            {
                string json = v.Data != null ? v.Data.ToJson(false) : "null";
                if (!full)
                    return v.Data != null && v.Data.Kind == DataKind.List ? "数据：" + v.Data.Count + " 项" : "数据";
                return json.Length > 400 ? json.Substring(0, 400) + " ..." : json;
            }
            string s = v.ToString();
            if (p != null && PhysicalUnit(p.Unit))
                s += " " + p.Unit;
            return s;
        }

        internal static string Doc(ParamInfo p)
        {
            if (p == null)
                return "（参数表里没有这个名字）";
            // a plugin's parameter may leave any of these null
            var sb = new StringBuilder(!string.IsNullOrEmpty(p.DocZh) ? p.DocZh : p.Doc ?? "");
            if (!string.IsNullOrEmpty(p.Unit))
                sb.Append(" · 单位 ").Append(p.Unit);
            if ((p.Type == ParamType.Number || p.Type == ParamType.Color3 || p.Type == ParamType.Color4) && !(double.IsInfinity(p.Min) && double.IsInfinity(p.Max)))
                sb.Append(" · 范围 ").Append(Num(p.Min)).Append(" … ").Append(Num(p.Max));
            if (p.Type == ParamType.Enum && p.EnumValues != null)
                sb.Append(" · 可选 ").Append(string.Join(" / ", p.EnumValues));
            if (!string.IsNullOrEmpty(p.Origin))
                sb.Append(" · ").Append(p.Origin);
            if (!string.IsNullOrEmpty(p.GltfName))
                sb.Append("（glTF ").Append(p.GltfName).Append('）');
            sb.Append(p.Status == ParamStatus.Reserved ? " · 预留：现在的渲染器不读它" : " · 渲染器在用");
            return sb.ToString();
        }

        /// <summary>The parameter table: every registered parameter that has a value, plus those without one that the renderer
        /// reads for this kind of material (all of them when asked), in the registry's order, each with every value offered.</summary>
        internal static List<ParamRow> Rows(ResolvedMaterial r, bool showEmpty)
        {
            var rows = new List<ParamRow>();
            var listed = new HashSet<string>(StringComparer.Ordinal);
            string kind = r.Facts.Text(MaterialFacts.Kind);
            foreach (ParamInfo p in Params.All)
            {
                listed.Add(p.Name);
                AddRow(rows, r, p, p.Name, kind, showEmpty);
            }
            var others = new List<string>();
            foreach (string name in r.Contributions.Keys)
                if (!listed.Contains(name))
                    others.Add(name);
            others.Sort(StringComparer.Ordinal);
            foreach (string name in others)
                AddRow(rows, r, null, name, kind, true);
            return rows;
        }

        private static void AddRow(List<ParamRow> rows, ResolvedMaterial r, ParamInfo p, string name, string kind, bool showEmpty)
        {
            bool has = r.Contributions.TryGetValue(name, out List<Contribution> list) && list.Count > 0;
            bool reserved = p != null && p.Status == ParamStatus.Reserved;
            bool read = !reserved && RendererReads(kind, name);
            if (!has && !read && !showEmpty)
                return;
            var row = new ParamRow { Name = name, Reserved = reserved, Empty = !has, Doc = Doc(p) };
            row.Label = name + (reserved ? "（预留，暂不影响画面）" : p != null && !read ? "（这类材质不读）" : "");
            if (!has)
            {
                row.Value = "—";
                row.Source = reserved ? "没有值" : "没有规则或代码阶段给它值（渲染器用自己的默认）";
                rows.Add(row);
                return;
            }
            Contribution winner = r.Winner(name);
            row.Value = ValueText(p, winner.Value, false);
            row.LayerText = Layer.NameZh(winner.Layer);
            row.Source = Origin(winner);
            var sorted = new List<Contribution>(list);
            sorted.Sort(HighestFirst);
            foreach (Contribution c in sorted)
            {
                bool wins = c == winner;
                string state = wins ? "【生效】" : c.Layer < winner.Layer ? "被更高的层盖过" : "同一层里写得较早，被盖过";
                row.Offers.Add(state + "  " + ValueText(p, c.Value, true) + " · " + Layer.NameZh(c.Layer) + " · " + Origin(c));
                row.Wins.Add(wins);
            }
            rows.Add(row);
        }

        /// <summary>A row as the self-test logs it: the row, then (as when it is opened) its description and every offer.</summary>
        internal static void RowLog(ParamRow row, List<string> into)
        {
            into.Add("param: " + row.Label + " | " + row.Value + " | " + (row.LayerText.Length > 0 ? row.LayerText : "-") + " | " + row.Source);
            into.Add("param:     " + row.Doc);
            foreach (string offer in row.Offers)
                into.Add("param:     " + offer);
        }

        internal static string FactName(string key)
        {
            switch (key)
            {
                case MaterialFacts.Kind: return "kind 种类";
                case MaterialFacts.Material: return "material 材质名";
                case MaterialFacts.Texture: return "texture 主贴图名";
                case MaterialFacts.Renderer: return "renderer 网格物体名";
                case MaterialFacts.Shader: return "shader 着色器";
                case MaterialFacts.OriginalShader: return "originalShader 原着色器";
                case MaterialFacts.Family: return "family 着色器家族";
                case MaterialFacts.Target: return "target 换成的统一着色器";
                case MaterialFacts.Part: return "part 部位";
                case MaterialFacts.Overlay: return "overlay 叠加层";
                case MaterialFacts.Map: return "map 地图";
                case MaterialFacts.MapNo: return "mapNo 地图编号";
                case MaterialFacts.Mod: return "mod 模组";
                case MaterialFacts.Queue: return "queue 渲染队列";
                case MaterialFacts.Shading: return "shading 着色方式";
                case MaterialFacts.Mode: return "mode 游戏模式";
                case "classSlot": return "classSlot 材质上的类别号";
                default: return key;
            }
        }

        /// <summary>The facts as name / value lines: kind first, then the texts and the numbers by name, then the keywords.</summary>
        internal static void Facts(MaterialFacts f, List<string> keys, List<string> values)
        {
            keys.Clear();
            values.Clear();
            string kind = f.Text(MaterialFacts.Kind);
            if (kind != null)
            {
                keys.Add(FactName(MaterialFacts.Kind));
                values.Add(kind);
            }
            var texts = new List<KeyValuePair<string, string>>(f.TextFacts);
            texts.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (KeyValuePair<string, string> t in texts)
                if (t.Key != MaterialFacts.Kind)
                {
                    keys.Add(FactName(t.Key));
                    values.Add(t.Value.Length > 0 ? t.Value : "（空）");
                }
            var numbers = new List<KeyValuePair<string, double>>(f.NumberFacts);
            numbers.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            foreach (KeyValuePair<string, double> n in numbers)
            {
                keys.Add(FactName(n.Key));
                values.Add(Num(n.Value));
            }
            var words = new List<string>(f.Keywords);
            if (words.Count > 0)
            {
                words.Sort(StringComparer.Ordinal);
                keys.Add("keyword 着色器关键字");
                values.Add(string.Join(" ", words.ToArray()));
            }
        }

        internal static List<string> HitLines(ResolvedMaterial r)
        {
            var lines = new List<string>();
            foreach (RuleHit h in r.Hits)
            {
                var sb = new StringBuilder();
                sb.Append("组 ").Append(h.GroupId).Append(" → 规则 ").Append(h.RuleId);
                if (h.Label != null && h.Label != h.RuleId)
                    sb.Append("「").Append(h.Label).Append('」');
                if (h.PackId != null)
                    sb.Append(" · 包 ").Append(h.PackId);
                string at = FileLine(h.Source);
                if (at != null)
                    sb.Append(" · ").Append(at);
                if (h.MatchedKey != null)
                    sb.Append(" · 关键字 '").Append(h.MatchedKey).Append("'（在").Append(NameSourceZh(h.MatchedSource)).Append("里）");
                else if (h.Detail != null)
                    sb.Append(" · ").Append(NoteZh(h.Detail));
                if (h.Tags.Count > 0)
                    sb.Append(" · 标签 ").Append(string.Join(", ", h.Tags.ToArray()));
                lines.Add(sb.ToString());
            }
            if (lines.Count == 0)
                lines.Add("没有规则命中（只有代码阶段和素材自己的值）。");
            return lines;
        }

        internal static List<string> Depends(ResolvedMaterial r)
        {
            var lines = new List<string>();
            foreach (KeyValuePair<string, double?> p in r.PropertiesRead)
                lines.Add("属性 " + p.Key + " = " + (p.Value.HasValue ? Num(p.Value.Value) : "（没有）"));
            foreach (KeyValuePair<string, string> t in r.TexturesRead)
                lines.Add("贴图槽 " + t.Key + " → " + (t.Value ?? "（空）"));
            if (lines.Count == 0)
                lines.Add("没读材质属性（结果只取决于事实和规则）。");
            return lines;
        }
    }

    /// <summary>"Copy as rule": the selected material as a one-rule pack of the player's own (my.overrides, priority 200) that
    /// sets the values it has now, to be edited and saved in the player's rule folder.</summary>
    internal static class RuleSnippet
    {
        internal const string PackId = "my.overrides";
        internal const string FileName = "my-overrides.yaml";
        internal const string MapGroup = "map-optics", CharacterGroup = "character-surface", ClassGroup = "character-class", AtlasGroup = "map-atlas-parts";

        /// <summary>"my." + the name in lower-case letters, digits and dashes + a short hash of the whole name (CJK names, and two
        /// names that differ only in other characters, still get ids of their own).</summary>
        internal static string RuleId(string name)
        {
            name = name ?? "";
            var sb = new StringBuilder("my.");
            bool dash = false;
            foreach (char ch in name.ToLowerInvariant())
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
                {
                    sb.Append(ch);
                    dash = false;
                }
                else if (!dash && sb.Length > 3)
                {
                    sb.Append('-');
                    dash = true;
                }
                if (sb.Length >= 40)
                    break;
            }
            while (sb.Length > 3 && sb[sb.Length - 1] == '-')
                sb.Length--;
            uint h = 2166136261u;
            foreach (char ch in name)
            {
                h ^= ch;
                h *= 16777619u;
            }
            if (sb.Length > 3)
                sb.Append('-');
            return sb.Append((h & 0xFFFFFF).ToString("x6", CultureInfo.InvariantCulture)).ToString();
        }

        /// <summary>A YAML double-quoted scalar (any name: quotes, backslashes, colons, '#', CJK).</summary>
        internal static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char ch in s ?? "")
            {
                switch (ch)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (ch < 0x20 || ch == 0x7F || ch == 0x85 || ch == 0x2028 || ch == 0x2029 || ch == 0xFEFF)
                            sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(ch);
                        break;
                }
            }
            return sb.Append('"').ToString();
        }

        // 6 decimals: readable, and below the float precision the renderer reads (a stage's 0.8f is 0.800000011920929)
        private static string Yaml(double v)
        {
            if (double.IsPositiveInfinity(v))
                return ".inf";
            if (double.IsNegativeInfinity(v))
                return "-.inf";
            return DataNode.FormatNumber(Math.Round(v, 6));
        }

        /// <summary>The value as YAML (null when it cannot be written: NaN, structured data).</summary>
        internal static string YamlValue(ParamValue v)
        {
            switch (v.Type)
            {
                case ParamType.Number:
                    return double.IsNaN(v.X) ? null : Yaml(v.X);
                case ParamType.Bool:
                    return v.AsBool ? "true" : "false";
                case ParamType.Color3:
                case ParamType.Color4:
                {
                    var parts = new string[v.Numbers.Length];
                    for (int i = 0; i < parts.Length; i++)
                    {
                        if (double.IsNaN(v.Numbers[i]))
                            return null;
                        parts[i] = Yaml(v.Numbers[i]);
                    }
                    return "[" + string.Join(", ", parts) + "]";
                }
                case ParamType.Text:
                case ParamType.Enum:
                    return Quote(v.Text);
                default:
                    return null;
            }
        }

        private static string OneLine(string s) => (s ?? "").Replace('\r', ' ').Replace('\n', ' ');

        private static void Line(StringBuilder sb, string indent, string keyValue, string comment)
        {
            sb.Append(indent).Append(keyValue);
            if (comment != null)
                sb.Append(' ', Math.Max(1, 30 - keyValue.Length)).Append("# ").Append(OneLine(comment));
            sb.Append('\n');
        }

        internal static string Build(ResolvedMaterial r, string userFolder, string reloadKey, string stamp, string ruleSet)
        {
            MaterialFacts f = r.Facts;
            string kind = f.Text(MaterialFacts.Kind);
            bool character = kind == "character";
            string name = f.Text(MaterialFacts.Material) ?? "";
            string id = RuleId(name);
            string file = System.IO.Path.Combine(userFolder ?? "", FileName);
            const string I = "          "; // the set: entries' indent
            var sb = new StringBuilder();
            sb.Append("# KKS RT Bridge 材质检查器生成的规则：").Append(character ? "人物" : "地图").Append("材质 ").Append(Quote(name))
              .Append("（").Append(stamp).Append("，规则集 ").Append(ruleSet).Append("）\n");
            sb.Append("# 用法：改下面 set: 里的数值，存到 ").Append(file).Append("，在游戏里按 ").Append(reloadKey).Append(" 重新读取（不用重开游戏）。\n");
            sb.Append("# 那个文件已经有了的话，只把 “- id: ").Append(id).Append("” 这一条加进它同名组（").Append(character ? CharacterGroup : MapGroup)
              .Append("）的 rules: 里；一个文件只能有一个 pack: 段。\n");
            sb.Append("# 叫这个名字的材质都会用这条规则。数值是检查器里现在的最终值：roughness 0 = 镜面、1 = 完全哑光；metallic 0 = 非金属、1 = 金属。\n");
            sb.Append("kksrt: rules/1\n");
            sb.Append("pack:\n");
            sb.Append("  id: ").Append(PackId).Append('\n');
            sb.Append("  name: 我的材质覆盖\n");
            sb.Append("  version: 1.0.0\n");
            sb.Append("  priority: 200\n");
            sb.Append("groups:\n");
            sb.Append("  - id: ").Append(character ? CharacterGroup : MapGroup).Append('\n');
            sb.Append("    rules:\n");
            sb.Append("      - id: ").Append(id).Append('\n');
            sb.Append("        label: ").Append(Quote(name)).Append('\n');
            sb.Append("        when: { material: { equals: ").Append(Quote(name)).Append(" } }\n");
            sb.Append("        set:\n");
            var after = new List<string>();
            foreach (ParamInfo p in Params.All)
            {
                if (p.Status != ParamStatus.Active)
                    continue;
                Contribution w = r.Winner(p.Name);
                bool writable = p.Type == ParamType.Number || p.Type == ParamType.Bool || p.Type == ParamType.Color3 || p.Type == ParamType.Color4;
                if (!writable)
                {
                    // the class and the atlas regions are decided in groups of their own
                    if (w != null && p.Name == Params.Class)
                        after.Add("# 类别 " + p.Name + " 现在是 " + w.Value + "（" + Layer.NameZh(w.Layer) + " · " + InspectorText.Origin(w) + "）。要改类别，在 " + ClassGroup +
                                  " 组里加一条同样 when: 的规则：set: { kksrt.class: " + w.Value + " }");
                    else if (w != null && p.Name == Params.AtlasParts)
                        after.Add("# 这个材质还有图集分区 " + p.Name + "（" + InspectorText.Origin(w) + "），不在这里复制；要改去 " + AtlasGroup + " 组");
                    continue;
                }
                bool read = InspectorText.RendererReads(kind, p.Name);
                if (w == null)
                {
                    // what the renderer reads but nothing offered: a commented line with the parameter's default, to fill in
                    double[] d = p.Default;
                    string def = d == null || d.Length == 0 ? null : p.Type == ParamType.Bool ? (d[0] != 0 ? "true" : "false") : d.Length == 1 ? Yaml(d[0]) : d.Length == 3 ? YamlValue(ParamValue.Color(d[0], d[1], d[2])) :
                                 d.Length >= 4 ? YamlValue(ParamValue.Color(d[0], d[1], d[2], d[3])) : null;
                    if (read && def != null)
                        Line(sb, I, "# " + p.Name + ": " + def, "现在没有值；去掉行首的 # 才生效");
                    continue;
                }
                string value = YamlValue(w.Value);
                if (value == null)
                    continue;
                if (w.Layer > Layer.Set)
                    sb.Append(I).Append("# 注意：").Append(p.Name).Append(" 现在来自「").Append(Layer.NameZh(w.Layer))
                      .Append("」，比 set: 高，这里改了也压不过它；要压过它，把这一行挪到和 set: 并列的 force: 段\n");
                Line(sb, I, p.Name + ": " + value, "现在：" + Layer.NameZh(w.Layer) + " · " + InspectorText.Origin(w) + (read ? "" : "（这类材质的渲染器不读它）"));
            }
            foreach (string s in after)
                sb.Append("        ").Append(OneLine(s)).Append('\n');
            return sb.ToString();
        }
    }

    // ---- END UNITY-FREE
}
