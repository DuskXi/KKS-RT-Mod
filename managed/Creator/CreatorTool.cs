// KKS RT Bridge, 2026-11-12 (creator tools that show the measured result and make editing handy: highlight views, clicking a part on the character
// to edit its properties; docs/创作者工具.md): in the main game and the studio, hold Alt and click a part of a character or of the scene: the
// creator panel (Ctrl+Shift+E) shows what it is and how the bridge draws it (PartFacts), outlines it on the picture, and lets a
// few of its values be changed on the spot - colour, smoothness, metalness, class, glow strength - kept per material as rules
// (CreatorEdits: the force layer of a pack of the bridge's own, exportable as a rule pack file). Highlight views over the whole
// picture: what is not taken over, what glows, what is see-through, what blocks light in the rays, the classes (Highlights).
//
// For the render bot, which neither clicks nor sees IMGUI in its pictures ([Creator] ... (test) settings): pick at a point of the
// screen as a click there would, change the selection as the panel would, and save a screenshot with the panel on it.
// Closed and without a view, this costs one key test per frame.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;
using UnityEngine.EventSystems;

namespace KKSRTBridge.Creator
{
    [DefaultExecutionOrder(-1000)] // before the game's scripts: a pick's click is taken from them in the same frame
    internal sealed class CreatorTool : MonoBehaviour
    {
        private const int WindowId = 0x4B4B4354; // "KKCT"
        private const float WindowWidth = 620f, LabelWidth = 118f;
        private static readonly Color OutlineColour = new Color(0.15f, 1f, 0.35f, 1f);

        private ManualLogSource _log;
        private Bridge _bridge;
        private ConfigEntry<KeyboardShortcut> _pickKey, _panelKey;
        private ConfigEntry<CreatorView> _view;
        private ConfigEntry<bool> _keepEdits, _outlineOn, _selectInWorkspace;
        private List<KeyValuePair<Renderer, int>> _workspaceParts; // the workspace's selection: its renderers and material slots
        private string _workspaceName;
        private int _workspaceSeen = -1;
        private bool _showWorkspace = true;
        private ConfigEntry<string> _testPick, _testEdit, _testCapture;
        private string _testPickDone = "", _testEditDone = "", _testCaptureDone = "";

        private readonly PartPick _picker = new PartPick();
        private List<PartHit> _hits = new List<PartHit>();
        private int _selected = -1, _slot;
        private PartInfo _info;
        private CreatorEdits _edits;
        private Highlights _highlights;
        private bool _open, _placed, _cardOnly = true, _showRules, _showEdits;
        private Rect _rect = new Rect(60f, 60f, WindowWidth, 0f);
        private Vector2 _scroll;
        private float _scale = 1f, _nextRefresh;
        private string _status = "", _pickStatus = "";
        private GUI.WindowFunction _window;
        private GUIStyle _wrap, _dim, _yellow, _green, _bold, _button, _swatch, _windowStyle;
        private Texture2D _white, _windowBack;

        internal static CreatorTool Instance { get; private set; }

        internal static void Install(BaseUnityPlugin plugin, ConfigFile config, ManualLogSource log, Bridge bridge)
        {
            try
            {
                plugin.gameObject.AddComponent<CreatorTool>().Init(plugin, config, log, bridge);
            }
            catch (Exception e)
            {
                log.LogError("Creator: the creator tools could not start: " + e);
            }
        }

        private void Init(BaseUnityPlugin plugin, ConfigFile config, ManualLogSource log, Bridge bridge)
        {
            Instance = this;
            _log = log;
            _bridge = bridge;
            _pickKey = config.Bind("Creator", "Pick a part", new KeyboardShortcut(KeyCode.Mouse0, KeyCode.LeftAlt),
                "Hold the modifier and click a part of a character or of the scene: the creator panel shows what it is and how it is drawn, " +
                "outlines it and lets its colour, smoothness, metalness, class and glow be changed (docs/创作者工具.md). Mouse0 is the left button.");
            _panelKey = config.Bind("Creator", "Creator panel", new KeyboardShortcut(KeyCode.E, KeyCode.LeftControl, KeyCode.LeftShift),
                "Opens and closes the creator panel.");
            _view = config.Bind("Creator", "Highlight view", CreatorView.Off,
                "Colours over the picture: NotTakenOver (parts on their own shader), Emitters (what glows), SeeThrough, BlocksLight (what the rays " +
                "meet), ByClass (material classes). The panel lists the colours.");
            _outlineOn = config.Bind("Creator", "Outline the selection", true, "The picked part outlined on the picture while the panel is open.");
            _selectInWorkspace = config.Bind("Creator", "Pick selects in the workspace", true,
                "The studio: a part picked on the picture selects its object (character, item) in the workspace too.");
            _keepEdits = config.Bind("Creator", "Keep edits between sessions", true,
                "The panel's changes saved in UserData\\kks_rt\\creator\\creator-edits.json and applied again at the next start.");
            _testPick = config.Bind("Creator", "Pick at screen point (test)", "",
                "For the render bot: x,y between 0 and 1 from the top left (as in a screenshot): picks there as a click would and opens the panel. " +
                "Once per value; empty: off.");
            _testEdit = config.Bind("Creator", "Edit the selection (test)", "",
                "For the render bot: changes to the picked material as the panel makes them, e.g. smoothness=0.9; metallic=0; class=metal; " +
                "color=1,0.2,0.2; emission=2; card=0 (all cards); undo (this material); reset (every edit). Not saved. Once per value.");
            _testCapture = config.Bind("Creator", "Screenshot with the panel (test)", "",
                "For the render bot: a PNG file path; the screen as shown, panel and outline included, is saved there. Once per value.");
            _edits = new CreatorEdits(log, () => _keepEdits.Value);
            _highlights = new Highlights(log, bridge);
            ExtraParams.Resend = bridge.Resend;
            _window = Window;
            useGUILayout = false;
            Camera.onPreCull += PreCull;
            _edits.Load();
            bool kkapi = BepInEx.Bootstrap.Chainloader.PluginInfos.ContainsKey(Ui.KkapiEntries.Guid);
            if (kkapi)
                try
                {
                    HookKkapi(plugin);
                }
                catch (Exception e)
                {
                    log.LogWarning("Creator: the studio and maker entries (KKSAPI) failed: " + e.Message);
                }
            log.LogInfo("Creator: tools ready (" + KeyText(_pickKey.Value) + " picks a part, " + KeyText(_panelKey.Value) + " opens the panel" +
                        (kkapi ? "; studio toolbar / maker sidebar / scene data through KKSAPI" : "; no KKSAPI: no studio scene data") + ")");
        }

