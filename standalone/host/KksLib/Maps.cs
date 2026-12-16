// KKSR Host, WP9 9B (docs/standalone/控制反转规划.md): the main game's maps called as a library.
//
// The game's own flow (docs/standalone/调研/加载链路与并行.md B.6.3): the title reads a save and asks for the level "Action";
// ActionScene.Start makes the player and the lists and calls Cycle.Change(time of day); that loads the map the player's MoveData
// names, makes the staff and the heroines about (NPCLoadAll), and goes into the game's loop. Another scene: back to the title, all
// of it again.
//
// Here the host decides: the level "Action" is entered once a process and stays - the stage. A scene on it is one call of
// Cycle.Change with the MoveData set first, the very call ActionScene.Start makes, so the game's own steps run in the game's own
// order (the fade, Map.Change, SetAllCharaActive, the sun, the gates), the staff and heroines about made by the game as always (the
// bot hides them); KKSR_LIB_NOBODY=1: NPCLoadAll ends as with nobody in its list (see Install: a light difference not explained).
//
// Depends on: Manager.Game.saveData (an emptied world: the bot reads or makes it before the first stage; kept after), the map table.
// Replaces: the title between scenes, the save read again, the level loaded again, two or three people made and hidden.
// KKSR_LIB=1 (off until it has passed); without it nothing here is patched and On is false.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Logging;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host.KksLib
{
    public static class Maps
    {
        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public static bool On { get; private set; }
        private static ManualLogSource _log;
        private static int _peopleAsked; // NPCLoadAll reached: the map is in, the player about to be placed
        private static int _entered, _changed;
        private static readonly Dictionary<FieldInfo, object> FirstMove = new Dictionary<FieldInfo, object>(); // the world's own MoveData, as its save has it

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            if (Environment.GetEnvironmentVariable("KKSR_LIB") != "1")
                return;
            var harmony = new Harmony("kksr.host.kkslib.maps");
            int n = 0;
            // 2026-12-13 (lib_bisect.py): with nobody made, the day street's ground in front of the camera lay in a shadow the old
            // flow does not have (brightness 140 against 179; pictures 3.4x the floor) - and with the game's staff made and hidden
            // as before it matches (1.71). Why the people hidden there change the light is not found (renderers, materials, the
            // rays' meshes, the hidden player all alike). So the game makes them, as it always did; KKSR_LIB_NOBODY=1: nobody
            bool people = Environment.GetEnvironmentVariable("KKSR_LIB_NOBODY") != "1";
            foreach (MethodInfo m in typeof(ActionScene).GetMethods(Any | BindingFlags.DeclaredOnly))
                if (m.Name == "NPCLoadAll" && m.ReturnType == typeof(UniTask))
                {
                    if (people)
                        harmony.Patch(m, prefix: new HarmonyMethod(typeof(Maps), nameof(Counted)));
                    else
                        harmony.Patch(m, prefix: new HarmonyMethod(typeof(Maps), nameof(Nobody)) { priority = Priority.Last });
                    n++;
                }
            On = n > 0;
            if (On)
                log.LogInfo("KKSR Host: the main game's maps as a library (KKSR_LIB=1): the level kept between scenes, nobody about but who is asked for");
            else
                log.LogWarning("KKSR Host: ActionScene.NPCLoadAll not found: the main game keeps its own flow");
        }

        private static void Counted() => _peopleAsked++;

        private static bool Nobody(ref UniTask __result)
        {
            _peopleAsked++;
            Manager.Character.enableCharaLoadGCClear = false;
            Manager.Character.EndLoadAssetBundle(false);
            Manager.Character.enableCharaLoadGCClear = true;
            __result = UniTask.CompletedTask;
            return false;
        }

        // the level is in: the next scene needs no other
        public static bool Standing
        {
            get
            {
                if (!On)
                    return false;
                ActionScene act = UnityEngine.Object.FindObjectOfType<ActionScene>();
                return act != null && act.Player != null && act.Player.initialized && act.Map != null && act.Map.mapRoot != null && Manager.Game.saveData != null;
            }
        }

        // the map `no` at `cycle`, the player at `at` (null: where the world's save has the player), loaded and quiet when the
        // enumeration ends. The first time from wherever the process is; after that on the level that stands
        public static IEnumerator Stage(int no, Vector3? at, ActionGame.Cycle.Type cycle)
        {
            long t0 = Stopwatch.GetTimestamp();
            bool standing = Standing;
            int asked = _peopleAsked;
            SaveData.WorldData world = Manager.Game.saveData;
            if (!standing || FirstMove.Count == 0)
            {
                FirstMove.Clear();
                foreach (FieldInfo f in typeof(SaveData.CharaData.MoveData).GetFields(Any | BindingFlags.DeclaredOnly))
                    if (!f.IsStatic)
                        FirstMove[f] = f.GetValue(world.player.moveData);
            }
            // the world's player and the game's own (it may keep one from an earlier load)
            foreach (SaveData.Player player in world.player == Manager.Game.Player ? new[] { world.player } : new[] { world.player, Manager.Game.Player })
            {
                SaveData.CharaData.MoveData move = player?.moveData;
                if (move == null)
                    continue;
                foreach (KeyValuePair<FieldInfo, object> f in FirstMove)
                    f.Key.SetValue(move, f.Value);
                SetMember(move, "isAlive", true); // false: the game would go to its own start map
                SetMember(move, "mapNo", no);
                if (at.HasValue)
                {
                    SetMember(move, "position", at.Value);
                    SetMember(move, "angle", Vector3.zero);
                }
            }
            world.cycle = (int)cycle;
            ActionScene act = null;
            if (!standing)
            {
                _entered++;
                Manager.Scene.LoadReserveAsyncForget(new Manager.Scene.Data { levelName = "Action", fadeType = FadeCanvas.Fade.In }, true);
            }
            else
            {
                _changed++;
                act = UnityEngine.Object.FindObjectOfType<ActionScene>();
                // the same map at another time (or asked anew): Cycle.Change alone would find it there and load nothing; the map's
                // objects follow its own nowCycle as it loads
                bool again = act.Map.no == no && act.Map.nowCycle != cycle;
                act.Map.nowCycle = cycle;
                if (again)
                {
                    // as Cycle.MapChangeFadeIn waits for it: the map in, the screen still dark - it is MapMove, below, that fades
                    // out (waiting for the fade here waited for ever: 2026-12-13, the night street back to its day)
                    act.Map.Change(no, FadeCanvas.Fade.In, true);
                    for (float from = Time.realtimeSinceStartup; act.Map.isMapLoading;)
                    {
                        Late(from, no);
                        yield return null;
                    }
                }
                SetMember(act.Cycle, "isNextCall", true); // an earlier time of day is not the next week
                act.Cycle.Change(cycle);
            }
            for (float from = Time.realtimeSinceStartup; ;)
            {
                yield return null;
                if (act == null)
                    act = UnityEngine.Object.FindObjectOfType<ActionScene>();
                if (act != null && act.Player != null && act.Player.initialized && act.Map != null && act.Map.mapRoot != null && act.Map.no == no && !act.Map.isMapLoading &&
                    _peopleAsked > asked && !Loading())
                    break;
                Late(from, no);
            }
            // 2026-12-13 (lib_check: the room's group 2.3 m from where the old flow stood it): no place asked for, the player where
            // the game puts one who has walked through no gate - ActionMap.CharaSetting with no gate link: the map's warp point,
            // the camera turned its way. The MoveData's place (forced alive above, so that the map asked for is the one loaded)
            // had put it at the save's coordinates on another map
            if (!at.HasValue && act.Map.warpPointTransform != null)
            {
                act.Player.HitGateReset();
                act.Player.SetPositionAndRotation(act.Map.warpPointTransform);
                act.CameraState.SetAngle(act.Map.warpPointTransform.eulerAngles);
            }
            int still = 0;
            for (float from = Time.realtimeSinceStartup; still < 3 && Time.realtimeSinceStartup - from < 5f;)
            {
                yield return null;
                still = Loading() || Manager.Scene.IsFadeNow ? 0 : still + 1;
            }
            _log.LogInfo("KKSR Host: map " + no + " at " + cycle + (standing ? " on the level that stands" : " with the level entered") + " in " +
                         ((Stopwatch.GetTimestamp() - t0) / (double)Stopwatch.Frequency).ToString("0.00") + " s (" + _entered + " entered, " + _changed + " changed)");
        }

        private static bool Loading() => Manager.Scene.IsNowLoading || Manager.Scene.IsNowLoadingFade;

        private static void Late(float from, int no)
        {
            if (Time.realtimeSinceStartup - from > 120f)
                throw new TimeoutException("map " + no + " not there after 120 s");
        }

        private static void SetMember(object target, string name, object value)
        {
            PropertyInfo p = target.GetType().GetProperty(name, Any);
            if (p != null && p.CanWrite)
                p.SetValue(target, value, null);
            else
                (target.GetType().GetField("<" + name + ">k__BackingField", Any) ?? target.GetType().GetField(name, Any) ??
                 throw new MissingMemberException(target.GetType().Name, name)).SetValue(target, value);
        }
    }
}
