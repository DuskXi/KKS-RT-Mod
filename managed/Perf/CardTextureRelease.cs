// KKS RT Bridge (2026-11-13: card textures left in video memory after a character goes - unload what is not on a keep
// list, a test that reloads a card may declare it kept). Material Editor 3.9 keeps a character's card textures in her
// controller's TextureDictionary and lets them go only when it purges unused ones (saving a card): KKSAPI's controllers have
// a virtual OnDestroy, Material Editor's does not override it. A character deleted (a studio scene changed, a partner swapped,
// the render bot's member swap) leaves her textures for good: 11-13 two cards in a row held 10 + 17 of them; the census
// sessions that swap hundreds of cards reached 24 GB.
//
// Here, when Material Editor's character controller is destroyed, each of her texture containers is disposed (Material
// Editor's own TextureContainer.Dispose: its shared texture is destroyed once no other character holds it - textures shared
// between characters by their bytes stay with the others) and her dictionary emptied. Generality: every character, whatever
// the card; the keep list holds card file names the user or a test names, nothing built in.
// [Performance] Card textures kept after their character: card file names (";" between them, folders ignored): those
// characters' textures stay when they go (Material Editor reuses them when the card loads again: no PNG decode).

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;

namespace KKSRTBridge.Perf
{
    internal static class CardTextureRelease
    {
        private static Harmony _harmony;
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _enabled;
        private static ConfigEntry<string> _kept;
        private static Type _controller;
        private static FieldInfo _textures;
        private static MethodInfo _dispose;
        private static PropertyInfo _chaControl;
        private static int _characters, _released, _keptCharacters;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            if (_harmony != null)
                return;
            _log = log;
            _enabled = config.Bind("Performance", "Release card textures with their character", true,
                "2026-11-13: when a character goes (a scene change, a partner swapped), her card textures go too. Material Editor keeps " +
                "them otherwise for the rest of the session (each card's textures take hundreds of MB of video memory).");
            _kept = config.Bind("Performance", "Card textures kept after their character", "",
                "2026-11-13: card file names (separated by ;, folders ignored) whose textures stay when their character goes: a card " +
                "loaded again then needs no decoding. For tests that reload a card; empty: none kept.");
            _controller = AccessTools.TypeByName("KK_Plugins.MaterialEditor.MaterialEditorCharaController");
            Type baseType = AccessTools.TypeByName("KKAPI.Chara.CharaCustomFunctionController");
            Type container = AccessTools.TypeByName("KK_Plugins.TextureContainer");
            _textures = _controller != null ? AccessTools.Field(_controller, "TextureDictionary") : null;
            _dispose = container != null ? AccessTools.Method(container, "Dispose") : null;
            _chaControl = baseType != null ? AccessTools.Property(baseType, "ChaControl") : null;
            MethodInfo onDestroy = baseType != null ? AccessTools.Method(baseType, "OnDestroy") : null;
            if (_controller == null || _textures == null || _dispose == null || onDestroy == null)
            {
                log.LogInfo("Card textures: Material Editor's character textures not found (another version?): released only as it does");
                return;
            }
            _harmony = new Harmony("kks.rtbridge.cardtexturerelease");
            try
            {
                _harmony.Patch(onDestroy, postfix: new HarmonyMethod(typeof(CardTextureRelease).GetMethod(nameof(AfterDestroy), BindingFlags.Static | BindingFlags.NonPublic)));
                log.LogInfo("Card textures: a character's Material Editor textures released when she goes");
            }
            catch (Exception e)
            {
                log.LogWarning("Card textures: KKSAPI's controller OnDestroy not patched: " + e.Message);
            }
        }

        private static void AfterDestroy(object __instance)
        {
            if (__instance == null || _enabled == null || !_enabled.Value || !_controller.IsInstanceOfType(__instance))
                return;
            try
            {
                if (!(_textures.GetValue(__instance) is IDictionary dictionary) || dictionary.Count == 0)
                    return;
                string card = CardOf(__instance);
                if (card != null && Kept(card))
                {
                    _keptCharacters++;
                    _log.LogInfo("Card textures: " + dictionary.Count + " of " + card + " kept after her (on the keep list)");
                    return;
                }
                int n = 0;
                foreach (object texture in new ArrayList(dictionary.Values))
                {
                    if (texture == null)
                        continue;
                    _dispose.Invoke(texture, null);
                    n++;
                }
                dictionary.Clear();
                _characters++;
                _released += n;
                _log.LogInfo("Card textures: " + n + " of " + (card ?? "a character") + " released with her (" + _released + " for " +
                             _characters + " characters so far" + (_keptCharacters > 0 ? ", " + _keptCharacters + " kept" : "") + ")");
            }
            catch (Exception e)
            {
                _log.LogWarning("Card textures: a character's textures not released: " + e.Message);
            }
        }

        // the card file she was loaded from (ChaFile.charaFileName: a plain field, readable while the components go)
        private static string CardOf(object controller)
        {
            try
            {
                object cha = _chaControl?.GetValue(controller, null);
                if (cha is ChaControl c && !ReferenceEquals(c, null) && c.chaFile != null && !string.IsNullOrEmpty(c.chaFile.charaFileName))
                    return Path.GetFileName(c.chaFile.charaFileName);
            }
            catch (Exception)
            {
            }
            return null;
        }

        private static bool Kept(string card)
        {
            string list = _kept.Value;
            if (string.IsNullOrEmpty(list))
                return false;
            foreach (string entry in list.Split(';'))
            {
                string name = entry.Trim();
                if (name.Length > 0 && string.Equals(Path.GetFileName(name), card, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
