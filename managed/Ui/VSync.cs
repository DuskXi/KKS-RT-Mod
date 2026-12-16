// KKS RT Bridge, release prep (2026-11-11: at high frame rates vertical sync is better off, as most players with fast cards run demanding games):
// [Performance] Vertical sync - the game's own setting (default: untouched), Off or On. With vertical sync on, a frame that misses
// a refresh waits for the next one: at 165 Hz a 13 ms frame is shown after 18 ms, so frame rates fall into steps (82, 55, 41...).
// Off shows every frame as soon as it is done (tearing without G-Sync / FreeSync). The game may set it again (its options, a
// scene change): a forced choice is checked once a second and put back.

using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Ui
{
    internal enum VSyncChoice
    {
        Game,
        Off,
        On,
    }

    internal sealed class VSync
    {
        private readonly ConfigEntry<VSyncChoice> _choice;
        private readonly ManualLogSource _log;
        private int _gameValue = -1; // the game's own vSyncCount, kept while a choice is forced
        private float _nextCheck;

        internal VSync(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _choice = config.Bind("Performance", "Vertical sync", VSyncChoice.Game,
                "2026-11-11: Game: as the game sets it (untouched). Off: every frame shown as soon as it is done (no waiting for the " +
                "screen's refresh; tearing without G-Sync / FreeSync). On: one frame per refresh at most.");
            _choice.SettingChanged += (s, e) => Apply(true);
        }

        /// <summary>Once a frame (cheap: a real check once a second).</summary>
        internal void Update()
        {
            if (Time.unscaledTime < _nextCheck)
                return;
            _nextCheck = Time.unscaledTime + 1f;
            Apply(false);
        }

        private void Apply(bool changed)
        {
            if (_choice.Value == VSyncChoice.Game)
            {
                if (_gameValue >= 0)
                {
                    QualitySettings.vSyncCount = _gameValue;
                    _log.LogInfo("Vertical sync: the game's own setting again (" + _gameValue + ")");
                    _gameValue = -1;
                }
                return;
            }
            int want = _choice.Value == VSyncChoice.Off ? 0 : 1;
            int now = QualitySettings.vSyncCount;
            if (now == want)
                return;
            if (_gameValue < 0)
                _gameValue = now;
            QualitySettings.vSyncCount = want;
            if (changed)
                _log.LogInfo("Vertical sync: " + (want == 0 ? "off" : "on") + " (the game had " + _gameValue + ")");
        }
    }
}
