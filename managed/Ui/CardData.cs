// KKS RT Bridge, release prep (2026-11-10, docs/release/发布计划.md §5: "角色卡级别的设定存进卡的扩展数据"): what the bridge
// keeps in a character card (ExtensibleSaveFormat, through KKSAPI's character controller), so it goes wherever the card goes:
//   - the card's own rule pack (YAML or JSON, as written for docs/materials): registered as a scoped pack of its own (rules/1.2:
//     its pack section replaced: id card.<key>, scope { card: <key> }), so its rules reach only this card's materials - a
//     card author ships "these buttons are metal, this coat is leather" inside the card, nothing to install;
//   - the skin's constitution set by hand for this character (the veins' depth: SkinScattering), which the bridge otherwise
//     keeps per machine (kks.rtbridge.skin-characters.txt, still read).
// The key is the card's seed as the skin keys it (MaterialHooks.CardKeyOf). KKSAPI types only: touched with KKSAPI loaded.

using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Logging;
using ExtensibleSaveFormat;
using KKAPI;
using KKAPI.Chara;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials;

namespace KKSRTBridge.Ui
{
    internal sealed class CardData : CharaCustomFunctionController
    {
        internal const string Id = "kks.rtbridge.card";
        internal static ManualLogSource Log;
        internal static Func<ChaControl, float?> OwnConstitution;    // SkinScattering: set by hand for this character, or null
        internal static Action<ChaControl, float?> SetConstitution;  // SkinScattering: the card's own (null: as before)
        private static readonly Dictionary<string, int> Holders = new Dictionary<string, int>(); // characters holding a key's pack

        internal string Rules, RulesName;
        internal float? Constitution;
        internal string Problem;
        private string _registered;

        protected override void OnReload(KKAPI.GameMode currentGameMode, bool maintainState)
        {
            if (maintainState)
                return;
            Rules = RulesName = Problem = null;
            Constitution = null;
            SkinBodyMask.CardSeed.Remove(ChaControl);
            PluginData data = GetExtendedData();
            if (data?.data != null)
            {
                if (data.data.TryGetValue("seed", out object seed) && seed != null)
                    try { SkinBodyMask.CardSeed[ChaControl] = Convert.ToInt32(seed, CultureInfo.InvariantCulture); }
                    catch (Exception) { }
                if (data.data.TryGetValue("rules", out object rules))
                    Rules = rules as string;
                if (data.data.TryGetValue("rulesName", out object name))
                    RulesName = name as string;
                if (data.data.TryGetValue("constitution", out object c) && c != null)
                    try { Constitution = Convert.ToSingle(c, CultureInfo.InvariantCulture); }
                    catch (Exception) { }
            }
            Apply();
        }

        protected override void OnCardBeingSaved(KKAPI.GameMode currentGameMode)
        {
            try
            {
                Constitution = OwnConstitution?.Invoke(ChaControl);
            }
            catch (Exception)
            {
                // the skin not running: the card keeps what it had
            }
            // the seed is pinned only for a card that keeps something of ours (its rules, its constitution, its seed already)
            bool pinned = SkinBodyMask.CardSeed.ContainsKey(ChaControl);
            if (string.IsNullOrEmpty(Rules) && !Constitution.HasValue && !pinned)
            {
                SetExtendedData(null);
                return;
            }
            var data = new PluginData { version = 1 };
            data.data["seed"] = SkinBodyMask.SeedOf(ChaControl); // pinned from now on: the card's key, veins and constitution survive a rename
            if (!string.IsNullOrEmpty(Rules))
            {
                data.data["rules"] = Rules;
                data.data["rulesName"] = RulesName ?? "";
            }
            if (Constitution.HasValue)
                data.data["constitution"] = Constitution.Value;
            SetExtendedData(data);
        }

        protected override void OnDestroy()
        {
            Unregister();
            SkinBodyMask.CardSeed.Remove(ChaControl);
            base.OnDestroy();
        }

        /// <summary>The card's own rule pack (null: none); saved with the card next time it is saved.</summary>
        internal void SetRules(string text, string name)
        {
            Rules = string.IsNullOrEmpty(text) ? null : text;
            RulesName = Rules != null ? name : null;
            Apply();
        }

        internal string Key => MaterialHooks.CardKeyOf(ChaControl);

        private void Apply()
        {
            Problem = null;
            try
            {
                if (Constitution.HasValue)
                    SetConstitution?.Invoke(ChaControl, Constitution);
            }
            catch (Exception e)
            {
                Log?.LogWarning("Card data: the constitution of " + Who() + ": " + e.Message);
            }
            Unregister();
            if (string.IsNullOrEmpty(Rules))
                return;
            string key = Key;
            string json = Scoped(Rules, RulesName, key, out string problem);
            if (json == null)
            {
                Problem = problem;
                Log?.LogWarning("Card data: the rule pack in " + Who() + " could not be read: " + problem);
                return;
            }
            MaterialSystem.RegisterRulePack(Origin(key), "card " + key + (string.IsNullOrEmpty(RulesName) ? "" : " " + RulesName), json, "json");
            _registered = key;
            Holders[key] = (Holders.TryGetValue(key, out int held) ? held : 0) + 1;
            Log?.LogInfo("Card data: " + Who() + " brings its own rule pack" + (string.IsNullOrEmpty(RulesName) ? "" : " (" + RulesName + ")") +
                         ", scoped to card " + key);
        }

        private void Unregister()
        {
            if (_registered == null)
                return;
            if (Holders.TryGetValue(_registered, out int held) && held > 1)
                Holders[_registered] = held - 1;
            else
            {
                Holders.Remove(_registered);
                MaterialSystem.RemoveRulePacks(Origin(_registered));
            }
            _registered = null;
        }

        private string Who()
        {
            try { return "'" + ChaControl.fileParam.fullname + "'"; }
            catch (Exception) { return "a character"; }
        }

        private static string Origin(string key) => "kks.rtbridge.card/" + key;

        /// <summary>The card's pack as a scoped pack of its own (JSON): its pack section replaced by one with the card's id and
        /// scope { card: key }, format rules/1.2, no includes (a card has no files). null and the problem when it cannot be read.</summary>
        internal static string Scoped(string text, string name, string key, out string problem)
        {
            problem = null;
            try
            {
                string format = text.TrimStart().StartsWith("{", StringComparison.Ordinal) ? "json" : "yaml";
                DataNode root = DataFile.Parse(text, string.IsNullOrEmpty(name) ? "card" : name, format);
                if (root.Kind != DataKind.Map)
                {
                    problem = "not a rule file (a map at the top)";
                    return null;
                }
                var scoped = DataNode.NewMap();
                scoped.Put("kksrt", DataNode.String("rules/1.2"));
                var pack = DataNode.NewMap();
                pack.Put("id", DataNode.String("card." + key));
                pack.Put("name", DataNode.String("角色卡 " + key + (string.IsNullOrEmpty(name) ? "" : " · " + name)));
                var scope = DataNode.NewMap();
                scope.Put("card", DataNode.String(key));
                pack.Put("scope", scope);
                scoped.Put("pack", pack);
                foreach (KeyValuePair<string, DataNode> entry in root.Entries)
                    if (entry.Key != "kksrt" && entry.Key != "pack" && entry.Key != "include")
                        scoped.Put(entry.Key, entry.Value);
                return scoped.ToJson(false);
            }
            catch (Exception e)
            {
                problem = e.Message;
                return null;
            }
        }
    }
}