        // only with KKSAPI loaded (its types are in CreatorKkapi, compiled on this call)
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private void HookKkapi(BaseUnityPlugin plugin) =>
            CreatorKkapi.Init(plugin, () => _open, SetOpen, () => _edits.SceneJson(), (what, json) =>
            {
                _edits.SceneLoaded(what, json);
                _hits.Clear();
                _selected = -1;
                _info = null;
                _workspaceParts = null;
                _pickStatus = "";
            }, _log);

        private void OnDestroy()
        {
            Camera.onPreCull -= PreCull;
            _highlights?.Dispose();
            _picker.Dispose();
            if (_white != null)
                Destroy(_white);
        }

        // ---- per frame

        private void Update()
        {
            try
            {
                Tick();
            }
            catch (Exception e)
            {
                _log.LogError("Creator: " + e);
            }
        }

        private void Tick()
        {
            ExtraParams.Tick(false);
            // the rules from the edits: when the mouse is let go (a slider dragged once is one rebuild of the rule set)
            if (_edits.Dirty && !Input.GetMouseButton(0) && Time.unscaledTime - _edits.ChangedAt > 0.15f)
            {
                _edits.Flush();
                _nextRefresh = Time.unscaledTime + 0.3f;
            }
            if (_panelKey.Value.IsDown())
                SetOpen(!_open);
            Link.Sync(); // the studio's toolbar button and the maker's sidebar switch in step with the panel
            if (_open && Link.SelectionVersion != _workspaceSeen)
            {
                _workspaceSeen = Link.SelectionVersion;
                Workspace();
            }
            if (_pickKey.Value.MainKey != KeyCode.None && _pickKey.Value.IsDown() && !OverWindow(Input.mousePosition) && !OverInterface())
            {
                Pick(Input.mousePosition, "click");
                Input.ResetInputAxes(); // the click is the pick's, not the game's
            }
            if (_open && OverWindow(Input.mousePosition) &&
                (Input.GetMouseButton(0) || Input.GetMouseButton(1) || Input.GetMouseButton(2) || Input.mouseScrollDelta.y != 0f))
                Input.ResetInputAxes(); // as the RT panel: the game gets no input while the mouse works the panel
            TestSettings();
            _highlights.UpdateView(ViewCamera(), _view.Value);
            if (_open && _info != null && Time.unscaledTime >= _nextRefresh)
            {
                _nextRefresh = Time.unscaledTime + 0.5f;
                Describe(false);
            }
        }

        // just before a camera renders: the outline follows its matrices this frame
        private void PreCull(Camera camera)
        {
            if (_highlights == null || camera != ViewCamera())
                return;
            if (_pickRequest != null)
                RunPick(camera); // 2026-11-13: the bones as this frame draws them (Pick)
            PartHit hit = Selected;
            if (!_open || !_outlineOn.Value || hit == null || hit.Renderer == null)
                _highlights.DetachOutline();
            else
                _highlights.UpdateOutline(camera, hit.Renderer, _slot, OutlineColour, Mathf.Max(2f, camera.pixelHeight / 540f));
        }

        private Camera ViewCamera()
        {
            Camera c = _bridge.Camera != null ? _bridge.Camera() : null;
            if (c != null && c.isActiveAndEnabled)
                return c;
            c = Camera.main;
            if (c != null && c.isActiveAndEnabled)
                return c;
            Camera best = null;
            foreach (Camera k in Camera.allCameras)
                if (k != null && k.isActiveAndEnabled && k.targetTexture == null && (best == null || k.depth > best.depth))
                    best = k;
            return best;
        }

        private static bool OverInterface()
        {
            EventSystem events = EventSystem.current;
            return events != null && events.IsPointerOverGameObject();
        }

        private bool OverWindow(Vector2 mouse)
        {
            if (!_open)
                return false;
            var screen = new Rect(_rect.x * _scale, _rect.y * _scale, _rect.width * _scale, _rect.height * _scale);
            return screen.Contains(new Vector2(mouse.x, Screen.height - mouse.y));
        }

        private void SetOpen(bool open)
        {
            _open = open;
            useGUILayout = open;
            if (open && !_placed)
            {
                // the studio: right of its left toolbar (its workspace tree and its own windows are on the right); elsewhere at the
                // right edge
                _placed = true;
                float scale = Mathf.Max(1f, Screen.height / 1080f);
                _rect.x = Link.InStudio() ? 120f : Mathf.Max(0f, Screen.width / scale - WindowWidth - 40f);
                _rect.y = Link.InStudio() ? 90f : 60f;
            }
            if (!open)
                _highlights.DetachOutline();
        }

