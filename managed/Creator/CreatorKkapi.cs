// KKS RT Bridge, 2026-11-12 (editing on the spot matters most in the studio, tied in with the studio's own workspace; the main game and the maker too):
// the creator tools in the studio and in the maker, through KKSAPI (marco.kkapi, a soft dependency: this file is touched only
// when it is loaded - CreatorTool.HookKkapi - so the bridge loads without it and only these are missing):
//   - the studio: a button in the left toolbar opens the panel; a part picked on the picture selects its object in the workspace
//     (the character, the item, the folder's child that holds it) and the workspace's selection lists its parts in the panel;
//     the edits made in the studio belong to the scene: saved inside the scene file (KKSAPI's scene data, kks.rtbridge.creator),
//     put back when the scene is loaded, added when one is imported, dropped when the scene is cleared;
//   - the maker: a sidebar switch opens the panel; the edits of the character being made can be written into its card's own rule
//     pack (Ui/CardData: saved with the card, scoped to it, they go wherever the card goes).

using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Logging;
using ExtensibleSaveFormat;
using KKAPI.Maker;
using KKAPI.Maker.UI;
using KKAPI.Maker.UI.Sidebar;
using KKAPI.Studio;
using KKAPI.Studio.SaveLoad;
using KKAPI.Studio.UI;
using KKAPI.Utilities;
using Studio;
using UnityEngine;

namespace KKSRTBridge.Creator
{
    internal static class CreatorKkapi
    {
        private static BaseEditableGuiEntry<bool> _sidebar, _toolbar;
        private static bool _sidebarSeen, _toolbarSeen;
        private static Func<bool> _isOpen;
        private static Action<bool> _setOpen;
        private static ManualLogSource _log;
        private static Studio.Studio _studio;

        internal static void Init(BaseUnityPlugin owner, Func<bool> isOpen, Action<bool> setOpen, Func<string> sceneJson, Action<string, string> sceneLoaded,
                                  ManualLogSource log)
        {
            _isOpen = isOpen;
            _setOpen = setOpen;
            _log = log;
            CreatorScene.SceneJson = sceneJson;
            CreatorScene.Loaded = sceneLoaded;
            try
            {
                StudioSaveLoadApi.RegisterExtraBehaviour<CreatorScene>(CreatorScene.Id);
            }
            catch (Exception e)
            {
                log.LogWarning("Creator: the studio scene data not registered with KKSAPI: " + e.Message);
            }
            MakerAPI.MakerBaseLoaded += (sender, e) =>
            {
                try
                {
                    _sidebar = MakerAPI.AddSidebarControl(new SidebarToggle("创作者工具（Alt+点部件）", isOpen(), owner));
                    _sidebarSeen = isOpen();
                }
                catch (Exception ex)
                {
                    log.LogWarning("Creator: no maker sidebar entry: " + ex.Message);
                }
            };
            MakerAPI.MakerExiting += (sender, e) => _sidebar = null;
            if (StudioAPI.InsideStudio)
                try
                {
                    _toolbar = CustomToolbarButtons.AddLeftToolbarToggle(Icon(), isOpen(), on => setOpen(on));
                    _toolbarSeen = isOpen();
                }
                catch (Exception ex)
                {
                    log.LogWarning("Creator: no studio toolbar entry: " + ex.Message);
                }
            Link.InStudio = () => StudioAPI.InsideStudio;
            Link.InMaker = () => MakerAPI.InsideMaker;
            Link.MakerCharacter = () => MakerAPI.InsideMaker ? MakerAPI.GetCharacterControl() : null;
            Link.OwnerName = r => NameOf(OwnerOf(r));
            Link.SelectOwner = SelectOwner;
            Link.SelectedName = () => NameOf(Selected());
            Link.SelectedRenderers = SelectedRenderers;
            Link.IntoCard = IntoCard;
            Link.Sync = Sync;
            Link.EatInput = rect => IMGUIUtils.EatInputInRect(rect); // the studio's workspace and the maker's menus behind the panel get no clicks
        }

        // ---- the entries follow the panel (closed by its key) and the panel follows them

        private static void Sync()
        {
            Follow(ref _sidebar, ref _sidebarSeen);
            Follow(ref _toolbar, ref _toolbarSeen);
        }

        private static void Follow(ref BaseEditableGuiEntry<bool> entry, ref bool seen)
        {
            if (entry == null)
                return;
            if (entry.IsDisposed)
            {
                entry = null;
                return;
            }
            bool value = entry.Value, open = _isOpen();
            if (value != seen)
            {
                seen = value;
                _setOpen(value);
            }
            else if (open != value)
            {
                entry.SetValue(open, false);
                seen = open;
            }
        }

        // ---- the studio's objects

        private static Studio.Studio StudioNow()
        {
            if (!StudioAPI.InsideStudio)
                return null;
            if (_studio == null)
                _studio = UnityEngine.Object.FindObjectOfType<Studio.Studio>();
            return _studio;
        }

        private static Transform RootOf(ObjectCtrlInfo oci)
        {
            if (oci is OCIChar c)
                return c.charInfo != null ? c.charInfo.transform : null;
            if (oci is OCIItem i && i.objectItem != null)
                return i.objectItem.transform;
            return oci.guideObject != null ? oci.guideObject.transformTarget : null;
        }

