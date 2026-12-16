// KKS RT Bridge, release prep (2026-11-10: a good-looking panel inside the game and the studio, its entry unobtrusive and its hotkey
// a plain one): the in-game settings panel. One key (F7: F9 is the screenshot plugin's UI shot), the badge in the main game,
// the maker's sidebar and the studio's toolbar (Ui/KkapiEntries.cs) open it.
//
// What it shows comes from the setting layers (SettingLayers.cs, docs/release/设置分层.md): by category, each feature's switch
// at the top of its card with its quality sliders under it, by their Chinese names; the debug entries only under 高级 (the web
// controller has every one). A feature whose parents are off says which to turn on. Values change at once; the config file is
// written when the panel closes. Drawn with IMGUI (its font falls back to the system's for Chinese, which uGUI's built-in
// Arial does not) in a skin of its own: textures made here, nothing loaded.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Ui
{
    internal sealed class ControlPanel
    {
        private const int WindowId = 0x4B4B5254;
        private const float Width = 760f, Height = 680f, TabsWidth = 136f, HeaderHeight = 62f, SearchHeight = 40f, FooterHeight = 48f;

        private static readonly string[] CategoryOrder =
            { "lighting", "shading", "sky", "air", "water", "exposure", "style", "characters-general", "skin", "hair", "clothes", "eyes", "materials", "liquid",
              "performance", "ui", "other", "diagnostics" };

        private static readonly Dictionary<string, string> CategoryNames = new Dictionary<string, string>
        {
            { "lighting", "光照" }, { "sky", "天空与云" }, { "exposure", "曝光与镜头" }, { "characters-general", "人物" }, { "skin", "皮肤" },
            { "hair", "头发" }, { "clothes", "衣服" }, { "eyes", "眼睛" }, { "materials", "材质" }, { "performance", "性能" },
            { "ui", "界面" }, { "other", "其他" }, { "liquid", "液体" },
            // 2026-11-12 (a category of its own for switching shaders; "style" and "diagnostics" showed in English)
            { "shading", "着色器" }, { "style", "画面" }, { "diagnostics", "诊断" },
            { "air", "空气" }, { "water", "水面" },
        };

        // what a category's features need on to show at all (SkinScattering.Frame: the bridge's lighting, unified shading and the
        // physical characters; the hair's and eyes' shaders are the unified ones), and a feature's own parents
        private static readonly Dictionary<string, string[]> CategoryNeeds = new Dictionary<string, string[]>
        {
            { "skin", new[] { "rt_lighting", "unified_shading", "physical_characters" } },
            { "hair", new[] { "unified_shading" } },
            { "eyes", new[] { "unified_shading" } },
            { "clothes", new[] { "unified_shading", "physical_characters" } },
        };

        private static readonly Dictionary<string, string[]> FeatureNeeds = new Dictionary<string, string[]>
        {
            { "realistic_characters", new[] { "unified_shading", "physical_characters" } },
            { "physical_characters", new[] { "rt_lighting" } },
            { "cloud_shadows", new[] { "clouds" } },
        };

        private sealed class Item
        {
            public ConfigEntryBase Entry;
            public SettingLayers.Row Row;
            public string Label, Tip;
            public bool Acts = true; // what it needs (SettingLayers.Row.Needs) is there
        }

        private sealed class Feature
        {
            public string Id;
            public Item Switch;
            public readonly List<Item> Settings = new List<Item>();
        }

        private sealed class Category
        {
            public string Id, Name;
            public readonly List<Feature> Features = new List<Feature>();
            public readonly List<Item> Debug = new List<Item>();
        }

        private readonly ConfigFile _config;
        private readonly ManualLogSource _log;
        private readonly Func<string> _status;
        private readonly Func<string> _webUrl;
        private readonly Action _openDevPanel;
        private readonly string _title;
        private readonly ConfigEntry<KeyboardShortcut> _key;
        private readonly ConfigEntry<bool> _advanced;

        private List<Category> _categories;
        private readonly Dictionary<string, Item> _switches = new Dictionary<string, Item>();
        private int _builtFor = -1;
        private string _tab = "lighting";
        private string _search = "";
        private Vector2 _scroll;
        private Rect _window = new Rect(-1f, -1f, Width, Height);
        private float _scale = 1f;
        private float _contentWidth = 400f;
        private string _message = "";
        private float _messageUntil;

        internal bool Open { get; private set; }

        /// <summary>The 角色卡 tab's content (Ui/KkapiEntries.cs: each character's card data), drawn with GUILayout in the
        /// panel's styles; null: no such tab (KKSAPI not loaded).</summary>
        internal Action CardSection;
        private const string CardsTab = "cards";

        /// <summary>2026-11-12 (a live test: ray tracing FAILED after a few scene changes and nothing in the panel to start it
        /// again): the header's 重启光追 button. Shuts the native bridge down and starts it afresh on a new device, also after it
        /// failed and gave up; null: no button.</summary>
        internal Action Restart;

        /// <summary>2026-12-13 (a test of the three styles: many entries were not filtered by the shader chosen, or the option was there and did nothing): the
        /// rendering style chosen now. Only what does something in it is listed (SettingLayers.Row.Styles), under a line saying how
        /// many more the other styles have. Null: everything, as before.</summary>
        internal Func<string> StyleNow;

        /// <summary>More of a feature's card, drawn under its settings with GUILayout in the panel's styles: by feature id, given
        /// the width inside the card. Not among the controls a test drives (Listing, SetAsPanel): what is drawn here acts on a
        /// hand's click only (Ui/DlssRuntimeDownload.cs).</summary>
        internal readonly Dictionary<string, Action<float>> FeatureExtras = new Dictionary<string, Action<float>>();
        private string _style; // read once a layout: a switch of style in the middle of an event must not change what is drawn in it

        private string ValueOf(string section, string key)
        {
            var definition = new ConfigDefinition(section, key);
            return _config.ContainsKey(definition) ? _config[definition].GetSerializedValue() : null;
        }

        private bool InStyle(Item item) => item != null && item.Row.In(_style);

        internal ControlPanel(ConfigFile config, ManualLogSource log, string title, Func<string> status, Func<string> webUrl, Action openDevPanel)
        {
            _config = config;
            _log = log;
            _title = title;
            _status = status;
            _webUrl = webUrl;
            _openDevPanel = openDevPanel;
            _key = config.Bind("General", "Open settings panel", new KeyboardShortcut(KeyCode.F7),
                "The in-game settings panel (also: click the badge in the main game, the sidebar in the maker, the toolbar in the " +
                "studio). F7 by default: F9 is the screenshot plugin's UI shot.");
            _advanced = config.Bind("General", "Settings panel shows debug entries", !RtBridgePlugin.IsReleaseBuild,
                "The panel's 高级 switch: the debug entries of each category under its features (all of them are in the web controller).");
        }

        internal void Update()
        {
            if (_key.Value.IsDown())
                SetOpen(!Open);
        }

        internal void SetOpen(bool open)
        {
            if (open == Open)
                return;
            Open = open;
            // the sliders change the values continuously: the file is written once, when the panel closes
            _config.SaveOnConfigSet = !open;
            if (!open)
            {
                try { _config.Save(); }
                catch (Exception e) { _log.LogWarning("Settings panel: saving the config: " + e.Message); }
            }
        }

        // ---- the model: categories, features, their settings (again when entries were bound since)

        private void Build()
        {
            int count = _config.Count;
            if (_categories != null && count == _builtFor)
                return;
            _builtFor = count;
            var byId = new Dictionary<string, Category>();
            _switches.Clear();
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in _config)
            {
                SettingLayers.Row row = SettingLayers.Of(pair.Key.Section, pair.Key.Key);
                if (row == null)
                    continue;
                if (!byId.TryGetValue(row.Category, out Category cat))
                    byId[row.Category] = cat = new Category { Id = row.Category, Name = CategoryNames.TryGetValue(row.Category, out string n) ? n : row.Category };
                var item = new Item { Entry = pair.Value, Row = row, Label = PlainLabel(row) ?? pair.Key.Key, Tip = row.Tooltip };
                if (row.Layer == SettingLayers.Debug)
                {
                    item.Label = pair.Key.Section + " · " + pair.Key.Key;
                    cat.Debug.Add(item);
                    continue;
                }
                string fid = row.FeatureId ?? "_" + pair.Key.Section + "/" + pair.Key.Key;
                Feature feature = cat.Features.FirstOrDefault(f => f.Id == fid);
                if (feature == null)
                    cat.Features.Add(feature = new Feature { Id = fid });
                if (row.Layer == SettingLayers.Feature && pair.Value.SettingType == typeof(bool) && feature.Switch == null)
                {
                    feature.Switch = item;
                    _switches[fid] = item;
                }
                else
                    feature.Settings.Add(item);
            }
            foreach (Category cat in byId.Values)
                cat.Features.Sort((a, b) => Rank(a).CompareTo(Rank(b))); // the quality level first, then switches; stable otherwise
            _categories = byId.Values.Where(c => c.Features.Count > 0 || c.Debug.Count > 0)
                .OrderBy(c => Array.IndexOf(CategoryOrder, c.Id) < 0 ? 99 : Array.IndexOf(CategoryOrder, c.Id)).ToList();
            if (_categories.Count > 0 && _tab != CardsTab && _categories.All(c => c.Id != _tab))
                _tab = _categories[0].Id;
        }

        // 2026-12-16: a category of debug entries only was an empty page with them switched off (the release's default): not listed
        private bool Listed(Category cat) => cat.Features.Count > 0 || (_advanced.Value && cat.Debug.Any(InStyle));

        // a label's own note of the style it is for goes: only the chosen style's are listed
        private static string PlainLabel(SettingLayers.Row row)
        {
            if (row.Label == null || row.Styles == null)
                return row.Label;
            foreach (string note in new[] { "（写实）", "（拟真）", "（动漫）", "（二次元）" })
                if (row.Label.EndsWith(note))
                    return row.Label.Substring(0, row.Label.Length - note.Length);
            return row.Label;
        }

        // the quality level and the rendering style first (着色器: the style above the switches it rules)
        private static int Rank(Feature f) => f.Id == "rt_quality" || f.Id == "rendering_style" || f.Id == "super_resolution" ? 0 : f.Switch != null ? 1 : 2;

        private bool IsOn(string featureId) =>
            !_switches.TryGetValue(featureId, out Item item) || !InStyle(item) /* the style holds it on */ || (item.Entry.BoxedValue is bool b && b);

        private string MissingParents(string category, string featureId)
        {
            var missing = new List<string>();
            if (CategoryNeeds.TryGetValue(category, out string[] needs))
                foreach (string need in needs)
                    if (need != featureId && !IsOn(need))
                        missing.Add(_switches[need].Label);
            if (FeatureNeeds.TryGetValue(featureId, out string[] own))
                foreach (string need in own)
                    if (!IsOn(need) && !missing.Contains(_switches[need].Label))
                        missing.Add(_switches[need].Label);
            return missing.Count == 0 ? null : "要先打开：" + string.Join("、", missing.ToArray());
        }

        // ---- drawing

        internal void OnGUI()
        {
            if (!Open)
                return;
            Styles.Ensure();
            Build();
            if (Event.current.type == EventType.Layout || _style == null)
                _style = StyleNow?.Invoke();
            _scale = Mathf.Clamp(Screen.height / 1080f, 1f, 2.5f);
            Matrix4x4 previous = GUI.matrix;
            GUI.matrix = Matrix4x4.TRS(Vector3.zero, Quaternion.identity, new Vector3(_scale, _scale, 1f));
            float sw = Screen.width / _scale, sh = Screen.height / _scale;
            if (_window.x < 0f)
                _window = new Rect(sw - Width - 40f, Mathf.Max(20f, (sh - Height) * 0.5f), Width, Mathf.Min(Height, sh - 40f));
            _window.height = Mathf.Min(Height, sh - 20f);
            _window = GUI.Window(WindowId, _window, DrawWindow, GUIContent.none, Styles.Window);
            _window.x = Mathf.Clamp(_window.x, -_window.width + 80f, sw - 80f);
            _window.y = Mathf.Clamp(_window.y, 0f, sh - 40f);
            if (!string.IsNullOrEmpty(GUI.tooltip))
                DrawTooltip(GUI.tooltip);
            GUI.matrix = previous;
            EatInput(new Rect(_window.x * _scale, _window.y * _scale, _window.width * _scale, _window.height * _scale));
        }

        // the game must not take the clicks and the wheel meant for the panel (as KKAPI's IMGUIUtils.EatInputInRect)
        private static void EatInput(Rect screenRect)
        {
            var mouse = new Vector2(Input.mousePosition.x, Screen.height - Input.mousePosition.y);
            if (screenRect.Contains(mouse))
                Input.ResetInputAxes();
        }

        private void DrawWindow(int id)
        {
            float w = _window.width, h = _window.height;
            // header: the name, the state, close
            GUI.Label(new Rect(20f, 12f, w - 170f, 24f), _title, Styles.Title);
            string status = "";
            try { status = _status?.Invoke() ?? ""; }
            catch (Exception) { }
            GUI.Label(new Rect(20f, 36f, w - 170f, 18f), status, Styles.Dim);
            if (GUI.Button(new Rect(w - 44f, 14f, 28f, 28f), new GUIContent("✕", "关闭（" + _key.Value + "）"), Styles.IconButton))
                SetOpen(false);
            if (Restart != null && GUI.Button(new Rect(w - 144f, 14f, 92f, 28f), new GUIContent("重启光追", "关掉光追再从头启动（光追失败后也能用）"), Styles.Button))
            {
                try
                {
                    Restart();
                    _message = "光追正在重新启动";
                }
                catch (Exception e)
                {
                    _message = "重启失败：" + e.Message;
                }
                _messageUntil = Time.unscaledTime + 4f;
            }
            // the search over every category
            GUI.SetNextControlName("kksrt-search");
            _search = GUI.TextField(new Rect(TabsWidth + 12f, HeaderHeight + 4f, w - TabsWidth - 32f, 28f), _search ?? "", 64, Styles.Search);
            if (string.IsNullOrEmpty(_search) && GUI.GetNameOfFocusedControl() != "kksrt-search")
                GUI.Label(new Rect(TabsWidth + 24f, HeaderHeight + 9f, 300f, 20f), "搜索设置", Styles.Placeholder);
            // the categories on the left; 2026-11-13 (the last ones ran under the footer's buttons): their rows squeezed
            // to fit between the header and the footer
            float y = HeaderHeight + 4f;
            List<Category> listed = _categories.Where(Listed).ToList();
            if (_tab != CardsTab && listed.Count > 0 && listed.All(c => c.Id != _tab))
                _tab = listed[0].Id;
            int rows = listed.Count + (CardSection != null ? 1 : 0);
            float step = Mathf.Clamp((h - FooterHeight - 8f - y - (CardSection != null ? 8f : 0f)) / Mathf.Max(rows, 1), 22f, 36f);
            float tabHeight = step - 4f;
            foreach (Category cat in listed)
            {
                bool on = cat.Id == _tab && string.IsNullOrEmpty(_search);
                if (GUI.Button(new Rect(10f, y, TabsWidth - 14f, tabHeight), cat.Name, on ? Styles.TabOn : Styles.Tab))
                {
                    _tab = cat.Id;
                    _search = "";
                    _scroll = Vector2.zero;
                    GUI.FocusControl(null);
                }
                y += step;
            }
            if (CardSection != null)
            {
                bool on = _tab == CardsTab && string.IsNullOrEmpty(_search);
                if (GUI.Button(new Rect(10f, y + 8f, TabsWidth - 14f, tabHeight), "角色卡", on ? Styles.TabOn : Styles.Tab))
                {
                    _tab = CardsTab;
                    _search = "";
                    _scroll = Vector2.zero;
                    GUI.FocusControl(null);
                }
            }
            // the cards
            var area = new Rect(TabsWidth, HeaderHeight + SearchHeight, w - TabsWidth - 6f, h - HeaderHeight - SearchHeight - FooterHeight);
            GUILayout.BeginArea(area);
            // 2026-11-12 (the panel ran past its width - every label lost its first characters): never scrolled
            // sideways; a row wider than the column used to slide the whole column left under the tabs
            _scroll.x = 0f;
            _scroll = GUILayout.BeginScrollView(_scroll, false, false, GUIStyle.none, Styles.ScrollBar, GUIStyle.none);
            _scroll.x = 0f;
            // 2026-11-11 (a live test: cards ran past the window): the column is held to the area's width; a row wider
            // than that (a long choice) used to widen every card and push the switches out of sight
            _contentWidth = area.width - 24f - Mathf.Max(0f, Styles.ScrollBar.fixedWidth - 8f);
            GUILayout.BeginVertical(GUILayout.Width(_contentWidth), GUILayout.MaxWidth(_contentWidth));
            DrawWarning(Ask(Notice), _contentWidth); // 2026-12-12: what the self-check found, on every tab
            if (!string.IsNullOrEmpty(_search))
                DrawSearch(_search.Trim());
            else if (_tab == CardsTab && CardSection != null)
            {
                try { CardSection(); }
                catch (Exception e) { GUILayout.Label("角色卡：" + e.Message, Styles.Warn); }
            }
            else
            {
                Category cat = _categories.FirstOrDefault(c => c.Id == _tab);
                if (cat != null)
                    DrawCategory(cat);
            }
            GUILayout.Space(12f);
            GUILayout.EndVertical();
            GUILayout.EndScrollView();
            GUILayout.EndArea();
            // footer
            float fy = h - FooterHeight + 8f;
            float fx = 14f;
            string url = null;
            try { url = _webUrl?.Invoke(); }
            catch (Exception) { }
            if (GUI.Button(new Rect(fx, fy, 128f, 30f), new GUIContent("网页控制器", url != null ? "在浏览器里打开：全部设置、指标、调试视图、转储" : "网页控制器没有在运行（[Web control] Enabled）"), Styles.Button) && url != null)
                Application.OpenURL(url);
            fx += 136f;
            if (_openDevPanel != null && GUI.Button(new Rect(fx, fy, 112f, 30f), new GUIContent("开发者面板", "原来的调试面板"), Styles.Button))
                _openDevPanel();
            fx += _openDevPanel != null ? 120f : 0f;
            bool advanced = Switch(new Rect(fx + 4f, fy + 4f, 40f, 22f), _advanced.Value);
            if (advanced != _advanced.Value)
                _advanced.Value = advanced;
            GUI.Label(new Rect(fx + 50f, fy + 5f, 140f, 22f), new GUIContent("高级", "每个类别末尾显示调试项（键名）"), Styles.Dim);
            if (Time.unscaledTime < _messageUntil)
                GUI.Label(new Rect(w - 260f, fy + 5f, 246f, 22f), _message, Styles.DimRight);
            else
                GUI.Label(new Rect(w - 260f, fy + 5f, 246f, 22f), "改动立即生效 · 关闭时保存", Styles.DimRight);
            GUI.DragWindow(new Rect(0f, 0f, w - 56f, HeaderHeight));
        }

        // 2026-12-12 (a failure must come with its reason): what is wrong and what to do about it, at the top of every tab.
        // Null or empty: nothing
        internal Func<string> Notice;

        private static string Ask(Func<string> source)
        {
            try { return source?.Invoke(); }
            catch (Exception) { return null; }
        }

        // an explicit width: IMGUI takes a Chinese line as one unbreakable word otherwise (see DrawFeature)
        private static void DrawWarning(string text, float width)
        {
            if (string.IsNullOrEmpty(text))
                return;
            GUILayout.BeginVertical(Styles.Card);
            GUILayout.Label(text, Styles.Warn, GUILayout.Width(Mathf.Max(120f, width - CardInset)));
            GUILayout.EndVertical();
            GUILayout.Space(8f);
        }

        private void DrawCategory(Category cat)
        {
            int others = 0;
            foreach (Feature f in cat.Features)
            {
                others += (f.Switch != null && !InStyle(f.Switch) ? 1 : 0) + f.Settings.Count(s => !InStyle(s));
                DrawFeature(cat, f);
            }
            if (others > 0)
                GUILayout.Label("这里只列当前着色器（" + SettingLayers.StyleName(_style) + "）用得上的；另有 " + others + " 项属于其他着色器，切换后出现", Styles.Tip);
            List<Item> debug = cat.Debug.Where(InStyle).ToList();
            if (_advanced.Value && debug.Count > 0)
            {
                GUILayout.Space(8f);
                GUILayout.Label("调试项（" + debug.Count + "）", Styles.Section);
                GUILayout.BeginVertical(Styles.Card);
                foreach (Item item in debug)
                    DrawSetting(item, true);
                GUILayout.EndVertical();
            }
        }

        private void DrawSearch(string query)
        {
            string q = query.ToLowerInvariant();
            int shown = 0, others = 0;
            foreach (Category cat in _categories)
            {
                bool header = false;
                foreach (Feature f in cat.Features)
                {
                    others += (Matches(f.Switch, q) && !InStyle(f.Switch) ? 1 : 0) + f.Settings.Count(s => Matches(s, q) && !InStyle(s));
                    if (!(Matches(f.Switch, q) && InStyle(f.Switch)) && !f.Settings.Any(s => Matches(s, q) && InStyle(s)))
                        continue;
                    if (!header)
                        GUILayout.Label(cat.Name, Styles.Section);
                    header = true;
                    DrawFeature(cat, f);
                    shown++;
                }
                if (_advanced.Value)
                    foreach (Item item in cat.Debug.Where(d => Matches(d, q) && InStyle(d)))
                    {
                        if (!header)
                            GUILayout.Label(cat.Name, Styles.Section);
                        header = true;
                        GUILayout.BeginVertical(Styles.Card);
                        DrawSetting(item, true);
                        GUILayout.EndVertical();
                        shown++;
                    }
            }
            if (others > 0)
                GUILayout.Label("还有 " + others + " 项属于其他着色器（现在是" + SettingLayers.StyleName(_style) + "），切换后出现", Styles.Tip);
            else if (shown == 0)
                GUILayout.Label("没有找到“" + query + "”" + (_advanced.Value ? "" : "（打开“高级”也搜调试项）"), Styles.Dim);
        }

        private static bool Matches(Item item, string q)
        {
            if (item == null)
                return false;
            return (item.Label ?? "").ToLowerInvariant().Contains(q) || (item.Tip ?? "").ToLowerInvariant().Contains(q) ||
                   item.Entry.Definition.Key.ToLowerInvariant().Contains(q);
        }

        private void DrawFeature(Category cat, Feature f)
        {
            if (!InStyle(f.Switch) && !f.Settings.Any(InStyle))
                return;
            GUILayout.BeginVertical(Styles.Card);
            bool on = true;
            if (InStyle(f.Switch))
            {
                bool value = f.Switch.Entry.BoxedValue is bool b && b;
                GUILayout.BeginHorizontal();
                // 2026-11-13 (the cards still ran past the panel, their switches cut off): an explicit width for the
                // name and tip column. A Chinese tip has no spaces, and IMGUI measured all of it as one unbreakable word: that
                // width, not the panel's, set the card's
                GUILayout.BeginVertical(GUILayout.Width(Mathf.Max(120f, _contentWidth - CardInset - 60f)));
                GUILayout.Label(new GUIContent(f.Switch.Label, Describe(f.Switch.Entry)), Styles.FeatureName);
                if (!string.IsNullOrEmpty(f.Switch.Tip))
                    GUILayout.Label(f.Switch.Tip, Styles.Tip);
                string missing = MissingParents(cat.Id, f.Id);
                if (missing != null)
                    GUILayout.Label(missing, Styles.Warn);
                GUILayout.EndVertical();
                GUILayout.FlexibleSpace();
                Rect r = GUILayoutUtility.GetRect(48f, 26f, GUILayout.Width(48f), GUILayout.Height(26f));
                bool now = Switch(new Rect(r.x, r.y + 2f, 44f, 24f), value);
                if (now != value)
                    Set(f.Switch, now);
                GUILayout.EndHorizontal();
                on = now;
                if (f.Settings.Any(InStyle))
                    GUILayout.Space(6f);
            }
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && on;
            foreach (Item item in f.Settings)
                if (InStyle(item))
                    DrawSetting(item, false);
            GUI.enabled = enabled;
            if (FeatureExtras.TryGetValue(f.Id, out Action<float> extra))
            {
                try { extra(_contentWidth - CardInset); }
                catch (ExitGUIException) { throw; }
                catch (Exception e) { GUILayout.Label(e.GetType().Name + "：" + e.Message, Styles.Warn); }
            }
            GUILayout.EndVertical();
            GUILayout.Space(8f);
        }

        // a card's margins and padding (Styles.Card): the width inside a card is the column's less this
        private const float CardInset = 36f;

        private void DrawSetting(Item item, bool debug)
        {
            ConfigEntryBase e = item.Entry;
            Type t = e.SettingType;
            // 2026-12-13: what acts only while another setting has some value: greyed, with which
            string[] needs = item.Row.Needs;
            if (Event.current.type == EventType.Layout) // as the style: not changed in the middle of an event
                item.Acts = needs == null || ValueOf(needs[0], needs[1]) == null || ValueOf(needs[0], needs[1]) == needs[2];
            bool enabledBefore = GUI.enabled, acts = item.Acts;
            if (!acts)
                GUILayout.Label(item.Label + "：只在“" + (SettingLayers.Of(needs[0], needs[1])?.Label ?? needs[1]) + "”选 " + Shown(needs[2]) + " 时起作用", Styles.Tip);
            GUI.enabled = enabledBefore && acts;
            GUILayout.BeginHorizontal();
            float labelWidth = debug ? 190f : 150f;
            GUILayout.Label(new GUIContent(item.Label, Describe(e)), debug ? Styles.DebugName : Styles.SettingName, GUILayout.Width(labelWidth));
            if (t == typeof(bool))
            {
                GUILayout.FlexibleSpace();
                bool value = e.BoxedValue is bool b && b;
                Rect r = GUILayoutUtility.GetRect(48f, 24f, GUILayout.Width(48f), GUILayout.Height(24f));
                bool now = Switch(new Rect(r.x + 4f, r.y + 1f, 40f, 22f), value);
                if (now != value)
                    Set(item, now);
            }
            else if ((t == typeof(float) || t == typeof(int)) && Range(e, out float min, out float max))
            {
                float value = Convert.ToSingle(e.BoxedValue, CultureInfo.InvariantCulture);
                float moved = GUILayout.HorizontalSlider(value, min, max, Styles.Slider, Styles.Thumb, GUILayout.ExpandWidth(true), GUILayout.Height(20f));
                if (Math.Abs(moved - value) > 1e-7f)
                {
                    if (t == typeof(int))
                        Set(item, Mathf.RoundToInt(moved));
                    else
                    {
                        float step = Step(max - min);
                        Set(item, Mathf.Clamp(Mathf.Round(moved / step) * step, min, max));
                    }
                }
                GUILayout.Label(Format(e.BoxedValue, max - min), Styles.Value, GUILayout.Width(58f));
            }
            else if (t.IsEnum || Choices(e) != null)
            {
                string[] names = t.IsEnum ? Enum.GetNames(t) : Choices(e);
                string current = t.IsEnum ? Enum.GetName(t, e.BoxedValue) : Convert.ToString(e.BoxedValue, CultureInfo.InvariantCulture);
                int index = Array.IndexOf(names, current);
                // side by side only when they fit beside the name (the card's inner width less the name, the reset, padding)
                float room = _contentWidth - 36f - labelWidth - 30f;
                float needed = 0f;
                foreach (string n in names)
                    needed += Styles.Segment.CalcSize(new GUIContent(n)).x + 16f;
                if (names.Length <= 4 && needed <= room)
                {
                    int picked = GUILayout.Toolbar(Mathf.Max(index, 0), Array.ConvertAll(names, Shown), Styles.Segment, GUILayout.ExpandWidth(true));
                    if (picked != index && picked >= 0)
                        Set(item, t.IsEnum ? Enum.Parse(t, names[picked]) : names[picked]);
                }
                else
                {
                    GUILayout.FlexibleSpace();
                    if (GUILayout.Button("‹", Styles.Segment, GUILayout.Width(26f)))
                        Pick(item, t, names, (index - 1 + names.Length) % names.Length);
                    GUILayout.Label(Shown(current), Styles.ValueCentered, GUILayout.Width(150f));
                    if (GUILayout.Button("›", Styles.Segment, GUILayout.Width(26f)))
                        Pick(item, t, names, (index + 1) % names.Length);
                }
            }
            else
            {
                GUILayout.FlexibleSpace();
                GUILayout.Label(e.GetSerializedValue(), Styles.Value, GUILayout.MaxWidth(240f));
            }
            bool changed = e.GetSerializedValue() != TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType);
            if (GUILayout.Button(new GUIContent(changed ? "↺" : " ", changed ? "恢复默认：" + TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType) : ""),
                                 Styles.IconButton, GUILayout.Width(24f), GUILayout.Height(22f)) && changed)
                Set(item, e.DefaultValue);
            GUILayout.EndHorizontal();
            GUI.enabled = enabledBefore;
        }

        // common choices by their Chinese names (shown only: the config keeps the English values)
        private static readonly Dictionary<string, string> ChoiceNames = new Dictionary<string, string>
        {
            { "Low", "低" }, { "Medium", "中" }, { "High", "高" }, { "Ultra", "超高" }, { "Auto", "自动" }, { "Full", "全尺寸" },
            { "Half", "半尺寸" }, { "Quarter", "四分之一" }, { "Off", "关" }, { "On", "开" },
            { "Third", "三分之一" }, { "Game", "按游戏设置" }, { "Own", "自带" },
            // 2026-11-12: the rendering styles and the upscalers
            { "Anime", "二次元" }, { "Realistic", "写实" }, { "Photoreal", "拟真" }, { "Bilinear", "双线性" }, { "Fsr", "FSR" },
            { "Dlss", "DLSS" }, { "Quality", "质量" }, { "Balanced", "平衡" }, { "Performance", "性能" }, { "UltraPerformance", "极致性能" },
        };

        private static string Shown(string value) => value != null && ChoiceNames.TryGetValue(value, out string zh) ? zh : value;

        private void Pick(Item item, Type t, string[] names, int index)
        {
            Set(item, t.IsEnum ? Enum.Parse(t, names[index]) : names[index]);
        }

        private void Set(Item item, object value)
        {
            try
            {
                item.Entry.BoxedValue = value;
            }
            catch (Exception ex)
            {
                _message = item.Label + "：" + ex.Message;
                _messageUntil = Time.unscaledTime + 4f;
                _log.LogWarning("Settings panel: " + item.Entry.Definition + ": " + ex.Message);
            }
        }

        // ---- 2026-12-13 (a slider that does nothing may be the panel's connection, not only the value): the panel as a
        // test drives it (tools/rtbot: panel) - what it lists in the style in force with the entry each control is bound to, and
        // a value set the way a hand on the control sets it (found by its label among what is shown, greyed controls refused,
        // the slider's range and step)

        private bool Acts(Item item)
        {
            string[] needs = item.Row.Needs;
            return needs == null || ValueOf(needs[0], needs[1]) == null || ValueOf(needs[0], needs[1]) == needs[2];
        }

        private IEnumerable<KeyValuePair<Item, object[]>> Everything()
        {
            Build();
            _style = StyleNow?.Invoke();
            foreach (Category cat in _categories)
            {
                foreach (Feature f in cat.Features)
                {
                    bool on = !InStyle(f.Switch) || (f.Switch.Entry.BoxedValue is bool b && b);
                    if (f.Switch != null)
                        yield return new KeyValuePair<Item, object[]>(f.Switch, new object[] { cat, "switch", InStyle(f.Switch), true });
                    foreach (Item item in f.Settings)
                        yield return new KeyValuePair<Item, object[]>(item, new object[] { cat, "setting", InStyle(item), on && Acts(item) });
                }
                foreach (Item item in cat.Debug)
                    yield return new KeyValuePair<Item, object[]>(item, new object[] { cat, "debug", InStyle(item), Acts(item) });
            }
        }

        /// <summary>Every control of the panel: where it is, whether the style in force shows it, whether a hand can move it, the
        /// entry it writes.</summary>
        internal List<Dictionary<string, object>> Listing()
        {
            var all = new List<Dictionary<string, object>>();
            foreach (KeyValuePair<Item, object[]> pair in Everything())
            {
                Item item = pair.Key;
                ConfigEntryBase e = item.Entry;
                var row = new Dictionary<string, object>
                {
                    { "category", ((Category)pair.Value[0]).Name }, { "kind", pair.Value[1] }, { "label", item.Label },
                    { "section", e.Definition.Section }, { "key", e.Definition.Key }, { "value", e.GetSerializedValue() },
                    { "default", TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType) },
                    { "shown", pair.Value[2] }, { "movable", pair.Value[3] }, { "style", _style },
                    { "styles", item.Row.Styles == null ? "" : string.Join(",", item.Row.Styles) },
                };
                Type t = e.SettingType;
                if ((t == typeof(float) || t == typeof(int)) && Range(e, out float min, out float max))
                {
                    row["control"] = "slider";
                    row["min"] = min;
                    row["max"] = max;
                    row["step"] = t == typeof(int) ? 1f : Step(max - min);
                }
                else
                    row["control"] = t == typeof(bool) ? "switch" : t.IsEnum || Choices(e) != null ? "choice" : "text only";
                all.Add(row);
            }
            return all;
        }

        /// <summary>A value set as a hand on the control sets it. Throws with the reason when the panel has no such control in
        /// the style in force, or it is greyed, or it shows the value as text only.</summary>
        internal Dictionary<string, object> SetAsPanel(string label, string value)
        {
            List<KeyValuePair<Item, object[]>> found = Everything().Where(p => p.Key.Label == label && (bool)p.Value[2]).ToList();
            if (found.Count == 0)
                throw new InvalidOperationException("the panel shows no control \"" + label + "\" in the style " + _style);
            if (found.Count > 1)
                throw new InvalidOperationException("the panel shows " + found.Count + " controls \"" + label + "\": " +
                    string.Join(", ", found.Select(p => p.Key.Entry.Definition.Section + " / " + p.Key.Entry.Definition.Key).ToArray()));
            Item item = found[0].Key;
            if (!(bool)found[0].Value[3])
                throw new InvalidOperationException("\"" + label + "\" is greyed (its feature's switch is off, or what it needs is not chosen)");
            ConfigEntryBase e = item.Entry;
            Type t = e.SettingType;
            object set;
            if (t == typeof(bool))
                set = bool.Parse(value);
            else if ((t == typeof(float) || t == typeof(int)) && Range(e, out float min, out float max))
            {
                float moved = Mathf.Clamp(float.Parse(value, CultureInfo.InvariantCulture), min, max);
                if (t == typeof(int))
                    set = Mathf.RoundToInt(moved);
                else
                {
                    float step = Step(max - min);
                    set = Mathf.Clamp(Mathf.Round(moved / step) * step, min, max);
                }
            }
            else if (t.IsEnum || Choices(e) != null)
            {
                string[] names = t.IsEnum ? Enum.GetNames(t) : Choices(e);
                if (Array.IndexOf(names, value) < 0)
                    throw new InvalidOperationException("\"" + label + "\" has no choice " + value + " (" + string.Join(", ", names) + ")");
                set = t.IsEnum ? Enum.Parse(t, value) : value;
            }
            else
                throw new InvalidOperationException("\"" + label + "\" is shown as text only: the panel has no control for it");
            Set(item, set);
            return new Dictionary<string, object>
            {
                { "section", e.Definition.Section }, { "key", e.Definition.Key }, { "asked", value }, { "value", e.GetSerializedValue() },
            };
        }

        // the entry's own description as the hover text (its first sentences)
        private static string Describe(ConfigEntryBase e)
        {
            string d = e.Description?.Description ?? "";
            if (d.Length > 360)
                d = d.Substring(0, 360) + "…";
            return d;
        }

        private static bool Range(ConfigEntryBase e, out float min, out float max)
        {
            min = max = 0f;
            AcceptableValueBase range = e.Description?.AcceptableValues;
            if (range == null)
                return false;
            Type rt = range.GetType();
            if (!rt.IsGenericType || rt.GetGenericTypeDefinition() != typeof(AcceptableValueRange<>))
                return false;
            min = Convert.ToSingle(rt.GetProperty("MinValue").GetValue(range, null), CultureInfo.InvariantCulture);
            max = Convert.ToSingle(rt.GetProperty("MaxValue").GetValue(range, null), CultureInfo.InvariantCulture);
            return max > min;
        }

        private static string[] Choices(ConfigEntryBase e)
        {
            AcceptableValueBase list = e.Description?.AcceptableValues;
            if (list == null)
                return null;
            Type lt = list.GetType();
            if (!lt.IsGenericType || lt.GetGenericTypeDefinition() != typeof(AcceptableValueList<>))
                return null;
            var values = lt.GetProperty("AcceptableValues").GetValue(list, null) as Array;
            return values?.Cast<object>().Select(v => Convert.ToString(v, CultureInfo.InvariantCulture)).ToArray();
        }

        private static float Step(float span)
        {
            if (span <= 0f)
                return 0.01f;
            return Mathf.Pow(10f, Mathf.Floor(Mathf.Log10(span)) - 2f);
        }

        private static string Format(object value, float span)
        {
            if (value is int i)
                return i.ToString(CultureInfo.InvariantCulture);
            float v = Convert.ToSingle(value, CultureInfo.InvariantCulture);
            string f = span >= 100f ? "0" : span >= 10f ? "0.0" : span >= 1f ? "0.00" : "0.000";
            return v.ToString(f, CultureInfo.InvariantCulture);
        }

        // a switch: a pill with a knob, accent when on
        private static bool Switch(Rect r, bool on)
        {
            if (Event.current.type == EventType.Repaint)
            {
                Color previous = GUI.color;
                if (!GUI.enabled)
                    GUI.color = new Color(1f, 1f, 1f, 0.4f);
                GUI.DrawTexture(r, on ? Styles.TrackOn : Styles.TrackOff);
                float k = r.height - 6f;
                GUI.DrawTexture(new Rect(on ? r.xMax - k - 3f : r.x + 3f, r.y + 3f, k, k), Styles.Knob);
                GUI.color = previous;
            }
            return GUI.Button(r, GUIContent.none, GUIStyle.none) ? !on : on;
        }

        private void DrawTooltip(string text)
        {
            Vector2 mouse = Event.current.mousePosition;
            var content = new GUIContent(text);
            float width = Mathf.Min(380f, Styles.TooltipText.CalcSize(content).x + 24f);
            float height = Styles.TooltipText.CalcHeight(content, width - 24f) + 18f;
            float sw = Screen.width / _scale, sh = Screen.height / _scale;
            var r = new Rect(Mathf.Min(mouse.x + 16f, sw - width - 8f), Mathf.Min(mouse.y + 20f, sh - height - 8f), width, height);
            GUI.Box(r, GUIContent.none, Styles.TooltipBox);
            GUI.Label(new Rect(r.x + 12f, r.y + 9f, r.width - 24f, r.height - 18f), content, Styles.TooltipText);
        }

        // ---- the skin: colours as tokens, textures drawn here once

        internal static class Styles
        {
            internal static GUIStyle Window, Title, Dim, DimRight, Placeholder, Search, Tab, TabOn, Card, Section, FeatureName, Tip, Warn,
                                     SettingName, DebugName, Value, ValueCentered, Slider, Thumb, Segment, Button, IconButton, ScrollBar,
                                     TooltipBox, TooltipText;
            internal static Texture2D TrackOn, TrackOff, Knob;
            private static bool _ready;

            private static readonly Color Bg = new Color(0.055f, 0.071f, 0.125f, 0.95f);
            private static readonly Color Panel = new Color(0.105f, 0.13f, 0.215f, 0.92f);
            private static readonly Color Line = new Color(0.58f, 0.64f, 0.84f, 0.16f);
            private static readonly Color Text = new Color(0.90f, 0.92f, 0.97f, 1f);
            private static readonly Color TextDim = new Color(0.62f, 0.67f, 0.80f, 1f);
            private static readonly Color TextFaint = new Color(0.44f, 0.48f, 0.60f, 1f);
            private static readonly Color Accent = new Color(0.22f, 0.74f, 0.97f, 1f);
            private static readonly Color AccentSoft = new Color(0.22f, 0.74f, 0.97f, 0.16f);
            private static readonly Color WarnColour = new Color(0.98f, 0.75f, 0.14f, 1f);

            internal static void Ensure()
            {
                if (_ready && TrackOn != null)
                    return;
                _ready = true;
                Font font = GUI.skin.font;
                Window = Box(Rounded(64, 64, 16f, Bg, Line), 16, 0);
                Window.padding = new RectOffset(0, 0, 0, 0);
                Title = Label(17, Text, FontStyle.Bold);
                Dim = Label(12, TextDim, FontStyle.Normal);
                DimRight = Label(12, TextFaint, FontStyle.Normal);
                DimRight.alignment = TextAnchor.MiddleRight;
                Placeholder = Label(13, TextFaint, FontStyle.Normal);
                Search = Box(Rounded(32, 32, 8f, new Color(0.04f, 0.055f, 0.10f, 0.9f), new Color(0.58f, 0.64f, 0.84f, 0.28f)), 8, 13);
                Search.normal.textColor = Search.focused.textColor = Search.hover.textColor = Text;
                Search.focused.background = Rounded(32, 32, 8f, new Color(0.04f, 0.055f, 0.10f, 0.95f), Accent);
                Search.padding = new RectOffset(12, 12, 6, 6);
                Search.alignment = TextAnchor.MiddleLeft;
                Tab = Box(null, 0, 13);
                Tab.normal.textColor = TextDim;
                Tab.hover.background = Rounded(32, 32, 9f, AccentSoft, Color.clear);
                Tab.hover.textColor = Text;
                Tab.alignment = TextAnchor.MiddleLeft;
                Tab.padding = new RectOffset(14, 8, 0, 0);
                TabOn = new GUIStyle(Tab) { fontStyle = FontStyle.Bold };
                TabOn.normal.background = TabOn.hover.background = Rounded(32, 32, 9f, AccentSoft, Color.clear);
                TabOn.normal.textColor = TabOn.hover.textColor = Accent;
                TabOn.border = Tab.border = new RectOffset(9, 9, 9, 9);
                Card = Box(Rounded(48, 48, 12f, Panel, Line), 12, 13);
                Card.padding = new RectOffset(16, 12, 12, 12);
                Card.margin = new RectOffset(4, 4, 0, 0);
                Section = Label(12, TextFaint, FontStyle.Bold);
                Section.margin = new RectOffset(8, 0, 6, 4);
                FeatureName = Label(15, Text, FontStyle.Bold);
                FeatureName.wordWrap = true; // a long name wraps instead of widening the column
                Tip = Label(12, TextDim, FontStyle.Normal);
                Tip.wordWrap = true;
                Warn = Label(12, WarnColour, FontStyle.Normal);
                Warn.wordWrap = true;
                SettingName = Label(13, Text, FontStyle.Normal);
                SettingName.alignment = TextAnchor.MiddleLeft;
                SettingName.fixedHeight = 24f;
                DebugName = new GUIStyle(SettingName) { fontSize = 11, wordWrap = true, fixedHeight = 0f };
                DebugName.normal.textColor = TextDim;
                Value = Label(12, Text, FontStyle.Normal);
                Value.alignment = TextAnchor.MiddleRight;
                Value.fixedHeight = 24f;
                ValueCentered = new GUIStyle(Value) { alignment = TextAnchor.MiddleCenter };
                Slider = new GUIStyle(GUI.skin.horizontalSlider);
                Slider.normal.background = Slider.hover.background = Slider.active.background = Slider.focused.background = Track(64, 14, 2f, new Color(0.58f, 0.64f, 0.84f, 0.38f));
                Slider.border = new RectOffset(7, 7, 0, 0);
                Slider.fixedHeight = 14f;
                Slider.margin = new RectOffset(8, 8, 6, 4);
                Slider.padding = new RectOffset(0, 0, 0, 0);
                Thumb = new GUIStyle(GUI.skin.horizontalSliderThumb);
                Thumb.normal.background = Circle(28, Accent);
                Thumb.hover.background = Thumb.active.background = Thumb.focused.background = Circle(28, Color.Lerp(Accent, Color.white, 0.25f));
                Thumb.fixedWidth = Thumb.fixedHeight = 14f;
                Thumb.border = new RectOffset(0, 0, 0, 0);
                Thumb.padding = new RectOffset(0, 0, 0, 0);
                Thumb.margin = new RectOffset(0, 0, 0, 0);
                Thumb.overflow = new RectOffset(0, 0, 0, 0);
                Segment = Box(Rounded(32, 32, 7f, new Color(0.04f, 0.055f, 0.10f, 0.7f), Line), 7, 12);
                Segment.normal.textColor = TextDim;
                Segment.hover.textColor = Text;
                Segment.onNormal.background = Segment.onHover.background = Segment.onActive.background = Rounded(32, 32, 7f, Accent, Color.clear);
                Segment.onNormal.textColor = Segment.onHover.textColor = new Color(0.02f, 0.07f, 0.12f, 1f);
                Segment.alignment = TextAnchor.MiddleCenter;
                Segment.fixedHeight = 24f;
                Segment.margin = new RectOffset(2, 2, 2, 2);
                Button = Box(Rounded(32, 32, 9f, new Color(0.13f, 0.17f, 0.28f, 0.95f), new Color(0.58f, 0.64f, 0.84f, 0.3f)), 9, 13);
                Button.hover.background = Rounded(32, 32, 9f, new Color(0.15f, 0.20f, 0.33f, 0.95f), Accent);
                Button.normal.textColor = Button.hover.textColor = Text;
                Button.alignment = TextAnchor.MiddleCenter;
                IconButton = Box(null, 0, 15);
                IconButton.normal.textColor = TextDim;
                IconButton.hover.textColor = Accent;
                IconButton.alignment = TextAnchor.MiddleCenter;
                // the scroll bar stays the skin's own (its thumb is looked up in the skin by name: changing it would change every
                // other plugin's IMGUI too)
                ScrollBar = GUI.skin.verticalScrollbar;
                TooltipBox = Box(Rounded(32, 32, 9f, new Color(0.03f, 0.04f, 0.08f, 0.97f), Line), 9, 12);
                TooltipText = Label(12, Text, FontStyle.Normal);
                TooltipText.wordWrap = true;
                TrackOn = Rounded(88, 48, 24f, Accent, Color.clear);
                TrackOff = Rounded(88, 48, 24f, new Color(0.58f, 0.64f, 0.84f, 0.30f), Color.clear);
                Knob = Circle(40, new Color(0.97f, 0.98f, 1f, 1f));
                if (font != null)
                    foreach (GUIStyle s in new[] { Title, Dim, DimRight, Placeholder, Search, Tab, TabOn, Section, FeatureName, Tip, Warn, SettingName, DebugName, Value, ValueCentered, Segment, Button, IconButton, TooltipText })
                        s.font = font;
            }

            private static GUIStyle Label(int size, Color colour, FontStyle style)
            {
                var s = new GUIStyle(GUI.skin.label) { fontSize = size, fontStyle = style, wordWrap = false, richText = false };
                s.normal.textColor = s.hover.textColor = colour;
                s.padding = new RectOffset(0, 0, 1, 1);
                return s;
            }

            private static GUIStyle Box(Texture2D background, int border, int fontSize)
            {
                var s = new GUIStyle(GUI.skin.box) { fontSize = fontSize, wordWrap = false };
                s.normal.background = s.hover.background = s.active.background = s.focused.background = background;
                s.onNormal.background = s.onHover.background = s.onActive.background = s.onFocused.background = background;
                s.border = new RectOffset(border, border, border, border);
                return s;
            }

            // a rounded rectangle, antialiased, with a one-pixel border (9-sliced by the style's border)
            private static Texture2D Rounded(int w, int h, float radius, Color fill, Color border)
            {
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear, hideFlags = HideFlags.HideAndDontSave };
                var pixels = new Color[w * h];
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        float px = x + 0.5f, py = y + 0.5f;
                        float dx = Mathf.Max(radius - px, px - (w - radius), 0f), dy = Mathf.Max(radius - py, py - (h - radius), 0f);
                        float d = Mathf.Sqrt(dx * dx + dy * dy) - radius; // < 0 inside the corner circle; corners only
                        if (dx <= 0f && dy <= 0f)
                            d = -Mathf.Min(Mathf.Min(px, w - px), Mathf.Min(py, h - py));
                        float inside = Mathf.Clamp01(0.5f - d);
                        float edge = Mathf.Clamp01(1f - Mathf.Abs(d + 0.75f));
                        Color c = Color.Lerp(fill, border, border.a > 0f ? edge : 0f);
                        c.a = Mathf.Max(fill.a, border.a * edge) * inside;
                        pixels[y * w + x] = c;
                    }
                t.SetPixels(pixels);
                t.Apply(false, true);
                return t;
            }

            // a slider's track: a thin line across the middle of a taller texture
            private static Texture2D Track(int w, int h, float half, Color colour)
            {
                var t = new Texture2D(w, h, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, hideFlags = HideFlags.HideAndDontSave };
                var pixels = new Color[w * h];
                float mid = h * 0.5f;
                for (int y = 0; y < h; y++)
                    for (int x = 0; x < w; x++)
                    {
                        float a = Mathf.Clamp01(half + 0.5f - Mathf.Abs(y + 0.5f - mid));
                        float ends = Mathf.Clamp01(Mathf.Min(x + 0.5f, w - x - 0.5f) - 0.5f);
                        Color c = colour;
                        c.a *= a * Mathf.Clamp01(ends + 0.5f);
                        pixels[y * w + x] = c;
                    }
                t.SetPixels(pixels);
                t.Apply(false, true);
                return t;
            }

            private static Texture2D Circle(int size, Color colour)
            {
                return Rounded(size, size, size * 0.5f, colour, Color.clear);
            }
        }
    }
}
