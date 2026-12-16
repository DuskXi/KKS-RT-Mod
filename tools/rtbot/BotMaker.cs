// KKS RT render bot, 2026-11-12 (the creator tools line): the character maker as a kept scene. From the title, as the
// title's female maker button does (TitleScene.OnCustomFemale): a new woman in the maker, kept for shots (shots=default: the
// maker's camera) and for the bridge's test settings (the creator tools' picks and edits). Not H: the maker's new woman is dressed.

using System;
using System.Collections;
using System.Globalization;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        [BotCommand("maker", Doc = "From the title into the character maker with a new woman (the title's female maker button) and keeps it " +
                                   "for shots (shots=default: the maker's camera). Result: the character's name and how long it took.")]
        [BotParam("settle", "number", Doc = "the most s to wait once the maker is up (default 15): it ends sooner once the bridge has taken the " +
                                            "character's materials over and taken nothing more for 2 s (at least 3 s)")]
        private IEnumerator CmdMaker(BotCall call)
        {
            if (InStudio)
                throw new InvalidOperationException("the maker is the game's, not the studio's");
            IEnumerator title = CmdTitle(call);
            while (title.MoveNext())
                yield return title.Current;
            title = ToTitle(false); // the maker is the title's own button (2026-12-13: the title command may stay on the host's stage)
            while (title.MoveNext())
                yield return title.Current;
            var titleScene = FindObjectOfType<TitleScene>();
            if (titleScene == null)
                throw new InvalidOperationException("not at the title");
            Log("==== maker (kept): a new woman");
            float started = Time.realtimeSinceStartup, loadedAt = Time.unscaledTime;
            titleScene.OnCustomFemale();
            ChaCustom.CustomBase custom = null;
            while (Time.realtimeSinceStartup - started < 90f)
            {
                custom = FindObjectOfType<ChaCustom.CustomBase>();
                if (custom != null && custom.chaCtrl != null && custom.chaCtrl.objBody != null && !Loading)
                    break;
                yield return null;
            }
            if (custom == null || custom.chaCtrl == null)
                throw new TimeoutException("the maker did not come up within 90 s");
            Log("maker up after " + (Time.realtimeSinceStartup - started).ToString("0.0", CultureInfo.InvariantCulture) + " s");
            float settle = call.Args.TryGetValue("settle", out object s) ? Convert.ToSingle(s, CultureInfo.InvariantCulture) : 15f;
            float waitFrom = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - waitFrom < settle)
            {
                float last = Shader.GetGlobalFloat("_KKSU_LastTakeover");
                if (Time.realtimeSinceStartup - waitFrom >= 3f && last >= loadedAt && Time.unscaledTime - last >= 2f)
                    break;
                yield return null;
            }
            Log("maker settled after " + (Time.realtimeSinceStartup - waitFrom).ToString("0.0", CultureInfo.InvariantCulture) + " s");
            var job = new Job { Name = "maker", Stay = true };
            _job = job;
            _scene = job;
            _sceneIsH = false;
            _sceneCamera = Camera.main;
            _sceneHeroine = custom.chaCtrl;
            if (_sceneCamera == null)
                throw new InvalidOperationException("the maker has no main camera");
            string name;
            try { name = custom.chaCtrl.fileParam.fullname; }
            catch (Exception) { name = custom.chaCtrl.name; }
            call.Result["character"] = name;
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - started, 1);
        }

        // 2026-11-14 (VRAM line): the maker's coordinate switch, through the game's own call (ChangeCoordinateTypeAndReload, as
        // the maker's coordinate buttons reach it), for the check of the dropped-composite release in the maker
        [BotCommand("makeroutfit", Doc = "In the kept maker (maker first): switches the character to another of her coordinates (0-3, more " +
                                         "with MoreOutfits) the way the maker's coordinate buttons do. Result: the coordinate now and seconds.")]
        [BotParam("outfit", "int", Doc = "the coordinate to switch to")]
        private IEnumerator CmdMakerOutfit(BotCall call)
        {
            var custom = FindObjectOfType<ChaCustom.CustomBase>();
            if (custom == null || custom.chaCtrl == null)
                throw new InvalidOperationException("not in the maker: maker first");
            int outfit = (int)call.Num("outfit", -1);
            if (outfit < 0 || outfit >= custom.chaCtrl.chaFile.coordinate.Length)
                throw new ArgumentException("outfit: 0 to " + (custom.chaCtrl.chaFile.coordinate.Length - 1));
            float started = Time.realtimeSinceStartup;
            custom.chaCtrl.ChangeCoordinateTypeAndReload((ChaFileDefine.CoordinateType)outfit, true);
            yield return null;
            yield return new WaitForSecondsRealtime(0.5f);
            call.Result["outfit"] = (int)custom.chaCtrl.fileStatus.coordinateType;
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - started, 2);
        }
    }
}
