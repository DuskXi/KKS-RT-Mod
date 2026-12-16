// KKS RT Bridge, release prep (M1, docs/release/性能优化方案.md). [Performance] Graphics jobs (restart): Unity's own graphics jobs
// (boot.config gfx-enable-gfx-jobs=1; on D3D11 the legacy mode) spread culling and building the draw commands over worker
// threads. Measured 2026-11-11 with seventeen characters and FSR: 31.6 -> 28.3 ms, the picture and the log unchanged.
// Unity reads boot.config once at start, so this takes effect when the game (or the studio) next starts. The file is the
// truth: the setting shows what the running program's boot.config says and is never written at start; switching it writes
// both the game's and the studio's boot.config (each kept once as boot.config.kksrt_bak first) and nothing else in them.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal sealed class GraphicsJobs
    {
        private const string Line = "gfx-enable-gfx-jobs=1";
        private readonly ConfigEntry<bool> _on;
        private readonly ManualLogSource _log;
        private bool _syncing;

        internal GraphicsJobs(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "Graphics jobs (restart)", false,
                "2026-11-11 (M1): Unity's graphics jobs (boot.config gfx-enable-gfx-jobs=1): culling and building the draw commands on " +
                "worker threads (seventeen characters with super resolution: 31.6 -> 28.3 ms). Read by Unity at start: takes effect " +
                "when the game or the studio next starts. Switching it writes both programs' boot.config (a copy of each kept first).");
            bool current = Enabled(Path.Combine(Application.dataPath, "boot.config"));
            if (_on.Value != current)
            {
                _syncing = true;
                _on.Value = current; // what this program started with
                _syncing = false;
            }
            _on.SettingChanged += (sender, e) =>
            {
                if (!_syncing)
                    Write(_on.Value);
            };
            _log.LogInfo("Graphics jobs: " + (current ? "on" : "off") + " (" + Path.Combine(Application.dataPath, "boot.config") + ")");
        }

        private static bool Enabled(string path)
        {
            try
            {
                return File.Exists(path) && File.ReadAllLines(path).Any(l => l.Trim() == Line);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // the game's and the studio's data folders beside this one (KoikatsuSunshine_Data, CharaStudio_Data)
        private static IEnumerable<string> Files()
        {
            string root = Path.GetDirectoryName(Application.dataPath);
            foreach (string folder in new[] { "KoikatsuSunshine_Data", "CharaStudio_Data" })
            {
                string path = Path.Combine(Path.Combine(root, folder), "boot.config");
                if (File.Exists(path))
                    yield return path;
            }
        }

        private void Write(bool on)
        {
            foreach (string path in Files())
            {
                try
                {
                    string backup = path + ".kksrt_bak";
                    if (!File.Exists(backup))
                        File.Copy(path, backup);
                    List<string> lines = File.ReadAllLines(path).Where(l => !l.Trim().StartsWith("gfx-enable-gfx-jobs", StringComparison.Ordinal)).ToList();
                    if (on)
                        lines.Add(Line);
                    File.WriteAllText(path, string.Join("\n", lines.ToArray()) + "\n");
                    _log.LogInfo("Graphics jobs: " + (on ? "on" : "off") + " in " + path + " (from the next start)");
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Graphics jobs: could not write " + path + ": " + ex.Message);
                }
            }
        }
    }
}
