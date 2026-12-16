// 2026-12-12 (VRAM line, fix F; measured with Perf/HeapHolders.cs): a character destroyed leaves her card's data in the managed heap.
//
// ExtensibleSaveFormat keeps every card's plugin data (Material Editor's textures as PNG bytes, 25-110 MB a card) in a table with
// weak keys: it goes when the card object (ChaFile) goes. After three maps and back at the title, with no character alive, 29 card
// objects with 720 MB were still held - none waiting for a collection - for the larger part through destroyed ChaControls: other
// plugins' statics keep the destroyed character (a table keyed by her, a "last character" field, a handler), and her managed half
// still points at her card.
//
// Those plugins are not touched. The link in the middle is the game's: ChaInfo.chaFile of a character already destroyed. It is
// cleared DelaySeconds after she went; what still refers to her then keeps a shell. The card itself is never written to: whoever
// holds it directly (the save's heroines, the Free H selection) keeps it whole.
//
// The Free H selection (FreeH.FreeHBackData on the game's common object) was the other large part: the Free H menu reads one and
// destroys it, but a plugin that restores the last selection adds one, with its cards read again, every time the title comes up - so
// each return to the title without opening that menu left two more cards in memory (about 80 MB with the test's cards). With more
// than one there, only the newest is kept; it is also the one the menu should read (it takes the first it finds, the oldest).
using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class GoneCharacterCards
    {
        private const float DelaySeconds = 10f;
        private const float ScanSeconds = 5f;

        private sealed class Seen
        {
            internal ChaControl Character;
            internal float GoneAt = -1f; // when a scan first saw her destroyed (-1: alive)
        }

        private static readonly List<Seen> Characters = new List<Seen>();
        private static readonly List<FreeH.FreeHBackData> Selections = new List<FreeH.FreeHBackData>();
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _on, _selections;
        private static Harmony _harmony;
        private static MethodInfo _setChaFile;
        private static float _nextScan;
        private static int _cleared;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "Release the cards of characters gone", true,
                "2026-12-12 (VRAM line): when a character is destroyed, let go of her card " + DelaySeconds + " s later: other plugins keep " +
                "destroyed characters in their tables, and through them her card's data (the Material Editor textures, 25 - 110 MB a card) " +
                "stayed in memory until the game closed. Characters alive and saved data are not touched.");
            _selections = config.Bind("Performance", "Keep only the newest Free H selection", false,
                "2026-12-13 (VRAM line): a plugin that restores the last Free H selection adds one, with its two cards read again, at every " +
                "return to the title, and only the Free H menu destroys one. This keeps the newest only. Off until the menu has been " +
                "checked with it (it was seen dropping the older ones in two runs).");
            _on.SettingChanged += (s, e) =>
            {
                if (_on.Value)
                    Patch();
                else
                    Characters.Clear(); // the list holds its characters: off means nothing of ours does
            };
            if (_on.Value)
                Patch();
        }

        private static void Patch()
        {
            if (_harmony == null)
            {
                _setChaFile = AccessTools.PropertySetter(typeof(ChaInfo), "chaFile");
                MethodInfo initialize = AccessTools.Method(typeof(ChaControl), "Initialize");
                if (_setChaFile == null || initialize == null)
                {
                    _log.LogWarning("Cards of characters gone: ChaControl.Initialize / ChaInfo.chaFile not found (another game version?): not released");
                    return;
                }
                _harmony = new Harmony("kks.rtbridge.gonecharactercards");
                _harmony.Patch(initialize, postfix: new HarmonyMethod(typeof(GoneCharacterCards).GetMethod(nameof(AfterInitialize), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            foreach (ChaControl character in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                Add(character); // switched on in mid-game
        }

        private static void AfterInitialize(ChaControl __instance)
        {
            if (_on.Value)
                Add(__instance);
        }

        private static void Add(ChaControl character)
        {
            foreach (Seen s in Characters)
                if (ReferenceEquals(s.Character, character))
                    return;
            Characters.Add(new Seen { Character = character });
        }

        private static void KeepNewestSelection()
        {
            GameObject common = Manager.Scene.commonSpace;
            if (common == null)
                return;
            common.GetComponents(Selections); // in the order they were added
            for (int i = 0; i < Selections.Count - 1; i++)
                UnityEngine.Object.Destroy(Selections[i]);
            if (Selections.Count > 1)
                _log.LogInfo("Cards of characters gone: " + (Selections.Count - 1) + " older Free H selection(s) dropped, the newest kept");
            Selections.Clear(); // the list would hold what it lists
        }

        /// <summary>From the plugin's one-second sweep.</summary>
        internal static void Scan()
        {
            float now = Time.unscaledTime;
            // 2026-12-13 (two NullReferenceExceptions here at Studio's start, seen on the HDR line): the sweep can run
            // before Install has bound the settings
            if (_on == null || now < _nextScan || !_on.Value)
                return;
            _nextScan = now + ScanSeconds;
            if (_selections.Value)
                KeepNewestSelection();
            int cleared = 0;
            for (int i = Characters.Count - 1; i >= 0; i--)
            {
                Seen s = Characters[i];
                if (s.Character != null)
                    continue;
                if (s.GoneAt < 0f)
                {
                    s.GoneAt = now; // at least one more scan before anything is cleared, however long a frame was
                    continue;
                }
                if (now - s.GoneAt < DelaySeconds)
                    continue;
                Characters.RemoveAt(i);
                try
                {
                    _setChaFile.Invoke(s.Character, new object[] { null });
                    cleared++;
                }
                catch (Exception e)
                {
                    _log.LogWarning("Cards of characters gone: not released (" + e.GetType().Name + ": " + (e.InnerException ?? e).Message + ")");
                }
            }
            if (cleared > 0)
            {
                _cleared += cleared;
                _log.LogInfo("Cards of characters gone: " + cleared + " released (" + _cleared + " since the start, " + Characters.Count + " characters watched)");
            }
        }
    }
}