        // ---- picking

        private PartHit Selected => _selected >= 0 && _selected < _hits.Count ? _hits[_selected] : null;

        private sealed class PickRequest
        {
            internal Vector2 Screen;
            internal string How;
        }

        private PickRequest _pickRequest;

        private void Pick(Vector2 screen, string how)
        {
            SetOpen(true);
            // 2026-11-13: done just before the view camera culls (PreCull), with the bones as the rays read them for this frame
            // (the bridge's own pre-cull): KKS's H scenes write their bones after Update (docs: KKS H bone timing), so a pick in
            // Update could bake a pose that is not the one drawn. Two frames later at the frame's end if the view camera did not
            // render meanwhile
            _pickRequest = new PickRequest { Screen = screen, How = how };
            StartCoroutine(PickIfNotDone(_pickRequest));
        }

        private IEnumerator PickIfNotDone(PickRequest request)
        {
            yield return new WaitForEndOfFrame();
            yield return new WaitForEndOfFrame();
            if (_pickRequest == request)
                RunPick(ViewCamera());
        }

        private void RunPick(Camera camera)
        {
            PickRequest request = _pickRequest;
            _pickRequest = null;
            if (request == null)
                return;
            try
            {
                if (camera == null)
                {
                    _pickStatus = "找不到相机，没法点选。";
                    return;
                }
                _hits = _picker.Pick(camera, request.Screen, w => _log.LogWarning("Creator: " + w));
                _selected = -1;
                _info = null;
                _pending = new PendingPick { Screen = request.Screen, How = request.How, Camera = camera.name };
                FinishPick();
            }
            catch (Exception e)
            {
                _log.LogError("Creator: the pick: " + e);
            }
        }

        private sealed class PendingPick
        {
            internal Vector2 Screen;
            internal string How, Camera;
        }

        private PendingPick _pending;

        // once the GPU pick is in (or there was none): the selection, the workspace, the log
        private void FinishPick()
        {
            PendingPick p = _pending;
            _pending = null;
            if (p == null)
                return;
            Vector2 screen = p.Screen;
            string how = p.How;
            string time = _picker.Milliseconds.ToString("0.0", CultureInfo.InvariantCulture) + " ms";
            if (_hits.Count == 0)
            {
                _pickStatus = "这里什么也没点中（只看网格；粒子、界面不算；射线穿过 " + _picker.Crossed + " 个包围盒，" + time + "）。";
                _log.LogInfo("Creator: pick (" + how + ") at " + screen.x.ToString("0") + ", " + screen.y.ToString("0") + " px: nothing (" + _picker.Crossed + " bounds crossed)");
                return;
            }
            // the nearest along the view (a mesh the CPU cannot read - the studio's characters - by where its bounds begin), not an
            // object the camera stands inside (a field, a dome, a large invisible plane: their bounds begin at the camera)
            int first = _hits.FindIndex(h => !(h.Approximate && h.Inside));
            Select(first >= 0 ? first : 0, -1);
            _pickStatus = "沿视线点中 " + _hits.Count + " 处（最近的选上了；用了 " + time + "）。";
            // the studio: its object selected in the workspace too (its gizmo, the workspace's own panels follow)
            if (Link.InStudio() && _selectInWorkspace.Value && Selected != null)
            {
                string owner = Link.SelectOwner(Selected.Renderer);
                if (owner != null)
                {
                    _pickStatus += "工作区里选中了" + owner + "。";
                    _log.LogInfo("Creator: workspace: selected " + owner);
                }
            }
            _log.LogInfo("Creator: pick (" + how + ") at " + screen.x.ToString("0") + ", " + screen.y.ToString("0") + " px, camera '" + p.Camera + "': " +
                         _hits.Count + " hits, " + _picker.Crossed + " bounds crossed, " + _picker.Tested + " tested, " + time);
            for (int i = 0; i < _hits.Count; i++)
                _log.LogInfo("Creator:   hit " + (i + 1) + ": " + HitLabel(i, _hits[i]) + (i == _selected ? " (selected)" : ""));
            LogInfo();
        }

        // the workspace's selection (the studio): its parts listed in the panel
        private void Workspace()
        {
            _workspaceParts = null;
            _workspaceName = Link.SelectedName();
            List<Renderer> renderers = _workspaceName != null ? Link.SelectedRenderers() : null;
            if (renderers == null)
                return;
            _workspaceParts = new List<KeyValuePair<Renderer, int>>();
            foreach (Renderer r in renderers)
            {
                int slots = r.sharedMaterials.Length;
                for (int i = 0; i < slots && _workspaceParts.Count < 80; i++)
                    _workspaceParts.Add(new KeyValuePair<Renderer, int>(r, i));
            }
        }

        // a part chosen from the workspace's list: selected as if picked there
        private void SelectPart(Renderer r, int slot)
        {
            int submeshes = r is SkinnedMeshRenderer s ? (s.sharedMesh != null ? s.sharedMesh.subMeshCount : 0)
                                                       : r.GetComponent<MeshFilter>() is MeshFilter f && f.sharedMesh != null ? f.sharedMesh.subMeshCount : 0;
            Camera camera = ViewCamera();
            _hits = new List<PartHit>
            {
                new PartHit
                {
                    Renderer = r, Slot = slot, Submesh = Mathf.Clamp(slot, 0, Mathf.Max(0, submeshes - 1)), Skinned = r is SkinnedMeshRenderer,
                    Batched = r.isPartOfStaticBatch, Distance = camera != null ? Vector3.Distance(camera.transform.position, r.bounds.center) : 0f,
                },
            };
            _pickStatus = "从工作区的" + _workspaceName + "里选的部件。";
            Select(0, slot);
            _log.LogInfo("Creator: part chosen from the workspace: " + PartFacts.Path(r.transform, 4) + " slot " + slot);
        }

