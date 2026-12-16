// KKS RT Bridge, 2026-11-12 (creator tools): what the creator panel changed, per material, kept as rules. Every change is a rule
// of a pack of the bridge's own (creator.edits), registered with the material system the way any plugin registers one
// (MaterialSystem.RegisterRulePack): the rule set is rebuilt and the materials get the new values through the same path a rule
// pack's take (MaterialHooks.Reapply; baseColor / emissiveStrength: ExtraParams). The values go in the force layer, the
// player's own overrides (docs/materials/写规则.md §3), in a group of their own (select: all, order 55: after the class
// rules, before the class's surface defaults, so a changed class also gets that class's surface).
//
// Kept between sessions in <game>\UserData\kks_rt\creator\creator-edits.json ([Creator] Keep edits between sessions); exported
// as a rule pack file (the same YAML) next to it, to put into BepInEx\config\kks.rtbridge.materials or a mod's kksrt-rules.
// Changes made through the bot's test setting are never saved.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge.Creator
{
    internal sealed class MaterialEdit
    {
        internal string Kind = "", Material = "", Card, Owner = "";
        internal double? Roughness, Metallic, Strength;
        internal double[] Colour; // linear RGBA
        internal string Class;
        internal bool Transient;
        internal bool Scene; // made in the studio: kept in the scene file (saved and loaded with it), not in the global file

        internal string Key => KeyOf(Kind, Material, Card);
        internal static string KeyOf(string kind, string material, string card) => kind + "|" + material + "|" + (card ?? "*");
        internal bool Empty => !Roughness.HasValue && !Metallic.HasValue && !Strength.HasValue && Colour == null && Class == null;

        internal string Label => Material + (Kind == "character" ? (Card != null ? "（" + (Owner.Length > 0 ? Owner : Card) + " 的）" : "（所有人物）") : "（场景物体）");

        internal string Summary()
        {
            var parts = new List<string>();
            if (Class != null)
                parts.Add("类别 " + PartFacts.ClassZh(Class));
            if (Roughness.HasValue)
                parts.Add("光滑度 " + (1.0 - Roughness.Value).ToString("0.00", CultureInfo.InvariantCulture));
            if (Metallic.HasValue)
                parts.Add("金属度 " + Metallic.Value.ToString("0.00", CultureInfo.InvariantCulture));
            if (Colour != null)
            {
                Color c = new Color((float)Colour[0], (float)Colour[1], (float)Colour[2]).gamma;
                parts.Add("颜色 #" + ColorUtility.ToHtmlStringRGB(c));
            }
            if (Strength.HasValue)
                parts.Add("自发光 ×" + Strength.Value.ToString("0.##", CultureInfo.InvariantCulture));
            return string.Join(" · ", parts.ToArray());
        }
    }

    internal sealed class CreatorEdits
    {
        internal const string Origin = "kks.rtbridge.creator", PackName = "creator-edits.yaml", PackId = "creator.edits", Group = "creator-edits";
        private readonly ManualLogSource _log;
        private readonly List<MaterialEdit> _edits = new List<MaterialEdit>();
        private readonly Func<bool> _keep;
        private bool _dirty;
        private float _changedAt;
        internal string LastText = "";
        internal string Folder => Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), Path.Combine("kks_rt", "creator"));
        private string StateFile => Path.Combine(Folder, "creator-edits.json");

        internal CreatorEdits(ManualLogSource log, Func<bool> keep)
        {
            _log = log;
            _keep = keep;
        }

        internal IList<MaterialEdit> All => _edits;
        internal bool Dirty => _dirty;
        internal float ChangedAt => _changedAt;

        // a global edit and a studio scene's edit of the same material are two edits (the scene's rules come after: they win)
        internal MaterialEdit Find(string kind, string material, string card, bool scene = false)
        {
            string key = MaterialEdit.KeyOf(kind, material, card);
            foreach (MaterialEdit e in _edits)
                if (e.Key == key && e.Scene == scene)
                    return e;
            return null;
        }

        internal MaterialEdit Get(string kind, string material, string card, string owner, bool transient, bool scene = false)
        {
            MaterialEdit e = Find(kind, material, card, scene);
            if (e == null)
            {
                e = new MaterialEdit { Kind = kind, Material = material, Card = card, Owner = owner ?? "", Transient = transient, Scene = scene };
                _edits.Add(e);
            }
            else if (!transient)
                e.Transient = false; // touched by hand: kept
            return e;
        }

        internal void Changed()
        {
            _dirty = true;
            _changedAt = Time.unscaledTime;
        }

        internal void Remove(MaterialEdit e)
        {
            if (e != null && _edits.Remove(e))
                Changed();
        }

        internal void Clear()
        {
            if (_edits.Count == 0)
                return;
            _edits.Clear();
            Changed();
        }

        /// <summary>The edits as rules, registered with the material system (the rule set is rebuilt next frame), and saved.</summary>
        internal void Flush()
        {
            _dirty = false;
            _edits.RemoveAll(e => e.Empty);
            if (_edits.Count == 0)
            {
                LastText = "";
                MaterialSystem.RemoveRulePacks(Origin);
            }
            else
            {
                LastText = Yaml(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                MaterialSystem.RegisterRulePack(Origin, PackName, LastText, "yaml");
            }
            _log.LogInfo("Creator: " + _edits.Count + " material edits as rules (" + PackId + ")" + (_edits.Count > 0 ? ": " + Describe() : ""));
            Save();
        }

        internal string Describe()
        {
            var sb = new StringBuilder();
            foreach (MaterialEdit e in _edits)
                sb.Append(sb.Length > 0 ? "; " : "").Append(e.Kind).Append(" '").Append(e.Material).Append("'").Append(e.Card != null ? " card " + e.Card : "")
                  .Append(": ").Append(Line(e));
            return sb.ToString();
        }

        private static string Line(MaterialEdit e)
        {
            var parts = new List<string>();
            foreach (KeyValuePair<string, string> w in Writes(e))
                parts.Add(w.Key + " " + w.Value);
            return string.Join(", ", parts.ToArray());
        }

        // ---- the rule pack

        private static string Num(double v) => Math.Round(v, 4).ToString("0.####", CultureInfo.InvariantCulture);

        private static List<KeyValuePair<string, string>> Writes(MaterialEdit e)
        {
            var w = new List<KeyValuePair<string, string>>();
            if (e.Class != null)
                w.Add(new KeyValuePair<string, string>(Params.Class, RuleSnippet.Quote(e.Class)));
            if (e.Roughness.HasValue)
            {
                w.Add(new KeyValuePair<string, string>(Params.Roughness, Num(Clamp01(e.Roughness.Value))));
                // characters: the picture takes the material's own roughness instead of its class's (the rays always did)
                if (e.Kind == "character")
                    w.Add(new KeyValuePair<string, string>(Params.SurfaceForShading, "true"));
            }
            if (e.Metallic.HasValue)
                w.Add(new KeyValuePair<string, string>(Params.Metallic, Num(Clamp01(e.Metallic.Value))));
            if (e.Colour != null)
                w.Add(new KeyValuePair<string, string>(Params.BaseColor, "[" + Num(Clamp01(e.Colour[0])) + ", " + Num(Clamp01(e.Colour[1])) + ", " +
                                                                         Num(Clamp01(e.Colour[2])) + ", " + Num(e.Colour.Length > 3 ? Clamp01(e.Colour[3]) : 1.0) + "]"));
            if (e.Strength.HasValue)
                w.Add(new KeyValuePair<string, string>(Params.EmissiveStrength, Num(Math.Max(0.0, e.Strength.Value))));
            return w;
        }

        private static double Clamp01(double v) => v < 0.0 ? 0.0 : v > 1.0 ? 1.0 : v;

        // the material's own name and nothing else, with however many " (Instance)" / "(Clone)" Unity put after it
        internal static string NamePattern(string name) =>
            "^" + System.Text.RegularExpressions.Regex.Escape(name ?? "") + @"( \(Instance\)| ?\(Clone\))*$";

        internal static string RuleId(MaterialEdit e) =>
            "creator." + (e.Scene ? "scene." : "") + RuleSnippet.RuleId(e.Kind + " " + e.Material + " " + (e.Card ?? "")).Substring(3);

        internal string Yaml(string stamp) => Yaml(stamp, null);

        internal string Yaml(string stamp, Func<MaterialEdit, bool> which)
        {
            var sb = new StringBuilder();
            sb.Append("# KKS RT Bridge 创作者工具的修改（").Append(stamp).Append("）：每个材质一条规则，写在 force 层（盖过规则包和材质自己的值）。\n");
            sb.Append("# 拿去复用：存成 .yaml 放进 BepInEx\\config\\kks.rtbridge.materials\\（自己用）或 mod 的 kksrt-rules\\（发给别人时把 force: 改成 set:）。\n");
            sb.Append("# 人物材质带 card: 的只对那张卡；去掉 card: 那一项就对所有用这个材质名的人物。\n");
            sb.Append("kksrt: rules/1\n");
            sb.Append("pack:\n");
            sb.Append("  id: ").Append(PackId).Append('\n');
            sb.Append("  name: 创作者工具的修改\n");
            sb.Append("  version: 1.0.0\n");
            sb.Append("groups:\n");
            sb.Append("  - id: ").Append(Group).Append('\n');
            sb.Append("    applies: any\n");
            sb.Append("    select: all\n");
            sb.Append("    order: 55\n");
            sb.Append("    rules:\n");
            // the global edits first, a studio scene's after them: in a select: all group the later rule wins a parameter
            var ordered = _edits.FindAll(e => !e.Scene);
            ordered.AddRange(_edits.FindAll(e => e.Scene));
            foreach (MaterialEdit e in ordered)
            {
                if (e.Empty || (which != null && !which(e)))
                    continue;
                sb.Append("      - id: ").Append(RuleId(e)).Append('\n');
                sb.Append("        label: ").Append(RuleSnippet.Quote(e.Label)).Append('\n');
                sb.Append("        when: { kind: ").Append(e.Kind).Append(", material: { regex: ").Append(RuleSnippet.Quote(NamePattern(e.Material))).Append(" }");
                if (e.Card != null)
                    sb.Append(", card: { equals: ").Append(RuleSnippet.Quote(e.Card)).Append(" }");
                sb.Append(" }\n");
                sb.Append("        force:\n");
                foreach (KeyValuePair<string, string> w in Writes(e))
                    sb.Append("          ").Append(w.Key).Append(": ").Append(w.Value).Append('\n');
            }
            return sb.ToString();
        }

        /// <summary>The rule pack as a file of its own (creator-edits-export-*.yaml next to the saved edits); its path.</summary>
        internal string Export()
        {
            Directory.CreateDirectory(Folder);
            string path = Path.Combine(Folder, "creator-edits-export-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".yaml");
            File.WriteAllText(path, Yaml(DateTime.Now.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)), new UTF8Encoding(false));
            _log.LogInfo("Creator: the edits exported as a rule pack: " + path);
            return path;
        }

        // ---- kept between sessions (the global ones), and in the studio's scene files (the scene's)

        private static string ToJson(IEnumerable<MaterialEdit> edits)
        {
            var list = new List<object>();
            foreach (MaterialEdit e in edits)
            {
                if (e.Empty)
                    continue;
                var d = new Dictionary<string, object> { { "kind", e.Kind }, { "material", e.Material }, { "owner", e.Owner } };
                if (e.Card != null)
                    d["card"] = e.Card;
                if (e.Class != null)
                    d["class"] = e.Class;
                if (e.Roughness.HasValue)
                    d["roughness"] = e.Roughness.Value;
                if (e.Metallic.HasValue)
                    d["metallic"] = e.Metallic.Value;
                if (e.Strength.HasValue)
                    d["emissiveStrength"] = e.Strength.Value;
                if (e.Colour != null)
                    d["baseColor"] = new List<object>(Array.ConvertAll(e.Colour, x => (object)x));
                list.Add(d);
            }
            return list.Count == 0 ? null : Web.Json.Write(new Dictionary<string, object> { { "format", "kksrt-creator-edits/1" }, { "edits", list } });
        }

        private int FromJson(string json, bool scene)
        {
            var root = Web.Json.Read(json) as Dictionary<string, object>;
            if (root == null || !(root.TryGetValue("edits", out object o) && o is List<object> list))
                return 0;
            int n = 0;
            foreach (object item in list)
            {
                if (!(item is Dictionary<string, object> d))
                    continue;
                string kind = Text(d, "kind"), material = Text(d, "material");
                if (kind == null || material == null)
                    continue;
                MaterialEdit e = Get(kind, material, Text(d, "card"), Text(d, "owner"), false, scene);
                e.Scene = scene;
                e.Class = Text(d, "class");
                e.Roughness = Number(d, "roughness");
                e.Metallic = Number(d, "metallic");
                e.Strength = Number(d, "emissiveStrength");
                e.Colour = d.TryGetValue("baseColor", out object c) && c is List<object> cl && cl.Count >= 3
                    ? cl.ConvertAll(x => Convert.ToDouble(x, CultureInfo.InvariantCulture)).ToArray() : null;
                n++;
            }
            return n;
        }

        private void Save()
        {
            if (!_keep())
                return;
            try
            {
                string json = ToJson(_edits.FindAll(e => !e.Transient && !e.Scene));
                Directory.CreateDirectory(Folder);
                if (json == null)
                {
                    if (File.Exists(StateFile))
                        File.Delete(StateFile);
                    return;
                }
                File.WriteAllText(StateFile, json, new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                _log.LogWarning("Creator: the edits could not be saved to " + StateFile + ": " + e.Message);
            }
        }

        internal void Load()
        {
            if (!_keep() || !File.Exists(StateFile))
                return;
            try
            {
                int n = FromJson(File.ReadAllText(StateFile), false);
                _log.LogInfo("Creator: " + n + " material edits from " + StateFile);
                if (n > 0)
                    Flush();
            }
            catch (Exception e)
            {
                _log.LogWarning("Creator: the saved edits could not be read (" + StateFile + "): " + e.Message);
            }
        }

        /// <summary>The studio scene's edits for its file (null: none). Test edits too: a scene the bot saves keeps them.</summary>
        internal string SceneJson() => ToJson(_edits.FindAll(e => e.Scene));

        internal int SceneCount => _edits.FindAll(e => e.Scene && !e.Empty).Count;

        /// <summary>A studio scene loaded ("load": its edits replace the scene's), imported ("import": added) or cleared ("clear").</summary>
        internal void SceneLoaded(string what, string json)
        {
            if (what != "import")
                _edits.RemoveAll(e => e.Scene);
            int n = 0;
            if (what != "clear" && !string.IsNullOrEmpty(json))
                try
                {
                    n = FromJson(json, true);
                }
                catch (Exception e)
                {
                    _log.LogWarning("Creator: the scene's edits could not be read: " + e.Message);
                }
            _log.LogInfo("Creator: studio scene " + what + ": " + n + " material edits from the scene, " + SceneCount + " in the scene now");
            Changed();
            Flush();
        }

        // ---- into a card (the maker): the card's own rule pack carries them from then on

        /// <summary>The card's own rule pack (YAML or JSON, null: none) with the creator's rules for it merged in: the creator-edits
        /// group's rules of the same ids replaced, the card's other rules and groups kept. JSON when there was a pack before.</summary>
        internal static string MergeIntoPack(string existing, string existingName, string creatorYaml)
        {
            if (string.IsNullOrEmpty(existing))
                return creatorYaml;
            KKSRT.Sdk.Data.DataNode mine = KKSRT.Sdk.Data.DataFile.Parse(creatorYaml, PackName, "yaml");
            KKSRT.Sdk.Data.DataNode myGroup = mine["groups"].Items[0];
            string format = existing.TrimStart().StartsWith("{", StringComparison.Ordinal) ? "json" : "yaml";
            KKSRT.Sdk.Data.DataNode root = KKSRT.Sdk.Data.DataFile.Parse(existing, string.IsNullOrEmpty(existingName) ? "card" : existingName, format);
            var merged = KKSRT.Sdk.Data.DataNode.NewMap();
            foreach (KeyValuePair<string, KKSRT.Sdk.Data.DataNode> entry in root.Entries)
                if (entry.Key != "groups")
                    merged.Put(entry.Key, entry.Value);
            var mineIds = new HashSet<string>();
            foreach (KKSRT.Sdk.Data.DataNode r in myGroup["rules"].Items)
                mineIds.Add(r["id"] != null ? r["id"].AsString : "");
            var groups = KKSRT.Sdk.Data.DataNode.NewList();
            var rules = KKSRT.Sdk.Data.DataNode.NewList();
            KKSRT.Sdk.Data.DataNode oldGroups = root["groups"];
            if (oldGroups != null)
                foreach (KKSRT.Sdk.Data.DataNode g in oldGroups.Items)
                {
                    if (g["id"] != null && g["id"].AsString == Group)
                    {
                        if (g["rules"] != null)
                            foreach (KKSRT.Sdk.Data.DataNode r in g["rules"].Items)
                                if (r["id"] == null || !mineIds.Contains(r["id"].AsString))
                                    rules.Add(r);
                        continue;
                    }
                    groups.Add(g);
                }
            foreach (KKSRT.Sdk.Data.DataNode r in myGroup["rules"].Items)
                rules.Add(r);
            var group = KKSRT.Sdk.Data.DataNode.NewMap();
            foreach (KeyValuePair<string, KKSRT.Sdk.Data.DataNode> entry in myGroup.Entries)
                if (entry.Key != "rules")
                    group.Put(entry.Key, entry.Value);
            group.Put("rules", rules);
            groups.Add(group);
            merged.Put("groups", groups);
            return merged.ToJson(true);
        }

        private static string Text(Dictionary<string, object> d, string key) => d.TryGetValue(key, out object v) && v is string s ? s : null;

        private static double? Number(Dictionary<string, object> d, string key) =>
            d.TryGetValue(key, out object v) && v is double x ? x : (double?)null;
    }
}
