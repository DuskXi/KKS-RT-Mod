// KKSR Host, WP9 trial T4 (docs/standalone/控制反转规划.md 8.2, 8.3): Free H entered without the title's Free H menu.
//
//   enterFreeH {card, map, timeZone, outfit, hideMale}
//
// The menu's start button (FreeHScene::<Start>b__116_28, read in its IL) does nothing but this: an ActionGame.H.OpenHData on
// Manager.Scene.commonSpace with its Data filled from the menu's choices, isLoad = true, isAsync = false, isFade = false,
// fadeType = 1; the component's Start (OpenData.Start) then asks Manager.Scene for the "H" level, which loads "HProc", whose
// HSceneProc.Start builds the scene. Here the same component is made from the title with the same fields; the choices the menu
// would show come from what the FreeHDefaults plugin left on commonSpace (FreeH.FreeHBackData: the player, the status, the
// stage, discovery), as the bot's path takes them. The menu's own scene, its UI and the bot's 2 s wait are what is left out.
// Then as the bot does after "H scene loaded": the male hidden, the heroine in the outfit asked for (ChangeCoordinateTypeAndReload)
// with all clothes on.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace KKSR.Host
{
    internal static class FreeHTrial
    {
        internal static void Register()
        {
            HostCommands.Register("enterFreeH", EnterFreeH);
            HostCommands.Register("hState", HState);
            HostCommands.Register("openHData", OpenHDataNow);
            HostCommands.Register("findNamed", FindNamed);
            try
            {
                var harmony = new HarmonyLib.Harmony("kksr.host.trials.freeh");
                MethodInfo start = typeof(ActionGame.H.OpenHData).GetMethod("Start", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                                   ?? typeof(OpenData).GetMethod("Start", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                harmony.Patch(start, prefix: new HarmonyLib.HarmonyMethod(typeof(FreeHTrial), nameof(StartPrefix)));
            }
            catch (Exception e)
            {
                HostPlugin.Log?.LogWarning("KKSR Host: OpenHData.Start not watched: " + e.Message);
            }
        }

        // findNamed {name}: the objects of that name (active or not): their paths, active flags; the frame and the time
        private static IEnumerator FindNamed(Dictionary<string, object> request, JObj result)
        {
            string name = HostCommands.Str(request, "name", "");
            var found = new List<object>();
            foreach (Transform t in Resources.FindObjectsOfTypeAll<Transform>())
                if (t != null && t.name == name && t.gameObject.scene.IsValid())
                {
                    string path = t.name;
                    for (Transform p = t.parent; p != null && path.Length < 400; p = p.parent)
                        path = p.name + "/" + path;
                    found.Add(path + (t.gameObject.activeInHierarchy ? "" : " (inactive)"));
                }
            result["found"] = found;
            result["frame"] = Time.frameCount;
            result["time"] = Math.Round(Time.realtimeSinceStartup, 2);
            yield break;
        }

        // what each OpenHData carried as it started (the menu's or ours): read by openHData
        private static readonly List<object> Started = new List<object>();

        private static void StartPrefix(object __instance)
        {
            try
            {
                if (__instance is ActionGame.H.OpenHData o)
                    Started.Add(Describe(o));
            }
            catch (Exception)
            {
            }
        }

        // openHData: the Data of the OpenHData on commonSpace (the menu's, after the bot's entry; ours after enterFreeH)
        private static IEnumerator OpenHDataNow(Dictionary<string, object> request, JObj result)
        {
            result["started"] = new List<object>(Started);
            Started.Clear();
            yield break;
        }

        private static JObj Describe(ActionGame.H.OpenHData o)
        {
            {
                var j = new JObj();
                j["component"] = Plain(o);
                var d = o.data as ActionGame.H.OpenHData.Data;
                if (d != null)
                {
                    j["data"] = Plain(d);
                    j["peepCategory"] = d.peepCategory != null ? string.Join(",", d.peepCategory.Select(x => x.ToString()).ToArray()) : "null";
                    j["females"] = d.lstFemale != null ? d.lstFemale.Count : -1;
                    if (d.lstFemale != null && d.lstFemale.Count > 0 && d.lstFemale[0] != null)
                    {
                        j["heroine"] = Plain(d.lstFemale[0]);
                        ChaFileControl cf = d.lstFemale[0].charFile;
                        ChaFileStatus st = cf?.status;
                        if (st != null)
                        {
                            j["status"] = Plain(st);
                            j["showAccessory"] = st.showAccessory != null ? string.Join("", st.showAccessory.Select(b => b ? "1" : "0").ToArray()) : "null";
                            j["clothesState"] = st.clothesState != null ? string.Join(",", st.clothesState.Select(b => b.ToString()).ToArray()) : "null";
                        }
                        if (cf != null)
                        {
                            j["charFileHash"] = cf.GetHashCode();
                            j["coordinates"] = cf.coordinate != null ? cf.coordinate.Length : -1;
                            j["accessoryParts"] = cf.coordinate != null
                                ? string.Join(" | ", cf.coordinate.Select(c => c?.accessory?.parts != null ? c.accessory.parts.Count(p => p != null && p.type != 120).ToString() : "-").ToArray())
                                : "";
                        }
                    }
                    if (d.player != null)
                        j["player"] = Plain(d.player);
                }
                return j;
            }
        }

        // the plain fields of an object (numbers, text, enums, vectors), for comparing two H scenes
        private static JObj Plain(object o)
        {
            var j = new JObj();
            if (o == null)
                return j;
            for (Type t = o.GetType(); t != null && t != typeof(MonoBehaviour) && t != typeof(object); t = t.BaseType)
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.Name.Contains("<") || j.Count > 400)
                        continue;
                    object v;
                    try { v = f.GetValue(o); } catch (Exception) { continue; }
                    string key = t.Name + "." + f.Name;
                    if (v == null)
                        continue;
                    if (v is bool || v is int || v is string || v is long || v is byte || v is short)
                        j[key] = v;
                    else if (v is float fv)
                        j[key] = Math.Round(fv, 4);
                    else if (v is double dv)
                        j[key] = Math.Round(dv, 4);
                    else if (v is Enum)
                        j[key] = v.ToString();
                    else if (v is Vector3 v3)
                        j[key] = string.Format("{0:F3},{1:F3},{2:F3}", v3.x, v3.y, v3.z);
                }
            return j;
        }

        // hState: the H scene's state - the flags (mode, animation, the point), the animation playing, where she and the camera are
        private static IEnumerator HState(Dictionary<string, object> request, JObj result)
        {
            HSceneProc h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
            if (h == null)
                throw new Exception("no H scene");
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            object flags = typeof(HSceneProc).GetField("flags", any)?.GetValue(h);
            result["flags"] = Plain(flags);
            object anim = flags?.GetType().GetField("nowAnimationInfo", any)?.GetValue(flags);
            result["animation"] = Plain(anim);
            var females = typeof(HSceneProc).GetField("lstFemale", any)?.GetValue(h) as List<ChaControl>;
            var chars = new List<object>();
            foreach (ChaControl c in females ?? new List<ChaControl>())
            {
                var cj = new JObj();
                cj["name"] = c.chaFile.parameter.fullname;
                Vector3 p = c.transform.position, e = c.transform.eulerAngles;
                cj["position"] = string.Format("{0:F3},{1:F3},{2:F3}", p.x, p.y, p.z);
                cj["rotation"] = string.Format("{0:F1},{1:F1},{2:F1}", e.x, e.y, e.z);
                Animator a = c.animBody;
                if (a != null && a.runtimeAnimatorController != null)
                {
                    cj["controller"] = a.runtimeAnimatorController.name;
                    AnimatorStateInfo s = a.GetCurrentAnimatorStateInfo(0);
                    cj["stateHash"] = s.shortNameHash;
                }
                cj["coordinate"] = (int)c.fileStatus.coordinateType;
                cj["visible"] = c.visibleAll;
                chars.Add(cj);
            }
            result["females"] = chars;
            var male = typeof(HSceneProc).GetField("male", any)?.GetValue(h) as ChaControl;
            result["maleVisible"] = male != null && male.visibleAll;
            Camera cam = Camera.main;
            if (cam != null)
            {
                Vector3 p = cam.transform.position;
                result["camera"] = string.Format("{0:F3},{1:F3},{2:F3}", p.x, p.y, p.z);
            }
            result["scene"] = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            var loaded = new List<object>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                loaded.Add(UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).name);
            result["loadedScenes"] = loaded;
            yield break;
        }

        // FreeHScene's mode -> peepCategory table (its static int[4], initialised from <PrivateImplementationDetails>)
        private static int PeepCategory(int mode)
        {
            try
            {
                Type details = typeof(FreeHScene).Assembly.GetType("<PrivateImplementationDetails>");
                FieldInfo f = details?.GetField("CA929C9D2351FC57C977416D9EFD338439329CF5", BindingFlags.Static | BindingFlags.NonPublic);
                if (f != null)
                {
                    var table = new int[4];
                    RuntimeHelpers.InitializeArray(table, f.FieldHandle);
                    return table[mode];
                }
            }
            catch (Exception)
            {
            }
            throw new Exception("FreeHScene's peep category table not found");
        }

        private static IEnumerator EnterFreeH(Dictionary<string, object> request, JObj result)
        {
            float t0 = Time.realtimeSinceStartup;
            string card = HostCommands.Str(request, "card", "");
            int map = HostCommands.Int(request, "map", -1);
            int timeZone = HostCommands.Int(request, "timeZone", 1);
            int outfit = HostCommands.Int(request, "outfit", -1);
            bool hideMale = !request.TryGetValue("hideMale", out object hm) || !(hm is bool hmb) || hmb;
            if (!File.Exists(card))
                throw new Exception("no card " + card);
            FreeH.FreeHBackData back = Manager.Scene.commonSpace.GetComponents<FreeH.FreeHBackData>().LastOrDefault();
            if (back == null || back.player == null)
                throw new Exception("no FreeH.FreeHBackData with a player on commonSpace (FreeHDefaults not loaded, or not at the title yet)");
            var file = new ChaFileControl();
            if (!file.LoadCharaFile(card, 1, true, true))
                throw new Exception("card not loaded: " + card);
            int mode = 0; // normal
            var data = new ActionGame.H.OpenHData.Data
            {
                lstFemale = new List<SaveData.Heroine> { new SaveData.Heroine(file, false) },
                player = back.player,
                isFreeH = true,
                mapNoFreeH = map >= 0 ? map : back.map,
                peepCategory = new List<int> { PeepCategory(mode) },
                timezoneFreeH = timeZone == 4 ? 3 : timeZone,
                SecretBeachStateFreeH = timeZone,
                statusFreeH = back.statusH,
                isFound = back.discovery,
                stageFreeH1 = back.stageH1,
                stageFreeH2 = 0,
            };
            // a component from an earlier entry has run its Start already: a fresh one
            foreach (ActionGame.H.OpenHData old in Manager.Scene.commonSpace.GetComponents<ActionGame.H.OpenHData>())
                UnityEngine.Object.DestroyImmediate(old);
            var open = Manager.Scene.commonSpace.AddComponent<ActionGame.H.OpenHData>();
            open.data = data;
            open.isLoad = true;
            open.isAsync = false;
            open.isFade = false;
            PropertyInfo fade = typeof(OpenData).GetProperty("fadeType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            fade?.SetValue(open, Enum.ToObject(fade.PropertyType, 1), null);
            result["requestedAt"] = Math.Round(t0, 2);
            result["map"] = data.mapNoFreeH;
            result["timeZone"] = data.timezoneFreeH;
            result["status"] = data.statusFreeH;
            result["peepCategory"] = data.peepCategory[0];
            // the H scene up: HSceneProc there, nothing loading, every female loaded
            HSceneProc h = null;
            List<ChaControl> females = null;
            while (true)
            {
                if (Time.realtimeSinceStartup - t0 > 180f)
                    throw new Exception("the H scene was not up in 180 s");
                h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
                if (h != null && !Manager.Scene.IsNowLoading)
                {
                    females = typeof(HSceneProc).GetField("lstFemale", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(h) as List<ChaControl>;
                    if (females != null && females.Count > 0 && females.All(f => f != null && f.loadEnd))
                        break;
                }
                yield return null;
            }
            result["hLoadedSeconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
            ChaControl heroine = females[0];
            // T4 run 3: changing the outfit in the frame loadEnd turned true left an accessory's o_Mask(Clone) the bot's path
            // (3 s later) does not have. afterLoad: seconds to wait first (the bot's 3), afterLoadFrames: frames to wait first
            float afterLoad = HostCommands.Int(request, "afterLoad", 0);
            int afterLoadFrames = HostCommands.Int(request, "afterLoadFrames", 0);
            float loadedAt = Time.realtimeSinceStartup;
            for (int f = 0; f < afterLoadFrames || Time.realtimeSinceStartup - loadedAt < afterLoad; f++)
                yield return null;
            var male = typeof(HSceneProc).GetField("male", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(h) as ChaControl;
            if (hideMale && male != null)
                male.visibleAll = false;
            if (outfit >= 0 && outfit < heroine.chaFile.coordinate.Length)
                heroine.ChangeCoordinateTypeAndReload((ChaFileDefine.CoordinateType)outfit, true);
            heroine.SetClothesStateAll(0);
            // the bot's settle when ready (RtBot.SettleFor): over once the bridge took the scene's materials over and took nothing
            // for 2 s, at least 3 s, at most settle s
            float settle = HostCommands.Int(request, "settle", 0);
            float settleFrom = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - settleFrom < settle)
            {
                float last = Shader.GetGlobalFloat("_KKSU_LastTakeover");
                if (Time.realtimeSinceStartup - settleFrom >= 3f && last >= t0 && Time.unscaledTime - last >= 2f)
                    break;
                yield return null;
            }
            result["settledSeconds"] = Math.Round(Time.realtimeSinceStartup - settleFrom, 2);
            // as the bot does after its settle: the H scene takes the shoes off indoors a few frames after the load (clothesState
            // 7 and 8 = 3 in the first T4 run, 0 in the bot's)
            heroine.SetClothesStateAll(0);
            result["heroine"] = heroine.chaFile.parameter.fullname;
            result["outfit"] = (int)heroine.fileStatus.coordinateType;
            result["scene"] = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            result["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
        }
    }
}
