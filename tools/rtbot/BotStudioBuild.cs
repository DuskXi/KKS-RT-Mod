// KKS render bot, 2026-12-13 (to compare with the card authors' pictures under one condition, their shaders, pose, scene
// and light set up again): a studio scene built by a script - one character in a pose, a map or a plain background, the studio's
// camera light, its effects, the camera on a bone - and saved as a scene file, so the plain game and the bridge load the same one.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using BepInEx;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        // 2026-12-13 (the skin line: the authors' pictures are taken in rooms, the empty scene's black background left ours without
        // any light from around): the studio's maps, to build the scene in one
        [BotCommand("studiomaps", Doc = "The studio only: its maps (number and name) whose name holds the text. Result: maps.")]
        [BotParam("match", "string", Doc = "part of a name; empty: all")]
        private IEnumerator CmdStudioMaps(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studiomaps is the studio's");
            string match = call.Args.TryGetValue("match", out object m) ? Convert.ToString(m) : "";
            var found = new List<string>();
            foreach (var map in Studio.Info.Instance.dicMapLoadInfo.OrderBy(p => p.Key))
            {
                string line = map.Key + " " + map.Value.name;
                if (line.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0)
                    found.Add(line);
            }
            call.Result["maps"] = found;
            yield break;
        }

        // 2026-12-13 (the skin line): where a map's furniture is, to seat a character on it (studiobuild's place)
        [BotCommand("studiofind", Doc = "The studio only: the loaded scene's renderers whose name or parents' names hold one of the texts " +
                                        "(comma separated), at most 80: name path, bounds centre x,y,z and size x,y,z (m), the object's yaw. Result: objects.")]
        [BotParam("match", "string", Doc = "parts of names, comma separated (bench,chair,sofa,isu,bed)")]
        private IEnumerator CmdStudioFind(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studiofind is the studio's");
            string[] wanted = call.Need("match").ToString().Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
            var found = new List<string>();
            foreach (Renderer renderer in FindObjectsOfType<Renderer>())
            {
                if (found.Count >= 80)
                    break;
                Transform at = renderer.transform;
                string path = at.name;
                for (Transform up = at.parent; up != null && path.Length < 160; up = up.parent)
                    path = up.name + "/" + path;
                if (path.IndexOf("chaF_", StringComparison.OrdinalIgnoreCase) >= 0 || path.IndexOf("chaM_", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue; // a character's parts
                if (!wanted.Any(w => path.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0))
                    continue;
                Bounds b = renderer.bounds;
                found.Add(string.Format(CultureInfo.InvariantCulture, "{0} | centre {1:0.00},{2:0.00},{3:0.00} | size {4:0.00},{5:0.00},{6:0.00} | yaw {7:0}",
                                        path, b.center.x, b.center.y, b.center.z, b.size.x, b.size.y, b.size.z, at.eulerAngles.y));
            }
            call.Result["objects"] = found;
            yield break;
        }

        [BotCommand("studioposes", Doc = "The studio only: its poses (group/category/number and name) whose name, category or group holds the " +
                                         "text, at most 200. Result: poses.")]
        [BotParam("match", "string", Doc = "part of a name; empty: all")]
        private IEnumerator CmdStudioPoses(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studioposes is the studio's");
            string match = call.Args.TryGetValue("match", out object m) ? Convert.ToString(m) : "";
            var found = new List<object>();
            foreach (KeyValuePair<int, Dictionary<int, Dictionary<int, Studio.Info.AnimeLoadInfo>>> group in Studio.Info.Instance.dicAnimeLoadInfo)
                foreach (KeyValuePair<int, Dictionary<int, Studio.Info.AnimeLoadInfo>> category in group.Value)
                    foreach (KeyValuePair<int, Studio.Info.AnimeLoadInfo> pose in category.Value)
                    {
                        string groupName = Studio.Info.Instance.dicAGroupCategory.TryGetValue(group.Key, out Studio.Info.GroupInfo g) ? g.name : "";
                        string categoryName = g != null && g.dicCategory.TryGetValue(category.Key, out string c) ? c : "";
                        string line = group.Key + "/" + category.Key + "/" + pose.Key + " " + groupName + " | " + categoryName + " | " + pose.Value.name;
                        if (found.Count < 200 && line.IndexOf(match, StringComparison.OrdinalIgnoreCase) >= 0)
                            found.Add(line);
                    }
            call.Result["poses"] = found;
            yield break;
        }

        // where the studio's character light points, read off the scene: lightForward the way its rays travel (world), lightElevation
        // the height of its source above the horizon in degrees (negative: it shines upwards, from below), lightNode the two nodes' turns
        internal static void StudioLightReadback(BotCall call)
        {
            foreach (Light lamp in FindObjectsOfType<Light>())
            {
                bool charas = false;
                for (Transform t = lamp.transform; t != null && !charas; t = t.parent)
                    charas = t.name == "Light Chara";
                if (!charas || lamp.type != LightType.Directional)
                    continue;
                Vector3 f = lamp.transform.forward;
                call.Result["lightForward"] = f.x.ToString("0.000", CultureInfo.InvariantCulture) + "," + f.y.ToString("0.000", CultureInfo.InvariantCulture) + "," +
                                              f.z.ToString("0.000", CultureInfo.InvariantCulture);
                call.Result["lightElevation"] = Math.Round(Mathf.Asin(Mathf.Clamp(-f.y, -1f, 1f)) * Mathf.Rad2Deg, 1);
                call.Result["lightNode"] = lamp.transform.name + " local " + lamp.transform.localEulerAngles.ToString("0.0") + " under " +
                                           (lamp.transform.parent != null ? lamp.transform.parent.name + " local " + lamp.transform.parent.localEulerAngles.ToString("0.0") : "nothing");
                return;
            }
        }

        [BotCommand("studiobuild", Doc = "The studio only: an empty scene with one character in a pose under the studio's own light, saved into " +
                                         "UserData/Studio/scene/_kksrt_test. Result: the file. Load it with studioscene.")]
        [BotParam("card", "string", Doc = "the character's .png, relative to UserData/chara/female, or a full path")]
        [BotParam("outfit", "int", Doc = "the coordinate, 0 - 6")]
        [BotParam("pose", "string", Doc = "group/category/number (studioposes)")]
        [BotParam("posetime", "number", Doc = "where in the pose's clip it stands still, 0 - 1 (default 0)")]
        [BotParam("map", "int", Doc = "the studio's map number (default -1: none)")]
        [BotParam("place", "string", Doc = "where the character stands, x,y,z,yaw (default 0,0,0,0)")]
        [BotParam("light", "string", Doc = "the studio's character light: X,Y,intensity,r,g,b - X and Y the panel's two sliders, written into the scene's data. Where the light points in the loaded scene: studioscene's lightForward / lightElevation (docs/bot/API.md: under the bridge the angles do not move it at present)")]
        [BotParam("background", "string", Doc = "a picture of UserData/bg, or r,g,b")]
        [BotParam("effects", "string", Doc = "SceneInfo fields name=value;... (enableBloom, bloomIntensity, enableVignette, enableDepth, aceNo, ...)")]
        [BotParam("bone", "string", Doc = "what the camera looks at (default cf_J_Nose_tip)")]
        [BotParam("offset", "string", Doc = "the point looked at moved by right,up (m, against the camera)")]
        [BotParam("camera", "string", Doc = "distance,yaw about the character (0 from the front),pitch (down positive),roll,field of view")]
        [BotParam("more", "string", Doc = "further characters: card|outfit|group/category/number|posetime|x,y,z,yaw; ... (2026-12-14, the skin line's stage-end scene)")]
        [BotParam("lights", "string", Doc = "studio lights: kind (0 directional, 1 point, 2 spot)|x,y,z|rx,ry|intensity|r,g,b|range|spot angle; ...")]
        private IEnumerator CmdStudioBuild(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studiobuild is the studio's");
            string Text(string key, string otherwise) => call.Args.TryGetValue(key, out object v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : otherwise;
            float[] Numbers(string key, string otherwise) =>
                Text(key, otherwise).Split(',').Select(p => float.Parse(p.Trim(), CultureInfo.InvariantCulture)).ToArray();
            string card = call.Need("card").ToString();
            string full = Path.IsPathRooted(card) ? card : Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "chara"), Path.Combine("female", card));
            if (!File.Exists(full))
                throw new FileNotFoundException("no card " + full);
            Studio.Studio studio = Studio.Studio.Instance;
            studio.InitScene(false);
            yield return null;
            int map = int.Parse(Text("map", "-1"), CultureInfo.InvariantCulture);
            if (map >= 0)
            {
                studio.AddMap(map, true, true, false);
                float since = Time.realtimeSinceStartup;
                var maps = FindObjectOfType<Studio.Map>();
                yield return null;
                while (maps != null && maps.isLoading && Time.realtimeSinceStartup - since < 60f)
                    yield return null;
            }
            studio.AddFemale(full);
            yield return new WaitForSecondsRealtime(2f);
            Studio.OCIChar one = studio.dicObjectCtrl.Values.OfType<Studio.OCIChar>().FirstOrDefault();
            if (one == null)
                throw new InvalidOperationException("the character did not come: " + full);
            one.SetCoordinateInfo((ChaFileDefine.CoordinateType)int.Parse(Text("outfit", "0"), CultureInfo.InvariantCulture), true);
            yield return new WaitForSecondsRealtime(2f);
            int[] pose = call.Need("pose").ToString().Split('/').Select(int.Parse).ToArray();
            one.LoadAnime(pose[0], pose[1], pose[2], float.Parse(Text("posetime", "0"), CultureInfo.InvariantCulture));
            one.animeSpeed = 0f; // a still: both sides take the same picture
            float[] place = Numbers("place", "0,0,0,0");
            one.objectInfo.changeAmount.pos = new Vector3(place[0], place[1], place[2]);
            one.objectInfo.changeAmount.rot = new Vector3(0f, place[3], 0f);
            one.ChangeLookNeckPtn(3); // as the pose has it
            one.ChangeLookEyesPtn(1, false); // at the camera

            foreach (string entry in Text("more", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split('|');
                string path = Path.IsPathRooted(f[0].Trim()) ? f[0].Trim() : Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "chara"), Path.Combine("female", f[0].Trim()));
                if (!File.Exists(path))
                    throw new FileNotFoundException("no card " + path);
                var before = new HashSet<Studio.OCIChar>(studio.dicObjectCtrl.Values.OfType<Studio.OCIChar>());
                studio.AddFemale(path);
                yield return new WaitForSecondsRealtime(2f);
                Studio.OCIChar next = studio.dicObjectCtrl.Values.OfType<Studio.OCIChar>().FirstOrDefault(c => !before.Contains(c));
                if (next == null)
                    throw new InvalidOperationException("the character did not come: " + path);
                next.SetCoordinateInfo((ChaFileDefine.CoordinateType)int.Parse(f[1], CultureInfo.InvariantCulture), true);
                yield return new WaitForSecondsRealtime(2f);
                int[] p = f[2].Split('/').Select(int.Parse).ToArray();
                next.LoadAnime(p[0], p[1], p[2], float.Parse(f[3], CultureInfo.InvariantCulture));
                next.animeSpeed = 0f;
                float[] at = f[4].Split(',').Select(v => float.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();
                next.objectInfo.changeAmount.pos = new Vector3(at[0], at[1], at[2]);
                next.objectInfo.changeAmount.rot = new Vector3(0f, at[3], 0f);
                next.ChangeLookNeckPtn(3);
            }
            foreach (string entry in Text("lights", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] f = entry.Split('|');
                Studio.OCILight lamp = Studio.AddObjectLight.Add(int.Parse(f[0].Trim()));
                if (lamp == null)
                    throw new ArgumentException("no studio light of kind " + f[0]);
                float[] at = f[1].Split(',').Select(v => float.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();
                lamp.objectInfo.changeAmount.pos = new Vector3(at[0], at[1], at[2]);
                float[] r = f[2].Split(',').Select(v => float.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();
                lamp.objectInfo.changeAmount.rot = new Vector3(r[0], r[1], 0f);
                lamp.SetIntensity(float.Parse(f[3], CultureInfo.InvariantCulture), true);
                float[] c = f[4].Split(',').Select(v => float.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();
                lamp.SetColor(new Color(c[0], c[1], c[2]));
                if (f.Length > 5 && f[5].Trim().Length > 0)
                    lamp.SetRange(float.Parse(f[5], CultureInfo.InvariantCulture), true);
                if (f.Length > 6 && f[6].Trim().Length > 0)
                    lamp.SetSpotAngle(float.Parse(f[6], CultureInfo.InvariantCulture), true);
                lamp.SetShadow(true);
                yield return null;
            }

            Studio.SceneInfo scene = studio.sceneInfo;
            float[] light = Numbers("light", "0,0,1,1,1,1");
            scene.charaLight.rot[0] = light[0];
            scene.charaLight.rot[1] = light[1];
            scene.charaLight.intensity = light[2];
            scene.charaLight.color = new Color(light[3], light[4], light[5]);
            scene.charaLight.shadow = true;
            // 2026-12-14 (the material line's frame diagnosis): Reflect() turns the parent node 'Light Chara', while loading a scene
            // sets the saved angles on the light itself - built and then loaded in one process the two added up (62,-28: 22 degrees
            // under the horizon as built, 64 as loaded; loaded in a fresh process, one of them). The angles go into the scene's
            // data only, the parent is put back to no turn, and the scene as loaded (studioscene) is the one pictured: its
            // result carries where the light then points (lightForward, lightElevation, lightNode)
            foreach (Transform t in Resources.FindObjectsOfTypeAll<Transform>())
                if (t.name == "Light Chara" && t.gameObject.scene.IsValid())
                    t.localRotation = Quaternion.identity;
            foreach (string effect in Text("effects", "").Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] part = effect.Split('=');
                System.Reflection.FieldInfo field = typeof(Studio.SceneInfo).GetField(part[0].Trim());
                if (field == null)
                    throw new ArgumentException("SceneInfo has no " + part[0]);
                field.SetValue(scene, Convert.ChangeType(part[1].Trim(), field.FieldType, CultureInfo.InvariantCulture));
            }
            foreach (Studio.SystemButtonCtrl buttons in Resources.FindObjectsOfTypeAll<Studio.SystemButtonCtrl>())
                buttons.UpdateInfo();
            string background = Text("background", "");
            if (background.Contains(","))
            {
                float[] c = Numbers("background", "");
                Camera.main.backgroundColor = new Color(c[0], c[1], c[2]);
            }
            else if (background.Length > 0)
            {
                var ground = FindObjectOfType<Studio.BackgroundCtrl>();
                if (ground != null && ground.Load(background))
                    scene.background = background;
            }
            yield return new WaitForSecondsRealtime(1.5f);

            float[] camera = Numbers("camera", "0.6,0,0,0,23");
            Transform bone = FindBone(one.charInfo, Text("bone", "cf_J_Nose_tip"));
            Quaternion turn = Quaternion.Euler(camera[2], one.charInfo.transform.eulerAngles.y + 180f + camera[1], camera[3]);
            float[] offset = Numbers("offset", "0,0");
            studio.cameraCtrl.Import(new Studio.CameraControl.CameraData
            {
                pos = bone.position + turn * new Vector3(offset[0], offset[1], 0f),
                rotate = turn.eulerAngles,
                distance = new Vector3(0f, 0f, -camera[0]),
                parse = camera[4]
            });
            yield return new WaitForSecondsRealtime(1f);
            IEnumerator save = CmdStudioSave(call);
            while (save.MoveNext())
                yield return save.Current;
        }

        private static Transform FindBone(ChaControl character, string name)
        {
            Transform found = character.GetComponentsInChildren<Transform>(true).FirstOrDefault(t => t.name == name);
            if (found == null)
                throw new ArgumentException("no bone " + name);
            return found;
        }
    }
}
