// KKSR Host, WP9 9E (2026-11-18): the maps' ambient sounds, sound effects and music not read in a muted instance.
//
// Trial T6: of a 4-character main-game load's LoadAsset time, 0.95 s were AudioClips - the map's environment loops
// (sound/data/se/map/env, 0.60 s), its effects (sound/data/se/map, 0.16 s) and the music (sound/data/bgm, 0.20 s). An instance
// is muted (HostPlugin.Mute), so they are never heard; nothing in a picture follows them. Asked for from those bundles, an
// AudioClip is answered with one shared clip of silence and the read skipped. Voices are left alone: in an H scene a voice
// moves the mouth (lip sync), a picture follows it.
//
// On unless KKSR_SOUND=1 (the sound wanted) or KKSR_QUIET_AUDIO=0.
using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    internal static class QuietAudio
    {
        private static readonly string[] Bundles = { "sound/data/se/map/", "sound/data/bgm/" };
        private static AudioClip _silence;
        private static int _skipped;

        internal static int Skipped => _skipped;

        internal static void Install(ManualLogSource log)
        {
            if (Environment.GetEnvironmentVariable("KKSR_SOUND") == "1" || Environment.GetEnvironmentVariable("KKSR_QUIET_AUDIO") == "0")
                return;
            MethodInfo load = typeof(AssetBundle).GetMethod("LoadAsset", BindingFlags.Instance | BindingFlags.Public, null, new[] { typeof(string), typeof(Type) }, null);
            new Harmony("kksr.host.loader.quietaudio").Patch(load, prefix: new HarmonyMethod(typeof(QuietAudio), nameof(Prefix)) { priority = Priority.First });
            log.LogInfo("KKSR Host: the maps' ambient sounds, effects and music answered with silence (KKSR_QUIET_AUDIO=0 or KKSR_SOUND=1: read)");
        }

        private static bool Prefix(AssetBundle __instance, Type type, ref UnityEngine.Object __result)
        {
            if (type != typeof(AudioClip) || __instance == null)
                return true;
            string bundle = __instance.name ?? "";
            bool quiet = false;
            foreach (string b in Bundles)
                if (bundle.StartsWith(b, StringComparison.OrdinalIgnoreCase))
                    quiet = true;
            if (!quiet)
                return true;
            if (_silence == null)
            {
                _silence = AudioClip.Create("KKSR silence", 441, 1, 44100, false);
                _silence.SetData(new float[441], 0);
                _silence.hideFlags = HideFlags.DontUnloadUnusedAsset;
            }
            _skipped++;
            __result = _silence;
            return false;
        }
    }
}
