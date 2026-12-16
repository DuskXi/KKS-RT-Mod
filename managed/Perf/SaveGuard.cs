// KKS RT Bridge (2026-11-11: the studio taken over). Unified shading in the studio too, and what the studio saves stays as the
// user set it: around a scene save (Studio.SaveScene) and any character card save (ChaFile.SaveFile, the innermost of every
// card save) the swapped materials are put back on their own shaders, and switched again the frame after. Material Editor's
// data and the cards then hold the game's shaders, never ours (a scene opened without this mod looks as it was made).
// The maker stays on the game's shaders as before (the user's own cards are made there).

using System;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;

namespace KKSRTBridge.Perf
{
    internal static class SaveGuard
    {
        private static Harmony _harmony;
        private static ManualLogSource _log;
        private static int _depth;

        internal static void Install(ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _log = log;
            _harmony = new Harmony("kks.rtbridge.saveguard");
            var prefix = new HarmonyMethod(typeof(SaveGuard).GetMethod(nameof(Before), BindingFlags.Static | BindingFlags.NonPublic));
            var postfix = new HarmonyMethod(typeof(SaveGuard).GetMethod(nameof(After), BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0;
            foreach (MethodBase target in Targets())
            {
                try
                {
                    _harmony.Patch(target, prefix, postfix);
                    patched++;
                }
                catch (Exception e)
                {
                    log.LogWarning("Save guard: " + target.DeclaringType?.Name + "." + target.Name + " not patched: " + e.Message);
                }
            }
            log.LogInfo("Save guard: " + patched + " save methods watched (the game's shaders put back while a scene or a card is saved)");
        }

        private static System.Collections.Generic.IEnumerable<MethodBase> Targets()
        {
            Type studio = AccessTools.TypeByName("Studio.Studio");
            MethodInfo scene = studio != null ? AccessTools.Method(studio, "SaveScene", Type.EmptyTypes) : null;
            if (scene != null)
                yield return scene;
            Type chaFile = AccessTools.TypeByName("ChaFile");
            if (chaFile != null)
                foreach (MethodInfo m in chaFile.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (m.Name == "SaveFile" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType.Name == "BinaryWriter")
                        yield return m;
        }

        private static void Before()
        {
            if (_depth++ == 0)
                UnifiedShading.Current?.SuspendForSave(_log);
        }

        private static void After()
        {
            if (--_depth <= 0)
            {
                _depth = 0;
                UnifiedShading.Current?.ResumeAfterSave();
            }
        }
    }
}
