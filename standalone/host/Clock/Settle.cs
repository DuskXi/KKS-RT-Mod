// KKSR Host, WP9 9C (docs/standalone/控制反转规划.md 9C, 8.4): a scene settled by conditions instead of seconds.
//
//   settle {maxFrames=600, quiet=2, bonesFrames=120, eyeFrames=600, minFrames=3}
//
// Waits, frame by frame, until all of these hold at once (each one's own cap: past it, it counts as done and the record says so):
//   loaded     every active ChaControl's loadEnd, then 3 frames more (KKAPI's and Material Editor's delayed frames)
//   scenes     no scene loading: Manager.Scene.IsNowLoading false and the bridge's SceneLoads.Busy false (read by reflection)
//   rays       the bridge's native part Ready (RTB_GetState() == 1); no native part: nothing to wait for
//   pending    the rays' work still to build all zero (RTB_GetPendingWork: meshes and texture copies waiting on the budget, normals
//              queued on the workers, GPU mesh reads in flight / not issued) on two frames running
//   takeover   the bridge's material takeover at rest: `quiet` s since its last (_KKSU_LastTakeover, unscaled time; the bridge
//              scans on a timer in seconds - T2 - so this one is in seconds)
//   bones      (bones=1 only) every dynamic bone (any component whose type name starts with DynamicBone and has an m_Root)
//              moved less than 0.2 mm on two frames running. Off by default: before a hold the characters' idle animation moves
//              them every frame (9C run 1: never under 1 mm in 120 frames), and the probe's hold stops the dynamic bones itself
//   camera     the main camera still (1 cm / 0.5 degree) for as many frames as the bridge's longest temporal history (as the
//              bot's SettleBeforeShot: its Reflections / Indirect light frames kept; 24 when none)
//   eye        the bridge's eye not adapting: its own state (RtBridgePlugin._eyeMoving false, or the eye held); without that
//              field, the shown exposure (_KKSU_CameraExposure) within 0.02 stop over the last 0.5 s. (9C run 1: the 0.02-stop
//              rule flickered on its edge and kept the settle going hundreds of frames; the eye's dead zone keeps the exposure
//              still while it is not moving, so "not moving" is the state to wait for)
// Not waited for, no state to read (T5): the skin masks' worker jobs, the pubic hair / nipple bakes, the indoor lighting's
// calibration rounds.
// Answer: per condition the frame (since the start) it first held, whether it held at the end or ran into its cap; frames and
// seconds in all.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSR.Host
{
    internal static class Settle
    {
        [DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetState();
        [DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetPendingWork(int[] values, int count);

        internal static void Register()
        {
            HostCommands.Register("settle", Run);
        }

        private sealed class Condition
        {
            internal string Name;
            internal int Cap;
            internal int FirstHeld = -1, HeldRun, Drops, LastDrop = -1;
            internal bool Now, Capped;
            internal string Detail = "";
        }

        private static bool? _nativeThere;

        private static int NativeState()
        {
            if (_nativeThere == false)
                return -2;
            try
            {
                int s = RTB_GetState();
                _nativeThere = true;
                return s;
            }
            catch (Exception)
            {
                _nativeThere = false;
                return -2;
            }
        }

        private static readonly int[] Pending = new int[5];

        private static int PendingSum()
        {
            if (_nativeThere == false)
                return 0;
            try
            {
                if (RTB_GetPendingWork(Pending, Pending.Length) < 5)
                    return 0;
                return Pending.Sum();
            }
            catch (Exception)
            {
                return 0;
            }
        }

        private static PropertyInfo _sceneLoadsBusy;

        private static bool BridgeSceneLoadsBusy()
        {
            try
            {
                if (_sceneLoadsBusy == null)
                    _sceneLoadsBusy = HarmonyLib.AccessTools.TypeByName("KKSRTBridge.SceneLoads")?.GetProperty("Busy", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                return _sceneLoadsBusy != null && (bool)_sceneLoadsBusy.GetValue(null, null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // the bridge's longest temporal history in frames (the bot's SettleFramesWanted)
        private static readonly string[][] HistorySettings =
        {
            new[] { "Reflections", "Frames for rough reflections" },
            new[] { "Indirect light", "Reuse light samples: frames kept" },
            new[] { "Indirect light", "Reuse: frames kept" },
        };

        private static int HistoryFrames()
        {
            int most = 0;
            if (Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out PluginInfo info) && info.Instance != null)
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in info.Instance.Config)
                    foreach (string[] s in HistorySettings)
                        if (pair.Key.Section == s[0] && pair.Key.Key == s[1] &&
                            int.TryParse(pair.Value.GetSerializedValue(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                            most = Math.Max(most, n);
            return most > 0 ? most : 24;
        }

        // the transforms under every dynamic bone's root
        private static List<Transform> DynamicBoneTransforms()
        {
            var list = new HashSet<Transform>();
            foreach (ChaControl c in UnityEngine.Object.FindObjectsOfType<ChaControl>())
            {
                if (c == null || !c.gameObject.activeInHierarchy)
                    continue;
                foreach (MonoBehaviour m in c.GetComponentsInChildren<MonoBehaviour>(false))
                {
                    if (m == null || !m.enabled || !m.GetType().Name.StartsWith("DynamicBone", StringComparison.Ordinal))
                        continue;
                    FieldInfo root = m.GetType().GetField("m_Root", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (root?.GetValue(m) is Transform r && r != null)
                        foreach (Transform t in r.GetComponentsInChildren<Transform>(false))
                            list.Add(t);
                }
            }
            return list.ToList();
        }

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            int maxFrames = HostCommands.Int(request, "maxFrames", 600);
            float quiet = HostCommands.Int(request, "quiet", 2);
            int bonesCap = HostCommands.Int(request, "bonesFrames", 120);
            int eyeCap = HostCommands.Int(request, "eyeFrames", 600);
            int minFrames = HostCommands.Int(request, "minFrames", 3);
            bool useBones = HostCommands.Int(request, "bones", 0) != 0;
            // 2026-11-18: the bridge's eye set at once for this settle (_KKSU_EyeSnap; the exposure = the target,
            // not within the dead zone of it); eyeSnap=0 for scripts that measure the eye's adaptation itself
            bool eyeSnap = HostCommands.Int(request, "eyeSnap", 1) != 0;
            // stats=0: the bridge's numbers not read at all (the A/B of 11-18: reading them changes no picture)
            MethodInfo statsSnapshot = HostCommands.Int(request, "stats", 1) == 0 ? null :
                HarmonyLib.AccessTools.TypeByName("KKSRTBridge.BotStats")?.GetMethod("Snapshot", BindingFlags.Static | BindingFlags.Public);
            object bridge = Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out PluginInfo bridgeInfo) ? bridgeInfo.Instance : null;
            FieldInfo eyeMoving = bridge?.GetType().GetField("_eyeMoving", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo eyeEv = bridge?.GetType().GetField("_eyeEv", BindingFlags.Instance | BindingFlags.NonPublic);
            FieldInfo eyeTarget = bridge?.GetType().GetField("_eyeTargetEv", BindingFlags.Instance | BindingFlags.NonPublic);
            int historyFrames = HistoryFrames();
            float t0 = Time.realtimeSinceStartup;
            int f0 = Time.frameCount;
            var conditions = new[]
            {
                new Condition { Name = "loaded", Cap = maxFrames }, new Condition { Name = "scenes", Cap = maxFrames },
                new Condition { Name = "rays", Cap = maxFrames }, new Condition { Name = "pending", Cap = maxFrames },
                new Condition { Name = "takeover", Cap = maxFrames }, new Condition { Name = "bones", Cap = bonesCap },
                new Condition { Name = "camera", Cap = Math.Max(maxFrames, historyFrames * 3) }, new Condition { Name = "eye", Cap = eyeCap },
                new Condition { Name = "skin", Cap = maxFrames }, new Condition { Name = "lights", Cap = maxFrames },
                new Condition { Name = "white", Cap = maxFrames }, new Condition { Name = "readbacks", Cap = maxFrames },
            };
            Dictionary<string, Condition> by = conditions.ToDictionary(c => c.Name);
            int loadedAt = -1;
            List<Transform> bones = null;
            Vector3[] bonePositions = null;
            Transform camTracked = null;
            Vector3 camPos = Vector3.zero;
            Quaternion camRot = Quaternion.identity;
            int camStill = 0;
            var eyeTrail = new List<KeyValuePair<float, float>>();
            var dropLog = new List<string>();
            int frame = 0;
            float snapBefore = Shader.GetGlobalFloat("_KKSU_EyeSnap");
            if (eyeSnap)
                Shader.SetGlobalFloat("_KKSU_EyeSnap", 1f);
            try
            {
            while (true)
            {
                yield return null;
                frame = Time.frameCount - f0;
                float now = Time.realtimeSinceStartup;
                // loaded
                ChaControl[] chars = UnityEngine.Object.FindObjectsOfType<ChaControl>().Where(c => c != null && c.gameObject.activeInHierarchy).ToArray();
                bool allLoaded = chars.All(c => c.loadEnd);
                if (!allLoaded)
                    loadedAt = -1;
                else if (loadedAt < 0)
                    loadedAt = frame;
                by["loaded"].Now = allLoaded && frame - loadedAt >= 3;
                by["loaded"].Detail = chars.Length + " characters";
                // scenes
                bool sceneBusy = Manager.Scene.IsNowLoading || BridgeSceneLoadsBusy();
                by["scenes"].Now = !sceneBusy;
                // rays
                int state = NativeState();
                by["rays"].Now = state == -2 || state == 1;
                by["rays"].Detail = state == -2 ? "no native part" : "state " + state;
                // pending (two frames running)
                int pending = PendingSum();
                by["pending"].Now = pending == 0;
                by["pending"].Detail = string.Join(",", Pending.Select(x => x.ToString()).ToArray());
                // takeover
                float last = Shader.GetGlobalFloat("_KKSU_LastTakeover");
                by["takeover"].Now = Time.unscaledTime - last >= quiet;
                by["takeover"].Detail = "last " + (Time.unscaledTime - last).ToString("0.0", CultureInfo.InvariantCulture) + " s ago";
                // bones: re-collected when the characters change (a load still running)
                if (bones == null || !allLoaded)
                {
                    bones = allLoaded ? DynamicBoneTransforms() : null;
                    bonePositions = null;
                }
                if (!useBones)
                {
                    by["bones"].Now = true;
                    by["bones"].Detail = "not asked (bones=1)";
                }
                else if (bones != null)
                {
                    float most = 0f;
                    var positions = new Vector3[bones.Count];
                    for (int i = 0; i < bones.Count; i++)
                    {
                        positions[i] = bones[i] != null ? bones[i].position : Vector3.zero;
                        if (bonePositions != null)
                            most = Mathf.Max(most, (positions[i] - bonePositions[i]).magnitude);
                    }
                    by["bones"].Now = bonePositions != null && most < 0.0002f;
                    by["bones"].Detail = bones.Count + " bones, last move " + (most * 1000f).ToString("0.000", CultureInfo.InvariantCulture) + " mm";
                    bonePositions = positions;
                }
                else
                    by["bones"].Now = false;
                // camera
                Camera cam = Camera.main;
                if (cam != null)
                {
                    Transform t = cam.transform;
                    if (t != camTracked || (t.position - camPos).sqrMagnitude > 0.0001f || Quaternion.Angle(t.rotation, camRot) > 0.5f)
                    {
                        camTracked = t;
                        camPos = t.position;
                        camRot = t.rotation;
                        camStill = 0;
                    }
                    else
                        camStill++;
                }
                by["camera"].Now = camStill >= historyFrames;
                by["camera"].Detail = camStill + " of " + historyFrames + " frames still";
                // eye
                float exposure = Shader.GetGlobalFloat("_KKSU_CameraExposure");
                eyeTrail.Add(new KeyValuePair<float, float>(now, exposure));
                while (eyeTrail.Count > 1 && now - eyeTrail[1].Key >= 0.5f)
                    eyeTrail.RemoveAt(0);
                float change = -1f;
                if (eyeTrail.Count >= 4 && now - eyeTrail[0].Key >= 0.5f)
                {
                    float lo = eyeTrail.Min(e => e.Value), hi = eyeTrail.Max(e => e.Value);
                    change = lo <= 0f ? 0f : Mathf.Log(hi / lo, 2f);
                }
                bool eyeHeld = Shader.GetGlobalFloat("_KKSU_EyeHold") > 0.5f;
                if (eyeMoving != null)
                {
                    bool moving = (bool)eyeMoving.GetValue(bridge);
                    by["eye"].Now = eyeHeld || !moving;
                    by["eye"].Detail = (eyeHeld ? "held; " : moving ? "adapting; " : "at rest; ") + "ev " +
                                       Convert.ToSingle(eyeEv?.GetValue(bridge) ?? 0f).ToString("0.000", CultureInfo.InvariantCulture) + " target " +
                                       Convert.ToSingle(eyeTarget?.GetValue(bridge) ?? 0f).ToString("0.000", CultureInfo.InvariantCulture) + "; ";
                }
                else
                {
                    by["eye"].Now = change >= 0f && change < 0.02f;
                    by["eye"].Detail = "";
                }
                by["eye"].Detail += "change " + change.ToString("0.000", CultureInfo.InvariantCulture) + " stop over 0.5 s, exposure " +
                                   exposure.ToString("0.000", CultureInfo.InvariantCulture);
                // skin and lights (the bridge's BotStats, read-only numbers added 11-18): the skin's worker jobs and the maps wanted,
                // the nipple bakes and the pubic strands growing all 0; the indoor lights' calibration not pending. An older
                // bridge without them: nothing to wait for
                IDictionary<string, object> stats = null;
                try
                {
                    stats = statsSnapshot?.Invoke(null, null) as IDictionary<string, object>;
                }
                catch (Exception)
                {
                }
                int StatInt(string key) => stats != null && stats.TryGetValue(key, out object v) && v != null ? Convert.ToInt32(v) : 0;
                bool StatBool(string key) => stats != null && stats.TryGetValue(key, out object v) && v is bool b && b;
                int skinWork = StatInt("skinMaskJobs") + StatInt("skinMaskWanted") + StatInt("skinNippleBaking") + StatInt("skinPubicGrowing");
                by["skin"].Now = skinWork == 0;
                by["skin"].Detail = stats == null || !stats.ContainsKey("skinMaskJobs") ? "no numbers (older bridge)" :
                    "mask jobs " + StatInt("skinMaskJobs") + ", wanted " + StatInt("skinMaskWanted") + ", nipple bakes " + StatInt("skinNippleBaking") +
                    ", pubic growing " + StatInt("skinPubicGrowing");
                by["lights"].Now = !StatBool("lightCalibrationPending");
                by["lights"].Detail = stats == null || !stats.ContainsKey("lightCalibrationPending") ? "no numbers (older bridge)" :
                    "calibrated " + StatBool("lightCalibrated") + ", passes " + StatInt("lightCalibrationPasses") + ", under a roof " + StatBool("underRoof") +
                    (StatBool("underRoof") ? ", roof calibrated " + StatBool("roofCalibrated") : "");
                // white: the bridge's white balance within 1 % of where it eases to (BotStats whiteChange; it eases with a 1 s time
                // constant in real time)
                float whiteChange = stats != null && stats.TryGetValue("whiteChange", out object wc) && wc != null ? Convert.ToSingle(wc) : 0f;
                by["white"].Now = whiteChange <= 0.01f;
                by["white"].Detail = stats == null || !stats.ContainsKey("whiteChange") ? "no numbers (older bridge)" :
                    "off by " + (whiteChange * 100f).ToString("0.00", CultureInfo.InvariantCulture) + " %";
                // read-backs: the bridge's asynchronous GPU read-backs not arrived (BotStats readbacksPending, 11-18 WP9 9E item 2:
                // a room material's texture mean; its colour for the rays is sent again on arrival)
                by["readbacks"].Now = StatInt("readbacksPending") == 0;
                by["readbacks"].Detail = stats == null || !stats.ContainsKey("readbacksPending") ? "no numbers (older bridge)" : "pending " + StatInt("readbacksPending");
                // bookkeeping: pending and bones want two frames running
                foreach (Condition c in conditions)
                {
                    // a condition that held and dropped again: when and why (9C run 2: settles ran 120 - 350 frames with every
                    // condition held early)
                    if (!c.Now && c.FirstHeld >= 0)
                    {
                        c.Drops++;
                        c.LastDrop = frame;
                        if (dropLog.Count < 40)
                            dropLog.Add(frame + " " + c.Name + ": " + c.Detail);
                    }
                    c.HeldRun = c.Now ? c.HeldRun + 1 : 0;
                    int need = c.Name == "pending" || c.Name == "bones" ? 2 : 1;
                    bool held = c.HeldRun >= need;
                    if (held && c.FirstHeld < 0)
                        c.FirstHeld = frame;
                    c.Capped = !held && frame >= c.Cap;
                }
                bool done = frame >= minFrames && conditions.All(c => c.HeldRun >= (c.Name == "pending" || c.Name == "bones" ? 2 : 1) || c.Capped);
                if (done)
                    break;
            }
            }
            finally
            {
                if (eyeSnap)
                    Shader.SetGlobalFloat("_KKSU_EyeSnap", snapBefore);
            }
            result["eyeSnap"] = eyeSnap;
            var list = new List<object>();
            foreach (Condition c in conditions)
                list.Add(new JObj
                {
                    ["name"] = c.Name, ["firstHeldFrame"] = c.FirstHeld, ["heldAtEnd"] = c.HeldRun > 0, ["capped"] = c.Capped, ["cap"] = c.Cap,
                    ["drops"] = c.Drops, ["lastDrop"] = c.LastDrop, ["detail"] = c.Detail,
                });
            result["conditions"] = list;
            result["drops"] = dropLog.Cast<object>().ToList();
            result["frames"] = frame;
            result["seconds"] = Math.Round(Time.realtimeSinceStartup - t0, 2);
            result["capped"] = conditions.Where(c => c.Capped).Select(c => (object)c.Name).ToList();
            result["historyFrames"] = historyFrames;
        }
    }
}
