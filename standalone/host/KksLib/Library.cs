// KKSR Host, WP9 9B (docs/standalone/控制反转规划.md): the game opened as a library - no title.
//
// The game's way: the Init scene makes the managers and asks for the card conversion, the logo, the title; TitleScene.Start prepares
// what every later scene counts on, builds its menu and waits for a player. Here the process stays in the Init scene and the host
// does the preparing (TitleScene/<Start>d__35, IL_0368 on, the same calls in the same order): a new game in memory, the base
// and added scenes let go, the fade canvas's colour and time as by default, the character bundles' book closed, the shared bundles
// (ui, map/common, map/materials) loaded and any other closed. Left out: the menu, its music and voice, the cursor.
//
// Idle = nothing of the game runs: the host waits for a scene, in Init or on the stage (Maps.cs). What needs the title itself (Free
// H's menu, the maker) asks for it by its name as before.
// KKSR_LIB=1; KKSR_LIB_OPEN=0: the title as before, the maps still called as a library.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace KKSR.Host.KksLib
{
    public static class Library
    {
        private static readonly string[] Shared = { "ui/00.unity3d", "map/common/00.unity3d", "map/materials/00.unity3d" };
        private static readonly string[] Kept = { "abdata", "sound/data/mixer/00.unity3d", "chara/00/mt_ramp_00.unity3d", "ui/00.unity3d", "map/common/00.unity3d", "map/materials/00.unity3d" };

        // the managers are up and the shared assets in: scenes can be asked for
        public static bool Opened { get; private set; }

        // ready for a main-game scene without the title
        public static bool Idle => Maps.On && (Maps.Standing || Opened && SceneManager.GetActiveScene().name == "Init" && !Manager.Scene.IsNowLoading);

        internal static bool Wanted => Maps.On && Environment.GetEnvironmentVariable("KKSR_LIB_OPEN") != "0";

        internal static IEnumerator Open(ManualLogSource log)
        {
            long t0 = Stopwatch.GetTimestamp();
            while (!Manager.Scene.initialized)
                yield return null;
            while (Manager.Scene.IsOverlap)
                yield return null;
            try
            {
                Time.timeScale = 1f;
                Manager.Game.NewGame();
                Manager.Scene.UnloadBaseScene();
                Manager.Scene.sceneFadeCanvas.DefaultColor();
                Manager.Scene.sceneFadeCanvas.DefaultTime();
                Manager.Scene.UnloadAddScene();
                Manager.Character.EndLoadAssetBundle(false);
                foreach (string bundle in Shared)
                    AssetBundleManager.LoadAssetBundle(bundle, null);
                foreach (KeyValuePair<string, AssetBundleManager.BundlePack> pack in AssetBundleManager.ManifestBundlePack.ToArray())
                    foreach (string name in pack.Value.LoadedAssetBundles.Keys.ToArray())
                        if (name != pack.Key && !Kept.Contains(name))
                            AssetBundleManager.UnloadAssetBundle(name, true, pack.Key, false);
            }
            catch (Exception e)
            {
                log.LogError("KKSR Host: the library not opened (" + e + "): the title instead");
                Manager.Scene.LoadReserve(new Manager.Scene.Data { levelName = "Title" }, false);
                yield break;
            }
            yield return null;
            yield return null;
            Opened = true;
            log.LogInfo("KKSR Host: the game open as a library, in " + SceneManager.GetActiveScene().name + ", no title (" +
                        ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency).ToString("0") + " ms)");
        }
    }
}