        /// <summary>The studio object a renderer belongs to: the one whose root is its nearest ancestor (an item inside a folder is
        /// the item's, a character's accessory the character's).</summary>
        private static ObjectCtrlInfo OwnerOf(Renderer r)
        {
            Studio.Studio studio = StudioNow();
            if (studio == null || r == null || studio.dicObjectCtrl == null)
                return null;
            ObjectCtrlInfo best = null;
            int bestDepth = int.MaxValue;
            foreach (ObjectCtrlInfo oci in studio.dicObjectCtrl.Values)
            {
                Transform root = oci != null ? RootOf(oci) : null;
                if (root == null || !r.transform.IsChildOf(root))
                    continue;
                int depth = 0;
                for (Transform t = r.transform; t != null && t != root; t = t.parent)
                    depth++;
                if (depth < bestDepth)
                {
                    best = oci;
                    bestDepth = depth;
                }
            }
            return best;
        }

        private static string NameOf(ObjectCtrlInfo oci)
        {
            if (oci == null)
                return null;
            string kind = oci is OCIChar ? "角色" : oci is OCIItem ? "道具" : oci is OCIFolder ? "文件夹" : "物体";
            string name = oci.treeNodeObject != null ? oci.treeNodeObject.textName : null;
            return kind + "「" + (string.IsNullOrEmpty(name) ? "?" : name) + "」";
        }

        private static string SelectOwner(Renderer r)
        {
            Studio.Studio studio = StudioNow();
            ObjectCtrlInfo oci = OwnerOf(r);
            if (studio == null || oci == null || oci.treeNodeObject == null || studio.treeNodeCtrl == null)
                return null;
            try
            {
                studio.treeNodeCtrl.SelectSingle(oci.treeNodeObject, true, false);
            }
            catch (Exception e)
            {
                _log.LogWarning("Creator: the workspace selection failed: " + e.Message);
                return null;
            }
            return NameOf(oci);
        }

        private static ObjectCtrlInfo Selected()
        {
            if (StudioNow() == null)
                return null;
            foreach (ObjectCtrlInfo oci in StudioAPI.GetSelectedObjects())
                if (oci != null)
                    return oci;
            return null;
        }

        private static List<Renderer> SelectedRenderers()
        {
            ObjectCtrlInfo oci = Selected();
            Transform root = oci != null ? RootOf(oci) : null;
            if (root == null)
                return null;
            var list = new List<Renderer>();
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!(r is MeshRenderer || r is SkinnedMeshRenderer) || !r.enabled || !r.gameObject.activeInHierarchy || r.forceRenderingOff)
                    continue;
                if (OwnerOf(r) != oci)
                    continue; // another object of the workspace below this one (a folder's items): selected on its own
                list.Add(r);
            }
            return list;
        }

        // ---- the maker: into the card

        private static string IntoCard(ChaControl character, string creatorYaml)
        {
            Ui.CardData data = character != null ? character.GetComponent<Ui.CardData>() : null;
            if (data == null)
                return "这个角色没有桥的卡数据（KKSAPI 的角色控制器没挂上）";
            string merged;
            try
            {
                merged = CreatorEdits.MergeIntoPack(data.Rules, data.RulesName, creatorYaml);
            }
            catch (Exception e)
            {
                return "卡里原有的规则包读不了：" + e.Message;
            }
            string name = string.IsNullOrEmpty(data.RulesName) ? "creator-edits.yaml" : data.RulesName;
            if (Ui.CardData.Scoped(merged, name, data.Key, out string problem) == null)
                return problem;
            data.SetRules(merged, name);
            _log.LogInfo("Creator: the edits written into the card of '" + Who(character) + "' (its own rule pack " + name + ", saved with the card)");
            return null;
        }

        private static string Who(ChaControl c)
        {
            try { return c.fileParam.fullname; }
            catch (Exception) { return c != null ? c.name : "?"; }
        }

        // the toolbar's icon: a green crosshair over a dot (32 x 32, drawn here)
        private static Texture2D Icon()
        {
            const int size = 32;
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            var green = new Color(0.25f, 0.95f, 0.45f, 1f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = x + 0.5f - size / 2f, v = y + 0.5f - size / 2f, d = Mathf.Sqrt(u * u + v * v);
                    float ring = Mathf.Clamp01(1.6f - Mathf.Abs(d - 10f));
                    float cross = (Mathf.Abs(u) < 1.2f || Mathf.Abs(v) < 1.2f) && d > 4f && d < 15f ? 1f : 0f;
                    float dot = Mathf.Clamp01(3f - d);
                    t.SetPixel(x, y, new Color(green.r, green.g, green.b, Mathf.Max(ring, Mathf.Max(cross, dot))));
                }
            t.Apply(false, true);
            return t;
        }
    }

    /// <summary>The studio scene's creator edits, saved inside the scene file and put back when it is loaded.</summary>
    internal sealed class CreatorScene : SceneCustomFunctionController
    {
        internal const string Id = "kks.rtbridge.creator";
        internal static Func<string> SceneJson;
        internal static Action<string, string> Loaded;

        protected override void OnSceneSave()
        {
            string json = SceneJson?.Invoke();
            if (json == null)
            {
                SetExtendedData(null);
                return;
            }
            var data = new PluginData { version = 1 };
            data.data["edits"] = json;
            SetExtendedData(data);
        }

        protected override void OnSceneLoad(SceneOperationKind operation, ReadOnlyDictionary<int, ObjectCtrlInfo> loadedItems)
        {
            string json = null;
            if (operation != SceneOperationKind.Clear)
            {
                PluginData data = GetExtendedData();
                if (data?.data != null && data.data.TryGetValue("edits", out object o))
                    json = o as string;
            }
            Loaded?.Invoke(operation == SceneOperationKind.Clear ? "clear" : operation == SceneOperationKind.Import ? "import" : "load", json);
        }

        protected override void OnObjectsSelected(List<ObjectCtrlInfo> objectCtrlInfo)
        {
            Link.SelectionVersion++;
        }
    }
}