        private void Select(int index, int slot)
        {
            if (index < 0 || index >= _hits.Count)
                return;
            _selected = index;
            _slot = slot >= 0 ? slot : _hits[index].Slot;
            Describe(true);
        }

        private void Describe(bool fresh)
        {
            PartHit hit = Selected;
            if (hit == null)
            {
                _info = null;
                return;
            }
            try
            {
                _info = PartFacts.Describe(_bridge, hit, _slot);
            }
            catch (Exception e)
            {
                _info = new PartInfo();
                _info.Add("出错", e.GetType().Name + ": " + e.Message, 1);
                if (fresh)
                    _log.LogWarning("Creator: describing the part failed: " + e);
            }
        }

        private void LogInfo()
        {
            if (_info == null)
                return;
            foreach (FactRow row in _info.Rows)
                _log.LogInfo("Creator:   " + row.Label + ": " + row.Value);
            foreach (string hit in _info.RuleHits)
                _log.LogInfo("Creator:   rule: " + hit);
            MaterialEdit e = CurrentEdit(false);
            if (e != null)
                _log.LogInfo("Creator:   edited: " + e.Summary());
        }

        private static string HitLabel(int index, PartHit h)
        {
            Renderer r = h.Renderer;
            if (r == null)
                return (index + 1) + ". （物体已经不在了）";
            Material[] materials = r.sharedMaterials;
            string material = h.Slot < materials.Length && materials[h.Slot] != null ? materials[h.Slot].name : "（空槽）";
            return (index + 1) + ". " + h.Distance.ToString("0.00", CultureInfo.InvariantCulture) + " m  " + PartFacts.Path(r.transform, 3) + " · " + material +
                   (h.Approximate ? " · 近似（按包围盒）" : "");
        }

        // ---- edits

        // the maker always edits the card being made
        private string CardFor(PartInfo info) => info.Kind == "character" && (_cardOnly || Link.InMaker()) ? info.Card : null;

        private MaterialEdit CurrentEdit(bool create, bool transient = false)
        {
            PartInfo info = _info;
            if (info == null || !(info.Handled || info.MakerOnly) || (info.Kind != "character" && info.Kind != "map"))
                return null;
            bool scene = Link.InStudio(); // the studio's edits belong to its scene
            return create ? _edits.Get(info.Kind, info.MaterialName, CardFor(info), info.Owner, transient, scene)
                          : _edits.Find(info.Kind, info.MaterialName, CardFor(info), scene);
        }

        /// <summary>The maker: the edits of the character being made written into its card's own rule pack (saved with the card
        /// when the maker saves it; from then on the card carries them) and taken off the panel's list. null: done, else why not.</summary>
        private string IntoCard()
        {
            ChaControl maker = Link.MakerCharacter();
            if (maker == null)
                return "只有在角色编辑器里才能写进卡。";
            string key = MaterialHooks.CardKeyOf(maker);
            List<MaterialEdit> mine = new List<MaterialEdit>(_edits.All).FindAll(e => e.Kind == "character" && e.Card == key && !e.Empty);
            if (mine.Count == 0)
                return "这张卡（" + key + "）还没有修改。";
            string yaml = _edits.Yaml(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), e => e.Kind == "character" && e.Card == key);
            string problem = Link.IntoCard(maker, yaml);
            if (problem != null)
                return "没写进去：" + problem;
            foreach (MaterialEdit e in mine)
                _edits.Remove(e);
            _log.LogInfo("Creator: " + mine.Count + " edits written into the card " + key + " (taken off the panel's list: the card carries them)");
            return null;
        }

        // ---- the bot's settings

        private void TestSettings()
        {
            string pick = _testPick.Value ?? "";
            if (pick != _testPickDone)
            {
                _testPickDone = pick;
                if (Acts(pick))
                {
                    if (TryPoint(pick, out float x, out float y))
                        Pick(new Vector2(x * Screen.width, (1f - y) * Screen.height), "test " + pick);
                    else
                        _log.LogWarning("Creator: pick at '" + pick + "': not x,y between 0 and 1");
                }
            }
            string edit = _testEdit.Value ?? "";
            if (edit != _testEditDone)
            {
                _testEditDone = edit;
                if (Acts(edit))
                    TestEdit(edit);
            }
            string capture = _testCapture.Value ?? "";
            if (capture != _testCaptureDone)
            {
                _testCaptureDone = capture;
                if (Acts(capture))
                    StartCoroutine(Capture(capture.Trim()));
            }
        }

