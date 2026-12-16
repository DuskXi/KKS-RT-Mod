// KKS RT Bridge, release prep (docs/release/发布计划.md §3, 设置分层.md): every config entry's layer - a feature's switch, a
// quality slider, or debug - with its category and Chinese name, from docs/release/settings_layers.json (compiled in as a
// resource, build.ps1). The in-game panel and the web controller read it; in the release the config manager (F1) shows the
// feature switches and sliders by their Chinese names, the switches first, and keeps the debug entries under its "Advanced
// settings" (each entry's description is given ConfigurationManager's tag; the entries and their values are untouched).

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace KKSRTBridge
{
    // read by name by ConfigurationManager (it looks for a tag of this type's name, field by field)
    internal sealed class ConfigurationManagerAttributes
    {
#pragma warning disable 0649, 0414 // read by ConfigurationManager through reflection
        public bool? IsAdvanced;
        public string DispName;
        public int? Order;
#pragma warning restore 0649, 0414
    }

    internal static class SettingLayers
    {
        internal const string Feature = "feature", Quality = "quality", Debug = "debug";
        private const string Resource = "KKSRT.SettingLayers.json";

        internal sealed class Row
        {
            public string Section, Key, Layer, Category, FeatureId, Label, Tooltip;

            // 2026-12-13 (many entries were not filtered by the shader chosen): the rendering styles it does anything in (Anime, Realistic, Photoreal); null: all
            public string[] Styles;

            // section, key, value: does something only while that setting has that value (the contrast of the Neutral curve); null: always
            public string[] Needs;

            public bool In(string style) => Styles == null || style == null || Array.IndexOf(Styles, style) >= 0;
        }

        // 写实, 拟真, 二次元: as the panels name the styles
        internal static string StyleName(string style) => style == "Realistic" ? "写实" : style == "Photoreal" ? "拟真" : "二次元";

        private static Dictionary<string, Row> _rows;

        internal static IEnumerable<Row> All
        {
            get
            {
                Load(null);
                return _rows.Values;
            }
        }

        internal static Row Of(string section, string key)
        {
            Load(null);
            return _rows.TryGetValue(section + "\u0001" + key, out Row row) ? row : null;
        }

        private static void Load(ManualLogSource log)
        {
            if (_rows != null)
                return;
            _rows = new Dictionary<string, Row>();
            try
            {
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(Resource))
                {
                    if (stream == null)
                    {
                        log?.LogWarning("Setting layers: " + Resource + " not in the plugin (every entry shown as before)");
                        return;
                    }
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                    {
                        if (!(Web.Json.Read(reader.ReadToEnd()) is List<object> list))
                            return;
                        foreach (object item in list)
                        {
                            if (!(item is Dictionary<string, object> d))
                                continue;
                            var row = new Row
                            {
                                Section = Str(d, "section"), Key = Str(d, "key"), Layer = Str(d, "layer") ?? Debug,
                                Category = Str(d, "category") ?? "other", FeatureId = Str(d, "feature_id"),
                                Label = Str(d, "label_zh"), Tooltip = Str(d, "tooltip_zh"),
                                Needs = d.TryGetValue("needs", out object needs) && needs is List<object> parts && parts.Count == 3
                                    ? parts.ConvertAll(n => n as string).ToArray() : null,
                                Styles = d.TryGetValue("styles", out object styles) && styles is List<object> names && names.Count > 0
                                    ? names.ConvertAll(n => n as string).ToArray() : null,
                            };
                            if (row.Section != null && row.Key != null)
                                _rows[row.Section + "\u0001" + row.Key] = row;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                log?.LogWarning("Setting layers: " + e.Message);
            }
        }

        private static string Str(Dictionary<string, object> d, string name)
        {
            return d.TryGetValue(name, out object v) && v is string s && s.Length > 0 ? s : null;
        }

        // the release's config manager view: debug entries advanced, the rest by their Chinese names, switches before sliders.
        // Entries not in the list (new since it was made) are left as they are. Once, after every Bind (RtBridgePlugin.Start).
        internal static void TagForRelease(ConfigFile config, ManualLogSource log)
        {
            Load(log);
            if (_rows.Count == 0)
                return;
            FieldInfo backing = typeof(ConfigEntryBase).GetField("<Description>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
            if (backing == null)
            {
                log.LogWarning("Setting layers: this BepInEx keeps an entry's description elsewhere; the config manager shows every entry");
                return;
            }
            int tagged = 0, unknown = 0;
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in config)
            {
                Row row = Of(pair.Key.Section, pair.Key.Key);
                if (row == null)
                {
                    unknown++;
                    continue;
                }
                ConfigEntryBase entry = pair.Value;
                ConfigDescription old = entry.Description ?? ConfigDescription.Empty;
                var attributes = new ConfigurationManagerAttributes();
                string description = old.Description;
                if (row.Layer == Debug)
                    attributes.IsAdvanced = true;
                else
                {
                    if (row.Label != null)
                        attributes.DispName = row.Label;
                    attributes.Order = row.Layer == Feature ? 100 : 50;
                    if (row.Tooltip != null)
                        description = row.Tooltip + "\n\n" + description;
                    // the config manager cannot follow the style: the name says which it is for
                    if (row.Styles != null && attributes.DispName != null && !attributes.DispName.EndsWith("）"))
                        attributes.DispName += "（" + string.Join("、", Array.ConvertAll(row.Styles, StyleName)) + "）";
                }
                var tags = new List<object>(old.Tags ?? new object[0]);
                tags.RemoveAll(t => t != null && t.GetType().Name == nameof(ConfigurationManagerAttributes));
                tags.Add(attributes);
                backing.SetValue(entry, new ConfigDescription(description, old.AcceptableValues, tags.ToArray()));
                tagged++;
            }
            log.LogInfo("Setting layers: " + tagged + " config entries tagged for the config manager" +
                        (unknown > 0 ? ", " + unknown + " not in the layer list (shown as they are)" : ""));
        }
    }
}
