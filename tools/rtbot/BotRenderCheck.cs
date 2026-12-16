// KKS RT render bot (2026-11-13): a check against polluted settings. A run of the look line came out path traced and
// over exposed because a killed run had left [Debug] Reference path tracing = true and Exposure = 4 in the test copy's config,
// and nobody saw it until the pictures were judged. Every script's hello now reads the settings that change which renderer
// draws the picture, or its whole brightness, and reports the ones that are not at their code default: the Python side refuses
// to run on a polluted game unless the script says it wants them.
//
// Why only these: a line's own parameters (skin, liquids, foliage) belong to it and change all the time. What is listed here
// is what makes a picture a picture of something else - another renderer (the reference path tracer, the preview, a debug
// view), the light's whole scale (the exposure, the eye, the film curve), or a takeover switched off. The list names settings,
// never cards or maps, and each entry says what it does to a picture.

using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;

namespace KKSRtBot
{
    public partial class RtBot
    {
        // section, key, the value a clean game has. "" means: the code default, whatever it is (read from the entry itself).
        private static readonly string[][] RenderCritical =
        {
            // another renderer draws the picture
            new[] { "Debug", "Reference path tracing", "false" },   // the reference path tracer in place of the hybrid picture
            new[] { "General", "Enabled", "true" },                 // the bridge off: the game's own picture
            new[] { "Unified shading", "Enabled", "true" },          // the takeover off: the cards' own shaders
            new[] { "General", "Show preview at start", "false" },   // the bridge's preview window over the picture
            new[] { "Skin", "Debug view", "0" },                     // skin debug views (albedo, smoothness, masks ...)
            new[] { "Debug", "Leftover kept at Unity scale (name part)", "" }, // materials kept at Unity's brightness
            new[] { "Debug", "Leftovers at Unity own scale", "false" },
            new[] { "Debug", "Takeover skips shaders", "" },         // a shader family left on the card's own shader
            // 2026-11-13 (the DLSS line): a killed *_gamedof sweep leaves the game's own depth of field on, which the bot's
            // pictures hide (it forces depth of field off) and which then shows in live play
            new[] { "Look", "Game depth of field", "" },
            // the whole picture's light scale. Not here: the exposure and the film curve - 2026-11-13, they are the user's own
            // taste on the test copy (0.6 and AgX, set in the panel), and a run stopped for them is a run lost for nothing. A
            // script that needs a known value sets it itself; renderclean leaves them alone as well
            // eye adaptation stays: it is how the project exposes a picture (since 0.9.87), so off is drift, not
            // taste. The glare and the light in the air were taken out 2026-11-13 (the review of that day's work): they are a
            // look and a performance choice the user may make on purpose, and renderclean would have reset them for good
            new[] { "Eye adaptation", "Eye adaptation (as in games)", "true" },
            new[] { "Unified lighting", "Auto exposure (as a camera)", "false" },
            // the upscaler's debug switches, but not the upscaler itself: which upscaler a session runs is the session's own
            // choice (run_jobs passes it), and [Look] Grade is the user's taste like the exposure above
            new[] { "Performance", "Debug super resolution without motion vectors", "false" },
            new[] { "Performance", "Debug super resolution motion vectors", "false" },
            new[] { "Performance", "Debug super resolution jitter flip", "0" },
            new[] { "Performance", "Debug skip ray tracing wait", "false" },
            new[] { "Performance", "Debug render thread delay (ms)", "0" },
        };

        // 2026-11-13 (the review of that day's work): settings that are the user's taste within reason and pollution far outside
        // it - section, key, lowest and highest value a clean game has. Exposure 4, left by a killed run, was the incident this
        // check was asked for, and after the exposure left the list above it went undetected; 0.6 or 1 set by hand must not stop
        // a run. renderclean puts an out-of-range value back to the code default
        private static readonly string[][] RenderSane =
        {
            new[] { "Unified lighting", "Exposure", "0.25", "2" },
        };

        /// <summary>2026-11-13: the render-critical settings that are not at their clean value, as "Section|Key|now|clean".
        /// Empty on a clean game. A setting this build does not have is skipped (an older or newer bridge).</summary>
        internal static List<string> RenderSettingsOffDefault()
        {
            var off = new List<string>();
            foreach (string[] row in RenderSane)
            {
                ConfigEntryBase entry = BridgeConfig(row[0], row[1]);
                if (entry == null || !(entry.BoxedValue is float value))
                    continue;
                float lowest = float.Parse(row[2], CultureInfo.InvariantCulture), highest = float.Parse(row[3], CultureInfo.InvariantCulture);
                if (value < lowest || value > highest)
                    off.Add(row[0] + "|" + row[1] + "|" + entry.GetSerializedValue() + "|" +
                            TomlTypeConverter.ConvertToString(entry.DefaultValue, entry.SettingType));
            }
            foreach (string[] row in RenderCritical)
            {
                string section = row[0], key = row[1];
                ConfigEntryBase entry = BridgeConfig(section, key);
                if (entry == null)
                    continue;
                string clean = row[2].Length > 0 ? row[2]
                             : TomlTypeConverter.ConvertToString(entry.DefaultValue, entry.SettingType);
                string now = entry.GetSerializedValue();
                if (!string.Equals((now ?? "").Trim(), (clean ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                    off.Add(section + "|" + key + "|" + now + "|" + clean);
            }
            return off;
        }

        /// <summary>The same list put back to its clean value; returns what was changed, and in failed what could not be.</summary>
        internal static List<string> RenderSettingsRestore(List<string> failed)
        {
            var done = new List<string>();
            foreach (string one in RenderSettingsOffDefault())
            {
                string[] parts = one.Split('|');
                ConfigEntryBase entry = BridgeConfig(parts[0], parts[1]);
                if (entry == null)
                    continue;
                try
                {
                    entry.SetSerializedValue(parts[3]);
                    done.Add(one);
                }
                catch (Exception e)
                {
                    failed?.Add(parts[0] + " / " + parts[1] + " = " + parts[3] + ": " + e.Message);
                }
            }
            return done;
        }

        [BotCommand("renderclean", Caps = "config", Doc = "The settings that decide which renderer draws the picture and its whole " +
                                                          "brightness put back to their clean values (what hello reports as polluted). " +
                                                          "For a run that found a game left dirty by a killed run.")]
        private System.Collections.IEnumerator CmdRenderClean(BotCall call)
        {
            var failed = new List<string>();
            List<string> done = RenderSettingsRestore(failed);
            foreach (string one in done)
                Log("renderclean: " + one);
            foreach (string one in failed)
                Log("renderclean FAILED: " + one);
            call.Result["restored"] = done.ConvertAll(x => (object)x);
            call.Result["left"] = RenderSettingsOffDefault().ConvertAll(x => (object)x);
            yield break;
        }
    }
}
