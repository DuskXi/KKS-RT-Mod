// KKS RT render bot, 2026-12-12 (VRAM line): what a player does with a card, through the game's own calls, for the check that letting
// go of a destroyed character's card ([Performance] Release the cards of characters gone) changes nothing for the plugins that keep
// such characters: the maker's card load and clothes copy, and a card saved and read back with every plugin's extended data.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private static ChaCustom.CustomBase Maker()
        {
            var custom = FindObjectOfType<ChaCustom.CustomBase>();
            if (custom == null || custom.chaCtrl == null)
                throw new InvalidOperationException("not in the maker: maker first");
            return custom;
        }

        [BotCommand("makercard", Doc = "In the kept maker (maker first): loads a card onto the character as the maker's load window does. " +
                                       "Result: her name and seconds.")]
        [BotParam("card", "string", Doc = "the card's full path")]
        private IEnumerator CmdMakerCard(BotCall call)
        {
            ChaControl character = Maker().chaCtrl;
            string card = call.Args.TryGetValue("card", out object c) ? c as string : null;
            if (string.IsNullOrEmpty(card) || !File.Exists(card))
                throw new ArgumentException("card: the card's full path");
            float started = Time.realtimeSinceStartup;
            // LoadFileLimited returns false whatever happens (its IL has no other return): the name tells whether it loaded
            string wanted = NameOf(LoadCard(card));
            character.chaFile.LoadFileLimited(card, 1, true, true, true, true, true);
            if (NameOf(character.chaFile) != wanted)
                throw new Exception("card not loaded: " + card + " (the maker's character is " + NameOf(character.chaFile) + ")");
            character.ChangeCoordinateType(true);
            character.Reload();
            Maker().updateCustomUI = true;
            yield return null;
            yield return new WaitForSecondsRealtime(3f);
            call.Result["character"] = NameOf(character.chaFile);
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - started, 1);
        }

        [BotCommand("makercopy", Doc = "In the kept maker: copies every clothes part of one coordinate onto another with the maker's own " +
                                       "copy (CvsClothesCopy.CopyClothes) and puts that coordinate on. Result: the parts' ids before and after.")]
        [BotParam("from", "int", Doc = "the coordinate copied")]
        [BotParam("to", "int", Doc = "the coordinate written")]
        private IEnumerator CmdMakerCopy(BotCall call)
        {
            ChaControl character = Maker().chaCtrl;
            int from = (int)call.Num("from", 0), to = (int)call.Num("to", 1);
            ChaCustom.CvsClothesCopy copy = Resources.FindObjectsOfTypeAll<ChaCustom.CvsClothesCopy>().FirstOrDefault(x => x.gameObject.scene.IsValid());
            if (copy == null)
                throw new InvalidOperationException("the maker has no clothes copy window");
            const BindingFlags Own = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var drop = (TMPro.TMP_Dropdown[])typeof(ChaCustom.CvsClothesCopy).GetField("ddCoordeType", Own).GetValue(copy);
            foreach (string field in new[] { "tglKind", "tglSubKind" })
                foreach (UnityEngine.UI.Toggle t in (UnityEngine.UI.Toggle[])typeof(ChaCustom.CvsClothesCopy).GetField(field, Own).GetValue(copy))
                    t.isOn = true;
            // which dropdown is the source: told by the result below, not assumed
            List<object> Parts(int coordinate) => character.chaFile.coordinate[coordinate].clothes.parts.Select(p => (object)p.id).ToList();
            call.Result["from_before"] = Parts(from);
            call.Result["to_before"] = Parts(to);
            drop[0].value = to;
            drop[1].value = from;
            yield return null;
            call.Result["dropdowns"] = drop.Select(d => (object)d.value).ToList();
            MethodInfo run = typeof(ChaCustom.CvsClothesCopy).GetMethod("CopyClothes", Own);
            run.Invoke(copy, null);
            call.Result["from_after"] = Parts(from);
            call.Result["to_after"] = Parts(to);
            character.ChangeCoordinateTypeAndReload((ChaFileDefine.CoordinateType)to, true);
            yield return new WaitForSecondsRealtime(2f);
        }

        [BotCommand("savecard", Doc = "Saves a character's card into the session folder as the game does (ChaFileControl.SaveCharaFile, so every " +
                                      "plugin writes its data) and reads it back into a new card. Result: per plugin, the bytes of its data in " +
                                      "the live card and in the one read back.")]
        [BotParam("who", "int", Default = "0", Doc = "the member's place in the group; in the maker, its character")]
        [BotParam("file", "string", Doc = "the file's name")]
        private IEnumerator CmdSaveCard(BotCall call)
        {
            int who = (int)call.Num("who", 0);
            var maker = FindObjectOfType<ChaCustom.CustomBase>();
            ChaControl character = maker != null ? maker.chaCtrl : _scene != null && who < _scene.Group.Count ? _scene.Group[who].Character : null;
            if (character == null)
                throw new InvalidOperationException("no such character: scene or maker first");
            string path = Path.Combine(_outDir, Path.GetFileName(call.Args["file"] as string));
            using (var stream = new FileStream(path, FileMode.Create))
            using (var writer = new BinaryWriter(stream))
                call.Result["saved"] = character.chaFile.SaveCharaFile(writer, true);
            var back = new ChaFileControl();
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read))
            using (var reader = new BinaryReader(stream))
                call.Result["read"] = back.LoadCharaFile(reader, true, true);
            yield return null;
            call.Result["name"] = NameOf(back);
            call.Result["bytes"] = new FileInfo(path).Length;
            call.Result["live"] = ExtendedBytes(character.chaFile);
            call.Result["back"] = ExtendedBytes(back);
        }

        // plugin id -> its entries and the bytes of its arrays and strings (ExtendedSave.GetAllExtendedData, by reflection: no reference)
        private static Dictionary<string, object> ExtendedBytes(ChaFile file)
        {
            var result = new Dictionary<string, object>();
            Type save = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("ExtensibleSaveFormat.ExtendedSave", false)).FirstOrDefault(t => t != null);
            MethodInfo all = save?.GetMethod("GetAllExtendedData", new[] { typeof(ChaFile) });
            if (!(all?.Invoke(null, new object[] { file }) is IDictionary plugins))
                return result;
            foreach (DictionaryEntry plugin in plugins)
            {
                if (!(plugin.Value?.GetType().GetField("data")?.GetValue(plugin.Value) is IDictionary data))
                    continue;
                long bytes = 0;
                foreach (object value in data.Values)
                    bytes += value is byte[] raw ? raw.LongLength : value is string text ? text.Length * 2L : 0L;
                result[(string)plugin.Key] = data.Count + " entries, " + bytes + " bytes";
            }
            return result;
        }
    }
}
