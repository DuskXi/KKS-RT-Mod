// KKS RT render bot, 2026-11-13 (after the creator line's tint A/B: the eye's meter and the rays' accumulation
// run in frames and readings, the bot's waits in seconds - with vertical sync on, or the CPU full with a shader build, the same
// seconds were fewer frames, and the same view right after a camera move came out up to 1.5 stops apart): before every picture
// (Shoot) the bot also waits, after its seconds, until
//   - the camera has stood still for as many rendered frames as the bridge's longest temporal history (its config: the rough
//     reflections' frames, the indirect light's reuse - every history then holds this view only; 24 when none is found), and
//   - the shown exposure (_KKSU_CameraExposure) has stayed within 0.02 stop over the last 0.5 s, at least 3 frames (the eye at
//     rest; held by holdeye=1, or no unified lighting: nothing to wait for).
// Both are tracked in LateUpdate all along, so a picture already settled during its seconds waits for nothing more. A move is
// 1 cm / 0.5 degree of the bot's own (pinned) camera, 10 cm / 5 degrees of the game's (its rig may sway every frame). Each wait
// has its limit (20 s for the frames, 10 s for the eye), a WARNING in the log past it. What was waited goes into the picture's
// record: "settle" (frames and seconds since the camera last moved, the frames wanted, what this wait added, the eye).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private const float SettleFramesLimit = 20f, SettleEyeLimit = 10f, EyeStillWindow = 0.5f, EyeStillStops = 0.02f;
        private const int EyeStillFrames = 3, SettleFramesFallback = 24;

        // the bridge's temporal histories (frames), the longest of them the frames a camera move needs
        private static readonly string[][] HistorySettings =
        {
            new[] { "Reflections", "Frames for rough reflections" },
            new[] { "Indirect light", "Reuse light samples: frames kept" },
            new[] { "Indirect light", "Reuse: frames kept" },
        };

        private Camera _trackedCamera;
        private Vector3 _trackedPosition;
        private Quaternion _trackedRotation = Quaternion.identity;
        private int _cameraMovedFrame;
        private float _cameraMovedAt;
        private readonly List<KeyValuePair<float, float>> _exposureTrail = new List<KeyValuePair<float, float>>(); // (real time, exposure)
        private Dictionary<string, object> _lastSettle;

        // from LateUpdate, after the camera's pose was set for this frame
        private void TrackSettle()
        {
            Camera camera = _pinned != null ? _pinned : Camera.main;
            float now = Time.realtimeSinceStartup;
            if (camera != null)
            {
                Transform t = camera.transform;
                // the bot's own camera (Place) jumps and then stands: 1 cm / 0.5 degree is a move. The game's (not pinned) may sway
                // a little every frame (a rig following its target): only 10 cm / 5 degrees count, or it would never stand still
                bool ours = camera == _pinned;
                float moved = ours ? 0.01f : 0.1f, turned = ours ? 0.5f : 5f;
                if (camera != _trackedCamera || (t.position - _trackedPosition).sqrMagnitude > moved * moved || Quaternion.Angle(t.rotation, _trackedRotation) > turned)
                {
                    _trackedCamera = camera;
                    _trackedPosition = t.position;
                    _trackedRotation = t.rotation;
                    _cameraMovedFrame = Time.frameCount;
                    _cameraMovedAt = now;
                }
            }
            _exposureTrail.Add(new KeyValuePair<float, float>(now, Shader.GetGlobalFloat("_KKSU_CameraExposure")));
            int drop = 0;
            while (drop < _exposureTrail.Count - 1 && now - _exposureTrail[drop + 1].Key >= EyeStillWindow)
                drop++;
            if (drop > 0)
                _exposureTrail.RemoveRange(0, drop);
        }

        private int SettleFramesWanted()
        {
            int most = 0;
            foreach (string[] s in HistorySettings)
            {
                ConfigEntryBase entry = BridgeConfig(s[0], s[1]);
                if (entry != null && int.TryParse(entry.GetSerializedValue(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int n))
                    most = Math.Max(most, n);
            }
            return most > 0 ? most : SettleFramesFallback;
        }

        // the exposure's change over the trail (oldest at least EyeStillWindow back): stops, or -1 while the trail is too short
        private float EyeChangeStops()
        {
            if (_exposureTrail.Count < EyeStillFrames + 1)
                return -1f;
            KeyValuePair<float, float> first = _exposureTrail[0];
            if (Time.realtimeSinceStartup - first.Key < EyeStillWindow)
                return -1f;
            float lo = float.MaxValue, hi = 0f;
            foreach (KeyValuePair<float, float> e in _exposureTrail)
            {
                if (e.Value <= 0f)
                    return 0f; // no unified lighting: nothing adapts
                lo = Mathf.Min(lo, e.Value);
                hi = Mathf.Max(hi, e.Value);
            }
            return Mathf.Log(hi / lo, 2f);
        }

        // 2026-11-18 (the standalone line): materials taken over. MarkMaterials (after a change that brings new materials: the
        // shots' SetClothesStateAll) notes the bridge's scan passes done (BotStats unifiedPasses) and the pass that must finish:
        // one begun after the mark (done + 1, or + 2 when a pass is under way at the mark). Each picture waits for it (limit
        // SettleMaterialsLimit); a bridge without the numbers: nothing to wait for
        private const float SettleMaterialsLimit = 5f;
        private const float SettleRaysLimit = 60f; // 2026-12-12
        private const float EyeMeanSeconds = 1.5f; // 2026-12-12: the exposure's mean before a picture
        private const int EyeMeanReadings = 12;
        private int _materialsPassWanted = int.MinValue;

        private static int? BridgeStat(Dictionary<string, object> all, string key)
        {
            if (all != null && all.TryGetValue("KKS_RTBridge", out object o) && o is IDictionary<string, object> d && d.TryGetValue(key, out object v) && v != null)
            {
                if (v is bool b)
                    return b ? 1 : 0;
                try { return Convert.ToInt32(v, CultureInfo.InvariantCulture); }
                catch (Exception) { return null; }
            }
            return null;
        }

        private const float WhiteStill = 0.01f;

        private static float? BridgeStatFloat(Dictionary<string, object> all, string key)
        {
            if (all != null && all.TryGetValue("KKS_RTBridge", out object o) && o is IDictionary<string, object> d && d.TryGetValue(key, out object v) && v != null)
            {
                try { return Convert.ToSingle(v, CultureInfo.InvariantCulture); }
                catch (Exception) { return null; }
            }
            return null;
        }

        // 2026-11-18: pershot 0 is safe only with the bridge's numbers the per-picture settle reads (unifiedPasses,
        // eyeCutSnap, whiteChange). An older bridge has none of them: then the old 3 s before each view, unless the script
        // wrote its own pershot
        private bool? _bridgeSettleNumbers;

        private float PerShotNow(Job job)
        {
            if (job.PerShotGiven)
                return job.PerShot;
            if (_bridgeSettleNumbers == null)
            {
                Dictionary<string, object> all = PluginStats();
                _bridgeSettleNumbers = BridgeStat(all, "unifiedPasses").HasValue && BridgeStat(all, "eyeCutSnap").HasValue &&
                                       BridgeStatFloat(all, "whiteChange").HasValue;
                if (_bridgeSettleNumbers == false)
                    Log("WARNING the bridge reports no unifiedPasses / eyeCutSnap / whiteChange (an older build): 3 s before each view, as before pershot 0");
            }
            return _bridgeSettleNumbers == true ? job.PerShot : 3f;
        }

        private void MarkMaterials()
        {
            Dictionary<string, object> all = PluginStats();
            int? passes = BridgeStat(all, "unifiedPasses");
            _materialsPassWanted = passes.HasValue ? passes.Value + ((BridgeStat(all, "unifiedScanning") ?? 0) != 0 ? 2 : 1) : int.MinValue;
        }

        private IEnumerator SettleBeforeShot(string label)
        {
            float from = Time.realtimeSinceStartup;
            int fromFrame = Time.frameCount;
            // 2026-12-14 (comparable pictures, kksbot Bot.comparable): eyecut=1 - a camera cut for the bridge's eye
            // before each picture (_KKSU_EyeCut changed): the exposure set at once to its target and the characters' highlight
            // protection counted from zero, not kept from whatever the scene went through while it loaded (one load of a studio
            // scene -0.4 stop of it, the next none). The waits below then see the cut's snap through. Until the bridge has seen
            // it (BotStats eyeCutAsked; an older bridge: none, no wait)
            if (_eyeCutEach && !_holdEye)
            {
                float asked = ++_eyeCutCount;
                Shader.SetGlobalFloat("_KKSU_EyeCut", asked);
                float askedFrom = Time.realtimeSinceStartup;
                while ((BridgeStatFloat(PluginStats(), "eyeCutAsked") ?? asked) != asked && Time.realtimeSinceStartup - askedFrom < 2f)
                    yield return null;
                yield return null;
            }
            if (_materialsPassWanted != int.MinValue)
            {
                int? done = BridgeStat(PluginStats(), "unifiedPasses");
                while (done.HasValue && done.Value < _materialsPassWanted && Time.realtimeSinceStartup - from < SettleMaterialsLimit)
                {
                    yield return null;
                    done = BridgeStat(PluginStats(), "unifiedPasses");
                }
                if (done.HasValue && done.Value < _materialsPassWanted)
                    Log("WARNING " + label + ": the bridge's scan pass after the clothes not finished in " + SettleMaterialsLimit.ToString("0") + " s");
                _materialsPassWanted = int.MinValue; // once per run: the later pictures only move the camera
            }
            int wanted = SettleFramesWanted();
            // 2026-12-12 (the standalone line): the rays' scene built, and as many frames since as a camera move needs (every
            // history then holds the whole scene only). The first view after a load was taken with 378 - 621 of the street's 936
            // meshes in it: what is not built yet throws no shadow and gives no light, so the same view differed from load to
            // load. BotStats raysPending / raysQuietFrames; an older bridge: none
            float builtFrom = Time.realtimeSinceStartup;
            int? pending = BridgeStat(PluginStats(), "raysPending"), quiet = BridgeStat(PluginStats(), "raysQuietFrames");
            while (quiet.HasValue && (pending > 0 || quiet < wanted) && Time.realtimeSinceStartup - builtFrom < SettleRaysLimit)
            {
                yield return null;
                Dictionary<string, object> now = PluginStats();
                pending = BridgeStat(now, "raysPending");
                quiet = BridgeStat(now, "raysQuietFrames");
            }
            float builtWait = Time.realtimeSinceStartup - builtFrom;
            bool raysBuilt = !quiet.HasValue || !(pending > 0) && quiet >= wanted;
            if (!raysBuilt)
                Log("WARNING " + label + ": the rays' scene still being built after " + SettleRaysLimit.ToString("0") + " s (" + pending + " pieces of work left)");
            while (Time.frameCount - _cameraMovedFrame < wanted && Time.realtimeSinceStartup - from < SettleFramesLimit)
                yield return null;
            int still = Time.frameCount - _cameraMovedFrame;
            bool framesOk = still >= wanted;
            if (!framesOk)
                Log("WARNING " + label + ": the camera still for " + still + " frames after " + SettleFramesLimit.ToString("0") + " s (" + wanted + " wanted)");
            float eyeFrom = Time.realtimeSinceStartup;
            float change = EyeChangeStops();
            while (!_holdEye && (change < 0f || change >= EyeStillStops) && Time.realtimeSinceStartup - eyeFrom < SettleEyeLimit)
            {
                yield return null;
                change = EyeChangeStops();
            }
            // 2026-11-18 (the standalone line, pershot_check hviews): and the bridge's cut snap over - after a camera move the eye
            // is set to each meter reading until they settle (at most 3 s); "still" above held during it, and the picture took the
            // exposure of a reading not settled yet (up to 0.3 stop off). The bridge's BotStats eyeCutSnap; an older bridge: none
            while (!_holdEye && (BridgeStat(PluginStats(), "eyeCutSnap") ?? 0) != 0 && Time.realtimeSinceStartup - eyeFrom < SettleEyeLimit)
                yield return null;
            // and the white balance at its target (the bridge eases it with a 1 s time constant; 11-18 pershot_check studio: 0.6 s
            // after a camera move the picture was warmer by 3 of 255): within 1 % (BotStats whiteChange; an older bridge: none)
            float white = BridgeStatFloat(PluginStats(), "whiteChange") ?? 0f;
            while (!_holdEye && white > WhiteStill && Time.realtimeSinceStartup - eyeFrom < SettleEyeLimit)
            {
                yield return null;
                white = BridgeStatFloat(PluginStats(), "whiteChange") ?? 0f;
            }
            // 2026-11-18 (the standalone line, WP9 9E item 2): and the bridge's asynchronous read-backs arrived (a room material's
            // texture mean: its colour for the rays sent again on arrival; BotStats readbacksPending; an older bridge: none)
            while ((BridgeStat(PluginStats(), "readbacksPending") ?? 0) != 0 && Time.realtimeSinceStartup - from < SettleMaterialsLimit)
                yield return null;
            // 2026-12-12 (the same conditions, the same picture): the exposure as the mean of the meter's readings over a while, not
            // wherever the eye's dead zone let it rest (0.25 stop either way, a reading's noise 0.2): the bridge's _KKSU_EyeSnap 2,
            // BotStats eyeMeanReadings; an older bridge: as before
            int meanReadings = 0;
            if (!_holdEye && BridgeStat(PluginStats(), "eyeMeanReadings").HasValue && change >= 0f)
            {
                float meanFrom = Time.realtimeSinceStartup;
                Shader.SetGlobalFloat("_KKSU_EyeSnap", 2f);
                while ((Time.realtimeSinceStartup - meanFrom < EyeMeanSeconds || meanReadings < EyeMeanReadings) && Time.realtimeSinceStartup - meanFrom < SettleEyeLimit)
                {
                    yield return null;
                    meanReadings = BridgeStat(PluginStats(), "eyeMeanReadings") ?? 0;
                }
                if (meanReadings < EyeMeanReadings)
                    Log("WARNING " + label + ": only " + meanReadings + " meter readings in " + SettleEyeLimit.ToString("0") + " s for the exposure's mean");
                Shader.SetGlobalFloat("_KKSU_EyeSnap", 0f);
                change = 0f;
            }
            bool eyeOk = _holdEye || (change >= 0f && change < EyeStillStops);
            if (!eyeOk)
                Log("WARNING " + label + ": the exposure still moving after " + SettleEyeLimit.ToString("0") + " s (" + change.ToString("0.000") + " stop over " +
                    EyeStillWindow.ToString("0.0") + " s)");
            float waited = Time.realtimeSinceStartup - from;
            _lastSettle = new Dictionary<string, object>
            {
                { "label", label }, { "framesSinceCameraMoved", Time.frameCount - _cameraMovedFrame },
                { "secondsSinceCameraMoved", Time.realtimeSinceStartup - _cameraMovedAt },
                { "framesWanted", wanted }, { "framesOk", framesOk },
                { "raysBuilt", raysBuilt }, { "raysWaitSeconds", builtWait }, { "eyeMeanReadings", meanReadings },
                { "addedFrames", Time.frameCount - fromFrame }, { "addedSeconds", waited },
                { "eyeHeld", _holdEye }, { "eyeStill", eyeOk }, { "eyeChangeStops", change }
            };
            if (waited > 0.05f)
                Log(label + ": settled " + waited.ToString("0.00", CultureInfo.InvariantCulture) + " s / " + (Time.frameCount - fromFrame) + " frames more (camera still " +
                    (Time.frameCount - _cameraMovedFrame) + " frames, " + wanted + " wanted; exposure " + (eyeOk ? "still" : "MOVING") + ")");
        }
    }
}
