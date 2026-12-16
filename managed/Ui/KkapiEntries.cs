// KKS RT Bridge, release prep (2026-11-10: entries through KKSAPI plus a single-key hotkey): the settings panel's entries in the maker
// (a sidebar switch next to the maker's own: blinking, mouth...) and the studio (a button in the left toolbar), kept in step
// with the panel both ways; the cards' own data (CardData: a card's rule pack, its constitution) and the panel's 角色卡 tab.
// KKSAPI (marco.kkapi) is a soft dependency: nothing here is touched unless it is loaded (RtBridgePlugin.HookKkapi), so the
// plugin loads without it and only these are missing.

using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using KKAPI.Chara;
using KKAPI.Maker;
using KKAPI.Maker.UI;
using KKAPI.Maker.UI.Sidebar;
using KKAPI.Studio;
using KKAPI.Studio.UI;
using KKAPI.Utilities;
using UnityEngine;

namespace KKSRTBridge.Ui
{
    internal static class KkapiEntries
    {
        internal const string Guid = "marco.kkapi";

        private static ControlPanel _panel;
        private static BaseEditableGuiEntry<bool> _sidebar, _toolbar;
        private static bool _sidebarSeen, _toolbarSeen;
        private static ManualLogSource _log;
        private static Action<ChaControl, float?> _setOwnConstitution;
        private static Func<ChaControl, float> _constitutionNow;
        // a rule pack picked in the file dialog, for one character's card (taken on the main thread: the dialog answers on its own)
        private static readonly object PendingLock = new object();
        private static CardData _pendingFor;
        private static string _pendingPath;

        /// <summary>Hooks the entries and the cards' data; returns the per-frame sync for the plugin's Update.</summary>
        internal static Action Init(BaseUnityPlugin owner, ControlPanel panel, ManualLogSource log, Func<ChaControl, float?> ownConstitution,
                                    Action<ChaControl, float?> cardConstitution, Action<ChaControl, float?> setOwnConstitution,
                                    Func<ChaControl, float> constitutionNow)
        {
            _panel = panel;
            _log = log;
            _setOwnConstitution = setOwnConstitution;
            _constitutionNow = constitutionNow;
            CardData.Log = log;
            CardData.OwnConstitution = ownConstitution;
            CardData.SetConstitution = cardConstitution;
            try
            {
                CharacterApi.RegisterExtraBehaviour<CardData>(CardData.Id);
                panel.CardSection = DrawCards;
            }
            catch (Exception ex)
            {
                log.LogWarning("Card data: not registered with KKSAPI: " + ex.Message);
            }
            MakerAPI.MakerBaseLoaded += (sender, e) =>
            {
                try
                {
                    _sidebar = MakerAPI.AddSidebarControl(new SidebarToggle("光追设置（F7）", panel.Open, owner));
                    _sidebarSeen = panel.Open;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Settings panel: no maker sidebar entry: " + ex.Message);
                }
            };
            MakerAPI.MakerExiting += (sender, e) => _sidebar = null;
            if (StudioAPI.InsideStudio)
            {
                try
                {
                    _toolbar = CustomToolbarButtons.AddLeftToolbarToggle(Icon(), panel.Open, on => panel.SetOpen(on));
                    _toolbarSeen = panel.Open;
                }
                catch (Exception ex)
                {
                    log.LogWarning("Settings panel: no studio toolbar entry: " + ex.Message);
                }
            }
            return Sync;
        }

        // the entries follow the panel (closed by its key or its ✕) and the panel follows the sidebar switch; a picked pack goes in
        private static void Sync()
        {
            Follow(ref _sidebar, ref _sidebarSeen);
            Follow(ref _toolbar, ref _toolbarSeen);
            CardData data;
            string path;
            lock (PendingLock)
            {
                data = _pendingFor;
                path = _pendingPath;
                _pendingFor = null;
                _pendingPath = null;
            }
            if (data != null && path != null)
                Import(data, path);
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
            bool value = entry.Value;
            if (value != seen)
            {
                seen = value;
                _panel.SetOpen(value);
            }
            else if (_panel.Open != value)
            {
                entry.SetValue(_panel.Open, false);
                seen = _panel.Open;
            }
        }

        private static void Import(CardData data, string path)
        {
            try
            {
                if (data == null)
                    return;
                string text = File.ReadAllText(path);
                string name = Path.GetFileName(path);
                if (CardData.Scoped(text, name, data.Key, out string problem) == null)
                {
                    data.Problem = name + "：" + problem;
                    return;
                }
                data.SetRules(text, name);
                _log.LogInfo("Card data: " + name + " put into the card (saved with it next time the card is saved)");
            }
            catch (Exception e)
            {
                data.Problem = e.Message;
            }
        }

        // ---- the panel's 角色卡 tab: each character's card data (the maker: the one being made)