        private static bool TryPoint(string text, out float x, out float y)
        {
            x = y = 0f;
            string[] p = text.Split(',');
            return p.Length == 2 && float.TryParse(p[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out x) &&
                   float.TryParse(p[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out y) && x >= 0f && x <= 1f && y >= 0f && y <= 1f;
        }

        // a test setting acts on a value of its own; empty, "-" or "off" do nothing (the bot cannot set an empty value: it clears one
        // with "-", so the same value can be set again)
        private static bool Acts(string value)
        {
            string v = (value ?? "").Trim();
            return v.Length > 0 && v != "-" && !v.Equals("off", StringComparison.OrdinalIgnoreCase);
        }

        private void TestEdit(string text)
        {
            foreach (string raw in text.Split(';'))
            {
                string item = raw.Trim();
                if (item.Length == 0)
                    continue;
                int eq = item.IndexOf('=');
                string key = (eq >= 0 ? item.Substring(0, eq) : item).Trim().ToLowerInvariant(), value = eq >= 0 ? item.Substring(eq + 1).Trim() : "";
                if (key == "reset")
                {
                    _edits.Clear();
                    continue;
                }
                if (key == "card")
                {
                    _cardOnly = value != "0";
                    continue;
                }
                if (key == "undo")
                {
                    _edits.Remove(CurrentEdit(false));
                    continue;
                }
                if (key == "intocard")
                {
                    string why = IntoCard();
                    _log.LogInfo("Creator: test edit 'intocard': " + (why ?? "written into the card"));
                    continue;
                }
                if (key == "workspace")
                {
                    // the studio: the n-th part of the workspace's selection, as clicking it in the panel's list does
                    Workspace();
                    if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int n) && _workspaceParts != null && n >= 0 &&
                        n < _workspaceParts.Count)
                        SelectPart(_workspaceParts[n].Key, _workspaceParts[n].Value);
                    else
                        _log.LogWarning("Creator: test edit 'workspace=" + value + "': the workspace's selection has " +
                                        (_workspaceParts != null ? _workspaceParts.Count + " parts" : "nothing"));
                    continue;
                }
                MaterialEdit e = CurrentEdit(true, true);
                if (e == null)
                {
                    _log.LogWarning("Creator: test edit '" + item + "': nothing editable is selected (pick a part the material system handles first)");
                    continue;
                }
                bool ok = true;
                switch (key)
                {
                    case "smoothness":
                        ok = Number(value, out double s);
                        if (ok)
                            e.Roughness = 1.0 - Math.Max(0.0, Math.Min(1.0, s));
                        break;
                    case "metallic":
                        ok = Number(value, out double mtl);
                        if (ok)
                            e.Metallic = Math.Max(0.0, Math.Min(1.0, mtl));
                        break;
                    case "emission":
                        ok = Number(value, out double k);
                        if (ok)
                            e.Strength = Math.Max(0.0, k);
                        break;
                    case "class":
                        ok = Array.IndexOf(Params.Classes, value) >= 0 && _info.Kind == "character";
                        if (ok)
                            e.Class = value;
                        break;
                    case "color":
                    case "colour":
                    {
                        string[] c = value.Split(',');
                        ok = c.Length >= 3 && Number(c[0], out double r) & Number(c[1], out double g) & Number(c[2], out double b);
                        if (ok)
                        {
                            Number(c[0], out r);
                            Number(c[1], out g);
                            Number(c[2], out b);
                            Color linear = new Color((float)r, (float)g, (float)b).linear; // given as sRGB, as the panel's sliders
                            e.Colour = new double[] { linear.r, linear.g, linear.b, 1.0 };
                        }
                        break;
                    }
                    default:
                        ok = false;
                        break;
                }
                if (!ok)
                    _log.LogWarning("Creator: test edit '" + item + "' not understood");
            }
            _edits.Changed();
            _edits.Flush();
            _log.LogInfo("Creator: test edit '" + text + "' done; " + (_info != null ? "'" + _info.MaterialName + "'" : "nothing selected") +
                         (CurrentEdit(false) != null ? ": " + CurrentEdit(false).Summary() : ""));
            _nextRefresh = Time.unscaledTime + 1.5f; // the rule set is rebuilt next frame and applied; describe it after
        }

