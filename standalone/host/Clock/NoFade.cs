// KKSR Host, WP9 9C (2026-12-12): the game's fades take one frame in an instance.
//
// A 4-character first load, frame by frame (trials/load_profile.py): 0.9 s of short frames fading to black before the map loads and
// 0.7 s fading back after it - nobody watches an instance's screen. FadeCanvas.StartAysnc keeps its way - the state, the callbacks,
// the raycast block, in their order - and only its duration is cut: every scene change goes through it (the main game's maps,
// Free H, the title). KKSR_NO_FADE=1 (the launcher sets it; 0 = the game's durations).
using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace KKSR.Host
{
    internal static class NoFade
    {
        private static int _cut;
        private static double _saved;

        internal static void Install(ManualLogSource log)
        {
            if (Environment.GetEnvironmentVariable("KKSR_NO_FADE") != "1")
                return;
            MethodInfo start = AccessTools.Method(typeof(FadeCanvas), "StartAysnc");
            if (start == null)
            {
                log.LogWarning("KKSR Host: FadeCanvas.StartAysnc not found: the fades keep their time");
                return;
            }
            new Harmony("kksr.host.clock.nofade").Patch(start, prefix: new HarmonyMethod(typeof(NoFade), nameof(Cut)));
            log.LogInfo("KKSR Host: fades in one frame (KKSR_NO_FADE=1)");
        }

        private static void Cut(ref float duration)
        {
            if (duration <= 0.001f)
                return;
            _cut++;
            _saved += duration;
            duration = 0.001f;
        }

        internal static string Line() => _cut > 0 ? "fades cut: " + _cut + ", " + _saved.ToString("0.0") + " s" : null;
    }
}
