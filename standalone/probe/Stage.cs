// KKSR Stage (in the probe's DLL; docs/standalone/渲染管线.md section 5): the one thing in this DLL that changes the scene,
// and only when asked - every character held at one moment, so two runs of the same scene (the game's, the renderer's, or the
// game's twice) show the same pose and face, whatever time each took to get there:
//   the animator's current state played at a fixed normalised time every frame (Animator.Play), its speed 0;
//   the face fixed: eyes, eyebrows and mouth patterns, eyes open, blinking off, mouth not moved by the voice.
//
//   <session>\probe\stage.json   {"id": "h1", "hold": true, "time": 0.3, "eyes": 0, "mouth": 0, "eyebrow": 0}
//   <session>\probe\stage.json   {"id": "h2", "hold": false}
// answer: <session>\probe\done_<id>.json (the characters held, each one's state). The session folder as the probe finds it.
// While held this runs in Update (before the animators) and again in LateUpdate (after the H scene's own Update, which can
// change the face when a voice starts), so no frame shows anything else.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using UnityEngine;

namespace KKSR.Probe
{
    [BepInPlugin(Guid, "KKSR Stage", ProbePlugin.Version)]
    public sealed partial class StagePlugin : BaseUnityPlugin
    {
        public const string Guid = "kksr.stage";

        private sealed class Held
        {
            internal ChaControl Character;
            internal int State;
            internal string StateName;
            internal float Time; // 2026-11-17 (WP7): its own normalised time when taken (a studio scene's pose as its author left it)
        }

        private string _folder;
        private int _nextPoll;
        private bool _hold;
        // 2026-11-17 (WP7): {"hold": true, "props": true}: every animated thing that is not a character held too, at its first
        // frame (a studio scene's turntable turned by game time: two runs' sets stood at different angles when the still began)
        private bool _props;
        private readonly List<KeyValuePair<Animator, int>> _propAnimators = new List<KeyValuePair<Animator, int>>();
        private readonly List<Animation> _propAnimations = new List<Animation>();
        private float _time;
        private int _eyes, _mouth, _eyebrow;
        // 2026-11-17: hair resting on the body has more than one rest; where it settles depends on how it moved before (two
        // runs, or two instances side by side at different frame rates, settled differently). Once the pose is held, every
        // dynamic bone of the held characters starts again from the animated pose (ResetParticlesPosition) and settles from
        // there: the same start, the same rest
        private int _resetIn = -1;
        private readonly List<Held> _held = new List<Held>();
        // 2026-11-17: the H scene's processor (HSceneProc, run after this in each frame) goes on changing faces, playing voices
        // (their lip sync follows the sound in real time, a stopped game time does not hold it) and driving the bodies: two runs
        // differed in eyes, mouth and outline. While held it is paused (enabled = false), and put back on release
        private readonly List<Behaviour> _paused = new List<Behaviour>();

