// KKS RT Bridge, the skin line (2026-11-03; a panel button that records the characters' places and turns and the
// camera, exported, so an artefact seen at one angle can be found again): the panel's 记录当前画面 writes what the screen shows
// now to UserData\kks_rt\repro_<time>.txt - the camera, every shown character (card, outfit, clothes states, root, animator
// state), the H scene's position, state and speed, the map and the time of day, the skin's debug view - followed by a render bot
// job (tools/rtbot) that loads the same and puts the camera back (cameraviews=, in the heroine's root's own space, so a different
// H point still frames her as the user saw her). Reads only; changes nothing in the game.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class SceneRecord
    {
        internal static string LastPath = "";
        internal static float LastAt = -1f;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        private static string F(float v) => v.ToString("0.#####", Inv);
        private static string V(Vector3 v) => F(v.x) + "," + F(v.y) + "," + F(v.z);
        private static string Q(Quaternion q) => F(q.x) + "," + F(q.y) + "," + F(q.z) + "," + F(q.w);

        internal static string Capture(ManualLogSource log, int skinDebugView)
        {
            try
            {
                Camera camera = Camera.main;
                if (camera == null)
                {
                    log.LogInfo("Skin: scene record: no main camera");
                    return "";
                }
                var text = new StringBuilder();
                var job = new List<string>();
                string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", Inv);
                text.AppendLine("# KKS RT Bridge scene record " + stamp + " (the panel's 记录当前画面; docs: managed/SceneRecord.cs)");

                // the camera
                Transform cam = camera.transform;
                text.AppendLine("camera.position=" + V(cam.position));
                text.AppendLine("camera.rotation=" + Q(cam.rotation));
                text.AppendLine("camera.euler=" + V(cam.eulerAngles));
                text.AppendLine("camera.fov=" + F(camera.fieldOfView) + " near=" + F(camera.nearClipPlane) + " far=" + F(camera.farClipPlane) +
                                " size=" + camera.pixelWidth + "x" + camera.pixelHeight);

                // the map and the time of day
                int mapNo = -1;
                string mapName = "";
                try
                {
                    BaseMap map = UnityEngine.Object.FindObjectOfType<BaseMap>();
                    if (map != null)
                    {
                        mapNo = map.no;
                        if (map.infoDic != null && map.infoDic.TryGetValue(mapNo, out MapInfo.Param info) && info != null)
                            mapName = info.MapName;
                    }
                }
                catch (Exception)
                {
                }
                int timeZone = -1;
                try
                {
                    timeZone = RtBridgePlugin.FreeHTimeZone(UnityEngine.Object.FindObjectOfType<HSceneProc>());
                }
                catch (Exception)
                {
                }
                // the main game's time of day (its Cycle) when this is not Free H: night maps to Free H's 3
                string cycle = "";
                try
                {
                    ActionScene action = UnityEngine.Object.FindObjectOfType<ActionScene>();
                    if (action != null && action.Cycle != null)
                        cycle = action.Cycle.nowType.ToString();
                }
                catch (Exception)
                {
                }
                if (timeZone < 0 && cycle.Length > 0)
                {
                    string c = cycle.ToLowerInvariant();
                    timeZone = c.Contains("night") ? 3 : c.Contains("evening") || c.Contains("after") ? 2 : c.Contains("morning") ? 0 : 1;
                }
                text.AppendLine("map=" + mapNo + " " + mapName);
                text.AppendLine("timezone=" + timeZone + " (0 morning, 1 noon, 2 evening, 3 night)" + (cycle.Length > 0 ? " main game cycle " + cycle : ""));

                // every light on: the key light under the H scene's camera turns with the camera, and its turn and strength are the
                // game's settings: what the bot needs to light the scene as the user saw it (lights= below)
                var lightLines = new List<string>();
                foreach (Light l in UnityEngine.Object.FindObjectsOfType<Light>())
                {
                    if (l == null || !l.enabled || !l.gameObject.activeInHierarchy)
                        continue;
                    string lightPath = l.transform.name;
                    for (Transform p = l.transform.parent; p != null && lightPath.Length < 200; p = p.parent)
                        lightPath = p.name + "/" + lightPath;
                    text.AppendLine("light '" + lightPath + "' " + l.type + " intensity=" + F(l.intensity) + " colour=" + F(l.color.r) + "," + F(l.color.g) + "," +
                                    F(l.color.b) + " shadows=" + l.shadows + " range=" + F(l.range) + " spot=" + F(l.spotAngle) + " position=" + V(l.transform.position) +
                                    " rotation=" + Q(l.transform.rotation) + " local=" + Q(l.transform.localRotation) + " mask=0x" + l.cullingMask.ToString("X8"));
                    lightLines.Add(lightPath + "@" + Q(l.transform.localRotation) + "@" + F(l.intensity) + "@" + F(l.color.r) + "," + F(l.color.g) + "," + F(l.color.b));
                }

                // the H scene
                HSceneProc h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
                string pose = "", state = "";
                float speed = -1f;
                if (h != null && h.flags != null)
                {
                    HSceneProc.AnimationListInfo now = h.flags.nowAnimationInfo;
                    state = h.flags.nowAnimStateName ?? "";
                    speed = h.flags.speedCalc;
                    if (now != null)
                        pose = h.flags.mode + "/" + now.id;
                    text.AppendLine("h.mode=" + h.flags.mode + " h.position=" + (now != null ? now.id + " " + now.nameAnimation : "-") +
                                    " h.state=" + state + " h.speedCalc=" + F(speed));
                }

                // the characters shown
                ChaControl heroine = null, male = null;
                foreach (ChaControl c in UnityEngine.Object.FindObjectsOfType<ChaControl>().OrderBy(c => c.GetInstanceID()))
                {
                    if (c == null || c.chaFile == null)
                        continue;
                    if (c.sex == 1 && c.visibleAll && heroine == null)
                        heroine = c;
                    if (c.sex == 0 && male == null)
                        male = c;
                    Transform root = c.transform;
                    string clothes = c.fileStatus != null && c.fileStatus.clothesState != null ? string.Join(",", c.fileStatus.clothesState.Select(b => b.ToString()).ToArray()) : "";
                    string anim = "";
                    try
                    {
                        if (c.animBody != null)
                        {
                            AnimatorStateInfo s = c.animBody.GetCurrentAnimatorStateInfo(0);
                            anim = " animator.hash=" + s.fullPathHash + " animator.time=" + F(s.normalizedTime);
                        }
                    }
                    catch (Exception)
                    {
                    }
                    text.AppendLine("character " + (c.sex == 1 ? "female" : "male") + " '" + c.chaFile.parameter.fullname + "' card=" + c.chaFile.charaFileName +
                                    " shown=" + c.visibleAll + " simple=" + c.fileStatus.visibleSimple + " root=" + V(root.position) + " turn=" + Q(root.rotation) +
                                    " outfit=" + c.fileStatus.coordinateType + " clothes=" + clothes + anim);
                }

                // the render bot job
                job.Add("# recorded " + stamp + " in the game (the panel's 记录当前画面): the same scene, the camera put back");
                job.Add("name=repro_" + stamp);
                job.Add("mode=freeh");
                if (heroine != null)
                {
                    string card = FindCard(heroine.chaFile.charaFileName, 1);
                    // the main game keeps no card file name: a card named like her (her full name in the file's name)
                    if (card.Length == 0)
                        card = FindCardByName(heroine.chaFile.parameter.fullname, 1);
                    job.Add("heroine=" + (card.Length > 0 ? card : heroine.chaFile.charaFileName + "   # card not found under UserData\\chara\\female: give its path"));
                    job.Add("outfit=" + heroine.fileStatus.coordinateType);
                    byte[] cs = heroine.fileStatus.clothesState;
                    bool nude = cs != null && cs.Length > 1 && cs[0] >= 3 && cs[1] >= 3;
                    if (nude)
                        job.Add("nude=1");
                }
                if (mapNo >= 0)
                    job.Add("map=" + mapNo);
                if (timeZone >= 0)
                    job.Add("timezone=" + timeZone);
                job.Add("shots=bodyonly");
                job.Add("settle=6");
                job.Add("pershot=1");
                job.Add("holdeye=1");
                if (pose.Length > 0)
                    job.Add("pose=" + pose);
                if (state.Length > 0 && state != "Idle")
                    job.Add("hmotion=" + state + (speed >= 0f ? "@" + F(Mathf.Clamp01(speed)) : ""));
                if (male != null && male.fileStatus.visibleSimple)
                    job.Add("malesilhouette=" + F(male.fileStatus.simpleColor.a));
                job.Add("set=Skin|Debug view|" + skinDebugView);
                if (heroine != null)
                {
                    Transform root = heroine.transform;
                    Vector3 local = root.InverseTransformPoint(cam.position);
                    Quaternion turn = Quaternion.Inverse(root.rotation) * cam.rotation;
                    // focus: how far ahead the heroine's chest is along the view (the bot's depth of field is off; for its log)
                    Transform chest = heroine.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == "cf_j_spine03");
                    float focus = chest != null ? Mathf.Max(Vector3.Dot(chest.position - cam.position, cam.forward), 0.05f) : 0.7f;
                    job.Add("cameraviews=view@" + V(local) + "@" + Q(turn) + "@" + F(camera.fieldOfView) + "@" + F(focus));
                }
                if (lightLines.Count > 0)
                    job.Add("lights=" + string.Join("|", lightLines.ToArray()));
                text.AppendLine();
                text.AppendLine("# the render bot job (tools/rtbot/jobs/<name>.txt; run_jobs.ps1 -Jobs <name>):");
                foreach (string line in job)
                    text.AppendLine(line);

                string dir = Path.Combine(Path.Combine(BepInEx.Paths.GameRootPath, "UserData"), "kks_rt");
                Directory.CreateDirectory(dir);
                string path = Path.Combine(dir, "repro_" + stamp + ".txt");
                File.WriteAllText(path, text.ToString(), new UTF8Encoding(false));
                LastPath = path;
                LastAt = Time.realtimeSinceStartup;
                log.LogInfo("Skin: scene record: " + path + " (camera at " + cam.position.ToString("F3") + ", " + (heroine != null ? heroine.name : "no heroine") +
                            ", position " + (pose.Length > 0 ? pose : "-") + " " + state + ")");
                return path;
            }
            catch (Exception e)
            {
                log.LogWarning("Skin: scene record: " + e.GetType().Name + ": " + e.Message);
                return "";
            }
        }

        private static string FindCardByName(string fullName, int sex)
        {
            try
            {
                string name = (fullName ?? "").Trim();
                if (name.Length < 2)
                    return "";
                string dir = Path.Combine(Path.Combine(Path.Combine(BepInEx.Paths.GameRootPath, "UserData"), "chara"), sex == 1 ? "female" : "male");
                if (!Directory.Exists(dir))
                    return "";
                return Directory.GetFiles(dir, "*.png", SearchOption.AllDirectories)
                                .Where(f => Path.GetFileNameWithoutExtension(f).IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0)
                                .OrderBy(f => Path.GetFileName(f).Length).FirstOrDefault() ?? "";
            }
            catch (Exception)
            {
                return "";
            }
        }

        // the card's path under UserData\chara\<female|male> by its file name (the bot loads a card by path)
        private static string FindCard(string fileName, int sex)
        {
            try
            {
                if (string.IsNullOrEmpty(fileName))
                    return "";
                string name = fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? fileName : fileName + ".png";
                string dir = Path.Combine(Path.Combine(Path.Combine(BepInEx.Paths.GameRootPath, "UserData"), "chara"), sex == 1 ? "female" : "male");
                if (!Directory.Exists(dir))
                    return "";
                string found = Directory.GetFiles(dir, Path.GetFileName(name), SearchOption.AllDirectories).FirstOrDefault();
                return found ?? "";
            }
            catch (Exception)
            {
                return "";
            }
        }
    }
}
