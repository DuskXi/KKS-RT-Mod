// KKS RT Bridge, 0.10.71 (generality): scene loads in flight, as Unity itself sees them.
//
// The bridge stops tracing while a scene loads (0.9.23: the GPU was reset twice tracing in the middle of a map's load). That
// went only by the game's own scene manager (Manager.Scene.IsNowLoading / IsNowLoadingFade), which a mod replacing the main
// game, or loading its maps its own way, need not use. Every scene in Unity loads through SceneManager (LoadSceneAsync,
// UnloadSceneAsync, LoadScene): their operations are followed here, whoever starts them.
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KKSRTBridge
{
    internal static class SceneLoads
    {
        private static Harmony _harmony;
        private static readonly List<AsyncOperation> Operations = new List<AsyncOperation>();
        private static readonly List<float> Started = new List<float>();
        private static int _syncFrame = -10;

        /// <summary>A scene is loading or unloading: an operation not done yet, or LoadScene called this frame or the last.</summary>
        internal static bool Busy
        {
            get
            {
                if (Time.frameCount - _syncFrame <= 1)
                    return true;
                bool busy = false;
                for (int i = Operations.Count - 1; i >= 0; i--)
                {
                    AsyncOperation op = Operations[i];
                    // done, or a minute old (never let a stuck one stop the rays for good): forgotten. One held back on purpose
                    // (allowSceneActivation off: preloaded in the background while the game goes on) does not count until it
                    // is let through
                    bool over, counts;
                    try
                    {
                        over = op == null || op.isDone || Time.unscaledTime - Started[i] > 60f;
                        counts = !over && op.allowSceneActivation;
                    }
                    catch (Exception)
                    {
                        over = true;
                        counts = false;
                    }
                    if (over)
                    {
                        Operations.RemoveAt(i);
                        Started.RemoveAt(i);
                    }
                    else if (counts)
                        busy = true;
                }
                return busy;
            }
        }

        internal static void Install(ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _harmony = new Harmony("kks.rtbridge.sceneloads");
            int patched = 0;
            var failed = new List<string>();
            var afterAsync = new HarmonyMethod(typeof(SceneLoads).GetMethod(nameof(AfterAsync), BindingFlags.Static | BindingFlags.NonPublic));
            var afterSync = new HarmonyMethod(typeof(SceneLoads).GetMethod(nameof(AfterSync), BindingFlags.Static | BindingFlags.NonPublic));
            foreach (MethodInfo m in typeof(SceneManager).GetMethods(BindingFlags.Static | BindingFlags.Public))
            {
                bool async = (m.Name == "LoadSceneAsync" || m.Name == "UnloadSceneAsync") && m.ReturnType == typeof(AsyncOperation);
                bool sync = m.Name == "LoadScene";
                if (!async && !sync)
                    continue;
                try
                {
                    _harmony.Patch(m, postfix: async ? afterAsync : afterSync);
                    patched++;
                }
                catch (Exception e)
                {
                    failed.Add(m.Name + "(" + m.GetParameters().Length + "): " + e.GetType().Name);
                }
            }
            log.LogInfo("Scene loads followed through " + patched + " SceneManager methods" +
                        (failed.Count > 0 ? " (not patched: " + string.Join("; ", failed.ToArray()) + ")" : ""));
        }

        private static void AfterAsync(AsyncOperation __result)
        {
            if (__result == null)
                return;
            Operations.Add(__result);
            Started.Add(Time.unscaledTime);
        }

        private static void AfterSync() => _syncFrame = Time.frameCount;
    }
}
