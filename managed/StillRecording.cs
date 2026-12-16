// KKS RT Bridge (2026-11-12, the look line; docs/release/无噪点渲染模式.md; the rendering mode must have no noise - a recording needs no
// frame rate, so every picture of it converged). [Look] Converged recording: while VideoExport records frame by frame, each
// picture it takes is a converged still. Its recording coroutine (VideoExport.VideoExport's <RecordVideo_Routine>, a compiler
// made state machine) is held at the step that takes the picture until the bridge has summed that moment's frames - time
// stopped meanwhile (Time.timeScale 1e-6: under the capture frame rate a frame's time is timeScale / rate); then let go, it
// takes the summed picture, and time runs for one frame (one step of the recording) before that step comes round again.
// Nothing of VideoExport's own path changes (its capture plugins, its frames, its encoding). VideoExport missing or made
// otherwise: nothing patched, logged.
//
// Which states the picture step starts in: in the build the test copy has (VideoExport 1.3.0, <RecordVideo_Routine>d__85)
// 0 sets the capture frame rate up and, limited by frames or seconds, goes straight on to the frame loop and takes the first
// picture in the same step (inside RecordVideo, mid-frame), 1 - 3 wait for an animation's loop to start (a prewarm), 4 sets
// the frame loop up after one and takes its first picture, 5 every later one (and leaves the loop: the capture frame rate
// put back), 6 on encode. 0 is held as soon as the switch is on (the recording not seen yet: no capture frame rate). Another
// build is learnt: every step held at first; a step let go that took no picture marks its state as one not to hold, a state
// that took a picture once is held always (its last step, leaving the loop, costs one sum).

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class StillRecording
    {
        private const float HeldTimeScale = 1e-6f; // as RtBridgePlugin.StillTimeScale (the game's look-at needs a time above 0)

        internal static bool Installed { get; private set; }
        internal static bool Enabled;      // the bridge, every frame: a recording under way and [Look] Converged recording on
        internal static bool Wanted;       // the bridge, every frame: [Look] Converged recording on (a recording or not)
        internal static bool Requested;    // the recording got to its picture step: sum this moment afresh (the bridge clears it)
        internal static bool Summing;      // from that step's hold until its picture is taken
        internal static bool SumDone;      // the bridge: the frames are summed, the picture can be taken
        internal static int Pictures;      // pictures taken summed (the log)

        private static ManualLogSource _log;
        private static FieldInfo _state;
        private static readonly HashSet<int> PictureStates = new HashSet<int>(), QuietStates = new HashSet<int>();
        private static int _entryState;
        private static bool _taking, _captured, _frozen, _inStep;
        private static int _stepState;
        private static float _timeScale = 1f, _lastStepAt;

        internal static void Install(ManualLogSource log)
        {
            _log = log;
            try
            {
                Type outer = AccessTools.TypeByName("VideoExport.VideoExport");
                if (outer == null)
                {
                    log.LogInfo("Converged recording: VideoExport not installed (recordings by other tools are not summed)");
                    return;
                }
                Type routine = outer.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic)
                    .FirstOrDefault(t => t.Name.StartsWith("<RecordVideo_Routine>", StringComparison.Ordinal));
                MethodInfo step = routine?.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                _state = routine?.GetField("<>1__state", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                Type capturer = AccessTools.TypeByName("VideoExport.ScreenshotPlugins.IScreenshotPlugin");
                if (step == null || _state == null || capturer == null)
                {
                    log.LogWarning("Converged recording: VideoExport made otherwise (its recording coroutine, its state or its capture " +
                                   "plugins not found): its recordings are not summed");
                    return;
                }
                if (routine.Name == "<RecordVideo_Routine>d__85")
                {
                    PictureStates.UnionWith(new[] { 0, 4, 5 });
                    QuietStates.UnionWith(new[] { 1, 2, 3 });
                }
                var harmony = new Harmony("kks.rtbridge.stillrecording");
                // a finalizer, not a postfix: it runs when the step throws too (another plugin's patch on StopRecording, called from
                // the step - the Graphics port's did, 2026-11-12), so time never stays stopped
                harmony.Patch(step, prefix: new HarmonyMethod(typeof(StillRecording).GetMethod(nameof(BeforeStep), BindingFlags.Static | BindingFlags.NonPublic)),
                    finalizer: new HarmonyMethod(typeof(StillRecording).GetMethod(nameof(AfterStep), BindingFlags.Static | BindingFlags.NonPublic)));
                int capturers = 0;
                foreach (Type t in capturer.Assembly.GetTypes().Where(t => capturer.IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract))
                {
                    MethodInfo capture = t.GetMethod("Capture", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (capture == null || capture.IsAbstract)
                        continue;
                    harmony.Patch(capture, prefix: new HarmonyMethod(typeof(StillRecording).GetMethod(nameof(BeforeCapture), BindingFlags.Static | BindingFlags.NonPublic)));
                    capturers++;
                }
                Installed = true;
                log.LogInfo("Converged recording: VideoExport held at its picture steps (" + routine.Name + ", " +
                            (PictureStates.Count == 0 ? "the steps learnt while recording" : "states " + string.Join(", ", PictureStates.Select(s => s.ToString()).ToArray())) +
                            "; " + capturers + " capture plugins watched)");
            }
            catch (Exception e)
            {
                log.LogWarning("Converged recording: " + e.GetType().Name + ": " + e.Message + " (recordings are not summed)");
            }
        }

        // the coroutine's step at a frame's end: the picture step held until its frames are summed (true: still running, its
        // wait unchanged - Unity comes back at the next frame's end)
        private static bool BeforeStep(object __instance, ref bool __result)
        {
            _taking = false;
            _lastStepAt = Time.realtimeSinceStartup;
            int state;
            try
            {
                state = (int)_state.GetValue(__instance);
            }
            catch
            {
                return true;
            }
            _inStep = true;
            _stepState = state;
            // not under way yet as the bridge sees it (no capture frame rate): held only in a state known to take a picture - the
            // first step of a recording limited by frames sets the rate up and takes its first picture at once, inside
            // VideoExport's RecordVideo (state 0); held, the bridge sums for it (it counts a held step as a recording)
            if (!Wanted || (!Enabled && !PictureStates.Contains(state)))
                return true;
            if (QuietStates.Contains(state) && !PictureStates.Contains(state))
                return true; // a step that takes no picture (a prewarm): as it is
            if (SumDone)
            {
                _taking = true; // Summing stays on through the capture (its extra render shows the sum); AfterStep ends it
                _captured = false;
                _entryState = state;
                return true;
            }
            if (!Summing)
            {
                Summing = true;
                Requested = true;
                Freeze();
            }
            __result = true;
            return false;
        }

        private static Exception AfterStep(Exception __exception)
        {
            _inStep = false;
            if (!_taking)
                return __exception;
            _taking = false;
            if (__exception != null)
                _log.LogWarning("Converged recording: VideoExport's step threw (" + __exception.GetType().Name + ": " + __exception.Message +
                                "): time running again");
            if (!_captured && !PictureStates.Contains(_entryState) && QuietStates.Add(_entryState))
                _log.LogInfo("Converged recording: VideoExport's state " + _entryState + " takes no picture: not held from now on");
            Summing = false;
            SumDone = false;
            Unfreeze(); // one frame of the recording's time before the next picture step
            return __exception;
        }

        // the bridge, every frame of a recording: time stopped for a step that no longer comes (the coroutine stopped from
        // outside, or died in a step this patch did not see) - let go after two seconds
        internal static void Watch()
        {
            if (!_frozen || Time.realtimeSinceStartup - _lastStepAt < 2f)
                return;
            _log.LogWarning("Converged recording: VideoExport's recording stopped stepping while held (stopped from outside, or it " +
                            "died): time running again");
            Summing = false;
            SumDone = false;
            Requested = false;
            _taking = false;
            Unfreeze();
        }

        private static void BeforeCapture()
        {
            if (!_taking)
            {
                // a picture taken in a step that was not held (2026-11-12: the first picture of a recording came out as rendered):
                // its state held from now on, and where it was logged
                if (!Wanted)
                    return; // [Look] Converged recording off: pictures as rendered
                if (!_inStep)
                {
                    _log.LogWarning("Converged recording: a picture taken outside VideoExport's recording steps: not summed");
                    return;
                }
                bool learnt = QuietStates.Remove(_stepState);
                learnt |= PictureStates.Add(_stepState);
                if (learnt || !Enabled)
                    _log.LogWarning("Converged recording: a picture taken without its frames summed (VideoExport's state " + _stepState +
                                    (Enabled ? "" : "; the recording not seen yet by the bridge") + ")" +
                                    (learnt ? ": that state held from now on" : ""));
                return;
            }
            _captured = true;
            Pictures++;
            if (PictureStates.Add(_entryState))
                _log.LogInfo("Converged recording: VideoExport takes pictures in state " + _entryState + " (held there always)");
        }

        private static void Freeze()
        {
            if (_frozen)
                return;
            _timeScale = Time.timeScale;
            Time.timeScale = HeldTimeScale;
            _frozen = true;
        }

        private static void Unfreeze()
        {
            if (!_frozen)
                return;
            Time.timeScale = _timeScale;
            _frozen = false;
        }

        // the recording over or the switch off: time as it was, nothing held
        internal static void Reset()
        {
            Unfreeze();
            Enabled = false;
            Requested = false;
            Summing = false;
            SumDone = false;
            _taking = false;
        }
    }
}