        private static bool Number(string s, out double v) => double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v);

        private IEnumerator Capture(string path)
        {
            if (!_open)
                SetOpen(true);
            // a few frames: the panel laid out and drawn, the outline on the picture
            for (int i = 0; i < 3; i++)
                yield return null;
            yield return new WaitForEndOfFrame();
            Texture2D shot = null;
            try
            {
                shot = ScreenCapture.CaptureScreenshotAsTexture();
                string full = Path.GetFullPath(path);
                Directory.CreateDirectory(Path.GetDirectoryName(full) ?? ".");
                File.WriteAllBytes(full, shot.EncodeToPNG());
                _log.LogInfo("Creator: screenshot with the panel saved: " + full + " (" + shot.width + " x " + shot.height + ")");
                LogInfo();
            }
            catch (Exception e)
            {
                _log.LogWarning("Creator: the screenshot could not be saved to " + path + ": " + e.Message);
            }
            finally
            {
                if (shot != null)
                    Destroy(shot);
            }
        }

        // ---- the panel

        private void Styles()
        {
            _wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
            _dim = new GUIStyle(_wrap);
            _dim.normal.textColor = new Color(0.68f, 0.68f, 0.68f);
            _yellow = new GUIStyle(_wrap);
            _yellow.normal.textColor = new Color(1f, 0.84f, 0.4f);
            _green = new GUIStyle(_wrap);
            _green.normal.textColor = new Color(0.55f, 0.95f, 0.55f);
            _bold = new GUIStyle(_wrap) { fontStyle = FontStyle.Bold };
            _button = new GUIStyle(GUI.skin.button) { alignment = TextAnchor.MiddleLeft, wordWrap = true };
            _white = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            _white.SetPixel(0, 0, Color.white);
            _white.Apply();
            _swatch = new GUIStyle { normal = { background = _white } };
            // an opaque window: the default skin's is see-through, and over the studio's workspace tree the text ran into its names
            _windowBack = new Texture2D(1, 1) { hideFlags = HideFlags.HideAndDontSave };
            _windowBack.SetPixel(0, 0, new Color(0.09f, 0.10f, 0.12f, 0.97f));
            _windowBack.Apply();
            _windowStyle = new GUIStyle(GUI.skin.window) { padding = new RectOffset(10, 10, 24, 10) };
            _windowStyle.normal.background = _windowStyle.onNormal.background = _windowStyle.focused.background = _windowStyle.onFocused.background = _windowBack;
            _windowStyle.normal.textColor = _windowStyle.onNormal.textColor = new Color(0.55f, 1f, 0.65f);
            _windowStyle.border = new RectOffset(0, 0, 0, 0);
        }

        private void OnGUI()
        {
            try
            {
                if (_wrap == null)
                    Styles();
                _scale = Mathf.Max(1f, Screen.height / 1080f);
                Matrix4x4 matrix = GUI.matrix;
                GUI.matrix = Matrix4x4.Scale(new Vector3(_scale, _scale, 1f));
                if (_view.Value != CreatorView.Off)
                {
                    // which view is on, also in screenshots without the panel
                    string line = "高亮：" + Highlights.ViewNames[(int)_view.Value] + " · " + Highlights.Legend(_view.Value);
                    GUI.Label(new Rect(12f, 8f, Screen.width / _scale - 24f, 44f), line, _yellow);
                }
                if (_open)
                {
                    _rect = GUILayout.Window(WindowId, _rect, _window, "KKS RT 创作者工具（" + KeyText(_panelKey.Value) + " 开 / 关）", _windowStyle,
                                             GUILayout.Width(WindowWidth));
                    _rect.x = Mathf.Clamp(_rect.x, 0f, Mathf.Max(0f, Screen.width / _scale - 120f));
                    _rect.y = Mathf.Clamp(_rect.y, 0f, Mathf.Max(0f, Screen.height / _scale - 60f));
                }
                GUI.matrix = matrix;
                if (_open)
                    Link.EatInput(new Rect(_rect.x * _scale, _rect.y * _scale, _rect.width * _scale, _rect.height * _scale));
            }
            catch (ExitGUIException)
            {
                throw;
            }
            catch (Exception e)
            {
                _log.LogError("Creator: drawing the panel failed: " + e);
                SetOpen(false);
            }
        }

        private void Window(int id)
        {
            // the view
            GUILayout.BeginHorizontal();
            GUILayout.Label("高亮视图", _bold, GUILayout.Width(70f));
            int view = GUILayout.Toolbar((int)_view.Value, Highlights.ViewNames);
            if (view != (int)_view.Value)
                _view.Value = (CreatorView)view;
            GUILayout.EndHorizontal();
            if (_view.Value != CreatorView.Off)
            {
                GUILayout.Label(Highlights.Legend(_view.Value), _dim);
                if (_highlights.ViewSummary.Length > 0)
                    GUILayout.Label("画面上 " + _highlights.ViewSummary, _dim);
            }
            GUILayout.Space(4f);
            GUILayout.Label(_hits.Count == 0 && _pickStatus.Length == 0
                ? "按住 " + ModifierText(_pickKey.Value) + " 点画面上的部件（人物身上、场景里都行）选中它。"
                : _pickStatus, _wrap);
            // a scroll view without a height of its own collapses inside an auto-sized window (the first trial showed one line):
            // a fixed height while there is something to show
            bool content = _info != null || _hits.Count > 1 || _edits.All.Count > 0 || (_workspaceParts != null && _workspaceParts.Count > 0);
            _scroll = GUILayout.BeginScrollView(_scroll, GUILayout.Height(content ? Mathf.Clamp(Screen.height / _scale - 260f, 160f, 720f) : 1f));
            WorkspaceList();
            if (_hits.Count > 1)
                for (int i = 0; i < _hits.Count; i++)
                {
                    bool on = GUILayout.Toggle(i == _selected, HitLabel(i, _hits[i]), _button);
                    if (on && i != _selected)
                        Select(i, -1);
                }
            PartHit hit = Selected;
            if (hit != null && hit.Renderer != null)
            {
                Material[] materials = hit.Renderer.sharedMaterials;
                if (materials.Length > 1)
                {
                    var names = new string[materials.Length];
                    for (int i = 0; i < materials.Length; i++)
                        names[i] = "槽 " + i + "：" + (materials[i] != null ? materials[i].name : "（空）") + (i == hit.Slot && !hit.Approximate ? "（点中）" : "");
                    int slot = GUILayout.SelectionGrid(_slot, names, 2, _button);
                    if (slot != _slot)
                    {
                        _slot = slot;
                        Describe(true);
                    }
                }
            }
            if (_info != null)
            {
                GUILayout.Space(4f);
                foreach (FactRow row in _info.Rows)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.Label(row.Label, _dim, GUILayout.Width(LabelWidth));
                    GUILayout.Label(row.Value, row.Kind == 1 ? _yellow : row.Kind == 2 ? _green : row.Kind == 3 ? _dim : _wrap);
                    GUILayout.EndHorizontal();
                }
                if (_info.RuleHits.Count > 0)
                {
                    if (GUILayout.Button((_showRules ? "[-] " : "[+] ") + "命中的规则（" + _info.RuleHits.Count + "）", _dim))
                        _showRules = !_showRules;
                    if (_showRules)
                        foreach (string s in _info.RuleHits)
                            GUILayout.Label("  " + s, _dim);
                }
                GUILayout.Space(6f);
                EditSection();
            }
            EditList();
            GUILayout.EndScrollView();
            if (_status.Length > 0)
                GUILayout.Label(_status, _yellow);
            GUILayout.Label(ModifierText(_pickKey.Value) + " 点选 · " + KeyText(_panelKey.Value) + " 开关面板 · 拖标题栏移动", _dim);
            GUI.DragWindow(new Rect(0f, 0f, 10000f, 22f));
        }

        // the studio: the parts of what is selected in the workspace, to choose without clicking on the picture
        private void WorkspaceList()
        {
            if (_workspaceParts == null || _workspaceParts.Count == 0 || !Link.InStudio())
                return;
            if (GUILayout.Button((_showWorkspace ? "[-] " : "[+] ") + "工作区选中：" + _workspaceName + "（" + _workspaceParts.Count + " 个部件，点一个看它）", _wrap))
                _showWorkspace = !_showWorkspace;
            if (!_showWorkspace)
                return;
            PartHit now = Selected;
            for (int i = 0; i < _workspaceParts.Count; i++)
            {
                KeyValuePair<Renderer, int> p = _workspaceParts[i];
                if (p.Key == null)
                    continue;
                Material[] materials = p.Key.sharedMaterials;
                Material m = p.Value < materials.Length ? materials[p.Value] : null;
                bool on = now != null && now.Renderer == p.Key && _slot == p.Value;
                string label = PartFacts.Path(p.Key.transform, 2) + " · " + (m != null ? PartFacts.BaseName(m.name) : "（空槽）") +
                               (m != null && m.shader != null && !m.shader.name.StartsWith("KKSUnified/", StringComparison.Ordinal) ? " · 没接管" : "");
                if (GUILayout.Toggle(on, label, _button) && !on)
                    SelectPart(p.Key, p.Value);
            }
            GUILayout.Space(6f);
        }

        private void EditSection()
        {
            PartInfo info = _info;
            if (!(info.Handled || info.MakerOnly) || (info.Kind != "character" && info.Kind != "map"))
            {
                GUILayout.Label("这个材质不经过材质系统（没被接管），这里改不了它。", _dim);
                return;
            }
            GUILayout.Label("修改（松开鼠标就生效；按材质记成规则，盖过别的规则和材质自己的值）", _bold);
            if (Link.InStudio())
                GUILayout.Label("Studio 里的修改属于这个场景：保存场景时存进场景文件，载入场景时恢复。", _dim);
            else if (Link.InMaker())
                GUILayout.Label("角色编辑器：改好后点“写进这张卡”，保存角色卡时一起存进卡里，卡带到哪里都有效。", _dim);
            if (info.Kind == "character" && !Link.InMaker())
            {
                bool cardOnly = GUILayout.Toggle(_cardOnly, " 只改这张卡（" + (info.Owner.Length > 0 ? info.Owner : info.Card ?? "?") + "）上的；不勾：所有人物的同名材质");
                if (cardOnly != _cardOnly)
                {
                    _cardOnly = cardOnly;
                    Describe(false);
                }
            }
            MaterialEdit e = CurrentEdit(false);
            // colour (sRGB on the sliders, as Unity's colour pickers; the rule keeps it linear)
            if (info.HasColour)
            {
                Color now = e != null && e.Colour != null ? new Color((float)e.Colour[0], (float)e.Colour[1], (float)e.Colour[2]).gamma : info.BaseColour;
                GUILayout.BeginHorizontal();
                GUILayout.Label("颜色", _dim, GUILayout.Width(LabelWidth));
                Color old = GUI.color;
                GUI.color = new Color(now.r, now.g, now.b, 1f);
                GUILayout.Box(GUIContent.none, _swatch, GUILayout.Width(36f), GUILayout.Height(18f));
                GUI.color = old;
                GUILayout.Label("#" + ColorUtility.ToHtmlStringRGB(now), _dim, GUILayout.Width(70f));
                GUILayout.FlexibleSpace();
                if (e != null && e.Colour != null && GUILayout.Button("还原", GUILayout.Width(56f)))
                {
                    e.Colour = null;
                    _edits.Changed();
                }
                GUILayout.EndHorizontal();
                float r = Slider("  红", now.r, 0f, 1f), g = Slider("  绿", now.g, 0f, 1f), b = Slider("  蓝", now.b, 0f, 1f);
                if (r != now.r || g != now.g || b != now.b)
                {
                    e = CurrentEdit(true);
                    Color linear = new Color(r, g, b).linear;
                    e.Colour = new double[] { linear.r, linear.g, linear.b, 1.0 };
                    _edits.Changed();
                }
            }
            // smoothness and metalness
            float smooth = e != null && e.Roughness.HasValue ? (float)(1.0 - e.Roughness.Value) : Mathf.Max(0f, info.Smoothness);
            float s2 = FieldSlider("光滑度", smooth, 0f, 1f, e != null && e.Roughness.HasValue, () => { e.Roughness = null; });
            if (s2 != smooth)
            {
                e = CurrentEdit(true);
                e.Roughness = 1.0 - s2;
                _edits.Changed();
            }
            float metal = e != null && e.Metallic.HasValue ? (float)e.Metallic.Value : Mathf.Max(0f, info.Metallic);
            float m2 = FieldSlider(info.Kind == "character" ? "金属度（光追）" : "金属度", metal, 0f, 1f, e != null && e.Metallic.HasValue, () => { e.Metallic = null; });
            if (m2 != metal)
            {
                e = CurrentEdit(true);
                e.Metallic = m2;
                _edits.Changed();
            }
            // the class (characters)
            if (info.Kind == "character")
            {
                string cls = e != null && e.Class != null ? e.Class : info.ClassName;
                int index = Array.IndexOf(Params.Classes, cls ?? "");
                GUILayout.BeginHorizontal();
                GUILayout.Label("类别", _dim, GUILayout.Width(LabelWidth));
                int picked = GUILayout.SelectionGrid(index, PartFacts.ClassesZh, 4);
                if (e != null && e.Class != null && GUILayout.Button("还原", GUILayout.Width(56f)))
                {
                    e.Class = null;
                    _edits.Changed();
                }
                GUILayout.EndHorizontal();
                if (picked != index && picked >= 0 && picked < Params.Classes.Length)
                {
                    e = CurrentEdit(true);
                    e.Class = Params.Classes[picked];
                    _edits.Changed();
                }
            }
            // the glow
            if (info.Emission >= 0f)
            {
                float k = e != null && e.Strength.HasValue ? (float)e.Strength.Value : info.Emission;
                float k2 = FieldSlider("自发光强度 ×", k, 0f, 10f, e != null && e.Strength.HasValue, () => { e.Strength = null; });
                if (k2 != k)
                {
                    e = CurrentEdit(true);
                    e.Strength = Math.Round(k2, 2);
                    _edits.Changed();
                }
            }
            GUILayout.BeginHorizontal();
            if (e != null && GUILayout.Button("撤销这个材质的修改", GUILayout.Width(170f)))
            {
                _edits.Remove(e);
                _status = "已撤销 " + info.MaterialName + " 的修改。";
            }
            if (_edits.All.Count > 0 && GUILayout.Button("导出为规则包", GUILayout.Width(130f)))
            {
                try
                {
                    _status = "已导出：" + _edits.Export() + "（放进 BepInEx\\config\\kks.rtbridge.materials\\ 就能在别处用）";
                }
                catch (Exception ex)
                {
                    _status = "导出失败：" + ex.Message;
                }
            }
            if (Link.InMaker() && info.Kind == "character" && GUILayout.Button("写进这张卡", GUILayout.Width(110f)))
            {
                string why = IntoCard();
                _status = why ?? "已写进这张卡的规则包（角色卡 tab 里能看到）；保存角色卡时存进卡里。";
            }
            if (GUILayout.Button("在材质检查器里看", GUILayout.Width(150f)))
                _status = "材质检查器：按 " + (MaterialHooks.Engine != null ? MaterialInspector.KeyText(MaterialHooks.Engine.InspectorKey.Value) : "Ctrl+Shift+I") +
                          "，再点同一个地方，能看到每个参数来自哪条规则。";
            GUILayout.FlexibleSpace();
            GUILayout.EndHorizontal();
        }

        private void EditList()
        {
            if (_edits.All.Count == 0)
                return;
            GUILayout.Space(6f);
            GUILayout.BeginHorizontal();
            if (GUILayout.Button((_showEdits ? "[-] " : "[+] ") + "现有修改 " + _edits.All.Count + " 个材质", _dim))
                _showEdits = !_showEdits;
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("全部撤销", GUILayout.Width(90f)))
            {
                _edits.Clear();
                _status = "所有修改都撤销了。";
            }
            GUILayout.EndHorizontal();
            if (!_showEdits)
                return;
            MaterialEdit drop = null;
            foreach (MaterialEdit e in _edits.All)
            {
                GUILayout.BeginHorizontal();
                GUILayout.Label((e.Scene ? "【场景】" : "【全局】") + e.Label + "：" + e.Summary() + (e.Transient && !e.Scene ? "（测试，不保存）" : ""), _wrap);
                if (GUILayout.Button("撤销", GUILayout.Width(56f)))
                    drop = e;
                GUILayout.EndHorizontal();
            }
            if (drop != null)
                _edits.Remove(drop);
        }

        private float Slider(string label, float value, float min, float max)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, _dim, GUILayout.Width(LabelWidth));
            float v = GUILayout.HorizontalSlider(value, min, max, GUILayout.Width(330f));
            GUILayout.Label(v.ToString("0.00", CultureInfo.InvariantCulture), _wrap, GUILayout.Width(44f));
            GUILayout.EndHorizontal();
            return Mathf.Abs(v - value) < 1e-4f ? value : v;
        }

        private float FieldSlider(string label, float value, float min, float max, bool edited, Action undo)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label, edited ? _green : _dim, GUILayout.Width(LabelWidth));
            float v = GUILayout.HorizontalSlider(value, min, max, GUILayout.Width(330f));
            GUILayout.Label(v.ToString("0.00", CultureInfo.InvariantCulture), _wrap, GUILayout.Width(44f));
            if (edited && GUILayout.Button("还原", GUILayout.Width(56f)))
            {
                undo();
                _edits.Changed();
            }
            GUILayout.EndHorizontal();
            return Mathf.Abs(v - value) < 1e-4f ? value : v;
        }

        internal static string KeyText(KeyboardShortcut key) => MaterialInspector.KeyText(key);

        private static string ModifierText(KeyboardShortcut key)
        {
            var parts = new List<string>();
            foreach (KeyCode m in key.Modifiers)
                parts.Add(m == KeyCode.LeftAlt || m == KeyCode.RightAlt ? "Alt" : m == KeyCode.LeftControl || m == KeyCode.RightControl ? "Ctrl" :
                          m == KeyCode.LeftShift || m == KeyCode.RightShift ? "Shift" : m.ToString());
            string main = key.MainKey == KeyCode.Mouse0 ? "左键" : key.MainKey == KeyCode.Mouse1 ? "右键" : key.MainKey == KeyCode.Mouse2 ? "中键" : key.MainKey.ToString();
            parts.Add(main);
            return string.Join("+", parts.ToArray());
        }
    }
}