        private static void DrawCards()
        {
            var characters = new List<ChaControl>();
            if (MakerAPI.InsideMaker)
            {
                ChaControl made = MakerAPI.GetCharacterControl();
                if (made != null)
                    characters.Add(made);
            }
            else
                characters.AddRange(UnityEngine.Object.FindObjectsOfType<ChaControl>());
            GUILayout.Label("卡里可以带一个只作用于这张卡的规则包（让扣子算金属、外套算皮革……，见 docs/materials/卡片和衣服作者.md），" +
                            "以及皮肤的体质。改动在保存角色卡时写进卡里。", ControlPanel.Styles.Tip);
            GUILayout.Space(6f);
            if (characters.Count == 0)
                GUILayout.Label("场景里没有角色", ControlPanel.Styles.Dim);
            foreach (ChaControl character in characters)
            {
                CardData data = character.GetComponent<CardData>();
                if (data == null)
                    continue;
                GUILayout.BeginVertical(ControlPanel.Styles.Card);
                string name;
                try { name = character.fileParam.fullname; }
                catch (Exception) { name = character.name; }
                GUILayout.Label(name, ControlPanel.Styles.FeatureName);
                GUILayout.Label("卡的键 " + data.Key, ControlPanel.Styles.Dim);
                GUILayout.Space(4f);
                GUILayout.Label(data.Rules != null ? "卡内规则包：" + (string.IsNullOrEmpty(data.RulesName) ? "（无名）" : data.RulesName) +
                                                    "，" + data.Rules.Length + " 字" : "没有卡内规则包", ControlPanel.Styles.Tip);
                if (!string.IsNullOrEmpty(data.Problem))
                    GUILayout.Label(data.Problem, ControlPanel.Styles.Warn);
                GUILayout.BeginHorizontal();
                if (GUILayout.Button("导入规则包…", ControlPanel.Styles.Button, GUILayout.Width(120f), GUILayout.Height(28f)))
                {
                    CardData target = data;
                    OpenFileDialog.Show(paths =>
                    {
                        if (paths == null || paths.Length == 0)
                            return;
                        lock (PendingLock)
                        {
                            _pendingFor = target;
                            _pendingPath = paths[0];
                        }
                    }, "选一个规则包放进这张卡", Path.Combine(Paths.ConfigPath, "kks.rtbridge.materials"),
                    "规则包 (*.yaml;*.yml;*.json)|*.yaml;*.yml;*.json", ".yaml");
                }
                if (data.Rules != null && GUILayout.Button("移除", ControlPanel.Styles.Button, GUILayout.Width(72f), GUILayout.Height(28f)))
                    data.SetRules(null, null);
                GUILayout.FlexibleSpace();
                GUILayout.EndHorizontal();
                GUILayout.Space(6f);
                GUILayout.BeginHorizontal();
                float now = 0f;
                try { now = _constitutionNow(character); }
                catch (Exception) { }
                GUILayout.Label(new GUIContent("体质（静脉）", "-1 偏胖（静脉深、淡）… +1 偏瘦健壮（浅、明显）；“自动”按卡面估算"),
                                ControlPanel.Styles.SettingName, GUILayout.Width(110f));
                float moved = GUILayout.HorizontalSlider(now, -1f, 1f, ControlPanel.Styles.Slider, ControlPanel.Styles.Thumb,
                                                         GUILayout.ExpandWidth(true), GUILayout.Height(20f));
                GUILayout.Label(now.ToString("0.00"), ControlPanel.Styles.Value, GUILayout.Width(44f));
                if (GUILayout.Button("自动", ControlPanel.Styles.Button, GUILayout.Width(52f), GUILayout.Height(24f)))
                {
                    _setOwnConstitution(character, null);
                    data.Constitution = null;
                    CardData.SetConstitution?.Invoke(character, null);
                }
                GUILayout.EndHorizontal();
                if (Mathf.Abs(moved - now) > 1e-4f)
                    _setOwnConstitution(character, Mathf.Round(moved * 100f) / 100f);
                GUILayout.EndVertical();
                GUILayout.Space(8f);
            }
        }

        // the toolbar's icon: a small crystal, as the badge (32 x 32, drawn here)
        private static Texture2D Icon()
        {
            const int size = 32;
            var t = new Texture2D(size, size, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
            var accent = new Color(0.22f, 0.74f, 0.97f, 1f);
            var light = new Color(0.75f, 0.93f, 1f, 1f);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    float u = (x + 0.5f) / size * 2f - 1f, v = (y + 0.5f) / size * 2f - 1f;
                    // a diamond, taller than wide, its left half lit
                    float d = Mathf.Abs(u) / 0.62f + Mathf.Abs(v) / 0.9f;
                    float inside = Mathf.Clamp01((1f - d) * size * 0.35f);
                    Color c = Color.Lerp(accent, light, u < 0f ? 0.55f : 0f);
                    c = Color.Lerp(c, Color.white, Mathf.Clamp01(1f - Mathf.Abs(u) * 18f) * 0.35f); // the ridge
                    c.a = inside;
                    t.SetPixel(x, y, c);
                }
            t.Apply(false, true);
            return t;
        }
    }
}
