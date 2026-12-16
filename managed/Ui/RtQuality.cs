// KKS RT Bridge, release prep (2026-11-11: the in-game panel can set the ray tracing's quality too): one setting for the ray tracing's cost,
// [Performance] Ray tracing quality. Picking a level writes a set of the ray counts and sizes behind it (High is the defaults);
// it never turns a feature on or off. The entries stay as they are after: changing one by hand is kept until a level is
// picked again. Applied only when the level changes, never at start (a hand-tuned setup is not overwritten by loading).

using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace KKSRTBridge.Ui
{
    internal enum RtQualityLevel
    {
        Low,
        Medium,
        High,
        Ultra,
    }

    internal static class RtQuality
    {
        // section, key, then the values for Low, Medium, High (the defaults), Ultra
        private static readonly string[][] Table =
        {
            new[] { "Ambient occlusion", "Rays per texel", "2", "4", "6", "10" },
            new[] { "Indirect light", "Rays per texel", "1", "2", "4", "8" },
            new[] { "Indirect light", "Reuse: rays per texel", "1", "1", "2", "4" },
            new[] { "Indirect light", "Reuse: neighbours", "2", "3", "4", "6" },
            new[] { "Indirect light", "Reuse light samples: neighbours", "2", "3", "4", "6" },
            new[] { "Indirect light", "Glow samples per texel", "2", "4", "8", "16" },
            new[] { "Indirect light", "Probe spacing", "2", "1.5", "1.25", "1" },
            new[] { "Performance", "Penumbra rays", "2", "4", "6", "12" },
            new[] { "Reflections", "Least smoothness", "0.5", "0.35", "0.2", "0.1" },
            new[] { "Skin", "Pre-pass size", "Half", "Half", "Auto", "Full" },
            new[] { "Performance", "Ray tracing resolution", "Quarter", "Third", "Auto", "Half" }, // 2026-11-11 (M1)
            new[] { "Performance", "Foliage LOD distance (m)", "0", "2", "5", "15" },
            new[] { "Performance", "Indirect light: new rays every other frame", "true", "true", "true", "false" }, // 2026-11-11 (M1)
        };

        internal static ConfigEntry<RtQualityLevel> Bind(ConfigFile config, ManualLogSource log)
        {
            ConfigEntry<RtQualityLevel> level = config.Bind("Performance", "Ray tracing quality", RtQualityLevel.High,
                "One setting for the ray tracing's cost: Low / Medium / High (the defaults) / Ultra set the occlusion's, the " +
                "indirect light's, the soft shadows' and the glowing parts' ray counts, how rough a surface still gets traced " +
                "reflections, the probes' spacing and the skin's pre-pass size together. Features stay as they are. Written when " +
                "a level is picked; an entry changed by hand afterwards keeps its value until a level is picked again.");
            level.SettingChanged += (sender, e) => Apply(config, level.Value, log);
            return level;
        }

        internal static void Apply(ConfigFile config, RtQualityLevel level, ManualLogSource log)
        {
            int column = 2 + (int)level;
            int set = 0;
            var missing = new List<string>();
            foreach (string[] row in Table)
            {
                var definition = new ConfigDefinition(row[0], row[1]);
                if (!config.ContainsKey(definition))
                {
                    missing.Add(row[0] + " / " + row[1]);
                    continue;
                }
                try
                {
                    config[definition].SetSerializedValue(row[column]);
                    set++;
                }
                catch (Exception e)
                {
                    log.LogWarning("Ray tracing quality: " + row[0] + " / " + row[1] + " = " + row[column] + ": " + e.Message);
                }
            }
            log.LogInfo("Ray tracing quality " + level + ": " + set + " settings written" +
                        (missing.Count > 0 ? " (not in this build: " + string.Join(", ", missing.ToArray()) + ")" : ""));
        }

        internal static string Describe(RtQualityLevel level) =>
            string.Format(CultureInfo.InvariantCulture, "{0}", level);
    }
}