        private void Awake()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "-kksr" || args[i] == "-rtbot-serve")
                    _folder = args[i + 1];
            if (_folder == null)
            {
                string env = Environment.GetEnvironmentVariable("KKSR_PROBE_DIR");
                _folder = string.IsNullOrEmpty(env) ? null : env;
            }
            // 2026-11-17 (WP6): the main game redraws its maps' action points (the ox cart's beacon, ...) at every time-of-day
            // change it enters with the map topic's refresh flag up - and it does on every load of a save (checked: the game's own
            // runs drew 1,2,3,7,... then 1,3,6,12,...; Manager.PlayerAction.Lottery shuffles by Guid.NewGuid, no seed to fix). A
            // repeatable shot keeps the save's points: in a session (a bot run, a renderer instance; never when the user plays)
            // the lottery is skipped, in the game and in the instance alike
            if (_folder != null)
            {
                try
                {
                    new HarmonyLib.Harmony("kksr.stage.points").Patch(
                        HarmonyLib.AccessTools.Method(typeof(Manager.PlayerAction), "Lottery"),
                        prefix: new HarmonyLib.HarmonyMethod(typeof(StagePlugin), nameof(SkipLottery)));
                    _logger = Logger;
                }
                catch (Exception e)
                {
                    Logger.LogWarning("KKSR Stage: the action-point lottery not fixed: " + e.Message);
                }
            }
        }

        private static BepInEx.Logging.ManualLogSource _logger;
        private static readonly System.Reflection.FieldInfo OpenRate = HarmonyLib.AccessTools.Field(typeof(FBSBlinkControl), "openRate");
        private static readonly System.Reflection.FieldInfo BlinkEx = HarmonyLib.AccessTools.Field(typeof(FaceBlendShape), "BlinkCtrlEx");

        private static bool SkipLottery()
        {
            _logger?.LogInfo("KKSR Stage: the action-point lottery skipped (the save's points kept: a repeatable scene)");
            return false;
        }

        private void Update()
        {
            Poll();
            if (_hold)
                Apply(true);
        }

        private void LateUpdate()
        {
            if (!_hold)
                return;
            Apply(false);
            if (_resetIn > 0 && --_resetIn == 0)
                ResetDynamicBones();
            else if (_resetIn == 0)
                KeepFrozenAtRest();
        }

        // 2026-11-17 (choice B): a stopped dynamic bone's bones were still written once after the reset (four
        // skirts' cf_j_sk_00_01 took a value that followed the load's timing: something stepped them from the state they had
        // before the reset); every frame of the hold they are put back to their initial pose, last in the frame
        private readonly Dictionary<Behaviour, System.Reflection.MethodInfo> _initOf = new Dictionary<Behaviour, System.Reflection.MethodInfo>();

        private void KeepFrozenAtRest()
        {
            foreach (Behaviour b in _frozen)
            {
                if (b == null)
                    continue;
                if (!_initOf.TryGetValue(b, out System.Reflection.MethodInfo init))
                    _initOf[b] = init = b.GetType().GetMethod("InitTransforms", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                                                 System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                try
                {
                    init?.Invoke(b, null);
                }
                catch (Exception)
                {
                }
            }
        }

        // the dynamic bones of the held characters put to their initial pose and stopped (InitTransforms, disabled): their
        // physics settles hair into different rests from run to run (restarting them did not help: frame times differ), so
        // the repeatable still has none. Started again when the hold is let go.
        private readonly List<Behaviour> _frozen = new List<Behaviour>();

        private void ResetDynamicBones()
        {
            int n = 0;
            foreach (Held h in _held)
            {
                if (h.Character == null)
                    continue;
                foreach (MonoBehaviour m in h.Character.GetComponentsInChildren<MonoBehaviour>(true))
                {
                    if (m == null || !m.GetType().Name.StartsWith("DynamicBone", StringComparison.Ordinal) || m.GetType().Name.Contains("Collider"))
                        continue;
                    var init = m.GetType().GetMethod("InitTransforms", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null);
                    if (init == null || !m.enabled)
                        continue;
                    try
                    {
                        init.Invoke(m, null);
                        m.enabled = false;
                        _frozen.Add(m);
                        n++;
                    }
                    catch (Exception e)
                    {
                        Logger.LogWarning("KKSR Stage: " + m.GetType().Name + " on " + m.name + ": " + (e.InnerException ?? e).Message);
                    }
                }
            }
            Logger.LogInfo("KKSR Stage: " + n + " dynamic bones at their initial pose and stopped while held");
        }

        private void Poll()
        {
            if (_folder == null || Time.frameCount < _nextPoll)
                return;
            _nextPoll = Time.frameCount + 15;
            string path = Path.Combine(Path.Combine(_folder, "probe"), "stage.json");
            if (!File.Exists(path))
                return;
            Dictionary<string, object> req;
            try
            {
                req = Json.ParseFlat(File.ReadAllText(path, Encoding.UTF8));
                File.Delete(path);
            }
            catch (Exception e)
            {
                Logger.LogWarning("KKSR Stage: request not read: " + e.Message);
                return;
            }
            string id = req.TryGetValue("id", out object idv) && idv != null ? Convert.ToString(idv) : "stage";
            // 2026-11-17: {"id", "waitStill": N, "timeout": s}: answered once the bridge's converged still has summed N frames
            // (_KKSU_StillCount; two instances sharing the card render at half the rate, a fixed wait left their sums short)
            // {"id", "waitFrames": N}: answered after N more rendered frames. The ray tracing's histories (probe volume, reuse,
            // temporal filters) advance by frames: a settle counted in seconds gave an instance sharing the card half the frames
            if (req.TryGetValue("waitFrames", out object wf) && wf is double wfd)
            {
                StartCoroutine(WaitFrames(id, (int)wfd));
                return;
            }
            // 2026-11-17 (WP8, the parallel "noise"): {"id", "stillAt": F, "frames": N}: the bridge's converged still switched on
            // exactly at frame F (its config, as the bot's set does). The rays' random numbers follow the frame number: two runs
            // whose stills began 15 frames apart summed 94 % the same samples and looked alike, two 450 frames apart did not - the
            // game-vs-game floor was the same samples' floor, the instance-vs-game difference the true residual noise. Begun at
            // the same frame in every run, every run sums the same samples
            if (req.TryGetValue("stillAt", out object sa) && sa is double sad)
            {
                int frames = req.TryGetValue("frames", out object fr) && fr is double frd ? (int)frd : 256;
                StartCoroutine(StillAt(id, (int)sad, frames));
                return;
            }
            if (req.TryGetValue("waitStill", out object ws) && ws is double wsd)
            {
                float timeout = req.TryGetValue("timeout", out object to) && to is double tod ? (float)tod : 300f;
                StartCoroutine(WaitStill(id, (int)wsd, timeout));
                return;
            }
            var done = new JObj { { "id", id } };
            // 2026-11-17 (WP8, the parallel noise): {"id", "fps": N}: the frame rate capped at N (vSync off, targetFrameRate; 0 lets
            // go) - a single instance run at the rate two sharing the card get, to tell time-based state from the sharing itself
            if (req.TryGetValue("fps", out object fv) && fv is double fd)
            {
                QualitySettings.vSyncCount = 0;
                Application.targetFrameRate = fd > 0 ? (int)fd : -1;
                done["ok"] = true;
                done["fps"] = Application.targetFrameRate;
                done["frame"] = Time.frameCount;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                Logger.LogInfo("KKSR Stage: frame rate capped at " + Application.targetFrameRate);
                return;
            }
            // 2026-11-17 (the unit cache's feasibility, choice 1; docs/standalone/进度.md): {"id", "clone": true} -
            // the first female rebuilt as a cached one would be (CloneCharacter), the original turned off
            // 11-18, a control for the unit cache: the shown female turned off and on again (what re-registering a character
            // alone changes in the picture, nothing restored)
            // 11-18: the restored character removed and the ones the restore turned off on again (several cards in one session)
            if (req.TryGetValue("dropRestored", out object drv) && drv is bool drb && drb)
            {
                int back = 0;
                if (_restored != null)
                {
                    ChaControl rc = _restored.GetComponent<ChaControl>();
                    if (rc != null)
                        DestroyImmediate(rc); // its ReleaseAll before the objects go
                    Destroy(_restored);
                    _restored = null;
                }
                foreach (GameObject off in _turnedOff)
                    if (off != null)
                    {
                        off.SetActive(true);
                        back++;
                    }
                _turnedOff.Clear();
                _restoredFrom = null;
                done["result"] = back;
                done["ok"] = true;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("toggleShown", out object tsv) && tsv is bool tsb && tsb)
            {
                ChaControl shown = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.objBody != null)
                    .OrderByDescending(c => c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).FirstOrDefault();
                if (shown != null)
                {
                    shown.gameObject.SetActive(false);
                    StartCoroutine(OnAgain(shown.gameObject));
                }
                done["result"] = shown != null ? shown.name : "none";
                done["ok"] = shown != null;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("rtState", out object rsv2) && rsv2 is string which)
            {
                GameObject root = which == "restored" ? _restored : FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.objBody != null)
                    .OrderByDescending(c => c.objBody.activeInHierarchy && c.visibleAll).ThenBy(c => c.name).Select(c => c.gameObject).FirstOrDefault();
                done["result"] = RtState(root);
                done["ok"] = true;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("compareRestored", out object crv) && crv is bool crb && crb)
            {
                done["result"] = CompareRestored(req.TryGetValue("extra", out object exv) && exv is List<object> exl ? exl.Cast<string>().ToList() : null);
                done["ok"] = true;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("restoredState", out object rsv) && rsv is bool rsb && rsb)
            {
                done["result"] = RestoredState();
                done["ok"] = true;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("restore", out object resv) && resv is string resf && resf.Length > 0)
            {
                try
                {
                    done["result"] = Restore(resf, req.TryGetValue("turnOff", out object tov) && tov is bool tob && tob,
                                             req.TryGetValue("sourceMeshes", out object smv) && smv is bool smb && smb);
                    done["ok"] = true;
                }
                catch (Exception e)
                {
                    done["ok"] = false;
                    done["error"] = e.ToString();
                    Logger.LogError("KKSR Stage: restore: " + e);
                }
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("capture", out object capv) && capv is string capf && capf.Length > 0)
            {
                try
                {
                    done["result"] = Capture(capf, req.TryGetValue("card", out object cardv) ? cardv as string : null);
                    done["ok"] = true;
                }
                catch (Exception e)
                {
                    done["ok"] = false;
                    done["error"] = e.ToString();
                    Logger.LogError("KKSR Stage: capture: " + e);
                }
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("inventory", out object iv) && iv is bool ib && ib)
            {
                try
                {
                    done["result"] = Inventory();
                    done["ok"] = true;
                }
                catch (Exception e)
                {
                    done["ok"] = false;
                    done["error"] = e.ToString();
                }
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            if (req.TryGetValue("clone", out object cv) && cv is bool cb && cb)
            {
                try
                {
                    done["result"] = CloneCharacter();
                    done["ok"] = true;
                }
                catch (Exception e)
                {
                    done["ok"] = false;
                    done["error"] = e.ToString();
                    Logger.LogError("KKSR Stage: clone: " + e);
                }
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            // 2026-11-17 (WP4, the repeatable burst): {"id", "pose": t} while held: the held animators moved to normalised time t,
            // nothing else changed (the frozen bones stay frozen, the H processor stays paused). A burst made of such steps is the
            // same frame by frame in every run: the pose a function of t, the noise summed away by each step's converged still
            if (req.TryGetValue("pose", out object pv) && pv is double pd)
            {
                done["ok"] = _hold;
                if (_hold)
                    _time = (float)pd;
                else
                    done["error"] = "pose needs a hold first";
                done["time"] = _time;
                done["frame"] = Time.frameCount;
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
                return;
            }
            try
            {
                bool hold = req.TryGetValue("hold", out object h) && h is bool hb && hb;
                if (hold)
                {
                    _time = req.TryGetValue("time", out object t) && t is double td ? (float)td : 0.3f;
                    _props = req.TryGetValue("props", out object pr) && pr is bool prb && prb;
                    _eyes = req.TryGetValue("eyes", out object e) && e is double ed ? (int)ed : 0;
                    _mouth = req.TryGetValue("mouth", out object m) && m is double md ? (int)md : 0;
                    _eyebrow = req.TryGetValue("eyebrow", out object b) && b is double bd ? (int)bd : 0;
                    Take();
                    // 11-18 (unit cache): {"look": false} also stops where the characters look (their eye and neck look
                    // controllers paused: the head and eyes stay as they are instead of turning to each new camera); put back on release
                    if (req.TryGetValue("look", out object lk) && lk is bool lkb && !lkb)
                        foreach (ChaControl c in FindObjectsOfType<ChaControl>())
                            foreach (Behaviour lookCtrl in new Behaviour[] { c != null ? c.eyeLookCtrl : null, c != null ? c.neckLookCtrl : null })
                                if (lookCtrl != null && lookCtrl.enabled)
                                {
                                    lookCtrl.enabled = false;
                                    _frozen.Add(lookCtrl);
                                }
                    _hold = true;
                    _resetIn = 3; // after the held pose has been played and drawn
                }
                else
                {
                    Release();
                    _hold = false;
                }
                done["ok"] = true;
                done["hold"] = _hold;
                done["time"] = _time;
                done["characters"] = _held.Select(x => (object)new JObj
                {
                    { "name", x.Character == null ? null : x.Character.fileParam?.fullname },
                    { "card", x.Character == null ? null : x.Character.chaFile?.charaFileName },
                    { "state", x.StateName },
                    { "stateHash", x.State },
                }).ToList();
            }
            catch (Exception e)
            {
                done["ok"] = false;
                done["error"] = e.ToString();
            }
            done["frame"] = Time.frameCount;
            try
            {
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
            }
            catch (Exception e)
            {
                Logger.LogError("KKSR Stage: done file: " + e.Message);
            }
            Logger.LogInfo("KKSR Stage: " + (_hold ? "holding " + _held.Count + " characters at t=" + _time : "let go"));
        }

        private System.Collections.IEnumerator WaitFrames(string id, int frames)
        {
            float start = Time.realtimeSinceStartup;
            int from = Time.frameCount;
            while (Time.frameCount - from < frames)
                yield return null;
            Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), new JObj
            {
                { "id", id }, { "ok", true }, { "frames", Time.frameCount - from }, { "seconds", Time.realtimeSinceStartup - start }, { "frame", Time.frameCount },
            });
        }

        private System.Collections.IEnumerator StillAt(string id, int at, int frames)
        {
            var done = new JObj { { "id", id }, { "at", at } };
            BepInEx.Configuration.ConfigFile config = BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) && info.Instance != null
                ? info.Instance.Config : null;
            BepInEx.Configuration.ConfigEntry<int> count = null;
            BepInEx.Configuration.ConfigEntry<bool> still = null;
            if (config != null)
            {
                config.TryGetEntry(new BepInEx.Configuration.ConfigDefinition("Look", "Converged still: frames"), out count);
                config.TryGetEntry(new BepInEx.Configuration.ConfigDefinition("Look", "Converged still"), out still);
            }
            if (count == null || still == null)
                done["error"] = "the bridge's [Look] Converged still settings were not found";
            else if (Time.frameCount > at)
                done["error"] = "frame " + Time.frameCount + " already past " + at;
            else
            {
                count.Value = frames;
                while (Time.frameCount < at)
                    yield return null;
                still.Value = true;
                done["ok"] = true;
            }
            done["frame"] = Time.frameCount;
            Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
        }

        private System.Collections.IEnumerator WaitStill(string id, int frames, float timeout)
        {
            float start = Time.realtimeSinceStartup;
            float count = 0f;
            while (Time.realtimeSinceStartup - start < timeout)
            {
                count = Shader.GetGlobalFloat("_KKSU_StillCount");
                if (count >= frames)
                    break;
                yield return null;
            }
            var done = new JObj
            {
                { "id", id }, { "ok", count >= frames }, { "summed", count }, { "wanted", frames },
                { "seconds", Time.realtimeSinceStartup - start }, { "frame", Time.frameCount },
            };
            if (count < frames)
                done["error"] = "the still summed " + count + " of " + frames + " frames in " + timeout + " s";
            Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
        }

        // the state each character's animator is in now: the one held (an H scene's position keeps its state)
        private void Take()
        {
            _held.Clear();
            foreach (HSceneProc h in FindObjectsOfType<HSceneProc>())
                if (h != null && h.enabled)
                {
                    h.enabled = false;
                    _paused.Add(h);
                }
            foreach (ChaControl c in FindObjectsOfType<ChaControl>().OrderBy(x => x.name, StringComparer.Ordinal))
            {
                Animator a = c.animBody;
                int state = 0;
                string name = null;
                float at = 0f;
                if (a != null && a.isActiveAndEnabled && a.runtimeAnimatorController != null)
                {
                    AnimatorStateInfo info = a.GetCurrentAnimatorStateInfo(0);
                    state = info.fullPathHash;
                    at = info.normalizedTime - Mathf.Floor(info.normalizedTime);
                    var clips = a.GetCurrentAnimatorClipInfo(0);
                    name = clips.Length > 0 && clips[0].clip != null ? clips[0].clip.name : info.fullPathHash.ToString();
                }
                _held.Add(new Held { Character = c, State = state, StateName = name, Time = at });
                // 2026-11-17 (WP8 8b): which character, and why not held if not (free H's heroine came out unheld all day)
                Logger.LogInfo("KKSR Stage: " + c.name + " (" + (c.fileParam != null ? c.fileParam.fullname : "?") + "): animator " +
                               (a == null ? "none" : (a.isActiveAndEnabled ? "active" : "inactive") + ", controller " + (a.runtimeAnimatorController != null ? a.runtimeAnimatorController.name : "none")) +
                               ", state " + (name ?? "-"));
            }
            _propAnimators.Clear();
            _propAnimations.Clear();
            if (!_props)
                return;
            foreach (Animator a in FindObjectsOfType<Animator>())
                if (a != null && a.isActiveAndEnabled && a.runtimeAnimatorController != null && a.GetComponentInParent<ChaControl>() == null)
                    _propAnimators.Add(new KeyValuePair<Animator, int>(a, a.GetCurrentAnimatorStateInfo(0).fullPathHash));
            foreach (Animation a in FindObjectsOfType<Animation>())
                if (a != null && a.isActiveAndEnabled && a.GetComponentInParent<ChaControl>() == null)
                    _propAnimations.Add(a);
            Logger.LogInfo("KKSR Stage: " + _propAnimators.Count + " animators and " + _propAnimations.Count + " animations of props held at their first frame");
        }

        private void ApplyProps()
        {
            foreach (KeyValuePair<Animator, int> p in _propAnimators)
                if (p.Key != null && p.Key.isActiveAndEnabled)
                {
                    p.Key.Play(p.Value, 0, 0f);
                    p.Key.speed = 0f;
                }
            foreach (Animation a in _propAnimations)
            {
                if (a == null)
                    continue;
                foreach (AnimationState st in a)
                {
                    st.time = 0f;
                    st.speed = 0f;
                }
                a.Sample();
            }
        }

        private void Apply(bool early)
        {
            if (early)
                ApplyProps();
            foreach (Held h in _held)
            {
                ChaControl c = h.Character;
                if (c == null)
                    continue;
                if (early)
                {
                    Animator a = c.animBody;
                    // 2026-11-17 (WP8 8b): a character whose animator was not ready when the hold was taken (an H scene still
                    // setting its heroine up) is taken as soon as it is: its state then, held at the same moment as the others
                    if (h.State == 0 && a != null && a.isActiveAndEnabled && a.runtimeAnimatorController != null)
                    {
                        AnimatorStateInfo info = a.GetCurrentAnimatorStateInfo(0);
                        h.State = info.fullPathHash;
                        h.Time = info.normalizedTime - Mathf.Floor(info.normalizedTime);
                        var clips = a.GetCurrentAnimatorClipInfo(0);
                        h.StateName = clips.Length > 0 && clips[0].clip != null ? clips[0].clip.name : info.fullPathHash.ToString();
                        Logger.LogInfo("KKSR Stage: " + c.name + " taken late: state " + h.StateName);
                    }
                    if (a != null && a.isActiveAndEnabled && h.State != 0)
                    {
                        a.Play(h.State, 0, _time < 0f ? h.Time : _time); // time < 0: each its own moment when taken
                        a.speed = 0f;
                    }
                }
                try
                {
                    // 2026-11-17 (WP7): a pattern < 0 keeps the character's own (a studio scene's face as its author left it); the
                    // blink stays off (random), the mouth is closed only when its pattern is fixed (the H voice's lip movement)
                    c.ChangeEyesBlinkFlag(false);
                    c.ChangeEyesOpenMax(1f);
                    // 2026-11-17 (WP8, the "parallel noise"): the blink flag off only freezes the blink control's openRate where it
                    // was (fixedFlags): caught mid-blink the eyes stay shut. The game's two runs had them shut, the instance's five
                    // open - the systematic difference read as noise from running two at once. Held fully open
                    // and the external blink control the H scene hangs on the face (FaceBlendShape.BlinkCtrlEx): when it is there
                    // the eyes follow its openRate, not the face's own (the game's runs came out half and almost shut)
                    if (c.fbsCtrl != null && OpenRate != null)
                    {
                        if (c.fbsCtrl.BlinkCtrl != null)
                            OpenRate.SetValue(c.fbsCtrl.BlinkCtrl, 1f);
                        if (BlinkEx != null && BlinkEx.GetValue(c.fbsCtrl) is FBSBlinkControl ex)
                            OpenRate.SetValue(ex, 1f);
                    }
                    if (_mouth >= 0)
                        c.ChangeMouthOpenMax(0f); // closed: the voice's lip movement would open it at a random moment
                    c.ChangeMouthFixed(true);
                    if (_eyes >= 0 && c.fileStatus.eyesPtn != _eyes)
                        c.ChangeEyesPtn(_eyes, false);
                    if (_mouth >= 0 && c.fileStatus.mouthPtn != _mouth)
                        c.ChangeMouthPtn(_mouth, false);
                    if (_eyebrow >= 0 && c.fileStatus.eyebrowPtn != _eyebrow)
                        c.ChangeEyebrowPtn(_eyebrow, false);
                }
                catch (Exception e)
                {
                    Logger.LogWarning("KKSR Stage: " + c.name + ": " + e.Message);
                }
            }
        }

        private void Release()
        {
            foreach (Behaviour b in _frozen)
            {
                if (b == null)
                    continue;
                b.enabled = true;
                b.GetType().GetMethod("ResetParticlesPosition", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, null, Type.EmptyTypes, null)?.Invoke(b, null);
            }
            _frozen.Clear();
            _initOf.Clear();
            foreach (Behaviour b in _paused)
                if (b != null)
                    b.enabled = true;
            _paused.Clear();
            foreach (Held h in _held)
            {
                ChaControl c = h.Character;
                if (c == null)
                    continue;
                if (c.animBody != null)
                    c.animBody.speed = 1f;
                c.ChangeEyesBlinkFlag(true);
                c.ChangeMouthOpenMax(1f);
                c.ChangeMouthFixed(false);
            }
            _held.Clear();
            foreach (KeyValuePair<Animator, int> p in _propAnimators)
                if (p.Key != null)
                    p.Key.speed = 1f;
            foreach (Animation a in _propAnimations)
                if (a != null)
                    foreach (AnimationState st in a)
                        st.speed = 1f;
            _propAnimators.Clear();
            _propAnimations.Clear();
        }
    }
}
