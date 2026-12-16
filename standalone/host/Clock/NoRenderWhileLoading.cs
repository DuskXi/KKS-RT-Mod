// KKSR Host, WP9 9C item 2 (2026-11-18, a first form): no rendering while the game says it is loading.
//
// Trial T1: a 4-character scene's frame is 77.8 ms rendered, 3.3 ms with PostLateUpdate/FinishFrameRendering out of the player
// loop; scripts, coroutines and animation go on. While Manager.Scene.IsNowLoading (the game's own loading screen) the frames
// show only that screen, so they are left unrendered and the load's per-frame steps come round sooner; the moment the game says
// the load is over the loop is put back. 2026-12-12: the bot's whole load as well, from its scene command to the people standing
// (Unseen): the map's first frames with nobody in them and those between two characters were 1 - 2 s. KKSR_NORENDER_LOAD=1 (off by default until measured).
using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine.LowLevel;

namespace KKSR.Host
{
    internal static class NoRenderWhileLoading
    {
        private static bool _on, _removed;
        private static PlayerLoopSystem _saved;
        private static int _times, _frames;
        private static bool _unseen;

        // from the bot (BotServer.TellHost): a load begins / its people stand, or the command is over whatever happened
        internal static void Unseen(bool yes)
        {
            _unseen = yes;
            if (!yes)
                Tick(); // put back now: the very next frame is seen
        }
        private static ManualLogSource _log;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            _on = Environment.GetEnvironmentVariable("KKSR_NORENDER_LOAD") == "1";
            if (_on)
                log.LogInfo("KKSR Host: no rendering while the game is loading (KKSR_NORENDER_LOAD=1)");
        }

        // from the host's Update, every frame
        internal static void Tick()
        {
            if (!_on)
                return;
            bool loading = _unseen || Manager.Scene.IsNowLoading;
            if (loading && !_removed)
            {
                _saved = PlayerLoop.GetCurrentPlayerLoop();
                PlayerLoop.SetPlayerLoop(Remove(_saved, "FinishFrameRendering"));
                _removed = true;
                _times++;
            }
            else if (!loading && _removed)
            {
                PlayerLoop.SetPlayerLoop(_saved);
                _removed = false;
                _log?.LogInfo("KKSR Host: rendering again after a load (" + _frames + " frames unrendered in " + _times + " loads)");
            }
            if (_removed)
                _frames++;
        }

        private static PlayerLoopSystem Remove(PlayerLoopSystem system, string name)
        {
            if (system.subSystemList == null)
                return system;
            var kept = new List<PlayerLoopSystem>();
            foreach (PlayerLoopSystem sub in system.subSystemList)
                if (sub.type == null || sub.type.Name != name)
                    kept.Add(Remove(sub, name));
            system.subSystemList = kept.ToArray();
            return system;
        }
    }
}
