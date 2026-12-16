// KKS RT render bot: drives the game through the scenes of a run file, shoots the main camera's image (after its image
// effects, without any UI) to PNG files, writes a log next to them and quits. It does nothing unless the game is started
// with the command line argument  -rtbot <run file>.
//
// Run file (UTF-8, key=value, # comments). Lines before the first name= are for the whole run:
//   out=<folder for the PNGs and the log>   timeout=<s for the whole run>   quit=1
// Each name= starts a scene:
//   mode=freeh | action      (freeh: Free H from the title; action: the main game from a save)
//   heroine=<card>  outfit=<n>          freeh: the heroine and her outfit (-1 as the card is)
//   map=<n>  mapmatch=<words | words>   the map (freeh: -1 keeps FreeHDefaults' map); words all found in its names
//   timezone=0..3                       freeh: morning, noon, evening, night (-1 keeps FreeHDefaults')
//   save=<file in UserData\save\game>   action: the save (empty: the newest)
//   cycle=Daytime | Evening | Night ... action: the times of day, shot one after another (the map reloaded for each)
//   member=<card>|<outfit>              (repeat) a group standing in a row; freeh: the H pair hidden; action: the player
//                                        hidden, the people about paused
//   place=water                         the group by the water nearest the anchor, facing it
//   door=<map n | map n>                action: the group in front of the gate leading to one of these maps, facing out (the
//                                        house behind them)
//   near=<mesh name>                    action: the group on the floor under the middle of the first mesh whose name has
//                                        this in it (a building's floor: o_ks_m03_syoku00f), the player behind them
//   spawn=x,y,z                         action: where the player is put in the save before the main game starts (so the
//                                        map loads once, at the time of day asked for)
//   shots=default | ring | group        settle=<s before the first shot>   pershot=<s per shot>
//   slide=<member>|<m/s>|<s>            0.6.39: that group member moving sideways across the picture for <s> seconds before
//                                        each shot and while it is taken (the light's smear behind a moving character)
//                                        group: views chosen round the group (front, sides, back, wide) that see the heads
//                                        through no wall, the camera not inside anything; depth of field focused on them
// Between scenes it goes back to the title. In the main game the game's save functions are skipped (the saves stay as they
// are) and the loaded save is emptied in memory (no heroines: nobody about, loads fast); the game ends through its own
// ExitDialog.GameEnd(false) (a plain Application.Quit is held by the "quit?" dialog). The male in Free H, the player and
// the town's crowd in the main game are hidden; the camera is pinned to each shot's pose just before it culls.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRtBot
{
    [BepInPlugin(GUID, "KKS RT render bot", Version)]
    [DefaultExecutionOrder(32000)] // its LateUpdate after everyone's: the shot's camera pose is the one every renderer reads
    public partial class RtBot : BaseUnityPlugin
    {
        public const string GUID = "kks.rtbot";
        public const string Version = "0.7.0"; // 0.7.0: the scripted API (BotServer.cs); 0.6.56 the skin line's with the main line's 0.6.52
        private static bool _mapsListed;

        private sealed class Member
        {
            public string Card;
            public int Outfit = -1;
            public ChaControl Character;
            public Vector3 Position;
            public Quaternion Rotation = Quaternion.identity;
        }

        private sealed class Job
        {
            public string Name = "job", Mode = "freeh", Shots = "default", MapMatch = "", Place = "", Save = "", Cycle = "Daytime", Door = "", Portraits = "";
            public string Near = ""; // 0.6.26
            public Vector3? Spawn;
            public readonly Member Heroine = new Member();
            public readonly List<Member> Group = new List<Member>();
            public int Map = -1, TimeZone = -1;
            // 2026-11-18 (after the standalone line's checks): pershot 0 by default (was 3 s). Every
            // picture waits by conditions instead (BotSettle.cs: the camera still for the bridge's history frames, the eye at rest
            // and its cut snap over, the white balance at its target, the bridge's scan pass after the run's clothes); outdoors,
            // indoors, Free H and Studio, 4 rounds each, the pictures within the 3 s ones' own spread (docs/standalone/进度.md)
            public float Settle = 10f, PerShot = 0f;
            public bool PerShotGiven; // the script wrote pershot= (else the default, which falls back to 3 s with an older bridge)
            // 2026-11-12: ready=1: settle= is the most, over once the bridge has taken the scene's materials over and taken nothing
            // for 2 s (at least 3 s); ready=0: the whole settle=; unset: ready in a fast look test (-rtbot-fast) only
            public int Ready = -1;
            public bool Diagnose, ExposureTest, Survey; // 0.6.21: survey=1 lists what still draws with its own shader
            // 0.6.40: holdeye=1: the eye adapts as in the game while the scene settles, then holds that exposure for every shot
            // of the job (hybrid, reference, sweeps alike): the same exposure each run (eye adaptation off froze whatever the eye
            // had then, and fell back on the old calibrations: the same scene came out up to half a stop apart between runs)
            public bool HoldEye;
            // 2026-12-14 (comparable pictures): eyecut=1 - before each picture the bridge takes a camera cut (BotSettle)
            public bool EyeCut;
            // 0.6.44: panel=1: after the debug shot's views, the bridge's panel (Ctrl+Shift+End) opened and the screen taken with
            // it, top and scrolled to the end (<label>_panel.png, _panel_end.png): its layout checked without the user
            public bool Panel;
            public string PanelAt; // 2026-12-12: panel=0,700,1400: taken scrolled to these places (pixels) instead
                                   // 2026-12-12: panel=ui:performance the settings panel (F7) on that tab, panel=ui?words on a search's results
            // skin line: bodyviews=<bone>[@dist[@yaw[@pitch]]]|...: close views of the heroine's body at a bone (the veins on the back
            // of the hand, the forearm, the foot): from dist metres (0.4), yaw degrees round her up from her front (0), pitch above (20)
            public string BodyViews = "";
            // skin line (2026-11-03): cameraviews=<label>@<x,y,z>@<qx,qy,qz,qw>@<fov>[@<focus m>]|...: views recorded in the game by the
            // panel's 记录当前画面 (UserData\kks_rt\repro_<time>.txt), the camera's place and turn in the heroine's root's own space
            public string CameraViews = "";
            // skin line (2026-11-03): lights=<path>@<qx,qy,qz,qw local>@<intensity>@<r,g,b>|...: the lights as the scene record found them
            // (the H scene's key light turns with the camera and its turn and strength are the game's settings), held every frame
            public string Lights = "";
            // 0.6.45: facelight=<degrees>: (mode=action) the group turned to face the strongest directional light (the sun),
            // then that many degrees further round (positive: anticlockwise seen from above); each time of day anew
            public float FaceLight = float.NaN;
            // 0.6.46: loadasync=1: the group's members loaded side by side (each ChaControl.LoadAsync started at once); 0 (default):
            // one after another with Load. Measured (the minshuku's six, load52): Load 4.1 s, then about 14 s of frames the
            // game's and the other mods' reactions to new characters take on the main thread (12.5 s with the bridge set aside,
            // load52_vanilla); side by side 19 s and about 1 s after: no faster. The main thread is the bound, not the loading
            public bool LoadAsync = false;
            // 2026-12-12 (VRAM line): redress=1: a member just loaded in her outfit has it reloaded once more, as before; 0 (default):
            // only put on. The second build of the same clothes stood beside the first for a frame or two: 3.5 GB of video memory
            // above the settled scene with two members, the peak the instances' slots are reckoned by
            public bool Redress = true; // 2026-12-13: the old way stays the default until redress_check.py has run
            public float Timing;            // 0.6.24: timing=<s>: the ray tracing's GPU time sampled every frame for that long
            public float FrameTimes;        // 2026-11-11: frametimes=<s>: every frame's time for that long (no bridge needed: the vanilla baseline)
            public float ScriptProfile;     // 2026-11-11: scriptprofile=<s>: the scripts' Update / LateUpdate / FixedUpdate time by type
            public string TimingSweep = "";   // 0.6.24: timingsweep=Section|Key|v1|v2...: the timing again at each value
            public float StayBefore;          // 0.6.25: staybefore=<s>: on the save's map that long before going to the job's map
            public string DebugShot = "";
            public string DebugViews = ""; // 0.6.36: debugviews=1,16: only these debug views (all 17 otherwise); debugshot=* after every shot
            public string Views = "";
            // 0.6.41: faceviews=front|left|right|back3l|back3r: close views of the face (the heroine, or the group's first member),
            // facedist= metres from the eyes (0.6), 25 degrees: the eyes and the face's overlays lit and against the light
            public string FaceViews = "";
            public float FaceDist = 0.6f;
            // skin line: mouth=<0..1>: every character's mouth held that far open (to see the tongue and teeth); -1 as the game has it
            public float Mouth = -1f;
            // skin line: sweat=<0..1>: every character's sweat held there (the game's ChaFileStatus.skinTuyaRate, which an H scene
            // raises: the skin's gloss towards 1, ChangeSettingSkinGlossPower); -1 as the game has it
            public float Sweat = -1f;
            // skin line: siru=<0..2>: every character's liquid on the skin held at that level on all parts (the game's
            // ChaControl.SetSiruFlags: face, front up / down, back up / down); -1 as the game has it
            public int Siru = -1;
            // skin line: nude=1: the heroine's clothes all off after settling (the breasts' and the trunk's skin; 0: all on)
            public bool Nude;
            public bool Direct = true; // 2026-11-18 (WP9 9B): Free H entered without the menu (direct=0: through it)
            public bool WorldCache = true; // 2026-11-18 (WP9 9B): the main game's emptied world kept as bytes (worldcache=0: the file)
            public string GroupViews = ""; // 0.6.6: shots=group: only these views (front | left | right | back | wide | wideback)
            public string NightKeys = "";  // 0.6.7: shots=group: the front view again at these night keys (lux, e.g. 20|10|5)
            public bool Chart;             // 0.6.7: shots=group: a ColorChecker, an 18 % grey ball and a chrome ball beside the group
            public string Sweep = "";
            public string Set = "";        // 0.6.37: set=Section|Key|value ; ...: bridge settings held for this job only (put back after)      // 0.6.18: "Section|Key|v1|v2...": the front view again at each value of a bridge setting (put back after)
            public bool TwinSwap;          // 0.6.17: the twin pair the other way round (the twin where the room grey was): the place's own light apart from the shader's
            public bool DumpRoom;
            public string Burst = "";
            public string Slide = ""; // 0.6.39: slide=<member>|<m/s>|<s>: that member moving across the picture while it is taken
            public bool BurstSettle;
            // skin line (liquid high-speed series): bursttimes=0,0.1,0.2 or 0-6/0.5 (from-to/step, mixed with commas): the burst's
            // moments in game seconds (the liquid simulation's clock, Time.deltaTime summed) instead of 0 ... 10 s;
            // burstsize=1920x1080 (960x540); sweepburst=1: each sweep value shot as a burst from the moment it is set (an emitter
            // switched on, a squirt started); burstonly=1: no 4K shot after a burst (one stalls the game about 2 s)
            public float[] BurstTimes;
            public int BurstWidth = 960, BurstHeight = 540, BurstMost;
            public bool SweepBurst, BurstOnly;
            // skin line: pose=<mode>/<id>[/<female controller>]: Free H in that position (HSceneProc.lstAnimInfo, set the way the
            // game's position list sets it); aibu/1/kha_f_01 lying on her back (仰向け愛撫), aibu/0/kha_f_00 standing (the scene's
            // first). The controller only checked (a mod's position can take a vanilla id); notes/kks_h_position_api.md
            public string Pose = "";
            // skin line: hmotion=<animator state>[@speed 0-1]: after the pose, the H scene's action processor plays that state
            // (HActionBase.SetPlay, as the scene's own flow does: WLoop / SLoop the insertion's loops) and the bot holds its speed
            // (HFlag.speedCalc) every frame while the job runs, so the body keeps moving through the shots (a liquid on a moving
            // body: a live test left none on her while she moved, the bot's still pose kept it)
            public string HMotion = "";
            // skin line: malesilhouette=<alpha 0-1>: the male drawn as the game's see-through silhouette (ChangeSimpleBodyDraw with
            // that alpha, as the user plays: 0.69) instead of hidden (visibleAll off); -1 (default) hidden. Live tests had
            // him as a silhouette and the liquid went through her; the bot's, with him hidden, kept it on her
            public float MaleSilhouette = -1f;
            // 0.7.0 (BotServer's scene command, not a key): the scene stays once settled, for the shots commands to come
            public bool Stay;
            // 0.7.0: steady=<at most s>: before the shots, until the picture and the exposure stop changing (BotServer.WaitSteady)
            public float Steady;
        }

        private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private const int CharacterLayer = 10;
        private static readonly string[] BaseOutfits = { "Plain 普段", "Swim 水着", "Pajamas パジャマ", "Bathing お風呂 (汉化: 浴衣)" };
        private static RtBot _instance;

        private readonly List<Job> _jobs = new List<Job>();
        private Job _job;
        private string _outDir;
        private float _timeout = 1800f;
        private bool _quit = true, _finished;
        private StreamWriter _log;
        private float _start;
        private readonly List<ChaControl> _hidden = new List<ChaControl>();
        private readonly Dictionary<ChaControl, Renderer[]> _hiddenRenderers = new Dictionary<ChaControl, Renderer[]>(); // 0.6.5
        private float _hiddenRenderersAt;
        private GameObject _groupRoot;
        private Vector3 _groupAt, _groupFacing = Vector3.forward; // 0.6.26: where the group stands, the way it faces
        private readonly List<ActionGame.Chara.Base> _hiddenBases = new List<ActionGame.Chara.Base>();
        private HashSet<ChaControl> _keepShown;
        private float _hideScanAt;
        private Camera _pinned;
        private Vector3 _pinPosition;
        private Quaternion _pinRotation;

        // 0.6.0: background mode (run_jobs.ps1 default): the game keeps rendering while another window has the focus, makes no
        // sound, and stays a borderless window of the render size (the game may switch itself to full screen from setup.xml;
        // full screen loses its picture when it loses the focus)
        private bool _background;
        private float _nextWindowCheck;
        private int _windowWidth, _windowHeight;
        private bool _sizeTold;

        private void KeepBackground()
        {
            if (!_background || Time.unscaledTime < _nextWindowCheck)
                return;
            _nextWindowCheck = Time.unscaledTime + 1f;
            if (!Application.runInBackground)
                Application.runInBackground = true;
            if (AudioListener.volume > 0f)
                AudioListener.volume = 0f;
            int width = _windowWidth > 0 ? _windowWidth : Screen.currentResolution.width;
            int height = _windowHeight > 0 ? _windowHeight : Screen.currentResolution.height;
            if (Screen.fullScreenMode != FullScreenMode.Windowed)
            {
                Log("background: the game went " + Screen.fullScreenMode + ": back to a window " + width + "x" + height);
                Screen.SetResolution(width, height, FullScreenMode.Windowed);
            }
            else if (_windowWidth > 0 && _windowHeight > 0 && (Screen.width != width || Screen.height != height) && !_sizeTold)
            {
                // the game's own setup put another size (setup.xml): the one asked for
                _sizeTold = true;
                Log("background: the window is " + Screen.width + "x" + Screen.height + ": back to " + width + "x" + height);
                Screen.SetResolution(width, height, FullScreenMode.Windowed);
            }
        }

        private void Awake()
        {
            string[] args = Environment.GetCommandLineArgs();
            // 2026-11-12: -rtbot-fast (run_jobs -Fast): a look test, not the user's view - no MSAA (run_jobs gives 1920 x 1080 too):
            // several lines queue for one game; a 4K picture with 8x MSAA took most of each run
            Fast = Array.IndexOf(args, "-rtbot-fast") >= 0;
            if (Fast)
                QualitySettings.antiAliasing = 0;
            ReadUpscaleArgs(args); // 2026-11-12: the session's super resolution (BotUpscale.cs)
            // the render size run_jobs asked for (-screen-width / -height): the window goes back to it, not to the monitor's
            // (a fast test's 1920 x 1080 became 3840 x 2160 when setup.xml put the game in full screen)
            int sw = Array.IndexOf(args, "-screen-width"), sh = Array.IndexOf(args, "-screen-height");
            if (sw >= 0 && sw + 1 < args.Length)
                int.TryParse(args[sw + 1], out _windowWidth);
            if (sh >= 0 && sh + 1 < args.Length)
                int.TryParse(args[sh + 1], out _windowHeight);
            // 0.7.0: -rtbot-serve <session folder>: the scripted API (BotServer.cs): commands from scripts instead of a run file
            int serve = Array.IndexOf(args, "-rtbot-serve");
            if (serve >= 0 && serve + 1 < args.Length)
            {
                AwakeServe(args[serve + 1]);
                return;
            }
            int at = Array.IndexOf(args, "-rtbot");
            if (at < 0 || at + 1 >= args.Length)
            {
                enabled = false;
                return;
            }
            _instance = this;
            _start = Time.realtimeSinceStartup;
            try
            {
                ReadRun(args[at + 1]);
                Directory.CreateDirectory(_outDir);
                _log = new StreamWriter(Path.Combine(_outDir, "run.log"), true, new UTF8Encoding(false)) { AutoFlush = true };
            }
            catch (Exception e)
            {
                Logger.LogError("render bot: run file " + args[at + 1] + " unreadable: " + e.Message);
                enabled = false;
                return;
            }
            Log("render bot " + Version + ", run " + args[at + 1] + ": " + string.Join(", ", _jobs.Select(j => j.Name + " (" + j.Mode + ")").ToArray()));
            BlockSaves();
            // the shot's camera pose, set again just before the camera culls (whatever else moved it in LateUpdate)
            Camera.onPreCull += PinCamera;
            // no sound while it works (title music, voices)
            AudioListener.volume = 0f;
            Application.runInBackground = true; // keeps rendering when the window loses focus (screen lock at night)
            StartCoroutine(Guard(RunAll()));
        }

        private void ReadRun(string path)
        {
            _outDir = Path.GetDirectoryName(path);
            ParseJobs(File.ReadAllLines(path, Encoding.UTF8), _jobs, true);
        }

        // a run file's lines into jobs: the whole run's keys before the first name= (only from a run file: globals), then the
        // jobs (0.7.0: also a job block from a script, BotServer's job command)
        private void ParseJobs(IEnumerable<string> lines, List<Job> jobs, bool globals)
        {
            Job job = null;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant(), value = line.Substring(eq + 1).Trim();
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                if (key == "name")
                {
                    job = new Job { Name = value };
                    jobs.Add(job);
                    continue;
                }
                if (job == null)
                {
                    if (globals)
                    switch (key)
                    {
                        case "out": _outDir = value; break;
                        case "timeout": _timeout = float.Parse(value, culture); break;
                        case "quit": _quit = value != "0"; break;
                        case "background": _background = value != "0"; break;
                    }
                    continue;
                }
                ApplyKey(job, key, value);
            }
            if (jobs.Count == 0)
                throw new Exception("no name= line");
            // 0.5.0: a main-game scene with several times of day becomes one start of the main game per time (reloading the
            // map in place showed only the area the player had walked into: the pool and the hotel were gone by noon)
            var expanded = new List<Job>();
            foreach (Job j in jobs)
            {
                string[] cycles = j.Cycle.Split('|').Select(c => c.Trim()).Where(c => c.Length > 0).ToArray();
                if (j.Mode != "action" || cycles.Length <= 1)
                {
                    expanded.Add(j);
                    continue;
                }
                foreach (string cycle in cycles)
                {
                    var copy = new Job
                    {
                        Name = j.Name + "_" + cycle, Mode = j.Mode, Shots = j.Shots, MapMatch = j.MapMatch, Place = j.Place, Save = j.Save, Cycle = cycle,
                        Door = j.Door, Spawn = j.Spawn, Map = j.Map, TimeZone = j.TimeZone, Settle = j.Settle, PerShot = j.PerShot, Portraits = j.Portraits, DebugShot = j.DebugShot, DebugViews = j.DebugViews, Views = j.Views, FaceViews = j.FaceViews, FaceDist = j.FaceDist, Mouth = j.Mouth, Sweat = j.Sweat, Siru = j.Siru, Nude = j.Nude, GroupViews = j.GroupViews, NightKeys = j.NightKeys, Chart = j.Chart, TwinSwap = j.TwinSwap, Sweep = j.Sweep, Set = j.Set, DumpRoom = j.DumpRoom, Burst = j.Burst, Slide = j.Slide, BurstSettle = j.BurstSettle, BurstTimes = j.BurstTimes, BurstWidth = j.BurstWidth, BurstHeight = j.BurstHeight, SweepBurst = j.SweepBurst, BurstOnly = j.BurstOnly, Pose = j.Pose, HMotion = j.HMotion, MaleSilhouette = j.MaleSilhouette, Diagnose = j.Diagnose, ExposureTest = j.ExposureTest, HoldEye = j.HoldEye, EyeCut = j.EyeCut, Panel = j.Panel, BodyViews = j.BodyViews, CameraViews = j.CameraViews, Lights = j.Lights, FaceLight = j.FaceLight, LoadAsync = j.LoadAsync, Redress = j.Redress, Survey = j.Survey, Timing = j.Timing, TimingSweep = j.TimingSweep, FrameTimes = j.FrameTimes, ScriptProfile = j.ScriptProfile, StayBefore = j.StayBefore, Direct = j.Direct, WorldCache = j.WorldCache, PerShotGiven = j.PerShotGiven
                    };
                    copy.Heroine.Card = j.Heroine.Card;
                    copy.Heroine.Outfit = j.Heroine.Outfit;
                    foreach (Member m in j.Group)
                        copy.Group.Add(new Member { Card = m.Card, Outfit = m.Outfit });
                    expanded.Add(copy);
                }
            }
            jobs.Clear();
            jobs.AddRange(expanded);
        }

        // 0.7.0: one key of a job block onto a job (the run file's and BotServer's job, scene and shots commands)
        private static void ApplyKey(Job job, string key, string value)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            switch (key)
            {
                case "mode": job.Mode = value.ToLowerInvariant(); break;
                case "heroine": job.Heroine.Card = value; break;
                case "outfit": job.Heroine.Outfit = int.Parse(value); break;
                case "map": job.Map = int.Parse(value); break;
                case "mapmatch": job.MapMatch = value; break;
                case "timezone": job.TimeZone = int.Parse(value); break;
                case "save": job.Save = value; break;
                case "cycle": job.Cycle = value; break;
                case "place": job.Place = value.ToLowerInvariant(); break;
                case "door": job.Door = value; break;
                case "near": job.Near = value; break;
                case "portraits": job.Portraits = value; break;
                case "diagnose": job.Diagnose = value == "1"; break;
                case "survey": job.Survey = value == "1"; break;
                case "timing": job.Timing = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "frametimes": job.FrameTimes = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "scriptprofile": job.ScriptProfile = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "timingsweep": job.TimingSweep = value; break;
                case "staybefore": job.StayBefore = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "exposuretest": job.ExposureTest = value == "1"; break;
                case "holdeye": job.HoldEye = value == "1"; break;
                case "eyecut": job.EyeCut = value == "1"; break;
                case "panel": job.Panel = value.Length > 0 && value != "0"; job.PanelAt = value.IndexOf(',') >= 0 || value.StartsWith("ui") ? value : null; break;
                case "bodyviews": job.BodyViews = value; break;
                case "cameraviews": job.CameraViews = value; break;
                case "lights": job.Lights = value; break;
                case "facelight": job.FaceLight = float.Parse(value, culture); break;
                case "loadasync": job.LoadAsync = value != "0"; break;
                case "redress": job.Redress = value != "0"; break;
                case "debugshot": job.DebugShot = value; break;
                case "debugviews": job.DebugViews = value; break;
                case "views": job.Views = value; break;
                case "faceviews": job.FaceViews = value; break;
                case "facedist": job.FaceDist = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "nude": job.Nude = value == "1"; break;
                case "mouth": job.Mouth = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "sweat": job.Sweat = float.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "siru": job.Siru = int.Parse(value, System.Globalization.CultureInfo.InvariantCulture); break;
                case "groupviews": job.GroupViews = value; break;
                case "nightkeys": job.NightKeys = value; break;
                case "chart": job.Chart = value == "1"; break;
                case "twinswap": job.TwinSwap = value == "1"; break;
                case "sweep": job.Sweep = value; break;
                case "set": job.Set = value; break;
                case "dumproom": job.DumpRoom = value == "1"; break;
                case "burst": job.Burst = value; break;
                case "slide": job.Slide = value; break;
                case "burstsettle": job.BurstSettle = value == "1"; break;
                case "bursttimes": job.BurstTimes = ParseTimes(value); break;
                case "burstsize":
                {
                    string[] wh = value.ToLowerInvariant().Split('x');
                    job.BurstWidth = int.Parse(wh[0].Trim(), culture);
                    // (the liquid line, 12-13: WxHxN - up to N moments instead of 160, for a 60 fps video; held to 3 GB of frames on the GPU)
                    job.BurstMost = wh.Length > 2 ? int.Parse(wh[2].Trim(), culture) : 0;
                    job.BurstHeight = int.Parse(wh[1].Trim(), culture);
                    break;
                }
                case "sweepburst": job.SweepBurst = value == "1"; break;
                case "burstonly": job.BurstOnly = value == "1"; break;
                case "pose": job.Pose = value; break;
                case "hmotion": job.HMotion = value; break;
                case "malesilhouette": job.MaleSilhouette = float.Parse(value, culture); break;
                case "spawn":
                {
                    float[] v = value.Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray();
                    job.Spawn = new Vector3(v[0], v[1], v[2]);
                    break;
                }
                case "shots": job.Shots = value.ToLowerInvariant(); break;
                case "settle": job.Settle = float.Parse(value, culture); break;
                case "ready": job.Ready = int.Parse(value, culture); break;
                case "pershot": job.PerShot = float.Parse(value, culture); job.PerShotGiven = true; break;
                case "direct": job.Direct = value.Trim() != "0"; break;
                case "worldcache": job.WorldCache = value.Trim() != "0"; break;
                case "steady": job.Steady = float.Parse(value, culture); break;
                case "member":
                {
                    string[] parts = value.Split('|');
                    job.Group.Add(new Member { Card = parts[0].Trim(), Outfit = parts.Length > 1 ? int.Parse(parts[1].Trim()) : -1 });
                    break;
                }
            }
        }

        // 0.6.7: a setting of the ray-tracing bridge (its BepInEx config), null when the bridge is not loaded
        private static ConfigEntryBase BridgeConfig(string section, string key)
        {
            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out PluginInfo info) || info.Instance == null)
                return null;
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in info.Instance.Config)
                if (pair.Key.Section == section && pair.Key.Key == key)
                    return pair.Value;
            return null;
        }

        // 2026-11-14 (VRAM line): for the set command only - a key the bridge does not have, looked up in the other loaded
        // plugins' configs, so a script can switch a companion plugin (the Graphics port's let-go) for an A/B in one session.
        // Held and put back at the script's end like a bridge setting.
        private static ConfigEntryBase OtherPluginConfig(string section, string key)
        {
            foreach (PluginInfo other in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
            {
                if (other == null || other.Instance == null || other.Metadata.GUID == "kks.rtbridge")
                    continue;
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in other.Instance.Config)
                    if (pair.Key.Section == section && pair.Key.Key == key)
                        return pair.Value;
            }
            return null;
        }

        // ---- 0.6.7: a lighting reference (chart=1), as film sets use one: an X-Rite ColorChecker (its 24 published sRGB values,
        // matte), an 18 % grey ball and a chrome ball, beside the group, facing where the group faces. Each group shot logs where
        // the patches and the balls are in the picture; tools\rtbot\chart_check.py measures them
        private static readonly byte[,] CheckerSrgb =
        {
            { 115, 82, 68 }, { 194, 150, 130 }, { 98, 122, 157 }, { 87, 108, 67 }, { 133, 128, 177 }, { 103, 189, 170 },
            { 214, 126, 44 }, { 80, 91, 166 }, { 193, 90, 99 }, { 94, 60, 108 }, { 157, 188, 64 }, { 224, 163, 46 },
            { 56, 61, 150 }, { 70, 148, 73 }, { 175, 54, 60 }, { 231, 199, 31 }, { 187, 86, 149 }, { 8, 133, 161 },
            { 243, 243, 242 }, { 200, 200, 200 }, { 160, 160, 160 }, { 122, 122, 121 }, { 85, 85, 85 }, { 52, 52, 52 },
        };
        private readonly List<GameObject> _chartObjects = new List<GameObject>();
        private readonly List<Vector3> _chartPoints = new List<Vector3>(); // 24 patch centres, the grey ball, the chrome ball
        private float _chartBallRadius = 0.125f;
        private bool _twinSwap;
        private bool _chartPatches;
        private int _chartLayer;

        private void ClearChart()
        {
            foreach (GameObject o in _chartObjects)
                if (o != null)
                    Destroy(o);
            _chartObjects.Clear();
            _chartPoints.Clear();
            _chartPatches = false;
        }

        // Free H: the two balls only (16 cm), at chest height 38 cm to each side of the heroine, a little in front
        private void PlaceBalls(ChaControl heroine)
        {
            ClearChart();
            Material template = ChartTemplate();
            if (template == null)
            {
                Log("balls: no opaque Standard material in the scene to copy: no balls");
                return;
            }
            Vector3 head = heroine.objHeadBone != null ? heroine.objHeadBone.transform.position : heroine.transform.position + Vector3.up * 1.5f;
            Vector3 chest = head + Vector3.down * 0.35f;
            Vector3 front = Vector3.ProjectOnPlane(heroine.transform.forward, Vector3.up);
            front = front.sqrMagnitude > 1e-4f ? front.normalized : Vector3.forward;
            Vector3 side = Vector3.Cross(Vector3.up, front).normalized;
            _chartBallRadius = 0.08f;
            GameObject grey = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, new Color(118f / 255f, 118f / 255f, 118f / 255f), 0f, 0.05f));
            grey.transform.position = chest - side * 0.38f + front * 0.1f;
            grey.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            GameObject chrome = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, Color.white, 1f, 1f));
            chrome.transform.position = chest + side * 0.38f + front * 0.1f;
            chrome.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            // 0.6.8: a glossy white ball (the reflections between matte and mirror: a lamp's soft highlight, the room's blurred
            // image), below the grey one
            GameObject glossy = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, new Color(230f / 255f, 230f / 255f, 230f / 255f), 0f, 0.6f));
            glossy.transform.position = chest + side * 0.38f + front * 0.1f + Vector3.down * 0.25f;
            glossy.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            _chartPoints.Add(grey.transform.position);
            _chartPoints.Add(chrome.transform.position);
            _chartPoints.Add(glossy.transform.position);
            // 0.6.11: the twin right below the grey ball (the glossy one below the chrome one)
            PlaceTwin(chest - side * 0.38f + front * 0.1f + Vector3.down * 0.25f);
            Log("balls: grey and chrome beside the chest at " + chest.ToString("F2") + " (copied from material '" + template.name + "')");
        }

        private void PlaceChart(Vector3 centre, Vector3 forward, float width)
        {
            ClearChart();
            _chartBallRadius = 0.125f;
            _chartPatches = true;
            Material template = ChartTemplate();
            if (template == null)
            {
                Log("chart: no opaque Standard material in the scene to copy: no chart");
                return;
            }
            Vector3 front = Vector3.ProjectOnPlane(forward, Vector3.up);
            front = front.sqrMagnitude > 1e-4f ? front.normalized : Vector3.forward;
            Vector3 side = Vector3.Cross(Vector3.up, front).normalized;
            // 0.6.13: 0.9 m beyond the last member again (1.2 m and the twin pair beyond it left the picture)
            Vector3 foot = new Vector3(centre.x, centre.y - 1.0f, centre.z) + side * (width * 0.5f + 0.9f);
            // the chart: 0.9 x 0.6 m, its middle 1.25 m up; patch 1 (dark skin) top left as seen from the front, greys at the bottom
            const int cell = 16, border = 2;
            var texture = new Texture2D(6 * cell, 4 * cell, TextureFormat.RGBA32, false, false)
            {
                name = "RTBot ColorChecker", filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp
            };
            var pixels = new Color32[6 * cell * 4 * cell];
            for (int y = 0; y < 4 * cell; y++)
                for (int x = 0; x < 6 * cell; x++)
                {
                    int i = (3 - y / cell) * 6 + x / cell;
                    bool edge = x % cell < border || x % cell >= cell - border || y % cell < border || y % cell >= cell - border;
                    pixels[y * 6 * cell + x] = edge ? new Color32(20, 20, 20, 255) : new Color32(CheckerSrgb[i, 0], CheckerSrgb[i, 1], CheckerSrgb[i, 2], 255);
                }
            texture.SetPixels32(pixels);
            texture.Apply(false, false);
            GameObject chart = ChartPrimitive(PrimitiveType.Quad, ChartMaterial(template, texture, Color.white, 0f, 0.05f));
            chart.transform.position = foot + Vector3.up * 1.25f;
            chart.transform.rotation = Quaternion.LookRotation(-front, Vector3.up); // its visible side towards the front
            chart.transform.localScale = new Vector3(0.9f, 0.6f, 1f);
            for (int row = 0; row < 4; row++)
                for (int col = 0; col < 6; col++)
                    _chartPoints.Add(chart.transform.TransformPoint(new Vector3(-0.5f + (col + 0.5f) / 6f, 0.5f - (row + 0.5f) / 4f, 0f)));
            // the balls below it: 18 % grey (sRGB 118) matte, and chrome
            GameObject grey = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, new Color(118f / 255f, 118f / 255f, 118f / 255f), 0f, 0.05f));
            grey.transform.position = foot + Vector3.up * 0.45f - side * 0.2f;
            grey.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            GameObject chrome = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, Color.white, 1f, 1f));
            chrome.transform.position = foot + Vector3.up * 0.45f + side * 0.2f;
            chrome.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            // 0.6.8: the glossy white ball beside them
            GameObject glossy = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, new Color(230f / 255f, 230f / 255f, 230f / 255f), 0f, 0.6f));
            glossy.transform.position = foot + Vector3.up * 0.45f + side * 0.6f;
            glossy.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            _chartPoints.Add(grey.transform.position);
            _chartPoints.Add(chrome.transform.position);
            _chartPoints.Add(glossy.transform.position);
            // 0.6.13: the twin pair at the group's other end, 0.95 m beyond its last member, mirroring the chart (0.6.11 put the
            // twin towards the group: inside 安洁莉娜's coat; 0.6.12 beyond the chart: out of the picture). The pair: index 27
            // (twin, the characters' shader) and 28 (room grey), 0.34 m apart
            Vector3 otherFoot = new Vector3(centre.x, centre.y - 1.0f, centre.z) - side * (width * 0.5f + 0.95f);
            float twinSide = _twinSwap ? -0.17f : 0.17f;
            PlaceTwin(otherFoot + Vector3.up * 0.45f + side * twinSide);
            GameObject pair = ChartPrimitive(PrimitiveType.Sphere, ChartMaterial(template, Texture2D.whiteTexture, new Color(118f / 255f, 118f / 255f, 118f / 255f), 0f, 0.05f));
            pair.transform.position = otherFoot + Vector3.up * 0.45f - side * twinSide;
            pair.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            _chartPoints.Add(pair.transform.position);
            Log("chart: ColorChecker, grey ball and chrome ball at " + foot.ToString("F2") + " (copied from material '" + template.name + "')");
        }

        private GameObject ChartPrimitive(PrimitiveType type, Material material)
        {
            GameObject o = GameObject.CreatePrimitive(type);
            o.name = "RTBot chart " + type;
            Collider c = o.GetComponent<Collider>();
            if (c != null)
                Destroy(c);
            o.layer = _chartLayer;
            MeshRenderer r = o.GetComponent<MeshRenderer>();
            r.sharedMaterial = material;
            r.shadowCastingMode = ShadowCastingMode.On;
            r.receiveShadows = true;
            _chartObjects.Add(o);
            return o;
        }

        // the twin grey ball at this place, as the fourth ball (logged after grey, chrome, glossy; "-" when there is none)
        private void PlaceTwin(Vector3 at)
        {
            Material twin = TwinMaterial();
            if (twin == null)
            {
                Log("twin ball: no character wears a KKSUnified item material: no twin");
                _chartPoints.Add(new Vector3(float.NaN, float.NaN, float.NaN));
                return;
            }
            GameObject ball = ChartPrimitive(PrimitiveType.Sphere, twin);
            ball.transform.position = at;
            ball.transform.localScale = Vector3.one * (2f * _chartBallRadius);
            _chartPoints.Add(at);
            Log("twin ball: 18 % grey in the characters' shader (" + twin.shader.name + ") at " + at.ToString("F2"));
        }

        // 0.6.9: the twin grey ball: the same 18 % grey, matte (smoothness 0.05, no metal) as the room's grey ball, drawn by the
        // characters' shader (KKSUnified item shader, physical shading) instead of the room's. One light field, two shaders:
        // where they differ, the characters are not lit as the scene is (the scene's light field must act on the
        // characters as on everything else). A room mesh (the rays see it as the room), so the screen's ray-traced light is
        // its own. Null when no character wears such a material
        private Material TwinMaterial()
        {
            Material source = null;
            foreach (ChaControl c in FindObjectsOfType<ChaControl>())
            {
                if (c == null)
                    continue;
                foreach (Renderer r in c.GetComponentsInChildren<Renderer>(true))
                {
                    Material m = r != null ? r.sharedMaterial : null;
                    if (m != null && m.shader != null && (m.shader.name == "KKSUnified/MainItemPlus" || m.shader.name == "KKSUnified/MainOpaquePlus"))
                    {
                        source = m;
                        break;
                    }
                }
                if (source != null)
                    break;
            }
            if (source == null)
                return null;
            var grey = new Texture2D(4, 4, TextureFormat.RGBA32, false, false) { name = "RTBot twin grey" };
            var pixels = new Color32[16];
            for (int i = 0; i < 16; i++)
                pixels[i] = new Color32(118, 118, 118, 255);
            grey.SetPixels32(pixels);
            grey.Apply(false, false);
            var m2 = new Material(source) { name = "RTBot twin" };
            foreach (string t in new[] { "_ColorMask", "_DetailMask", "_EmissionMask", "_AlphaMask", "_KKSU_MetalMap", "_MetallicGlossMap" })
                if (m2.HasProperty(t))
                    m2.SetTexture(t, null);
            foreach (string t in new[] { "_NormalMap", "_NormalMapDetail" })
                if (m2.HasProperty(t))
                    m2.SetTexture(t, null);
            // 0.6.10: the line mask: red 0 (no KK metal), green 0 (no drawn lines), blue 1 (no drawn shadow). Left empty its
            // default is black: drawn shadow everywhere, and the first twin came out black
            // 0.6.16: MainItemPlus reads its line mask otherwise: blue takes the diffuse colour away (the twin had none), the
            // drawn shadow comes from _ShadowExtend and the detail mask, the lines from _DetailBLineG: a black mask there,
            // with both 0
            bool itemPlus = source.shader.name == "KKSUnified/MainItemPlus";
            var lineMask = new Texture2D(4, 4, TextureFormat.RGBA32, false, true) { name = "RTBot twin line mask" };
            var linePixels = new Color32[16];
            for (int i = 0; i < 16; i++)
                linePixels[i] = itemPlus ? new Color32(0, 0, 0, 255) : new Color32(0, 0, 255, 255);
            if (itemPlus)
            {
                m2.SetFloat("_ShadowExtend", 0f);  // drawn shadow 1 (no drawn shadow)
                m2.SetFloat("_DetailBLineG", 0f);  // no drawn lines
            }
            lineMask.SetPixels32(linePixels);
            lineMask.Apply(false, false);
            m2.SetTexture("_LineMask", lineMask);
            m2.SetFloat("_KKSU_HeadReachOn", 0f); // the source character's head reach is not this ball's
            m2.SetTexture("_MainTex", grey);
            m2.SetTextureScale("_MainTex", Vector2.one);
            m2.SetTextureOffset("_MainTex", Vector2.zero);
            m2.SetColor("_Color", Color.white);
            m2.SetFloat("_LineWidthS", 0f);         // no outline
            m2.SetFloat("_UseKKMetal", 0f);         // no KK metal / sheen
            m2.SetFloat("_ReflectiveBlend", 0f);
            m2.SetFloat("_UseKKPRim", 0f);
            m2.SetFloat("_KKSU_Class", 0f);         // cloth, with the smoothness given here (PBR)
            m2.SetFloat("_KKSU_Pbr", 1f);
            // 0.6.15: a PBR material's colour is its _KKSU_Tint (the bridge sets it for PBR cards): unset it is black, and
            // every twin until 0.6.14 had no diffuse colour at all
            m2.SetColor("_KKSU_Tint", Color.white);
            m2.SetFloat("_KKSU_PbrMetal", 0f);
            m2.SetFloat("_KKSU_PbrSmooth", 0.05f);
            m2.SetFloat("_KKSU_GlossScale", 1f);
            m2.SetFloat("_Glossiness", 0.05f);      // what the rays read where they take it
            m2.SetFloat("_Metallic", 0f);
            m2.renderQueue = 2000;
            return m2;
        }

        // an opaque Standard (or the bridge's room) material of the map, to copy: the chart is lit as the map is
        private Material ChartTemplate()
        {
            foreach (MeshRenderer r in FindObjectsOfType<MeshRenderer>())
            {
                Material m = r.sharedMaterial;
                if (m == null || m.shader == null || m.renderQueue > 2500 || !r.enabled || !r.gameObject.activeInHierarchy)
                    continue;
                if (m.shader.name == "Standard" || m.shader.name == "KKSUnified/RoomStandard")
                {
                    _chartLayer = r.gameObject.layer;
                    return m;
                }
            }
            return null;
        }

        private static Material ChartMaterial(Material template, Texture texture, Color color, float metallic, float smoothness)
        {
            var m = new Material(template) { name = "RTBot chart" };
            foreach (string k in new[] { "_EMISSION", "_NORMALMAP", "_METALLICGLOSSMAP", "_SPECGLOSSMAP", "_PARALLAXMAP", "_DETAIL_MULX2", "_ALPHATEST_ON", "_ALPHABLEND_ON", "_ALPHAPREMULTIPLY_ON" })
                m.DisableKeyword(k);
            foreach (string t in new[] { "_BumpMap", "_OcclusionMap", "_MetallicGlossMap", "_SpecGlossMap", "_EmissionMap", "_DetailAlbedoMap", "_DetailNormalMap", "_ParallaxMap", "_DetailMask" })
                if (m.HasProperty(t))
                    m.SetTexture(t, null);
            if (m.HasProperty("_MainTex"))
            {
                m.SetTexture("_MainTex", texture);
                m.SetTextureScale("_MainTex", Vector2.one);
                m.SetTextureOffset("_MainTex", Vector2.zero);
            }
            if (m.HasProperty("_Color"))
                m.SetColor("_Color", color);
            if (m.HasProperty("_Metallic"))
                m.SetFloat("_Metallic", metallic);
            if (m.HasProperty("_Glossiness"))
                m.SetFloat("_Glossiness", smoothness);
            if (m.HasProperty("_GlossMapScale"))
                m.SetFloat("_GlossMapScale", smoothness);
            if (m.HasProperty("_EmissionColor"))
                m.SetColor("_EmissionColor", Color.black);
            // what the bridge wrote on the template is not ours: its flags (normal map, metallic map, emission, smoothness in
            // alpha), its optics by name (the minshuku floor's wood, the Free H door's paper: the chrome ball came out a matte
            // white ball, 0.6.7 first run), its parts by texture area, its cut-out, its ripples. Optics -1: our own values
            m.SetVector("_KKSU_RoomFlags", Vector4.zero);
            m.SetVector("_KKSU_Optics", new Vector4(-1f, -1f, 0f, 0f));
            // 2026-11-12 (the realistic line: the beach's 18 % grey ball, copied from the sand, kept the sand's measured
            // reflectance, 0.23, in the realistic styles and in the rays): none of the template's measured values
            m.SetVector("_KKSU_Measured", Vector4.zero);
            m.SetFloat("_KKSU_PartCount", 0f);
            m.SetFloat("_KKSU_RoomCutout", 0f);
            m.SetFloat("_KKSU_HasRipples", 0f);
            m.renderQueue = 2000;
            return m;
        }

        // where the chart's patches and balls are in this shot (pixels, top left origin), for chart_check.py
        private void LogChart(Camera camera, string label)
        {
            if (_chartPoints.Count == 0)
                return;
            // 0.6.8: from the shot's pinned pose (the game moves the camera back between frames: read as it stood, 0.6.7 logged
            // positions from the game's own camera, behind or beside the chart)
            Vector3 heldPosition = camera.transform.position;
            Quaternion heldRotation = camera.transform.rotation;
            if (_pinned == camera)
                camera.transform.SetPositionAndRotation(_pinPosition, _pinRotation); // else the game's own view (Free H's first)
            try
            {
                LogChartFromPose(camera, label);
            }
            finally
            {
                camera.transform.SetPositionAndRotation(heldPosition, heldRotation);
            }
        }

        private void LogChartFromPose(Camera camera, string label)
        {
            var sb = new StringBuilder("chart ").Append(label).Append(": ").Append(camera.pixelWidth).Append('x').Append(camera.pixelHeight);
            // the balls alone (Free H): the 24 patches logged as absent
            int first = _chartPatches ? 0 : 24;
            for (int i = 0; i < first; i++)
                sb.Append(i == 0 ? " | -" : "; -");
            for (int k = 0; k < _chartPoints.Count; k++)
            {
                int i = first + k;
                Vector3 s = camera.WorldToScreenPoint(_chartPoints[k]);
                sb.Append(i == 0 ? " | " : "; ");
                if (float.IsNaN(_chartPoints[k].x) || s.z <= 0f)
                {
                    sb.Append('-');
                    continue;
                }
                sb.Append(s.x.ToString("0")).Append(',').Append((camera.pixelHeight - s.y).ToString("0"));
                if (i >= 24)
                {
                    // the ball's radius in pixels
                    Vector3 edge = camera.WorldToScreenPoint(_chartPoints[k] + camera.transform.right * _chartBallRadius);
                    sb.Append(',').Append(Mathf.Abs(edge.x - s.x).ToString("0"));
                }
            }
            Log(sb.ToString());
        }

        private string Elapsed => (Time.realtimeSinceStartup - _start).ToString("0.0") + " s";

        private void Log(string text)
        {
            string prefix = _job != null ? _job.Name + ": " : "";
            Logger.LogInfo("render bot: " + prefix + text);
            _log?.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + " " + Elapsed + "] " + prefix + text);
        }

        // ---- the saves stay as they are: the game's save functions skipped while the bot runs (memory only)

        private void BlockSaves()
        {
            try
            {
                var harmony = new Harmony(GUID);
                var skip = new HarmonyMethod(typeof(RtBot).GetMethod(nameof(SkipSave), BindingFlags.Static | BindingFlags.NonPublic));
                int patched = 0;
                foreach (Type type in new[] { typeof(SaveData.WorldData), typeof(SaveData.GlobalData) })
                    foreach (MethodInfo method in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if ((method.Name == "Save" || method.Name == "AutoSave") && !method.IsAbstract && !method.ContainsGenericParameters)
                        {
                            harmony.Patch(method, prefix: skip);
                            patched++;
                        }
                Log("save functions skipped while the bot runs: " + patched);
            }
            catch (Exception e)
            {
                Log("WARNING save functions not patched: " + e.Message);
            }
        }

        private static bool SkipSave(MethodBase __originalMethod)
        {
            _instance?.Log("skipped " + __originalMethod.DeclaringType?.Name + "." + __originalMethod.Name);
            return false;
        }

        private void Update()
        {
            HeartbeatTick(); // 2026-11-12: the watchdog's heartbeat (BotWatchdog.cs), from the main thread
            KeepBackground();
            KeepAntiAliasing(); // 0.6.51
            if (_finished)
                return;
            if (Time.realtimeSinceStartup - _start > _timeout)
            {
                Log("TIMEOUT after " + Elapsed);
                Finish(false);
                return;
            }
        }

        // 0.6.51: the picture as the user sees it in front. The bot's window never takes the focus (run_jobs keeps it under
        // the others), and the user's GraphicsSettings plugin (keelhauled.graphicssettings, "Optimize in background") sets
        // the anti-aliasing to none while the game is unfocused: the bot's shots had no MSAA (renders 20261103_145058: 0x;
        // the user's own play 8x): edges, hair and leaves aliased, read as noise (the bot's pictures came out noisier than
        // the game). Every 2 s while that plugin holds the MSAA at 0, it is told the game has the focus (its own handler puts
        // its saved value back); nothing else of it is touched, and nothing is saved.
        private float _nextAntiAliasingCheck;
        private bool _antiAliasingLogged;
        internal static bool Fast; // 2026-11-12: a fast look test (-rtbot-fast)

        private void KeepAntiAliasing()
        {
            if (Time.realtimeSinceStartup < _nextAntiAliasingCheck)
                return;
            _nextAntiAliasingCheck = Time.realtimeSinceStartup + 2f;
            if (Fast)
            {
                QualitySettings.antiAliasing = 0;
                return;
            }
            try
            {
                if (QualitySettings.antiAliasing > 0 ||
                    !BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("keelhauled.graphicssettings", out PluginInfo info) || info.Instance == null)
                    return;
                object plugin = info.Instance;
                FieldInfo saved = plugin.GetType().GetField("lastAntiAliasingValue", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                MethodInfo focus = plugin.GetType().GetMethod("OnApplicationFocus", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                int value = saved != null ? (int)saved.GetValue(plugin) : 0;
                if (focus == null || value <= 0)
                    return;
                focus.Invoke(plugin, new object[] { true });
                if (!_antiAliasingLogged)
                {
                    _antiAliasingLogged = true;
                    Log("MSAA: the graphics settings plugin had turned it off (the window has no focus): back to " + QualitySettings.antiAliasing + "x, as in front");
                }
            }
            catch (Exception e)
            {
                if (!_antiAliasingLogged)
                {
                    _antiAliasingLogged = true;
                    Log("MSAA: could not restore it (" + e.Message + ")");
                }
            }
        }

        // the hidden stay hidden, every frame (the scenes show them again on their own events); the shot's camera pose set
        // after every other LateUpdate (the main game's rig moves the camera every frame)
        private void LateUpdate()
        {
            // 0.6.3: no depth of field while the bot drives the camera, every frame after the game's own scripts (the game's
            // camera effector switches it on again each frame: 0.6.2 switched it off once, the pool's front view stayed
            // blurred and so did every diagnosis shot)
            // 2026-11-13: a camera_pan's pose for this frame set here too, before every camera's pre-cull (the bridge's, which
            // commits the camera to the ray tracing and the upscaler, may run before the pin's)
            if (_pinned != null && _panning)
            {
                PanStep();
                _pinned.transform.SetPositionAndRotation(_pinPosition, _pinRotation);
            }
            if (_pinned != null && !AllowDepthOfField)
                foreach (MonoBehaviour b in _pinned.GetComponents<MonoBehaviour>())
                    if (b != null && b.enabled && b.GetType().Name.Contains("DepthOfField"))
                        b.enabled = false;
            // 0.6.1: background mode: the cursor never locked or hidden (the main game locks it for its camera; a locked cursor
            // is pulled to the window's centre whenever the window has the focus, even for a moment)
            if (_background)
            {
                if (Cursor.lockState != CursorLockMode.None)
                    Cursor.lockState = CursorLockMode.None;
                if (!Cursor.visible)
                    Cursor.visible = true;
            }
            if (_finished)
                return;
            if (_pinned != null)
                _pinned.transform.SetPositionAndRotation(_pinPosition, _pinRotation);
            TrackSettle(); // 2026-11-13: when the camera last moved, the exposure's last half second (BotSettle.cs)
            Shader.SetGlobalFloat("_KKSU_ForcedExposure", _forcedExposure > 0f ? _forcedExposure : 0f);
            Shader.SetGlobalFloat("_KKSU_StillRayFrame", _rayFrame); // 2026-11-17: the rayframe command (0: none)
            Shader.SetGlobalFloat("_KKSU_EyeHold", _holdEye ? 1f : 0f); // 0.6.40
            if (_job != null && _job.Mouth >= 0f)
                HoldMouths(Mathf.Clamp01(_job.Mouth));
            if (_job != null && _job.Sweat >= 0f)
                HoldSweat(Mathf.Clamp01(_job.Sweat));
            if (_job != null && _job.Siru >= 0)
                HoldSiru((byte)Mathf.Clamp(_job.Siru, 0, 2));
            // 0.6.5: and their renderers forced off: the main game sets the player visible again every frame and its renderers
            // were back on before this ran (the player stood in every minshuku group shot); forceRenderingOff is left alone by
            // the game (and the bridge leaves such renderers out of the traced world)
            bool rescan = Time.realtimeSinceStartup >= _hiddenRenderersAt;
            if (rescan)
                _hiddenRenderersAt = Time.realtimeSinceStartup + 1f;
            foreach (ChaControl c in _hidden)
            {
                if (c == null)
                    continue;
                if (c.visibleAll)
                    c.visibleAll = false;
                if (rescan || !_hiddenRenderers.ContainsKey(c))
                    _hiddenRenderers[c] = c.GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in _hiddenRenderers[c])
                    if (r != null && !r.forceRenderingOff)
                        r.forceRenderingOff = true;
            }
            foreach (ActionGame.Chara.Base b in _hiddenBases)
                if (b != null && b.Visible)
                    b.Visible = false;
            if (_keepShown != null && Time.realtimeSinceStartup >= _hideScanAt)
            {
                _hideScanAt = Time.realtimeSinceStartup + 0.5f;
                foreach (ChaControl c in FindObjectsOfType<ChaControl>())
                    if (c != null && !_keepShown.Contains(c) && !_hidden.Contains(c))
                        _hidden.Add(c);
            }
        }

        // skin line: sweat=: every character's skinTuyaRate (ChaFileStatus) held there and the skin's gloss set again from it
        // (ChaControl.ChangeSettingSkinGlossPower: the body material's _SpecularPower = lerp(skin gloss, 1, rate)), by reflection,
        // every frame after the game's scripts; logged once
        private bool _sweatLooked, _sweatFailed;
        private System.Reflection.MethodInfo _sweatApply;
        private System.Reflection.PropertyInfo _sweatRate;
        private ChaControl[] _sweatCharacters = new ChaControl[0];
        private float _sweatScanAt;

        private void HoldSweat(float rate)
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            if (!_sweatLooked)
            {
                _sweatLooked = true;
                _sweatApply = typeof(ChaControl).GetMethod("ChangeSettingSkinGlossPower", flags, null, Type.EmptyTypes, null);
                _sweatRate = typeof(ChaFileStatus).GetProperty("skinTuyaRate", flags);
                Log("sweat=" + rate.ToString("0.##") + ": skinTuyaRate " + (_sweatRate != null && _sweatRate.CanWrite) +
                    ", ChangeSettingSkinGlossPower " + (_sweatApply != null));
            }
            if (Time.realtimeSinceStartup >= _sweatScanAt)
            {
                _sweatScanAt = Time.realtimeSinceStartup + 0.5f;
                _sweatCharacters = FindObjectsOfType<ChaControl>();
            }
            foreach (ChaControl c in _sweatCharacters)
            {
                if (c == null || c.fileStatus == null)
                    continue;
                try
                {
                    if (_sweatRate != null && _sweatRate.CanWrite)
                        _sweatRate.SetValue(c.fileStatus, rate, null);
                    _sweatApply?.Invoke(c, null);
                }
                catch (Exception e)
                {
                    if (!_sweatFailed)
                    {
                        _sweatFailed = true;
                        Log("sweat: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
                    }
                }
            }
        }

        // skin line: siru=: every character's liquid held at that level on all its parts (ChaControl.SetSiruFlags), every frame
        // after the game's scripts (the game applies a changed level itself); logged once
        private bool _siruLogged, _siruFailed;
        private ChaControl[] _siruCharacters = new ChaControl[0];
        private float _siruScanAt;

        private void HoldSiru(byte level)
        {
            if (!_siruLogged)
            {
                _siruLogged = true;
                Log("siru=" + level + ": parts " + string.Join(", ", Enum.GetNames(typeof(ChaFileDefine.SiruParts))));
            }
            if (Time.realtimeSinceStartup >= _siruScanAt)
            {
                _siruScanAt = Time.realtimeSinceStartup + 0.5f;
                _siruCharacters = FindObjectsOfType<ChaControl>();
            }
            foreach (ChaControl c in _siruCharacters)
            {
                if (c == null)
                    continue;
                try
                {
                    foreach (ChaFileDefine.SiruParts part in Enum.GetValues(typeof(ChaFileDefine.SiruParts)))
                        c.SetSiruFlags(part, level);
                }
                catch (Exception e)
                {
                    if (!_siruFailed)
                    {
                        _siruFailed = true;
                        Log("siru: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
                    }
                }
            }
        }

        // skin line: mouth=: the characters' mouths held open (the game's own controls, by reflection: ChangeMouthOpenMax /
        // ChangeMouthOpenMin / ChangeMouthFixed on ChaControl, and the mouth controller's FixedRate), every frame after the game's
        // scripts; what was found is logged once
        private bool _mouthLooked;
        private System.Reflection.MethodInfo _mouthMax, _mouthMin, _mouthFixed;
        private System.Reflection.FieldInfo _mouthCtrlField;
        private System.Reflection.PropertyInfo _mouthCtrlProperty;
        private ChaControl[] _mouthCharacters = new ChaControl[0];
        private float _mouthScanAt;
        private bool _mouthFailed;

        private void HoldMouths(float open)
        {
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
            if (!_mouthLooked)
            {
                _mouthLooked = true;
                Type t = typeof(ChaControl);
                _mouthMax = t.GetMethod("ChangeMouthOpenMax", flags, null, new[] { typeof(float) }, null);
                _mouthMin = t.GetMethod("ChangeMouthOpenMin", flags, null, new[] { typeof(float) }, null);
                _mouthFixed = t.GetMethod("ChangeMouthFixed", flags, null, new[] { typeof(bool) }, null);
                _mouthCtrlField = t.GetField("mouthCtrl", flags);
                _mouthCtrlProperty = _mouthCtrlField == null ? t.GetProperty("mouthCtrl", flags) : null;
                Log("mouth=" + open.ToString("0.##") + ": ChangeMouthOpenMax " + (_mouthMax != null) + ", ChangeMouthOpenMin " + (_mouthMin != null) +
                    ", ChangeMouthFixed " + (_mouthFixed != null) + ", mouthCtrl " + (_mouthCtrlField != null || _mouthCtrlProperty != null));
            }
            if (Time.realtimeSinceStartup >= _mouthScanAt)
            {
                _mouthScanAt = Time.realtimeSinceStartup + 0.5f;
                _mouthCharacters = FindObjectsOfType<ChaControl>();
            }
            foreach (ChaControl c in _mouthCharacters)
            {
                if (c == null)
                    continue;
                try
                {
                    _mouthMax?.Invoke(c, new object[] { open });
                    _mouthMin?.Invoke(c, new object[] { open });
                    object ctrl = _mouthCtrlField != null ? _mouthCtrlField.GetValue(c) : _mouthCtrlProperty?.GetValue(c, null);
                    System.Reflection.PropertyInfo rate = ctrl?.GetType().GetProperty("FixedRate", flags);
                    if (rate != null && rate.CanWrite && rate.PropertyType == typeof(float))
                        rate.SetValue(ctrl, open, null);
                    else
                    {
                        System.Reflection.FieldInfo rateField = ctrl?.GetType().GetField("FixedRate", flags);
                        if (rateField != null && rateField.FieldType == typeof(float))
                            rateField.SetValue(ctrl, open);
                    }
                    _mouthFixed?.Invoke(c, new object[] { true });
                }
                catch (Exception e)
                {
                    if (!_mouthFailed)
                    {
                        _mouthFailed = true;
                        Log("mouth: " + e.GetType().Name + ": " + (e.InnerException ?? e).Message);
                    }
                }
            }
        }

        private int _pinFixes;
        private float _forcedExposure = -1f;
        private int _rayFrame; // 2026-11-17: BotServer's rayframe
        private bool _holdEye; // 0.6.40
        private bool _eyeCutEach; // 2026-12-14: this shots' eyecut=1
        private int _eyeCutCount;

        private void PinCamera(Camera camera)
        {
            if (_pinned != null && camera == _pinned)
            {
                PanStep(); // 2026-11-13: camera_pan moves the pinned pose (BotCamera.cs)
                if ((camera.transform.position - _pinPosition).sqrMagnitude > 1e-4f && !_panning)
                    _pinFixes++;
                camera.transform.SetPositionAndRotation(_pinPosition, _pinRotation);
            }
        }

        private void Place(Camera camera, Vector3 position, Vector3 lookAt)
        {
            camera.transform.position = position;
            camera.transform.LookAt(lookAt);
            _pinned = camera;
            _pinPosition = camera.transform.position;
            _pinRotation = camera.transform.rotation;
            _pinFixes = 0;
        }

        // whether anything moved the camera between our LateUpdate and the cameras' culling (what every renderer reads then)
        private void CheckPlaced(Camera camera, string label)
        {
            if (_pinFixes > 0)
                Log("WARNING camera for " + label + ": moved after our LateUpdate in " + _pinFixes + " frames (set again before culling)");
            _pinFixes = 0;
        }

        private void Finish(bool ok)
        {
            if (_finished)
                return;
            _finished = true;
            _job = null;
            PutBackSessionUpscale(); // 2026-11-12 (BotUpscale.cs)
            _phase = ok ? "finished" : "failed"; // 2026-11-12: the watchdog sees the game on its way out
            Heartbeat(DefaultStall);
            Log(ok ? "DONE" : "FAILED");
            _log?.Flush();
            if (_quit)
                StartCoroutine(Quit());
        }

        // the game's own way out without its "quit?" dialog; the process ended if it is still there 20 s later
        private IEnumerator Quit()
        {
            try
            {
                ExitDialog.GameEnd(false);
            }
            catch (Exception e)
            {
                Log("ExitDialog.GameEnd failed (" + e.Message + "): Application.Quit");
                Application.Quit();
            }
            yield return new WaitForSecondsRealtime(20f);
            Log("still running 20 s after quitting: ending the process");
            _log?.Flush();
            System.Diagnostics.Process.GetCurrentProcess().Kill();
        }

        // runs a coroutine, logging what it throws (inner steps are stepped by hand, so their exceptions arrive here too)
        private IEnumerator Guard(IEnumerator body)
        {
            while (true)
            {
                object current;
                try
                {
                    if (!body.MoveNext())
                        break;
                    current = body.Current;
                }
                catch (Exception e)
                {
                    Log("ERROR: " + e);
                    Finish(false);
                    yield break;
                }
                yield return current;
            }
            Finish(true);
        }

        private IEnumerator RunAll()
        {
            yield return null; // 2026-11-12: every plugin loaded: the session's super resolution (BotUpscale.cs)
            ApplySessionUpscale();
            _phase = "jobs"; // 2026-11-12: job files load scenes all along: the larger stall allowed throughout (BotWatchdog.cs)
            Heartbeat(LoadingStall);
            int failed = 0;
            for (int i = 0; i < _jobs.Count; i++)
            {
                var ran = new bool[1];
                IEnumerator one = RunJob(_jobs[i], i + 1 < _jobs.Count ? _jobs[i + 1] : null, i > 0, ran);
                while (one.MoveNext())
                    yield return one.Current;
                if (!ran[0])
                    failed++;
            }
            DropKeptGroup();
            _job = null;
            IEnumerator written = WaitWrites(); // 0.7.0: the asynchronous shots on disk before the game ends
            while (written.MoveNext())
                yield return written.Current;
            Log(failed == 0 ? "all scenes done" : failed + " scene(s) failed");
        }

        // 0.7.0 (out of RunAll, for BotServer's job command too): one job from the title (gone back to first when back is
        // set): its held settings, its scene, its clean-up; ran[0] whether it ran through. next: the job after it (its group
        // kept when the same cards)
        private IEnumerator RunJob(Job job, Job next, bool back, bool[] ran)
        {
            {
                _job = null;
                if (back)
                {
                    Log("back to the title");
                    Manager.Scene.LoadReserveAsyncForget(new Manager.Scene.Data { levelName = "Title", isFade = true, fadeType = FadeCanvas.Fade.InOut }, false);
                    yield return new WaitForSecondsRealtime(1f);
                }
                while (FindObjectOfType<TitleScene>() == null || Loading)
                    yield return null;
                yield return new WaitForSecondsRealtime(0.5f);
                _job = job;
                Log("==== " + _job.Mode + " scene, title reached");
                // 0.6.37: the job's held settings (e.g. set=Clouds|Coverage|0 for a comparison under the same clear sun)
                var held = new List<KeyValuePair<ConfigEntryBase, object>>();
                foreach (string one in _job.Set.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    string[] kv = one.Split('|').Select(x => x.Trim()).ToArray();
                    ConfigEntryBase key = kv.Length >= 3 ? BridgeConfig(kv[0], kv[1]) : null;
                    if (key == null)
                    {
                        Log("set: the bridge setting '" + one + "' not found");
                        continue;
                    }
                    try
                    {
                        object before = key.BoxedValue;
                        key.BoxedValue = TomlTypeConverter.ConvertToValue(kv[2], key.SettingType);
                        held.Add(new KeyValuePair<ConfigEntryBase, object>(key, before));
                        Log("set: " + kv[1] + " = " + kv[2] + " for this job");
                    }
                    catch (Exception e) { Log("set: '" + kv[2] + "' is no value of " + kv[1] + ": " + e.Message); }
                }
                IEnumerator body = _job.Mode == "action" ? RunAction(_job) : RunFreeH(_job);
                bool ok = true;
                while (true)
                {
                    object current;
                    try
                    {
                        if (!body.MoveNext())
                            break;
                        current = body.Current;
                    }
                    catch (Exception e)
                    {
                        Log("ERROR: " + e);
                        ok = false;
                        break;
                    }
                    yield return current;
                }
                foreach (var h in held)
                    h.Key.BoxedValue = h.Value;
                Log(ok ? "scene done" : "scene FAILED");
                ran[0] = ok;
                // 0.6.47: the group kept for the next job when that one is in the main game with the same cards in the same outfits
                // (each load of six cost 16 - 18 s, most of it the game's and the other mods' work on new characters)
                CleanUp(ok && _job.Mode == "action" && next != null && next.Mode == "action" && _job.Group.Count > 0 &&
                        GroupSignature(next) == GroupSignature(_job));
            }
        }

        // 0.6.47: the group kept between jobs (hidden: its root inactive), its members in the job's order, the cards and outfits
        private GameObject _keptRoot;
        private readonly List<ChaControl> _keptCharacters = new List<ChaControl>();
        private string _keptSignature;

        private static string GroupSignature(Job job) =>
            string.Join("|", job.Group.Select(m => m.Card + "#" + m.Outfit).ToArray());

        private void DropKeptGroup()
        {
            foreach (ChaControl c in _keptCharacters)
                if (c != null)
                {
                    try
                    {
                        Manager.Character.DeleteChara(c, false);
                    }
                    catch (Exception e)
                    {
                        Log("WARNING kept character not deleted: " + e.Message);
                    }
                }
            _keptCharacters.Clear();
            if (_keptRoot != null)
                Destroy(_keptRoot);
            _keptRoot = null;
            _keptSignature = null;
        }

        private void CleanUp(bool keepGroup = false)
        {
            if (keepGroup && _groupRoot != null && _job.Group.All(m => m.Character != null))
            {
                // hidden until the next job's map has loaded (not drawn on the title, not traced by the bridge meanwhile)
                _keptCharacters.Clear();
                _keptCharacters.AddRange(_job.Group.Select(m => m.Character));
                _keptSignature = GroupSignature(_job);
                _keptRoot = _groupRoot;
                _keptRoot.SetActive(false);
                _groupRoot = null;
                foreach (Member m in _job.Group)
                    m.Character = null;
                Log("group kept for the next job (" + _keptCharacters.Count + " members, hidden)");
            }
            foreach (Member m in _job.Group)
                if (m.Character != null)
                {
                    try
                    {
                        Manager.Character.DeleteChara(m.Character, false);
                    }
                    catch (Exception e)
                    {
                        Log("WARNING group character not deleted: " + e.Message);
                    }
                    m.Character = null;
                }
            _keepShown = null;
            _pinned = null;
            _solids = null;
            _probeRenderers = null;
            ShotPrefix = "";
            if (_focus != null)
                Destroy(_focus);
            _focus = null;
            if (_groupRoot != null)
                Destroy(_groupRoot);
            _groupRoot = null;
            _hidden.Clear();
            _hiddenBases.Clear();
            _hiddenRenderers.Clear();
        }

        // ---- helpers

        private static object Field(object target, string name)
        {
            FieldInfo f = target.GetType().GetField(name, Any);
            if (f == null)
                throw new MissingFieldException(target.GetType().Name, name);
            return f.GetValue(target);
        }

        private static void SetField(object target, string name, object value)
        {
            FieldInfo f = target.GetType().GetField(name, Any);
            if (f == null)
                throw new MissingFieldException(target.GetType().Name, name);
            f.SetValue(target, value);
        }

        private static void SetMember(object target, string name, object value)
        {
            PropertyInfo property = target.GetType().GetProperty(name, Any);
            if (property != null && property.CanWrite)
            {
                property.SetValue(target, value, null);
                return;
            }
            FieldInfo field = target.GetType().GetField(name, Any) ?? target.GetType().GetField("<" + name + ">k__BackingField", Any);
            if (field == null)
                throw new MissingMemberException(target.GetType().Name, name);
            field.SetValue(target, value);
        }

        private static object Reactive(object property) => property.GetType().GetProperty("Value").GetValue(property, null);

        private static void SetReactive(object property, object value) => property.GetType().GetProperty("Value").SetValue(property, value, null);

        private static string NameOf(ChaFile file) =>
            file == null ? "(none)" : ((file.parameter.lastname ?? "") + " " + (file.parameter.firstname ?? "")).Trim();

        private static bool Loading => Manager.Scene.IsNowLoading || Manager.Scene.IsNowLoadingFade;

        private static ChaFileControl LoadCard(string path)
        {
            var file = new ChaFileControl();
            if (!File.Exists(path) || !file.LoadCharaFile(path, 1, true, true))
                throw new Exception("card not loaded: " + path);
            return file;
        }

        private static string OutfitName(ChaControl character, int index)
        {
            if (index >= 0 && index < BaseOutfits.Length)
                return BaseOutfits[index];
            try
            {
                Type plugin = Type.GetType("KK_Plugins.MoreOutfits.Plugin, KKS_MoreOutfits");
                MethodInfo name = plugin?.GetMethod("GetCoodinateName", BindingFlags.Public | BindingFlags.Static);
                if (name != null && character != null)
                    return (string)name.Invoke(null, new object[] { character, index }) + (index == 4 ? " (汉化: 校内)" : "");
            }
            catch (Exception)
            {
            }
            return "Outfit " + (index + 1);
        }

        private void LogOutfits(string role, ChaControl character)
        {
            ChaFileCoordinate[] coordinates = character.chaFile.coordinate;
            var sb = new StringBuilder();
            sb.Append(role).Append(' ').Append(NameOf(character.chaFile)).Append(": ").Append(coordinates.Length).Append(" outfits:");
            for (int i = 0; i < coordinates.Length; i++)
                sb.Append(" [").Append(i).Append("] ").Append(OutfitName(character, i));
            Log(sb.ToString());
        }

        // 2026-12-12 (VRAM line): she was loaded in this outfit: the coordinate is the one asked for and what she wears now is that
        // coordinate's clothes and accessories, piece by piece (a plugin's further outfits may come into the card only as it loads)
        private static bool LoadedIn(ChaControl character, int outfit)
        {
            ChaFileCoordinate[] all = character.chaFile.coordinate;
            if (outfit < 0 || outfit >= all.Length || (int)character.fileStatus.coordinateType != outfit || character.nowCoordinate == null)
                return false;
            ChaFileCoordinate now = character.nowCoordinate, asked = all[outfit];
            if (now.clothes.parts.Length != asked.clothes.parts.Length || now.accessory.parts.Length != asked.accessory.parts.Length)
                return false;
            for (int i = 0; i < now.clothes.parts.Length; i++)
                if (now.clothes.parts[i].id != asked.clothes.parts[i].id)
                    return false;
            for (int i = 0; i < now.accessory.parts.Length; i++)
                if (now.accessory.parts[i].type != asked.accessory.parts[i].type || now.accessory.parts[i].id != asked.accessory.parts[i].id)
                    return false;
            return true;
        }

        private void Dress(ChaControl character, int outfit, bool reload = true)
        {
            // 0.6.47: a member the last job kept is in this outfit already: its clothes put on, not loaded again (the reload of six
            // members' clothes was most of the 6 s a kept group still took)
            if (!reload && outfit >= 0 && (int)character.fileStatus.coordinateType == outfit)
            {
                character.SetClothesStateAll(0);
                Log(NameOf(character.chaFile) + ": outfit " + outfit + " (" + OutfitName(character, outfit) + ") as kept or loaded, all clothes on");
                return;
            }
            if (outfit < 0)
            {
                Log(NameOf(character.chaFile) + ": outfit as the scene set it, " + character.fileStatus.coordinateType + " (" +
                    OutfitName(character, character.fileStatus.coordinateType) + ")");
                return;
            }
            int count = character.chaFile.coordinate.Length;
            if (outfit >= count)
            {
                Log("WARNING " + NameOf(character.chaFile) + ": outfit " + outfit + " missing (" + count + " outfits); left at " +
                    character.fileStatus.coordinateType);
                return;
            }
            bool changed = character.ChangeCoordinateTypeAndReload((ChaFileDefine.CoordinateType)outfit, true);
            character.SetClothesStateAll(0);
            Log(NameOf(character.chaFile) + ": outfit " + outfit + " (" + OutfitName(character, outfit) + ") of " + count + ", changed " + changed +
                ", now " + character.fileStatus.coordinateType + ", all clothes on");
        }

        // 0.7.0: how many of top, bottom, bra and shorts she wears: the slots with a renderer drawing (an empty slot keeps its
        // object, without one); 0: an empty outfit of the card, she stands naked (nude is H - a non-H script must
        // hear of it). Read a frame or more after dressing: the game turns the pieces' renderers on in its own update
        internal static int ClothesWorn(ChaControl character)
        {
            int worn = 0;
            for (int i = 0; i < 4 && character.objClothes != null && i < character.objClothes.Length; i++)
            {
                GameObject piece = character.objClothes[i];
                if (piece != null && piece.activeInHierarchy && piece.GetComponentsInChildren<Renderer>(false).Any(r => r != null && r.enabled))
                    worn++;
            }
            return worn;
        }

        // 2026-12-13 (WP9 9B): the host's library of the game's maps, null outside an instance or without KKSR_LIB=1
        private static Type _hostMaps;
        private static readonly bool LibAsked = Environment.GetEnvironmentVariable("KKSR_LIB") == "1";
        private static readonly List<Collider> PlayerCollidersOff = new List<Collider>();

        private static Type HostMaps
        {
            get
            {
                // only a yes is kept: the bot asks from its first frame, before the host's plugin has installed its library
                if (_hostMaps == null && LibAsked)
                {
                    Type t = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "KKSR.Host")?.GetType("KKSR.Host.KksLib.Maps");
                    _hostMaps = t != null && (bool)t.GetProperty("On").GetValue(null, null) ? t : null;
                }
                return _hostMaps;
            }
        }

        // the host waits for a main-game scene (its library open or its stage standing): no title needed
        private static bool HostIdle => HostMaps != null && (bool)HostMaps.Assembly.GetType("KKSR.Host.KksLib.Library").GetProperty("Idle").GetValue(null, null);

        private static bool HostStanding => HostMaps != null && (bool)HostMaps.GetProperty("Standing").GetValue(null, null);

        private static MapInfo.Param MapOf(Job job)
        {
            if (_mapInfo == null)
                _mapInfo = typeof(BaseMap).GetMethod("LoadMapInfo", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null)
                           as Dictionary<int, MapInfo.Param>;
            MapInfo.Param map = _mapInfo == null ? null : job.MapMatch.Length > 0 ? MatchMap(_mapInfo.Values, job.MapMatch) :
                                _mapInfo.TryGetValue(job.Map, out MapInfo.Param by) ? by : null;
            return map != null && !string.IsNullOrEmpty(map.AssetName) ? map : null; // not told: the game's own way says what is wrong
        }

        private static MapInfo.Param MatchMap(IEnumerable<MapInfo.Param> maps, string match)
        {
            string[] words = match.Split('|').Select(w => w.Trim().ToLowerInvariant()).Where(w => w.Length > 0).ToArray();
            return maps.FirstOrDefault(p => words.All(w => (p.MapName ?? "").ToLowerInvariant().Contains(w) ||
                (p.DisplayName ?? "").ToLowerInvariant().Contains(w) || (p.AssetName ?? "").ToLowerInvariant().Contains(w)));
        }

        // ---- Free H: the selection put in place on the title screen, entered through the game's own button

        // 2026-11-12 (runs kept waiting for the render queue): settle= as the most when the job is ready= (see Job.Ready):
        // over once the bridge has taken the new scene's materials over (_KKSU_LastTakeover, the time it last took one, after
        // from) and taken nothing for 2 s, at least 3 s. Without the bridge's unified shading nothing marks it: the whole settle=
        private IEnumerator SettleFor(Job job, float from)
        {
            bool ready = job.Ready < 0 ? Fast : job.Ready > 0;
            if (!ready)
            {
                yield return new WaitForSecondsRealtime(job.Settle);
                yield break;
            }
            float started = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - started < job.Settle)
            {
                float last = Shader.GetGlobalFloat("_KKSU_LastTakeover");
                if (Time.realtimeSinceStartup - started >= 3f && last >= from && Time.unscaledTime - last >= 2f)
                    break;
                yield return null;
            }
            Log("ready after " + (Time.realtimeSinceStartup - started).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) +
                " s (settle= " + job.Settle + " the most)");
        }

        // ---- 2026-11-18 (WP9 9B, the standalone line): Free H without its menu. The menu's enter button (FreeHScene's
        // <Start>b__116_28, read in its IL) does only this: an ActionGame.H.OpenHData on Manager.Scene.commonSpace, its Data from
        // the menu's choices, isLoad, no async, no fade; its Start asks for the "H" level. The choices: the heroine, the map asked
        // for (mapmatch / map, else FreeHDefaults'), the time of day; the player, the status, discovery and the stage as
        // FreeHDefaults left them (FreeH.FreeHBackData), as the menu shows them. The map table without the menu: BaseMap's static
        // LoadMapInfo (the menu's own source). Checked against the menu's way (trial T4, 11-18): the same H scene.
        private static Dictionary<int, MapInfo.Param> _mapInfo;

        private MapInfo.Param EnterFreeHDirect(Job job, FreeH.FreeHBackData back, ChaFileControl heroineFile)
        {
            if (back.player == null)
                throw new Exception("no player in FreeHDefaults' selection");
            if (_mapInfo == null)
                _mapInfo = typeof(BaseMap).GetMethod("LoadMapInfo", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.Invoke(null, null)
                           as Dictionary<int, MapInfo.Param>;
            if (_mapInfo == null)
                throw new Exception("BaseMap.LoadMapInfo gave no map table");
            MapInfo.Param map;
            if (job.MapMatch.Length > 0)
            {
                map = MatchMap(_mapInfo.Values.Where(p => p.isFreeH), job.MapMatch);
                if (map == null)
                    throw new Exception("no Free H map matches '" + job.MapMatch + "'");
            }
            else if (!_mapInfo.TryGetValue(job.Map >= 0 ? job.Map : back.map, out map) || map == null)
                throw new Exception("no Free H map " + (job.Map >= 0 ? job.Map : back.map));
            int timeZone = job.TimeZone >= 0 ? job.TimeZone : back.timeZone;
            var data = new ActionGame.H.OpenHData.Data
            {
                lstFemale = new List<SaveData.Heroine> { new SaveData.Heroine(heroineFile, false) },
                player = back.player,
                isFreeH = true,
                mapNoFreeH = map.No,
                peepCategory = new List<int> { FreeHPeepCategory(0) },
                timezoneFreeH = timeZone == 4 ? 3 : timeZone,
                SecretBeachStateFreeH = timeZone,
                statusFreeH = back.statusH,
                isFound = back.discovery,
                stageFreeH1 = back.stageH1,
                stageFreeH2 = 0,
            };
            foreach (ActionGame.H.OpenHData old in Manager.Scene.commonSpace.GetComponents<ActionGame.H.OpenHData>())
                DestroyImmediate(old);
            var open = Manager.Scene.commonSpace.AddComponent<ActionGame.H.OpenHData>();
            open.data = data;
            open.isLoad = true;
            open.isAsync = false;
            open.isFade = false;
            PropertyInfo fade = typeof(OpenData).GetProperty("fadeType", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            fade?.SetValue(open, Enum.ToObject(fade.PropertyType, 1), null);
            Log("entering Free H directly: heroine " + NameOf(heroineFile) + ", map " + map.No + " " + map.MapName + " | " + map.DisplayName + ", time zone " + timeZone);
            return map;
        }

        // FreeHScene's mode -> peep category table (its static int[4] in <PrivateImplementationDetails>; mode 0, normal)
        private static int FreeHPeepCategory(int mode)
        {
            Type details = typeof(FreeHScene).Assembly.GetType("<PrivateImplementationDetails>");
            FieldInfo f = details?.GetField("CA929C9D2351FC57C977416D9EFD338439329CF5", BindingFlags.Static | BindingFlags.NonPublic);
            if (f == null)
                throw new Exception("FreeHScene's peep category table not found (another game version?): use direct=0");
            var table = new int[4];
            System.Runtime.CompilerServices.RuntimeHelpers.InitializeArray(table, f.FieldHandle);
            return table[mode];
        }

        // the emptied world (RunAction), saved by the game's own WorldData.Save into this process's temporary folder, and the
        // save file it came from: its path, size and time written
        private static readonly string WorldCacheDir = Path.Combine(Path.GetTempPath(), "kksr_world_" + System.Diagnostics.Process.GetCurrentProcess().Id) + Path.DirectorySeparatorChar;
        // (the game's WorldData.Save / Load put the folder and the name together as they are: the separator at the folder's end; before
        // 2026-12-12 the copies lay beside the folders, kksr_world_<pid>emptied.dat, never cleared: 277 of them, 773 MB)
        private const string WorldCacheFile = "emptied.dat";
        private static string _worldCacheKey;

        // 2026-12-12 (WP9 9E, the standalone renderer): the emptied world kept across processes, for the instances
        // (KKSR_WORLDCACHE, a folder they share): a process's first scene read the whole save (656 MB here, 21 heroines' cards
        // parsed, 20 thrown away: 1.5 s of a 4-character scene's 14.5) to get the same emptied world every time. The key is the
        // save's path, size, time written (100 ns), 18 samples of its bytes (a hash of it all takes longer than reading it) and
        // the plugins' DLLs (their data goes into the save): another save or another plugin, another file. Written aside and renamed:
        // two instances writing at once never leave a half
        private static readonly string WorldStore = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("KKSR_WORLDCACHE")) ? null :
            Environment.GetEnvironmentVariable("KKSR_WORLDCACHE").TrimEnd('\\') + Path.DirectorySeparatorChar;
        private static string _pluginPrint;

        private static string WorldStoreFile(string folder, string save)
        {
            if (string.IsNullOrEmpty(WorldStore))
                return null;
            try
            {
                var file = new FileInfo(Path.Combine(folder, save));
                if (!file.Exists)
                    return null;
                if (_pluginPrint == null)
                    _pluginPrint = string.Join("\n", Directory.GetFiles(Paths.BepInExRootPath, "*.dll", SearchOption.AllDirectories)
                        .Where(f => f.IndexOf("\\cache\\", StringComparison.OrdinalIgnoreCase) < 0)
                        // not the renderer's own host, probe and bot: they put nothing into a save, and change with every build of theirs
                        .Where(f => !Path.GetFileName(f).StartsWith("KKSR", StringComparison.OrdinalIgnoreCase) && Path.GetFileName(f) != "KKS_RTBot.dll")
                        .Select(f => new FileInfo(f)).Select(f => f.Name + "|" + f.Length + "|" + f.LastWriteTimeUtc.Ticks).OrderBy(x => x, StringComparer.Ordinal).ToArray());
                using (var sha = System.Security.Cryptography.SHA256.Create())
                using (FileStream s = file.OpenRead())
                {
                    byte[] head = Encoding.UTF8.GetBytes("1|" + Path.GetFileName(save) + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks + "|" + _pluginPrint);
                    sha.TransformBlock(head, 0, head.Length, null, 0);
                    var block = new byte[65536];
                    for (int i = 0; i < 18; i++)
                    {
                        s.Position = Math.Max(0, Math.Min(file.Length - block.Length, (long)(file.Length / 17.0 * i)));
                        int n = s.Read(block, 0, block.Length);
                        sha.TransformBlock(block, 0, n, null, 0);
                    }
                    sha.TransformFinalBlock(block, 0, 0);
                    return BitConverter.ToString(sha.Hash).Replace("-", "").Substring(0, 32).ToLowerInvariant() + ".dat";
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string SaveCacheKey(string folder, string save)
        {
            try
            {
                var file = new FileInfo(Path.Combine(folder, save));
                return file.Exists ? file.FullName + "|" + file.Length + "|" + file.LastWriteTimeUtc.Ticks : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private SaveData.WorldData WorldFromCache(string dir, string name)
        {
            try
            {
                SaveData.WorldData world = SaveData.WorldData.Load(dir, name);
                if (world == null)
                    return null;
                PropertyInfo set = typeof(Manager.Game).GetProperty("saveData", BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                MethodInfo setter = set?.GetSetMethod(true);
                if (setter == null)
                    return null;
                object target = null;
                if (!setter.IsStatic)
                    target = typeof(Manager.Game).GetProperty("Instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy)?.GetValue(null, null)
                             ?? UnityEngine.Object.FindObjectOfType(typeof(Manager.Game));
                setter.Invoke(target, new object[] { world });
                return Manager.Game.saveData == world ? world : null;
            }
            catch (Exception e)
            {
                Log("the world's copy not read back (" + e.Message + "): the save file");
                return null;
            }
        }

        private IEnumerator RunFreeH(Job job)
        {
            float loadedFrom = Time.unscaledTime;
            TitleScene title = FindObjectOfType<TitleScene>();
            var back = Manager.Scene.commonSpace.GetComponents<FreeH.FreeHBackData>().LastOrDefault();
            if (back == null)
                throw new Exception("no Free H selection on the title screen (FreeHDefaults not loaded?)");
            Log("FreeHDefaults selection: map " + back.map + ", time zone " + back.timeZone + ", heroine " + NameOf(back.heroine?.charFile) +
                ", player " + NameOf(back.player?.charFile));
            ChaFileControl heroineFile = LoadCard(job.Heroine.Card);
            back.heroine = new SaveData.Heroine(heroineFile, false);
            if (job.Map >= 0)
                back.map = job.Map;
            if (job.TimeZone >= 0)
                back.timeZone = job.TimeZone;
            // 2026-11-18 (WP9 9B, the standalone line): direct=1 (the default) enters Free H as the menu's enter button does -
            // an ActionGame.H.OpenHData on commonSpace with the menu's fields (EnterFreeHDirect) - without loading the menu's
            // scene and its 2 s wait; the same H scene (trial T4: HFlag, the animation, her place equal; probe L1 equal but one
            // inactive mask object). direct=0: through the menu as before
            MapInfo.Param map;
            if (job.Direct)
            {
                map = EnterFreeHDirect(job, back, heroineFile);
                // as the menu does on opening: the selection is gone while the H scene runs (the game makes a new one only after
                // it has ended). Left there it gave the bridge data a player's own H scene never has
                foreach (FreeH.FreeHBackData old in Manager.Scene.commonSpace.GetComponents<FreeH.FreeHBackData>())
                    DestroyImmediate(old);
            }
            else
            {
                title.OnOtherFreeH();

                FreeHScene freeH;
                while ((freeH = FindObjectOfType<FreeHScene>()) == null || Loading)
                    yield return null;
                yield return new WaitForSecondsRealtime(2f);
                object member = Field(freeH, "member");
                var baseMap = (BaseMap)Field(member, "map");
                if (job.MapMatch.Length > 0)
                {
                    MapInfo.Param chosen = MatchMap(baseMap.infoDic.Values.Where(p => p.isFreeH), job.MapMatch);
                    if (chosen == null)
                        throw new Exception("no Free H map matches '" + job.MapMatch + "'");
                    SetReactive(Field(member, "resultMapInfo"), chosen);
                    SetField(freeH, "mapNo", chosen.No);
                }
                else if (job.Map >= 0)
                {
                    // 0.6.38: after action-mode jobs the title's selection (back.map) did not reach the scene: vn_music_room
                    // (map 7207) entered map 18, the selection's own. Set the map here as MapMatch does
                    var current = Reactive(Field(member, "resultMapInfo")) as MapInfo.Param;
                    if (current == null || current.No != job.Map)
                    {
                        if (!baseMap.infoDic.TryGetValue(job.Map, out MapInfo.Param wanted) || wanted == null)
                            throw new Exception("no Free H map " + job.Map);
                        Log("the selection took map " + (current != null ? current.No.ToString() : "(none)") + ": map " + job.Map + " set again");
                        SetReactive(Field(member, "resultMapInfo"), wanted);
                        SetField(freeH, "mapNo", wanted.No);
                    }
                }
                if (job.TimeZone >= 0)
                    SetReactive(Field(member, "resultTimeZone"), job.TimeZone);
                var selected = Reactive(Field(member, "resultHeroine")) as SaveData.Heroine;
                if (selected == null || NameOf(selected.charFile) != NameOf(heroineFile))
                {
                    Log("the selection took " + NameOf(selected?.charFile) + ": heroine set again");
                    SetReactive(Field(member, "resultHeroine"), new SaveData.Heroine(heroineFile, false));
                }
                map = Reactive(Field(member, "resultMapInfo")) as MapInfo.Param;
                Log("entering Free H: heroine " + NameOf((Reactive(Field(member, "resultHeroine")) as SaveData.Heroine)?.charFile) + ", map " +
                    (map != null ? map.No + " " + map.MapName + " | " + map.DisplayName : "(none)") + ", time zone " + Reactive(Field(member, "resultTimeZone")));
                ((UnityEngine.UI.Button)Field(freeH, "enterButton")).onClick.Invoke();
            }

            // 0.6.35: given up after 2 minutes (the School Cafeteria mod map never finished loading: the whole run waited for
            // its timeout)
            HSceneProc h;
            float enteredAt = Time.realtimeSinceStartup;
            while ((h = FindObjectOfType<HSceneProc>()) == null || Loading)
            {
                if (Time.realtimeSinceStartup - enteredAt > 120f)
                    throw new Exception("the H scene did not load within 2 minutes (map " + (map != null ? map.No.ToString() : "?") + ")");
                yield return null;
            }
            List<ChaControl> females;
            while ((females = Field(h, "lstFemale") as List<ChaControl>) == null || females.Count == 0 || females.Any(f => f == null || !f.loadEnd))
            {
                if (Time.realtimeSinceStartup - enteredAt > 180f)
                    throw new Exception("the H scene's heroine did not load within 3 minutes");
                yield return null;
            }
            var male = Field(h, "male") as ChaControl;
            // the menu's way waited 3 s here; the direct way a few frames (the H scene's own first frames: it takes a room's
            // shoes off, the KKAPI controllers' delayed reload) - the clothes are put on after the settle anyway
            if (job.Direct)
                for (int f = 0; f < 10; f++)
                    yield return null;
            else
                yield return new WaitForSecondsRealtime(3f);
            ChaControl heroine = females[0];
            Log("H scene loaded: heroine " + NameOf(heroine.chaFile) + ", male " + NameOf(male?.chaFile) + ", scene " +
                UnityEngine.SceneManagement.SceneManager.GetActiveScene().name);
            LogOutfits("heroine", heroine);
            Camera camera = Camera.main;
            if (camera == null)
                throw new Exception("no main camera");
            LogCamera(camera);

            if (male != null && job.MaleSilhouette >= 0f)
                ShowSilhouette(male, job.MaleSilhouette);
            else if (male != null)
            {
                male.visibleAll = false;
                _hidden.Add(male);
                Log("male hidden: " + NameOf(male.chaFile));
            }
            // skin line: the position first (it may move her to another H point and sets the clothes' state)
            if (job.Pose.Length > 0)
            {
                IEnumerator pose = ChangePose(job, h, heroine, male);
                while (pose.MoveNext())
                    yield return pose.Current;
            }
            if (job.Group.Count > 0)
            {
                heroine.visibleAll = false;
                _hidden.Add(heroine);
                IEnumerator spawn = SpawnGroup(job, heroine.transform.position, heroine.transform.forward);
                while (spawn.MoveNext())
                    yield return spawn.Current;
            }
            else
                Dress(heroine, job.Heroine.Outfit);
            // skin line: the body moving through the shots (held until the job's shots are done)
            Coroutine motion = job.HMotion.Length > 0 ? StartCoroutine(HoldHMotion(job, h, heroine)) : null;
            Coroutine lights = job.Lights.Length > 0 ? StartCoroutine(HoldLights(job)) : null;
            if (male != null && job.MaleSilhouette >= 0f)
                ShowSilhouette(male, job.MaleSilhouette); // again after the pose (ChangeAnimator sets his drawing)

            TellHost("Unseen", false); TellHost("Keep");
            Log("settling " + job.Settle + " s");
            IEnumerator settled = SettleFor(job, loadedFrom);
            while (settled.MoveNext())
                yield return settled.Current;
            if (job.Group.Count == 0)
            {
                heroine.SetClothesStateAll(job.Nude ? (byte)2 : (byte)0);
                Log((job.Nude ? "heroine undressed; " : "") + "heroine now outfit " + heroine.fileStatus.coordinateType + " (" + OutfitName(heroine, heroine.fileStatus.coordinateType) + ")");
            }
            // 0.7.0: kept for the script's H commands and shots (BotServer.CmdHScene): its motion and lights held on until it is left
            if (job.Stay)
            {
                _sceneCamera = camera;
                _sceneHeroine = heroine;
                _sceneH = h;
                _sceneMale = male;
                _sceneMotion = motion;
                _sceneLights = lights;
                yield break;
            }
            IEnumerator shots = Shots(job, camera, heroine);
            while (shots.MoveNext())
                yield return shots.Current;
            _holdEye = false; // 0.6.40
            if (motion != null)
                StopCoroutine(motion);
            if (lights != null)
                StopCoroutine(lights);
            if (job.Survey)
                SurveyRenderers(); // 0.6.42: in Free H too
            if (job.ExposureTest)
            {
                // the camera's exposure forced (after everyone's LateUpdate): does the whole-picture exposure buffer work here
                foreach (float e in new[] { 0.25f, 4f })
                {
                    _forcedExposure = e;
                    yield return new WaitForSecondsRealtime(1.5f);
                    IEnumerator shot = Shoot(job, camera, "exposure_" + e.ToString("0.00"));
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
                _forcedExposure = -1f;
            }
            if (job.Diagnose && job.DebugShot.Length == 0)
            {
                IEnumerator diagnose = DiagnoseEffects(job, camera);
                while (diagnose.MoveNext())
                    yield return diagnose.Current;
            }
        }

        // 0.6.24: the bridge's GPU times (the native DLL is already loaded by the bridge: found by its name)
        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")] private static extern float RTB_GetGpuMs();
        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")] private static extern float RTB_GetBuildMs();
        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")] private static extern void RTB_GetPassMs8(float[] eight);

        private IEnumerator TimingRun(Job job)
        {
            string[] sweep = job.TimingSweep.Length > 0 ? job.TimingSweep.Split('|') : new string[0];
            ConfigEntryBase entry = sweep.Length >= 3 ? BridgeConfig(sweep[0], sweep[1]) : null;
            if (sweep.Length >= 3 && entry == null)
                Log("timing: the bridge's setting " + sweep[0] + " / " + sweep[1] + " not found");
            object before = entry != null ? entry.BoxedValue : null;
            var labels = new List<string>();
            if (entry == null)
                labels.Add("as set");
            else
                for (int i = 2; i < sweep.Length; i++)
                    labels.Add(sweep[i]);
            foreach (string label in labels)
            {
                if (entry != null)
                {
                    entry.BoxedValue = TomlTypeConverter.ConvertToValue(label, entry.SettingType);
                    yield return new WaitForSecondsRealtime(4f); // the bottom levels rebuilt, the histories settled
                }
                var total = new List<float>();
                var passes = new List<float[]>();
                var builds = new List<float>();
                float until = Time.realtimeSinceStartup + job.Timing;
                float last = -2f;
                while (Time.realtimeSinceStartup < until)
                {
                    yield return null;
                    float gpu = RTB_GetGpuMs();
                    if (gpu <= 0f || gpu == last)
                        continue;
                    last = gpu;
                    total.Add(gpu);
                    builds.Add(RTB_GetBuildMs());
                    var eight = new float[8];
                    RTB_GetPassMs8(eight);
                    passes.Add(eight);
                }
                if (total.Count == 0)
                {
                    Log("timing [" + label + "]: no samples");
                    continue;
                }
                string[] names = { "shadows", "AO", "probes", "GI", "reflections", "history", "filter", "preview" };
                var sb = new StringBuilder();
                for (int k = 0; k < 7; k++)
                    sb.Append(", ").Append(names[k]).Append(' ').Append(Median(passes.Select(x => x[k]).ToList()).ToString("0.00"));
                Log("timing [" + (entry != null ? sweep[1] + " = " : "") + label + "]: " + total.Count + " frames, GPU trace median " +
                    Median(total).ToString("0.00") + " ms (p10 " + Percentile(total, 0.1f).ToString("0.00") + ", p90 " + Percentile(total, 0.9f).ToString("0.00") +
                    "), builds " + Median(builds).ToString("0.00") + " ms" + sb);
            }
            if (entry != null)
            {
                entry.BoxedValue = before;
                yield return new WaitForSecondsRealtime(2f);
            }
        }

        // every frame's time for job.FrameTimes seconds: one log line (mean, fps, percentiles, frames over the milestones' budgets)
        // with the characters in the scene and the scenes loaded. Unity's own clock only: the same with the bridge set aside
        private IEnumerator FrameTimesRun(Job job)
        {
            // 2026-11-11 (high frame rates want vertical sync off): measured with it off, put back after - with it on,
            // frames wait for the screen's refresh and the times fall into its steps (165 Hz: 12.1, 18.2, 24.2 ms)
            int vsyncBefore = QualitySettings.vSyncCount;
            QualitySettings.vSyncCount = 0;
            yield return null;
            yield return null;
            var ms = new List<float>();
            float until = Time.realtimeSinceStartup + job.FrameTimes;
            while (Time.realtimeSinceStartup < until)
            {
                yield return null;
                ms.Add(Time.unscaledDeltaTime * 1000f);
            }
            QualitySettings.vSyncCount = vsyncBefore;
            if (ms.Count == 0)
            {
                Log("frametimes: no frames");
                yield break;
            }
            float mean = ms.Average();
            // (2026-12-15) when the long frames fell, seconds into the window: periodic stalls show their period
            string spikes = "";
            float at = 0f;
            int listed = 0;
            foreach (float v in ms)
            {
                at += v;
                if (v > 100f && listed++ < 24)
                    spikes += (spikes.Length == 0 ? "; frames over 100 ms at " : ", ") + (at * 0.001f).ToString("0.0") + " s (" + v.ToString("0") + " ms)";
            }
            int characters = UnityEngine.Object.FindObjectsOfType<ChaControl>().Length;
            var scenes = new List<string>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
                scenes.Add(UnityEngine.SceneManagement.SceneManager.GetSceneAt(i).name);
            Log("frametimes [" + job.Name + "]: " + ms.Count + " frames in " + job.FrameTimes.ToString("0") + " s, mean " + mean.ToString("0.00") +
                " ms (" + (1000f / mean).ToString("0.0") + " fps), p50 " + Percentile(ms, 0.5f).ToString("0.00") + ", p95 " +
                Percentile(ms, 0.95f).ToString("0.00") + ", p99 " + Percentile(ms, 0.99f).ToString("0.00") + ", max " + ms.Max().ToString("0.00") +
                " ms; over 33.3 ms " + ms.Count(v => v > 33.3f) + ", over 16.7 ms " + ms.Count(v => v > 16.7f) + ", over 8.3 ms " +
                ms.Count(v => v > 8.33f) + "; " + characters + " characters; scenes " + string.Join("+", scenes.ToArray()) + "; screen " +
                Screen.width + "x" + Screen.height + "; super resolution " + UpscaleShort() + "; vertical sync off while measured" + spikes);
        }

        // 2026-11-11 (docs/release/性能优化方案.md, M1: twelve characters spend 53 ms a frame in LateUpdate, the game alone 62 ms):
        // where the scripts' main-thread time goes. Every MonoBehaviour type with a live instance whose own class declares
        // Update, LateUpdate or FixedUpdate is timed (a Harmony prefix and postfix) for job.ScriptProfile seconds, then the
        // patches go. One log block: the types by milliseconds per frame (calls per frame, live instances), the same summed by
        // assembly (which mod), and Unity's own Update / LateUpdate totals untimed and timed (what the timing itself adds).
        private sealed class ScriptStat
        {
            public string Name;
            public long Ticks;
            public int Calls;
        }

        private static Dictionary<Type, ScriptStat>[] _scriptStats;
        // one frame's LateUpdate calls in the order Unity made them (type, the character it sits under), for where a batch of
        // the game's dynamic bones may run without changing what the other scripts see
        private static List<string> _lateOrder;
        private static int _lateOrderFrame = -1;

        private static void ScriptBefore(out long __state)
        {
            __state = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        private static void ScriptAfter(long __state, object __instance, MethodBase __originalMethod)
        {
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - __state;
            Dictionary<Type, ScriptStat>[] stats = _scriptStats;
            if (stats == null || __instance == null)
                return;
            string method = __originalMethod.Name;
            int which = method == "LateUpdate" ? 1 : method == "FixedUpdate" ? 2 : 0;
            Type type = __instance.GetType();
            if (which == 1 && _lateOrder != null && Time.frameCount == _lateOrderFrame)
            {
                var component = __instance as Component;
                ChaControl owner = component != null ? component.GetComponentInParent<ChaControl>() : null;
                _lateOrder.Add(type.Name + (owner != null ? "@" + (owner.GetInstanceID() & 0xFFFF).ToString("x4") : ""));
            }
            if (!stats[which].TryGetValue(type, out ScriptStat stat))
                stats[which][type] = stat = new ScriptStat { Name = type.FullName + "." + method };
            stat.Ticks += ticks;
            stat.Calls++;
        }

        private IEnumerator ScriptProfileRun(Job job)
        {
            yield return null;
            string[] markers = { "Update.ScriptRunBehaviourUpdate", "PreLateUpdate.ScriptRunBehaviourLateUpdate", "FixedUpdate.ScriptRunBehaviourFixedUpdate" };
            var recorders = new UnityEngine.Profiling.Recorder[markers.Length];
            for (int i = 0; i < markers.Length; i++)
            {
                recorders[i] = UnityEngine.Profiling.Recorder.Get(markers[i]);
                if (recorders[i] != null && recorders[i].isValid)
                    recorders[i].enabled = true;
            }
            // Unity's totals untimed (3 s), then timed
            var plain = new double[markers.Length + 1];
            int plainFrames = 0;
            float until = Time.realtimeSinceStartup + 3f;
            while (Time.realtimeSinceStartup < until)
            {
                yield return null;
                plainFrames++;
                plain[markers.Length] += Time.unscaledDeltaTime * 1000.0;
                for (int i = 0; i < markers.Length; i++)
                    plain[i] += recorders[i] != null && recorders[i].isValid ? recorders[i].elapsedNanoseconds / 1e6 : 0.0;
            }
            var types = new HashSet<Type>();
            var instances = new Dictionary<Type, int>();
            foreach (MonoBehaviour b in UnityEngine.Object.FindObjectsOfType<MonoBehaviour>())
            {
                if (b == null || !b.isActiveAndEnabled)
                    continue;
                Type t = b.GetType();
                instances[t] = instances.TryGetValue(t, out int n) ? n + 1 : 1;
                for (Type up = t; up != null && up != typeof(MonoBehaviour); up = up.BaseType)
                    types.Add(up);
            }
            var harmony = new Harmony("kks.rtbot.scriptprofile");
            var before = new HarmonyMethod(typeof(RtBot).GetMethod(nameof(ScriptBefore), BindingFlags.Static | BindingFlags.NonPublic));
            var after = new HarmonyMethod(typeof(RtBot).GetMethod(nameof(ScriptAfter), BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0, failed = 0;
            foreach (Type t in types)
            {
                if (t.ContainsGenericParameters)
                    continue;
                foreach (string name in new[] { "Update", "LateUpdate", "FixedUpdate" })
                {
                    MethodInfo m = t.GetMethod(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                    if (m == null || m.IsAbstract || m.GetMethodBody() == null)
                        continue;
                    try
                    {
                        harmony.Patch(m, before, after);
                        patched++;
                    }
                    catch (Exception)
                    {
                        failed++;
                    }
                }
            }
            yield return null; // the patches' first frame (JIT) left out
            _scriptStats = new[] { new Dictionary<Type, ScriptStat>(), new Dictionary<Type, ScriptStat>(), new Dictionary<Type, ScriptStat>() };
            _lateOrder = new List<string>();
            _lateOrderFrame = Time.frameCount + 2;
            var timed = new double[markers.Length + 1];
            int frames = 0;
            until = Time.realtimeSinceStartup + job.ScriptProfile;
            while (Time.realtimeSinceStartup < until)
            {
                yield return null;
                frames++;
                timed[markers.Length] += Time.unscaledDeltaTime * 1000.0;
                for (int i = 0; i < markers.Length; i++)
                    timed[i] += recorders[i] != null && recorders[i].isValid ? recorders[i].elapsedNanoseconds / 1e6 : 0.0;
            }
            Dictionary<Type, ScriptStat>[] stats = _scriptStats;
            _scriptStats = null;
            harmony.UnpatchSelf();
            if (frames == 0 || plainFrames == 0 || stats == null)
            {
                Log("scriptprofile: no frames");
                yield break;
            }
            double toMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var sb = new StringBuilder();
            sb.Append("scriptprofile [").Append(job.Name).Append("]: ").Append(patched).Append(" methods timed (").Append(failed)
              .Append(" could not be), ").Append(frames).Append(" frames; ").Append(UnityEngine.Object.FindObjectsOfType<ChaControl>().Length)
              .Append(" characters. Untimed: frame ").Append((plain[3] / plainFrames).ToString("0.00")).Append(" ms, Update ")
              .Append((plain[0] / plainFrames).ToString("0.00")).Append(", LateUpdate ").Append((plain[1] / plainFrames).ToString("0.00"))
              .Append(", FixedUpdate ").Append((plain[2] / plainFrames).ToString("0.00")).Append(". Timed: frame ")
              .Append((timed[3] / frames).ToString("0.00")).Append(" ms, Update ").Append((timed[0] / frames).ToString("0.00"))
              .Append(", LateUpdate ").Append((timed[1] / frames).ToString("0.00")).Append(", FixedUpdate ").Append((timed[2] / frames).ToString("0.00")).Append('\n');
            var all = stats.SelectMany(d => d.Select(kv => new { Type = kv.Key, Stat = kv.Value })).OrderByDescending(x => x.Stat.Ticks).ToList();
            double sum = all.Sum(x => x.Stat.Ticks) * toMs / frames;
            sb.Append("  by type (ms per frame, calls per frame, live instances), all timed ").Append(sum.ToString("0.00")).Append(" ms:\n");
            foreach (var x in all.Take(45))
            {
                instances.TryGetValue(x.Type, out int live);
                sb.Append("    ").Append((x.Stat.Ticks * toMs / frames).ToString("0.000").PadLeft(8)).Append("  ")
                  .Append(((float)x.Stat.Calls / frames).ToString("0.#").PadLeft(6)).Append("  ").Append(live.ToString().PadLeft(4)).Append("  ")
                  .Append(x.Stat.Name).Append(" [").Append(x.Type.Assembly.GetName().Name).Append("]\n");
            }
            sb.Append("  by assembly:\n");
            foreach (var g in all.GroupBy(x => x.Type.Assembly.GetName().Name).Select(g => new { Name = g.Key, Ms = g.Sum(x => x.Stat.Ticks) * toMs / frames })
                                 .OrderByDescending(g => g.Ms).Take(20))
                sb.Append("    ").Append(g.Ms.ToString("0.000").PadLeft(8)).Append("  ").Append(g.Name).Append('\n');
            // the LateUpdate order, runs of the same type and character as one entry
            List<string> order = _lateOrder;
            _lateOrder = null;
            if (order != null && order.Count > 0)
            {
                sb.Append("  LateUpdate order (one frame, ").Append(order.Count).Append(" calls; type@character, runs as xN):\n    ");
                int run = 1, shown = 0;
                for (int i = 1; i <= order.Count; i++)
                {
                    if (i < order.Count && order[i] == order[i - 1])
                    {
                        run++;
                        continue;
                    }
                    sb.Append(order[i - 1]).Append(run > 1 ? " x" + run : "").Append(i < order.Count ? " | " : "");
                    run = 1;
                    if (++shown % 8 == 0)
                        sb.Append("\n    ");
                }
                sb.Append('\n');
            }
            Log(sb.ToString().TrimEnd('\n'));
        }

        private static float Median(List<float> values)
        {
            return Percentile(values, 0.5f);
        }

        private static float Percentile(List<float> values, float q)
        {
            if (values.Count == 0)
                return -1f;
            var sorted = values.OrderBy(v => v).ToList();
            return sorted[Mathf.Clamp(Mathf.RoundToInt(q * (sorted.Count - 1)), 0, sorted.Count - 1)];
        }

        // 0.6.21: every renderer drawn with a shader that is not the bridge's (KKSUnified), grouped by its kind and shader,
        // with a few names, its layer and how far from the camera; and the terrains (their trees and grass are drawn by the
        // terrain, not by renderers of their own)
        private void SurveyRenderers()
        {
            Camera camera = Camera.main;
            Vector3 eye = camera != null ? camera.transform.position : Vector3.zero;
            var groups = new Dictionary<string, List<string>>();
            int unified = 0, total = 0;
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy)
                    continue;
                total++;
                foreach (Material m in r.sharedMaterials)
                {
                    if (m == null || m.shader == null)
                        continue;
                    if (m.shader.name.StartsWith("KKSUnified", StringComparison.Ordinal))
                    {
                        unified++;
                        // 0.6.42: unless it glows (an emission mask, or an emission colour with an intensity): a glow is drawn as
                        // it is, whatever the light (the Free H heroine's choker stripes white at night)
                        bool mask = m.HasProperty("_EmissionMask") && m.GetTexture("_EmissionMask") != null;
                        float intensity = m.HasProperty("_EmissionIntensity") ? m.GetFloat("_EmissionIntensity") : 1f;
                        Color glow = m.HasProperty("_EmissionColor") ? m.GetColor("_EmissionColor") : Color.black;
                        if (!(mask && intensity > 0f && glow.maxColorComponent > 0.01f))
                            continue;
                        string glowKey = "glowing " + r.GetType().Name + " | " + m.shader.name + " | '" + m.name + "' mask " + m.GetTexture("_EmissionMask").name +
                                         " colour " + glow.ToString("F2") + " x " + intensity.ToString("0.##");
                        if (!groups.TryGetValue(glowKey, out List<string> glowList))
                            groups[glowKey] = glowList = new List<string>();
                        if (glowList.Count < 6)
                            glowList.Add(r.name + " @" + Vector3.Distance(eye, r.bounds.center).ToString("0") + " m");
                        continue;
                    }
                    string key = r.GetType().Name + " | " + m.shader.name + " | layer " + r.gameObject.layer;
                    if (!groups.TryGetValue(key, out List<string> list))
                        groups[key] = list = new List<string>();
                    if (list.Count < 6)
                        list.Add(r.name + " @" + Vector3.Distance(eye, r.bounds.center).ToString("0") + " m");
                    else
                        list.Add(null);
                }
            }
            Log("survey: " + total + " renderers on, " + unified + " materials already KKSUnified; others:");
            foreach (var g in groups.OrderByDescending(x => x.Value.Count))
                Log("survey:   " + g.Value.Count + " x " + g.Key + ": " + string.Join(", ", g.Value.Where(x => x != null).ToArray()));
            // scripts that draw meshes themselves (Graphics.DrawMesh / DrawMeshInstanced: no renderer of their own): every
            // Material or Material[] field of the scene's scripts whose shader is not the bridge's
            var drawers = new Dictionary<string, List<string>>();
            foreach (MonoBehaviour b in FindObjectsOfType<MonoBehaviour>())
            {
                if (b == null)
                    continue;
                for (Type t = b.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
                    foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    {
                        var mats = new List<Material>();
                        try
                        {
                            object v = f.GetValue(b);
                            if (v is Material one)
                                mats.Add(one);
                            else if (v is Material[] many)
                                mats.AddRange(many);
                            else if (v is List<Material> list)
                                mats.AddRange(list);
                        }
                        catch (Exception)
                        {
                        }
                        foreach (Material m in mats)
                        {
                            if (m == null || m.shader == null || m.shader.name.StartsWith("KKSUnified", StringComparison.Ordinal))
                                continue;
                            string key = b.GetType().FullName + "." + f.Name + " | " + m.shader.name;
                            if (!drawers.TryGetValue(key, out List<string> where))
                                drawers[key] = where = new List<string>();
                            if (where.Count < 4)
                                where.Add(b.name + " (" + m.name + ")");
                            else
                                where.Add(null);
                        }
                    }
            }
            foreach (var g in drawers.OrderByDescending(x => x.Value.Count))
                Log("survey: script material " + g.Value.Count + " x " + g.Key + ": " + string.Join(", ", g.Value.Where(x => x != null).ToArray()));
            // SpeedTree's far LOD: a BillboardRenderer draws its BillboardAsset's material (not in sharedMaterials)
            var boards = new Dictionary<string, int>();
            foreach (BillboardRenderer br in FindObjectsOfType<BillboardRenderer>())
            {
                if (br == null)
                    continue;
                Material bm = br.billboard != null ? br.billboard.material : null;
                string key = (br.enabled && br.gameObject.activeInHierarchy ? "on" : "off") + " | " + (bm != null && bm.shader != null ? bm.shader.name + " (" + bm.name + ")" : "no material");
                boards[key] = boards.TryGetValue(key, out int n) ? n + 1 : 1;
            }
            foreach (var g in boards.OrderByDescending(x => x.Value))
                Log("survey: billboard " + g.Value + " x " + g.Key);
            foreach (Terrain t in Terrain.activeTerrains)
            {
                TerrainData d = t.terrainData;
                Log("survey: terrain '" + t.name + "' at " + t.transform.position.ToString("F0") + ", draw trees " + t.drawTreesAndFoliage +
                    (d != null ? ", " + d.treeInstanceCount + " trees of " + d.treePrototypes.Length + " kinds, " + d.detailPrototypes.Length + " detail kinds, size " + d.size.ToString("F0") : "") +
                    ", material " + (t.materialTemplate != null ? t.materialTemplate.shader.name : "built-in"));
            }
        }

        // each image effect on the camera switched off on its own for one shot (then on again): which one makes the picture
        // what it is (the noon room came out washed white whatever the exposure)
        private IEnumerator DiagnoseEffects(Job job, Camera camera)
        {
            var effects = camera.GetComponents<MonoBehaviour>().Where(b => b != null && b.enabled && b != this &&
                (b.GetType().GetMethod("OnRenderImage", Any) != null || b.GetType().FullName.Contains("PostProcess") || b.GetType().Name.Contains("Effect") ||
                 b.GetType().Name.Contains("Fog") || b.GetType().Name.Contains("Shaft") || b.GetType().Name.Contains("Color"))).ToList();
            Log("diagnosis: " + effects.Count + " effects: " + string.Join(", ", effects.Select(e => e.GetType().Name).ToArray()));
            foreach (MonoBehaviour effect in effects)
            {
                effect.enabled = false;
                yield return new WaitForSecondsRealtime(1.5f);
                IEnumerator shot = Shoot(job, camera, "without_" + effect.GetType().Name);
                while (shot.MoveNext())
                    yield return shot.Current;
                effect.enabled = true;
                yield return new WaitForSecondsRealtime(0.5f);
            }
            // 0.6.20: and all of them off at once
            if (effects.Count > 1)
            {
                foreach (MonoBehaviour effect in effects)
                    effect.enabled = false;
                yield return new WaitForSecondsRealtime(1.5f);
                IEnumerator all = Shoot(job, camera, "without_all");
                while (all.MoveNext())
                    yield return all.Current;
                foreach (MonoBehaviour effect in effects)
                    effect.enabled = true;
                yield return new WaitForSecondsRealtime(0.5f);
            }
        }

        // ---- the main game: a save loaded and entered as the title's Load does, the time of day and the map set, the
        // people about paused (they would start talks), the player hidden, the group standing where the player stands

        // 2026-12-12 (WP9 9C, the standalone renderer): a scene just loaded is left a moment before it is worked on - a second, as it
        // always was; in the instances (KKSR_SHORT_WAITS=1) until nothing loads or fades any more, and three frames after that
        // (the objects' Start, what they do in their first frames). That second was spent rendering an empty map
        private static readonly bool ShortWaits = Environment.GetEnvironmentVariable("KKSR_SHORT_WAITS") == "1";

        private static IEnumerator SceneThere()
        {
            if (!ShortWaits)
            {
                yield return new WaitForSecondsRealtime(1f);
                yield break;
            }
            float from = Time.realtimeSinceStartup;
            int still = 0;
            while (still < 3 && Time.realtimeSinceStartup - from < 5f)
            {
                yield return null;
                still = Loading || Manager.Scene.IsFadeNow ? 0 : still + 1;
            }
        }

        private IEnumerator RunAction(Job job)
        {
            float loadedFrom = Time.unscaledTime;
            string folder = Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "save"), "game");
            string save = job.Save;
            if (string.IsNullOrEmpty(save))
                save = new DirectoryInfo(folder).GetFiles("*.dat").OrderByDescending(f => f.LastWriteTimeUtc).First().Name;
            Log("loading save " + save);
            Manager.Game.SaveFileName = save;
            // emptied in memory (the file stays as it is): no heroines (nobody about to load or to start a talk), the
            // player already on the map asked for, at the time of day asked for: one map load
            ActionGame.Cycle.Type[] cycles = job.Cycle.Split('|').Select(c => (ActionGame.Cycle.Type)Enum.Parse(typeof(ActionGame.Cycle.Type), c.Trim(), true)).ToArray();
            var cycle = cycles[0];
            // 2026-11-18 (WP9 9B, the standalone line): the emptied world kept as bytes (the game's own save format:
            // WorldData.GetBytes / SetBytes) for this save file as it is on disk; the next scene of this process reads those bytes
            // - the save's 26 heroines' cards were 1.13 s of the 1.26 s load, every scene, to be thrown away. A fresh copy each
            // time (what a played scene changed in its world is not carried over). worldcache=0: the file every time
            string saveKey = SaveCacheKey(folder, save);
            string stored = job.WorldCache ? WorldStoreFile(folder, save) : null;
            string storedAt = stored != null ? Path.Combine(WorldStore, stored) : null;
            // 2026-12-13 (WP9 9B, the standalone line): the host calls the game's maps as a library (KksLib/Maps.cs, KKSR_LIB=1): the
            // map looked up in the game's table first, the level "Action" entered once a process and kept, no title and no save
            // between scenes
            MapInfo.Param libMap = HostMaps != null && (job.Map >= 0 || job.MapMatch.Length > 0) ? MapOf(job) : null;
            bool standing = libMap != null && HostStanding;
            SaveData.WorldData world = standing ? Manager.Game.saveData : storedAt != null && File.Exists(storedAt) ? WorldFromCache(WorldStore, stored) : null;
            bool fromStore = world != null;
            if (world == null && job.WorldCache && saveKey != null && saveKey == _worldCacheKey)
                world = WorldFromCache(WorldCacheDir, WorldCacheFile);
            int heroines = 0;
            if (standing)
                Log("the host's stage stands: the world in it kept, no title, no save read");
            else if (world != null)
                Log("save " + save + ": the emptied world from " + (fromStore ? "the instances' copy (" + storedAt : "this process's copy (" + WorldCacheDir) + "; the save file unchanged)");
            else
            {
                Manager.Game.Load(save);
                world = Manager.Game.saveData;
                // the fixed characters (guide, shop staff: fixCharaID set) stay, the game places them as it loads (without
                // them it stops on the loading screen); they are hidden afterwards
                var fixIds = world.heroineList.Where(h => h != null).GroupBy(h => h.fixCharaID).Select(g => g.Key + " x" + g.Count()).ToArray();
                heroines = world.heroineList.RemoveAll(h => h == null || h.fixCharaID == 0);
                Log("heroines by fixCharaID: " + string.Join(", ", fixIds) + "; " + world.heroineList.Count + " fixed kept (" + heroines + " left out)");
                if (storedAt != null)
                    try
                    {
                        Directory.CreateDirectory(WorldStore);
                        string aside = stored + "." + System.Diagnostics.Process.GetCurrentProcess().Id + ".tmp";
                        world.Save(WorldStore, aside);
                        if (File.Exists(storedAt))
                            File.Delete(Path.Combine(WorldStore, aside)); // another instance was quicker
                        else
                            File.Move(Path.Combine(WorldStore, aside), storedAt);
                        Log("the emptied world kept for the instances: " + storedAt);
                        foreach (FileInfo old in new DirectoryInfo(WorldStore).GetFiles("*").OrderByDescending(f => f.LastWriteTimeUtc).Skip(16))
                            try { old.Delete(); } catch (Exception) { } // older builds' and other saves'
                    }
                    catch (Exception e)
                    {
                        Log("the emptied world not kept for the instances (" + e.Message + ")");
                    }
                if (job.WorldCache && saveKey != null && storedAt == null)
                {
                    // the game's own save (BepisPlugins forbids WorldData.GetBytes: the extended save data goes with Save /
                    // Load) into this process's temporary folder, not the game's save folder
                    try
                    {
                        // the copies of processes gone first (one folder a process: kksr_world_<pid>)
                        foreach (string old in Directory.GetFileSystemEntries(Path.GetTempPath(), "kksr_world_*"))
                        {
                            string digits = new string(Path.GetFileName(old).Substring("kksr_world_".Length).TakeWhile(char.IsDigit).ToArray());
                            if (!int.TryParse(digits, out int pid) || pid == System.Diagnostics.Process.GetCurrentProcess().Id)
                                continue;
                            bool alive;
                            try { alive = !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
                            catch (Exception) { alive = false; }
                            if (!alive)
                                try { if (Directory.Exists(old)) Directory.Delete(old, true); else File.Delete(old); } catch (Exception) { }
                        }
                        Directory.CreateDirectory(WorldCacheDir);
                        world.Save(WorldCacheDir, WorldCacheFile);
                        _worldCacheKey = saveKey;
                    }
                    catch (Exception e)
                    {
                        Log("the emptied world not kept (" + e.Message + ")");
                        _worldCacheKey = null;
                    }
                }
            }
            world.cycle = (int)cycle;
            MapInfo.Param target = null;
            if (libMap == null && (job.Map >= 0 || job.MapMatch.Length > 0))
            {
                // the save's player and the game's own (it keeps one from the previous load)
                object moveData = null;
                foreach (SaveData.Player p in new[] { world.player, Manager.Game.Player }.Where(x => x != null).Distinct())
                {
                    object data = p.GetType().GetProperty("moveData", Any)?.GetValue(p, null);
                    if (data == null || job.Map < 0)
                        continue;
                    moveData = data;
                    SetMember(data, "mapNo", job.Map);
                    if (job.Spawn.HasValue)
                    {
                        SetMember(data, "position", job.Spawn.Value);
                        SetMember(data, "angle", Vector3.zero);
                    }
                }
                Log("save emptied in memory: " + heroines + " heroines left out; player put on map " + job.Map + (job.Spawn.HasValue ? " at " + job.Spawn.Value : "") +
                    ", time " + cycle + (moveData == null ? " (WARNING no move data)" : ""));
            }
            ActionScene act;
            if (libMap != null)
            {
                foreach (Collider c in PlayerCollidersOff) // what the last scene switched off
                    if (c != null)
                        c.enabled = true;
                PlayerCollidersOff.Clear();
                var stage = (IEnumerator)HostMaps.GetMethod("Stage").Invoke(null, new object[] { libMap.No, job.Spawn, cycle });
                while (stage.MoveNext())
                    yield return stage.Current;
            }
            else
                Manager.Scene.LoadReserveAsyncForget(new Manager.Scene.Data { levelName = "Action", fadeType = FadeCanvas.Fade.In }, true);
            while ((act = FindObjectOfType<ActionScene>()) == null || act.Player == null || act.Map == null || act.Map.mapRoot == null || Loading)
                yield return null;
            for (IEnumerator there = SceneThere(); libMap == null && there.MoveNext();)
                yield return there.Current;
            Log("main game: map " + act.Map.no + " " + act.Map.infoDic[act.Map.no].MapName + ", time " + act.Cycle.nowType + ", player at " +
                act.Player.transform.position.ToString("F2") + ", event " + act.isEventNow);
            // 0.6.5: every map once per run (new test places for the lighting)
            if (!_mapsListed)
            {
                _mapsListed = true;
                Log("maps: " + string.Join("; ", act.Map.infoDic.Values.OrderBy(p => p.No)
                    .Select(p => p.No + " " + p.MapName + " | " + p.DisplayName + (p.isFreeH ? " (H)" : "")).ToArray()));
            }
            target = job.MapMatch.Length > 0 ? MatchMap(act.Map.infoDic.Values, job.MapMatch) :
                job.Map >= 0 && act.Map.infoDic.ContainsKey(job.Map) ? act.Map.infoDic[job.Map] : null;
            if (target == null)
                throw new Exception("no map matches '" + job.MapMatch + "' / " + job.Map);
            // 0.6.29: the restaurant (12), the shop (20), the ping-pong corner (26) and the like have no scene of their own (their
            // asset name is empty: entered as 2D screens / mini games): the game logs "Cannot load scene" and never gets there
            if (string.IsNullOrEmpty(target.AssetName))
                throw new Exception("map " + target.No + " " + target.MapName + " has no scene of its own (asset '" + target.AssetBundleName + "' / '" +
                                    target.AssetName + "', 2D " + target.is2D + "): not a place to stand in");
            if (act.Cycle.nowType != cycle)
            {
                act.Cycle.Change(cycle);
                Log("time of day set: " + act.Cycle.nowType);
            }
            // 0.6.25: as a player walks in: the bridge has measured the first map's lights before the job's map loads (the main
            // game loads its maps additively: in live play the rooms by day kept the first map's measurement)
            if (job.StayBefore > 0f && act.Map.no != target.No)
            {
                Log("staying " + job.StayBefore.ToString("0") + " s on map " + act.Map.no + " before going to map " + target.No);
                yield return new WaitForSecondsRealtime(job.StayBefore);
            }
            if (act.Map.no != target.No)
            {
                // not entered where the save was set to: moved there (its lights and sky follow the time of day)
                Log("map " + target.No + " " + target.MapName + " | " + target.DisplayName + ": loading");
                act.Player.mapNo = target.No;
                act.Map.ChangeAsync(target.No, FadeCanvas.Fade.InOut, true);
                float waitFrom = Time.realtimeSinceStartup;
                if (ShortWaits)
                    while (act.Map.no != target.No && !Loading && Time.realtimeSinceStartup - waitFrom < 1f)
                        yield return null; // the change taken: the loading begun (at most the second it always was)
                else
                    yield return new WaitForSecondsRealtime(1f);
                while (act.Map.no != target.No || act.Map.mapRoot == null || Loading)
                {
                    if (Time.realtimeSinceStartup - waitFrom > 120f)
                        throw new Exception("map " + target.No + " did not load");
                    yield return null;
                }
                for (IEnumerator there = SceneThere(); there.MoveNext();)
                    yield return there.Current;
            }
            Log("on the map: " + act.Map.no + ", time " + act.Cycle.nowType + ", player at " + act.Player.transform.position.ToString("F2") +
                ", event " + act.isEventNow + ", scene " + UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + ", " +
                MapRenderers(act) + " map renderers on");

            // where the player stands: put back there after each reload (the main game shows only the player's area of the map)
            Vector3 playerAt = act.Player.transform.position;
            Quaternion playerTurn = act.Player.transform.rotation;
            // anyone left about (shop staff, NPCs) and the town's crowd hidden; the player hidden
            int hidden = 0;
            if (act.npcList != null)
                foreach (ActionGame.Chara.NPC npc in act.npcList)
                    if (npc != null)
                    {
                        npc.SetActive(false);
                        _hiddenBases.Add(npc);
                        if (npc.chaCtrl != null)
                            _hidden.Add(npc.chaCtrl);
                        hidden++;
                    }
            if (act.fixChara != null)
            {
                act.fixChara.SetActive(false);
                _hiddenBases.Add(act.fixChara);
                if (act.fixChara.chaCtrl != null)
                    _hidden.Add(act.fixChara.chaCtrl);
                hidden++;
            }
            act.Map.IsMobVisible = false;
            _hiddenBases.Add(act.Player);
            if (act.Player.chaCtrl != null)
                _hidden.Add(act.Player.chaCtrl);
            int others = 0;
            foreach (ChaControl c in FindObjectsOfType<ChaControl>())
                if (c != null && !_hidden.Contains(c))
                {
                    _hidden.Add(c);
                    others++;
                }
            Log("hidden: player, " + hidden + " people about, " + others + " other characters, the crowd (mob visible " + act.Map.IsMobVisible + ")");

            Camera camera = Camera.main;
            if (camera == null)
                throw new Exception("no main camera");
            LogCamera(camera);
            // 2026-12-11 (WP9 9D): the anchor the group is placed from, for a group swapped on this map later (SwapGroup)
            _sceneAnchor = act.Player.transform.position;
            _sceneAnchorFacing = act.Player.transform.forward;
            _sceneAnchorSet = cycles.Length == 1;
            IEnumerator spawn = SpawnGroup(job, act.Player.transform.position, act.Player.transform.forward);
            while (spawn.MoveNext())
                yield return spawn.Current;
            // 0.6.26: the group by a door far from where the player stood (the clothes shop: the player outside the shop, the
            // game's camera behind it saw the shop from the sky): the player (hidden) 2 m behind the group, facing its way
            // 0.6.29: 3 m (was 8: the bath's player stood 6.9 m away, outside the building, its camera saw the bath from the sky)
            // 0.6.30: and always when the group stands where the player stands (no door / near: the harbour, the beach, the park):
            // the hidden player's collider stood among them and every view's line of sight to their heads met it (all skipped);
            // its colliders off too (they blocked the back view, and could walk it through a map's gate)
            foreach (Collider c in act.Player.GetComponentsInChildren<Collider>(true))
                if (c != null && c.enabled)
                {
                    c.enabled = false;
                    PlayerCollidersOff.Add(c);
                }
            // 0.6.33: not when the group stands where the player stands (0.6.30 - 0.6.32 moved it 2 m back: the default shot's
            // follow camera went with it, out of the minshuku room); with its colliders off it blocks no view
            if (job.Group.Count > 0 && ((job.Door.Length > 0 && Vector3.Distance(act.Player.transform.position, _groupAt) > 3f) || job.Near.Length > 0))
            {
                float away = Vector3.Distance(act.Player.transform.position, _groupAt);
                playerAt = _groupAt - _groupFacing * 2f;
                playerTurn = Quaternion.LookRotation(_groupFacing, Vector3.up);
                act.Player.SetPositionAndRotation(playerAt, playerTurn);
                Log("player " + away.ToString("0.0") + " m from the group: moved behind it to " + playerAt.ToString("F2"));
            }
            for (int c = 0; c < cycles.Length; c++)
            {
                float cycleFrom = Time.unscaledTime;
                if (c > 0)
                {
                    IEnumerator again = ReloadForCycle(job, act, target, cycles[c], playerAt, playerTurn);
                    while (again.MoveNext())
                        yield return again.Current;
                }
                FaceLight(job); // 0.6.45
                ShotPrefix = cycles.Length > 1 ? cycles[c] + "_" : "";
                TellHost("Unseen", false); TellHost("Keep"); // 2026-12-12 (WP9 9E)
                Log("settling " + job.Settle + " s (" + act.Cycle.nowType + "); map: " + MapSeen(act, camera));
                if (job.BurstSettle)
                {
                    IEnumerator burst = Burst(job, camera, ShotPrefix + "settle");
                    while (burst.MoveNext())
                        yield return burst.Current;
                }
                else
                {
                    IEnumerator settled = SettleFor(job, c > 0 ? cycleFrom : loadedFrom);
                    while (settled.MoveNext())
                        yield return settled.Current;
                }
                // 0.7.0: kept for the script's shots (BotServer.CmdScene): no shots here, no clean-up; the map and the player's
                // place kept for the time / outfit / member commands
                if (job.Stay)
                {
                    _sceneCamera = camera;
                    _sceneAct = act;
                    _sceneMap = target;
                    _scenePlayerAt = playerAt;
                    _scenePlayerTurn = playerTurn;
                    yield break;
                }
                IEnumerator shots = Shots(job, camera, null);
                while (shots.MoveNext())
                    yield return shots.Current;
                _holdEye = false; // 0.6.40
                // 0.6.21: what still draws with its own shader (the stone-wall path's cane glowing green at night)
                if (job.Survey)
                    SurveyRenderers();
                // 0.6.24: the GPU time where the camera stands (and at each value of a setting: opacity micromaps on / off)
                if (job.Timing > 0f)
                {
                    IEnumerator timing = TimingRun(job);
                    while (timing.MoveNext())
                        yield return timing.Current;
                }
                // 0.6.20: the image effects one by one in the main game too (diagnose=1; the beach's grey sky)
                if (job.Diagnose)
                {
                    IEnumerator diagnose = DiagnoseEffects(job, camera);
                    while (diagnose.MoveNext())
                        yield return diagnose.Current;
                }
            }
        }

        // another time of day on the same map: the map loaded again (its sun, sky and lamps follow the time as it loads), the
        // player back where it stood (its area of the map shown), everyone not of the group hidden again (the reload makes the
        // player and the staff anew), the group back in place
        private IEnumerator ReloadForCycle(Job job, ActionScene act, MapInfo.Param target, ActionGame.Cycle.Type cycle, Vector3 playerAt, Quaternion playerTurn)
        {
            Log("reloading map " + target.No + " " + target.MapName + " for " + cycle + " (map now " + act.Map.no + ", the player's " + act.Player.mapNo + ")");
            // 0.7.0: the time's change starts the game's own move of the player (Cycle.MapMove: at night to the minshuku's
            // outside, map 1); it raced the reload below and won from a kept scene (the beach's group stood in the minshuku's
            // empty outside): cancelled at once (Cycle.CancelMapMove; waiting for it instead took 36 s and changed nothing else).
            // The map keeps a time of its own (ActionMap.nowCycle: its objects for the time - the beach's parasols and tables at
            // night - and its sun light), which Cycle.Change leaves: set before the reload, as a fresh load at that time has it
            act.Player.mapNo = target.No;
            ActionGame.Cycle.Type mapCycleBefore = act.Map.nowCycle;
            act.Cycle.Change(cycle);
            Type cycleType = typeof(ActionGame.Cycle);
            bool moving = cycleType.GetProperty("cancellationMapMove", Any)?.GetValue(act.Cycle, null) != null;
            cycleType.GetMethod("CancelMapMove", Any, null, Type.EmptyTypes, null)?.Invoke(act.Cycle, null);
            act.Map.nowCycle = cycle;
            Log("time of day changed to " + act.Cycle.nowType + (moving ? " (the game's own move of the player cancelled)" : "") + "; the map's own time " +
                mapCycleBefore + " -> " + act.Map.nowCycle);
            act.Map.ChangeAsync(target.No, FadeCanvas.Fade.InOut, true);
            yield return new WaitForSecondsRealtime(1f);
            float from = Time.realtimeSinceStartup;
            while (act.Map.no != target.No || act.Map.mapRoot == null || Loading)
            {
                if (Time.realtimeSinceStartup - from > 120f)
                    throw new Exception("map " + target.No + " did not load again for " + cycle);
                yield return null;
            }
            act.Map.SetCycleToSunLight();
            act.Map.IsMobVisible = false;
            if (act.npcList != null)
                foreach (ActionGame.Chara.NPC npc in act.npcList)
                    if (npc != null)
                        npc.SetActive(false);
            act.Player.SetPositionAndRotation(playerAt, playerTurn);
            yield return new WaitForSecondsRealtime(1f);
            Log("map after the reload: " + act.Map.no + ", " + MapSeen(act, Camera.main));
            if (act.Map.no != target.No)
                throw new Exception("the reload for " + cycle + " loaded map " + act.Map.no + ", not " + target.No + " " + target.MapName);
            _hidden.Clear();
            _hiddenBases.Clear();
            _hiddenBases.Add(act.Player);
            if (act.fixChara != null)
                _hiddenBases.Add(act.fixChara);
            var groupChars = new HashSet<ChaControl>(job.Group.Where(m => m.Character != null).Select(m => m.Character));
            foreach (ChaControl other in FindObjectsOfType<ChaControl>())
                if (other != null && !groupChars.Contains(other))
                    _hidden.Add(other);
            _solids = null;
            foreach (Member m in job.Group)
                if (m.Character != null)
                    m.Character.transform.SetPositionAndRotation(m.Position, m.Rotation);
            Log("time of day " + act.Cycle.nowType + ": map reloaded, player back at " + act.Player.transform.position.ToString("F2") +
                ", " + _hidden.Count + " other characters hidden, event " + act.isEventNow);
        }

        // the map's renderers drawn now (enabled, their object active): how much of the map shows, for the log
        private static int MapRenderers(ActionScene act)
        {
            if (act.Map.mapRoot == null)
                return 0;
            return act.Map.mapRoot.GetComponentsInChildren<Renderer>(false).Count(r => r != null && r.enabled);
        }

        // 0.7.0: what of the map shows (a reload from a kept scene once loaded the wrong map: the group stood in an empty
        // outside): the renderers a camera drew last frame, those within 15 m of the camera, the scenes loaded, the camera
        private static string MapSeen(ActionScene act, Camera camera)
        {
            if (act.Map.mapRoot == null)
                return "no map root";
            Renderer[] all = act.Map.mapRoot.GetComponentsInChildren<Renderer>(false).Where(r => r != null && r.enabled).ToArray();
            Vector3 at = camera != null ? camera.transform.position : Vector3.zero;
            int near = all.Count(r => r.bounds.SqrDistance(at) < 15f * 15f);
            var scenes = new List<string>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                UnityEngine.SceneManagement.Scene s = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                scenes.Add(s.name + (s.isLoaded ? "" : " (loading)"));
            }
            return all.Length + " on, " + all.Count(r => r.isVisible) + " drawn, " + near + " within 15 m (" +
                   all.Count(r => r.isVisible && r.bounds.SqrDistance(at) < 15f * 15f) + " of them drawn); map root " + act.Map.mapRoot.name + " at " +
                   act.Map.mapRoot.transform.position.ToString("F1") + " active " + act.Map.mapRoot.activeInHierarchy + "; scenes " + string.Join(", ", scenes.ToArray()) +
                   (camera != null ? "; camera " + camera.name + " mask 0x" + camera.cullingMask.ToString("X") + ", occlusion " + camera.useOcclusionCulling +
                                     ", far " + camera.farClipPlane.ToString("0") + ", at " + at.ToString("F1") : "; no camera");
        }

        // a group member standing: the custom pose's standing state for her personality (or the plain one)
        private void StandPose(ChaControl c)
        {
            c.LoadAnimation("custom/custompose.unity3d", "custom_pose", "");
            string pose = string.Format("Stand_{0:00}_00", c.chaFile.parameter.personality);
            if (c.animBody != null && !c.animBody.HasState(0, Animator.StringToHash(pose)))
                pose = "Stand_00_00";
            bool hasPose = c.animBody != null && c.animBody.HasState(0, Animator.StringToHash(pose));
            if (hasPose)
                c.animBody.Play(pose, 0, 0f);
            Log(NameOf(c.chaFile) + " at " + c.transform.position.ToString("F2") + ", pose " + pose + (hasPose ? "" : " MISSING"));
        }

        private void LogCamera(Camera camera)
        {
            var parts = new List<string>();
            for (Transform t = camera.transform; t != null; t = t.parent)
                foreach (MonoBehaviour b in t.GetComponents<MonoBehaviour>())
                    if (b != null)
                        parts.Add((t == camera.transform ? "" : t.name + "/") + b.GetType().FullName + (b.enabled ? "" : " (off)"));
            Log("camera " + camera.name + " at " + camera.transform.position.ToString("F2") + " fov " + camera.fieldOfView.ToString("F1") + ", " +
                Screen.width + "x" + Screen.height + ", hdr " + camera.allowHDR + "; scripts: " + string.Join(", ", parts.ToArray()));
        }

        // what moves the camera (the H camera, the main game's StrayTech rig) switched off; image effects stay
        private void FreeCamera(Camera camera)
        {
            var off = new List<string>();
            for (Transform t = camera.transform; t != null; t = t.parent)
                foreach (MonoBehaviour b in t.GetComponents<MonoBehaviour>())
                {
                    if (b == null || !b.enabled)
                        continue;
                    Type type = b.GetType();
                    string name = type.FullName ?? type.Name;
                    bool effect = type.GetMethod("OnRenderImage", Any) != null;
                    bool driver = b is BaseCameraControl_Ver2 || name.StartsWith("StrayTech.", StringComparison.Ordinal) || name.Contains("CameraControl") ||
                                  name.Contains("FollowTarget") || name.StartsWith("Cinemachine.", StringComparison.Ordinal);
                    if (driver && !effect)
                    {
                        b.enabled = false;
                        off.Add(name);
                    }
                }
            // and anything elsewhere in the scene that holds this camera (or its transform) and looks like a camera rig
            // (the main game's rig sets the camera from another object every frame)
            foreach (MonoBehaviour b in FindObjectsOfType<MonoBehaviour>())
            {
                if (b == null || !b.enabled || b == this)
                    continue;
                Type type = b.GetType();
                string name = type.FullName ?? type.Name;
                if (type.GetMethod("OnRenderImage", Any) != null || off.Contains(name + " @" + b.name))
                    continue;
                bool rigLike = name.StartsWith("StrayTech.", StringComparison.Ordinal) || name.Contains("Cinemachine") || name.Contains("CameraControl") ||
                               name.Contains("CameraRig") || name.Contains("Follow");
                if (!rigLike)
                    continue;
                bool holds = false;
                for (Type t = type; t != null && t != typeof(MonoBehaviour) && !holds; t = t.BaseType)
                    foreach (FieldInfo f in t.GetFields(Any | BindingFlags.DeclaredOnly))
                    {
                        object v = null;
                        try
                        {
                            v = f.GetValue(b);
                        }
                        catch (Exception)
                        {
                        }
                        if (v != null && (ReferenceEquals(v, camera) || ReferenceEquals(v, camera.transform) || ReferenceEquals(v, camera.gameObject)))
                        {
                            holds = true;
                            break;
                        }
                    }
                if (holds || name.Contains("CinemachineBrain") || name == "StrayTech.CameraSystem")
                {
                    b.enabled = false;
                    off.Add(name + " @" + b.name);
                }
            }
            Log("camera drivers off: " + (off.Count > 0 ? string.Join(", ", off.ToArray()) : "none"));
        }

        // 0.6.45: facelight=: the group turned in place to face the strongest directional light (the sun; RenderSettings.sun
        // first), plus the job's degrees. The thigh stripes seen in live play show on a standing character whose front the light meets,
        // seen a little from the side (not in an H pose)
        private void FaceLight(Job job)
        {
            if (float.IsNaN(job.FaceLight) || job.Group.Count == 0)
                return;
            Light sun = RenderSettings.sun != null && RenderSettings.sun.isActiveAndEnabled && RenderSettings.sun.type == LightType.Directional ? RenderSettings.sun : null;
            if (sun == null)
                sun = FindObjectsOfType<Light>().Where(l => l != null && l.isActiveAndEnabled && l.type == LightType.Directional)
                    .OrderByDescending(l => l.intensity * l.color.grayscale).FirstOrDefault();
            if (sun == null)
            {
                Log("facelight: no directional light");
                return;
            }
            Vector3 toLight = -sun.transform.forward;
            Vector3 flat = Vector3.ProjectOnPlane(toLight, Vector3.up);
            if (flat.sqrMagnitude < 1e-4f)
            {
                Log("facelight: '" + sun.name + "' straight overhead: the group left as it stands");
                return;
            }
            Quaternion turn = Quaternion.AngleAxis(job.FaceLight, Vector3.up) * Quaternion.LookRotation(flat.normalized, Vector3.up);
            foreach (Member m in job.Group)
            {
                m.Rotation = turn;
                if (m.Character != null)
                    m.Character.transform.SetPositionAndRotation(m.Position, m.Rotation);
            }
            Log("facelight: the group faces '" + sun.name + "' (" + (Mathf.Asin(Mathf.Clamp(toLight.y, -1f, 1f)) * Mathf.Rad2Deg).ToString("0") +
                "° up, intensity " + sun.intensity.ToString("0.00") + "), turned " + job.FaceLight.ToString("0") + "° more");
        }

        // the group standing in a row at the anchor facing its way (or by the water), dressed, in the maker's standing pose
        // ---- 2026-12-11 (WP9 9D, the standalone line): the map kept, the group swapped. A kept main-game scene whose next scene
        // command differs only in its member= lines (BotServer.LoadScene, the 'keepmap' capability): the old group deleted as a
        // scene's clean-up deletes it, the new one made, placed and dressed by SpawnGroup from the anchor the map's load recorded
        // (the same keys: the same door / near / place / spawn, so the same spot and facing as a fresh load), the scene's first
        // camera put back, the same face light and settle. What a fresh load would also do and this does not: the save, the
        // Action scene and the map (7.7 s of the 14 s of a repeated 4-person load, 11-18).
        private Vector3 _sceneAnchor, _sceneAnchorFacing;
        private bool _sceneAnchorSet;

        private static string MapPart(string sceneKey) =>
            string.Join("\n", sceneKey.Substring(2).Split('\n').Where(l => !l.StartsWith("member=", StringComparison.OrdinalIgnoreCase)).ToArray());

        private IEnumerator SwapGroup(Job job)
        {
            float from = Time.unscaledTime, started = Time.realtimeSinceStartup;
            foreach (Member m in _scene.Group)
                if (m.Character != null)
                {
                    try
                    {
                        Manager.Character.DeleteChara(m.Character, false);
                    }
                    catch (Exception e)
                    {
                        Log("WARNING group character not deleted: " + e.Message);
                    }
                    m.Character = null;
                }
            DropKeptGroup();
            _keepShown = null;
            _pinned = null;
            _solids = null;
            _probeRenderers = null;
            ShotPrefix = "";
            if (_focus != null)
                Destroy(_focus);
            _focus = null;
            if (_groupRoot != null)
                Destroy(_groupRoot);
            _groupRoot = null;
            yield return null;
            job.Stay = true;
            _job = job;
            _scene = job;
            float spawnFrom = Time.realtimeSinceStartup;
            IEnumerator spawn = SpawnGroup(job, _sceneAnchor, _sceneAnchorFacing);
            while (spawn.MoveNext())
                yield return spawn.Current;
            float spawned = Time.realtimeSinceStartup - spawnFrom;
            _sceneCamera.transform.SetPositionAndRotation(_sceneCamPos, _sceneCamRot);
            _sceneCamera.fieldOfView = _sceneCamFov;
            FaceLight(job);
            TellHost("Unseen", false); TellHost("Keep");
            Log("settling " + job.Settle + " s (" + _sceneAct.Cycle.nowType + ", the group swapped on the kept map)");
            IEnumerator settled = SettleFor(job, from);
            while (settled.MoveNext())
                yield return settled.Current;
            Log("group swapped on the kept map in " + (Time.realtimeSinceStartup - started).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                " s (made, placed and dressed " + spawned.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " s)");
        }

        private IEnumerator SpawnGroup(Job job, Vector3 anchor, Vector3 facing)
        {
            Vector3 basePosition = anchor;
            Vector3 forward = Vector3.ProjectOnPlane(facing, Vector3.up).normalized;
            if (forward.sqrMagnitude < 0.5f)
                forward = Vector3.forward;
            // 0.6.26: under the middle of a mesh (a building's floor), on what is under it
            if (job.Near.Length > 0)
            {
                MeshRenderer mesh = FindObjectsOfType<MeshRenderer>().Where(r => r.enabled && r.gameObject.activeInHierarchy && r.name.Contains(job.Near))
                    .OrderBy(r => Vector3.Distance(r.bounds.center, anchor)).FirstOrDefault();
                if (mesh != null)
                {
                    Bounds b = mesh.bounds;
                    basePosition = b.center;
                    // 0.6.27: from inside it, 1.6 m over its bottom (from over its top the ray met the harbour shop's roof: the group
                    // stood on it)
                    float from = b.size.y > 2f ? b.min.y + 1.6f : b.max.y + 0.5f;
                    if (Physics.Raycast(new Vector3(b.center.x, from, b.center.z), Vector3.down, out RaycastHit floor, from - b.min.y + 3f,
                                        ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore))
                        basePosition = floor.point;
                    // facing along the mesh's longer side
                    forward = b.size.x >= b.size.z ? Vector3.right : Vector3.forward;
                    Log("near '" + mesh.name + "' (bounds " + b.center.ToString("F2") + " size " + b.size.ToString("F2") + "): group at " + basePosition.ToString("F2"));
                }
                else
                    Log("WARNING no mesh named like '" + job.Near + "': group at the anchor");
            }
            if (job.Place == "water")
            {
                Renderer water = FindWater(basePosition);
                if (water != null)
                {
                    Bounds b = water.bounds;
                    // the side of the water facing the anchor: the nearest point of its outline, the way out from there
                    var flat = new Vector3(basePosition.x, b.center.y, basePosition.z);
                    Vector3 edge = b.ClosestPoint(flat);
                    Vector3 outward = Vector3.ProjectOnPlane(flat - edge, Vector3.up);
                    if (outward.sqrMagnitude < 1e-4f)
                    {
                        // the anchor over the water: out through the nearest side
                        float[] gaps = { b.max.x - flat.x, flat.x - b.min.x, b.max.z - flat.z, flat.z - b.min.z };
                        Vector3[] ways = { Vector3.right, Vector3.left, Vector3.forward, Vector3.back };
                        int nearest = Array.IndexOf(gaps, gaps.Min());
                        outward = ways[nearest];
                        edge = flat + outward * gaps[nearest];
                    }
                    outward = outward.normalized;
                    Vector3 spot = new Vector3(edge.x, b.max.y, edge.z) + outward * 1.2f;
                    if (Physics.Raycast(spot + Vector3.up * 2f, Vector3.down, out RaycastHit ground, 4f, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore) &&
                        Mathf.Abs(ground.point.y - b.max.y) < 1.5f)
                        spot.y = ground.point.y;
                    else
                        spot.y = b.max.y + 0.15f;
                    basePosition = spot;
                    forward = -outward;
                    Log("by the water: " + water.name + " (" + water.sharedMaterial?.shader?.name + ") bounds " + b.center.ToString("F1") + " size " +
                        b.size.ToString("F1") + ", group at " + spot.ToString("F2") + " facing " + forward.ToString("F2"));
                }
                else
                    Log("WARNING no water found: group at the anchor");
            }
            if (job.Door.Length > 0)
            {
                int[] maps = job.Door.Split('|').Select(x => int.Parse(x.Trim())).ToArray();
                ActionGame.Point.Gate[] gates = FindObjectsOfType<ActionGame.Point.Gate>();
                Log("gates: " + string.Join(", ", gates.Select(g => g.ID + " -> map " + g.mapNo + " at " + g.transform.position.ToString("F1")).ToArray()));
                ActionGame.Point.Gate door = gates.Where(g => maps.Contains(g.mapNo)).OrderBy(g => Vector3.Distance(g.transform.position, basePosition)).FirstOrDefault();
                // 0.6.29: no gate to the maps asked for (door=0 on a room whose only door leads elsewhere): the nearest gate of
                // any map (a room's own door: the group inside the room, not at the player's spot left from the last map)
                // 0.6.32: only when the anchor stands on nothing (the player's spot left from the last map: the toilets, the
                // beach changing room); a room whose spawn is on its floor keeps it (the minshuku room: 0.6.29 - 0.6.31 put the
                // group at its door and the camera outside the house, the room a box floating in white)
                bool anchorOnFloor = Physics.Raycast(basePosition + Vector3.up * 2f, Vector3.down, 4f, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore);
                if (door == null && gates.Length > 0 && anchorOnFloor)
                    Log("no gate to map " + job.Door + ": the anchor stands on a floor, kept");
                else if (door == null && gates.Length > 0)
                {
                    door = gates.OrderBy(g => Vector3.Distance(g.transform.position, basePosition)).First();
                    Log("no gate to map " + job.Door + ": the nearest gate instead, " + door.ID + " -> map " + door.mapNo);
                }
                if (door != null)
                {
                    // out of the door: of 24 directions, the one open furthest (nothing in the way at chest height, ground
                    // under it); the group 3 m out facing that way, the house behind them
                    Vector3 at = door.transform.position;
                    Vector3 best = Vector3.zero;
                    float bestRun = 0f;
                    for (int k = 0; k < 24; k++)
                    {
                        Vector3 way = Quaternion.AngleAxis(k * 15f, Vector3.up) * Vector3.forward;
                        float run = 0f;
                        for (float d = 1f; d <= 12f; d += 1f)
                        {
                            Vector3 p = at + way * d;
                            bool blocked = Physics.Raycast(at + Vector3.up * 1.2f, way, d, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore);
                            bool ground = Physics.Raycast(p + Vector3.up * 2f, Vector3.down, out RaycastHit g, 4f, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore) &&
                                          Mathf.Abs(g.point.y - at.y) < 1.2f;
                            if (blocked || !ground)
                                break;
                            run = d;
                        }
                        if (run > bestRun)
                        {
                            bestRun = run;
                            best = way;
                        }
                    }
                    if (bestRun >= 2f)
                    {
                        forward = best;
                        basePosition = at + best * Mathf.Min(3f, bestRun * 0.4f);
                        if (Physics.Raycast(basePosition + Vector3.up * 2f, Vector3.down, out RaycastHit floor, 4f, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore))
                            basePosition.y = floor.point.y;
                    }
                    Log("in front of the door: gate " + door.ID + " -> map " + door.mapNo + " at " + at.ToString("F2") + ", open " + bestRun + " m towards " +
                        best.ToString("F2") + "; group at " + basePosition.ToString("F2"));
                }
                else
                    Log("WARNING no gate to map " + job.Door + ": group at the anchor");
            }
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            _groupAt = basePosition;
            _groupFacing = forward;
            // 0.6.47: the group the last job kept (the same cards in the same outfits, all still there): shown again, nothing loaded
            bool reused = false;
            if (_keptRoot != null)
            {
                bool alive = _keptCharacters.Count == job.Group.Count && _keptCharacters.All(k => k != null);
                if (_keptSignature == GroupSignature(job) && alive)
                {
                    _groupRoot = _keptRoot;
                    _groupRoot.SetActive(true);
                    for (int i = 0; i < job.Group.Count; i++)
                        job.Group[i].Character = _keptCharacters[i];
                    reused = true;
                }
                else
                {
                    Log("group: the kept group not used (" + (alive ? "another group" : "the game removed some of it while the scene changed") + "): loaded anew");
                    DropKeptGroup();
                }
                _keptRoot = null;
                _keptCharacters.Clear();
                _keptSignature = null;
            }
            if (!reused)
            {
                _groupRoot = new GameObject("RtBotGroup");
                DontDestroyOnLoad(_groupRoot); // kept when the map loads again for another time of day
            }
            // 0.6.46: side by side (loadasync=1): each member's ChaControl.LoadAsync, the game's own asynchronous load, started at
            // once; one after another with Load (the default). The time each took is logged
            float loadFrom = Time.realtimeSinceStartup;
            var syncMs = new List<string>();
            for (int i = 0; i < job.Group.Count; i++)
            {
                Member m = job.Group[i];
                ChaControl c = m.Character;
                if (!reused)
                {
                    c = Manager.Character.CreateFemale(_groupRoot, 90 + i, LoadCard(m.Card), true);
                    c.ChangeCoordinateType((ChaFileDefine.CoordinateType)Mathf.Max(m.Outfit, 0), true);
                    if (job.LoadAsync)
                        StartCoroutine(c.LoadAsync(false, true));
                    else
                    {
                        float one = Time.realtimeSinceStartup;
                        c.Load(false);
                        syncMs.Add(((Time.realtimeSinceStartup - one) * 1000f).ToString("0"));
                    }
                }
                m.Character = c;
                Vector3 at = basePosition + right * ((i - (job.Group.Count - 1) * 0.5f) * 0.8f);
                if (Physics.Raycast(at + Vector3.up * 1.5f, Vector3.down, out RaycastHit hit, 4f, ~(1 << CharacterLayer), QueryTriggerInteraction.Ignore))
                    at.y = hit.point.y;
                m.Position = at;
                m.Rotation = Quaternion.LookRotation(forward, Vector3.up);
                c.transform.SetPositionAndRotation(m.Position, m.Rotation);
            }
            float loadWait = Time.realtimeSinceStartup;
            foreach (Member m in job.Group)
                while (!m.Character.loadEnd)
                {
                    if (Time.realtimeSinceStartup - loadWait > 120f)
                        throw new Exception("the group did not finish loading in 120 s");
                    yield return null;
                }
            if (reused)
                Log("group: the " + job.Group.Count + " members the last job kept, shown again (nothing loaded)");
            else
                Log("group: " + job.Group.Count + " members loaded in " + (Time.realtimeSinceStartup - loadFrom).ToString("0.00") + " s " +
                    (job.LoadAsync ? "side by side (LoadAsync)" : "one after another (Load: " + string.Join(" / ", syncMs.ToArray()) + " ms)"));
            yield return new WaitForSecondsRealtime(1f);
            foreach (Member m in job.Group)
            {
                ChaControl c = m.Character;
                c.transform.SetPositionAndRotation(m.Position, m.Rotation);
                LogOutfits("group", c);
                Dress(c, m.Outfit, !reused && (job.Redress || !LoadedIn(c, m.Outfit)));
                StandPose(c);
            }
        }

        private IEnumerator Shots(Job job, Camera camera, ChaControl heroine)
        {
            _eyeCutEach = job.EyeCut; // 2026-12-14 (BotSettle.SettleBeforeShot)
            // 2026-11-12: the ray tracing Ready first (the bridge starts on a thread of its own: BotWatchdog.cs)
            IEnumerator rays = WaitRayTracingReady("shots " + job.Name);
            while (rays.MoveNext())
                yield return rays.Current;
            // 2026-11-11 (docs/release/性能优化方案.md, M1's baseline): every frame's time where the camera stands, before the
            // pictures; here so the main game's jobs, Free H's and the scripts' shots all take it
            if (job.FrameTimes > 0f)
            {
                IEnumerator frames = FrameTimesRun(job);
                while (frames.MoveNext())
                    yield return frames.Current;
            }
            if (job.ScriptProfile > 0f)
            {
                IEnumerator scripts = ScriptProfileRun(job);
                while (scripts.MoveNext())
                    yield return scripts.Current;
            }
            // 0.6.40: the settled eye held for all of this job's shots (released after them, below the two calls)
            if (job.HoldEye)
            {
                // 0.6.41: first the eye at rest: the camera's exposure read once a second from here on, held once it moved less
                // than 0.03 stop over two seconds running (at most 30 s). Measured here, from the start: a flag the bridge kept
                // from the scene before (a night bedroom) let the hotel lobby be held at the night's exposure after a second
                float waitFrom = Time.realtimeSinceStartup, readAt = waitFrom;
                float lastExposure = Shader.GetGlobalFloat("_KKSU_CameraExposure");
                int stillSeconds = 0;
                while (Time.realtimeSinceStartup - waitFrom < 30f && stillSeconds < 2)
                {
                    yield return null;
                    if (Time.realtimeSinceStartup - readAt < 1f)
                        continue;
                    float now = Shader.GetGlobalFloat("_KKSU_CameraExposure");
                    bool still = now > 0f && lastExposure > 0f && Mathf.Abs(Mathf.Log(now / lastExposure, 2f)) < 0.03f;
                    stillSeconds = still ? stillSeconds + 1 : 0;
                    lastExposure = now;
                    readAt = Time.realtimeSinceStartup;
                }
                _holdEye = true;
                Log("eye held after " + (Time.realtimeSinceStartup - waitFrom).ToString("0.0") + " s" + (stillSeconds < 2 ? " (still moving)" : "") +
                    ": camera exposure " + Shader.GetGlobalFloat("_KKSU_CameraExposure").ToString("0.0000"));
            }
            // 0.5.8: the bridge's room dump (textures + materials report) once the scene has settled
            if (job.DumpRoom)
            {
                Shader.SetGlobalFloat("_KKSU_DumpRoom", 1f);
                Log("room dump requested (bridge: BepInEx\\KKS_RTBridge_dump)");
                yield return new WaitForSecondsRealtime(2f);
            }
            IEnumerator body = ShotsBody(job, camera, heroine);
            while (body.MoveNext())
                yield return body.Current;
            // 0.5.8: views set in the job: name:x,y,z>tx,ty,tz (world positions), one shot each
            foreach (string view in job.Views.Split('|').Select(v => v.Trim()).Where(v => v.Length > 0))
            {
                string[] parts = view.Split(':');
                string[] ends = parts.Length > 1 ? parts[1].Split('>') : new string[0];
                if (ends.Length != 2)
                {
                    Log("view '" + view + "' not understood (name:x,y,z>tx,ty,tz)");
                    continue;
                }
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                float[] a = ends[0].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray();
                float[] b = ends[1].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray();
                Vector3 from = new Vector3(a[0], a[1], a[2]), to = new Vector3(b[0], b[1], b[2]);
                FreeCamera(camera);
                camera.fieldOfView = 45f;
                FocusOn(camera, to);
                Place(camera, from, to);
                string label = ShotPrefix + "view_" + parts[0].Trim();
                bool burstHere = job.Burst.Length > 0 && label.EndsWith(job.Burst, StringComparison.Ordinal);
                if (burstHere)
                {
                    IEnumerator burst = Burst(job, camera, label);
                    while (burst.MoveNext())
                        yield return burst.Current;
                }
                else
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                CheckPlaced(camera, label);
                IEnumerator shot;
                if (!(burstHere && job.BurstOnly))
                {
                    shot = Shoot(job, camera, label);
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
                // 0.6.30: a sweep from each set view too (the lighthouse's sea at night from where the survey saw it)
                if (job.Sweep.Length > 0)
                {
                    shot = SweepShots(job, camera, label);
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
            }
            // 0.6.45: in the main game (mode=action) the body views are of the group's first member, standing
            if (heroine == null && job.Group.Count > 0)
                heroine = job.Group[0].Character;
            // skin line: close views of the body at bones
            if (job.BodyViews.Length > 0 && heroine != null)
            {
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                Transform[] all = heroine.GetComponentsInChildren<Transform>(true);
                Vector3 bodyFront = Vector3.ProjectOnPlane(heroine.transform.forward, Vector3.up).normalized;
                foreach (string v in job.BodyViews.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    string[] p = v.Split('@');
                    Transform bone = all.FirstOrDefault(x => x.name == p[0].Trim());
                    if (bone == null)
                    {
                        // the bones whose names share the asked one's stem, to pick the right one next time
                        string stem = p[0].Trim().Length > 6 ? p[0].Trim().Substring(0, 6) : p[0].Trim();
                        Log("bodyview '" + v + "': no bone " + p[0] + "; like it: " +
                            string.Join(", ", all.Select(x => x.name).Where(x => x.StartsWith(stem, StringComparison.Ordinal)).Distinct().Take(40).ToArray()));
                        continue;
                    }
                    // 0.7.0: dist "fit<fraction>": the bone's region of the body (its vertices, posed this frame) filling that share
                    // of the picture's height, whatever the card's proportions (a fixed distance missed on another card)
                    float fit = p.Length > 1 && p[1].Trim().StartsWith("fit", StringComparison.OrdinalIgnoreCase)
                        ? (p[1].Trim().Length > 3 ? float.Parse(p[1].Trim().Substring(3), culture) : 0.5f) : 0f;
                    float dist = fit > 0f ? 0.4f : p.Length > 1 ? float.Parse(p[1], culture) : 0.4f;
                    float yaw = p.Length > 2 ? float.Parse(p[2], culture) : 0f;
                    float pitch = p.Length > 3 ? float.Parse(p[3], culture) : 20f;
                    // 0.6.54: the bone where the frame leaves it - after the animation, IK and the breasts' dynamic bones. Read
                    // mid-frame (in the coroutine, as before) an H scene's bones are the pose before the animation: a kneeling
                    // heroine's chest at a standing height (houshi 15: the camera aimed 1.22 m high and saw her hair, from either
                    // side), a large breast's nipple bone where it hangs before it sags (庄方宜: the nipple out of the frame)
                    Vector3 midFrame = bone.position;
                    yield return new WaitForEndOfFrame();
                    Vector3 target = bone.position;
                    Transform chest = all.FirstOrDefault(x => x.name == "cf_j_spine03");
                    Vector3 chestFront = chest != null ? Vector3.ProjectOnPlane(chest.forward, Vector3.up) : Vector3.zero;
                    Log("bodyview '" + v + "': " + bone.name + " at " + target.ToString("F3") + " (mid-frame " + midFrame.ToString("F3") + ", " +
                        (target - midFrame).magnitude.ToString("0.000") + " m off); the chest faces " +
                        (chestFront.sqrMagnitude > 0.01f ? Vector3.SignedAngle(bodyFront, chestFront.normalized, Vector3.up).ToString("0") + " deg from her root's front" : "up or down"));
                    if (fit > 0f)
                    {
                        if (RegionOf(heroine, bone, out Vector3 centre, out float radius, out Vector3[] samples))
                        {
                            target = centre;
                            dist = radius / Mathf.Sin(Mathf.Clamp(fit, 0.05f, 1f) * 15f * Mathf.Deg2Rad); // the 30-degree view below
                            Log("bodyview '" + v + "': " + bone.name + "'s region at " + centre.ToString("F3") + ", radius " + radius.ToString("0.000") +
                                " m: " + dist.ToString("0.00") + " m away for " + fit.ToString("0.##") + " of the height");
                            // 0.7.0: an angle where the region is not hidden (by her own raised leg, the male, their clothes)
                            ChooseUnblocked(target, dist, bodyFront, samples, ref yaw, ref pitch, "bodyview '" + v + "'");
                        }
                        else
                            Log("bodyview '" + v + "': no body vertices on " + bone.name + " or under it: " + dist.ToString("0.00") + " m from the bone");
                    }
                    Vector3 from = ViewFrom(target, dist, bodyFront, yaw, pitch);
                    FreeCamera(camera);
                    camera.fieldOfView = 30f;
                    FocusOn(camera, target);
                    Place(camera, from, target);
                    string label = ShotPrefix + "body_" + p[0].Trim() + (p.Length > 2 ? "_" + p[2].Trim() : "");
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    IEnumerator bodyShot = Shoot(job, camera, label);
                    while (bodyShot.MoveNext())
                        yield return bodyShot.Current;
                    if (job.Sweep.Length > 0)
                    {
                        bodyShot = SweepShots(job, camera, label);
                        while (bodyShot.MoveNext())
                            yield return bodyShot.Current;
                    }
                }
            }
            // skin line (2026-11-03): views the user recorded in the game (the panel's 记录当前画面), in the heroine's root's space: a
            // different H point still frames her as the user saw her
            if (job.CameraViews.Length > 0 && heroine != null)
            {
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                Transform root = heroine.transform;
                foreach (string v in job.CameraViews.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    string[] p = v.Split('@');
                    float[] at = p.Length > 1 ? p[1].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray() : new float[0];
                    float[] turn = p.Length > 2 ? p[2].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray() : new float[0];
                    if (at.Length != 3 || turn.Length != 4)
                    {
                        Log("cameraview '" + v + "': wants <label>@<x,y,z>@<qx,qy,qz,qw>@<fov>[@<focus m>]");
                        continue;
                    }
                    float fov = p.Length > 3 ? float.Parse(p[3], culture) : 30f;
                    float focus = p.Length > 4 ? float.Parse(p[4], culture) : 0.7f;
                    Vector3 from = root.TransformPoint(new Vector3(at[0], at[1], at[2]));
                    Quaternion rotation = root.rotation * new Quaternion(turn[0], turn[1], turn[2], turn[3]);
                    Vector3 target = from + rotation * Vector3.forward * Mathf.Max(focus, 0.05f);
                    FreeCamera(camera);
                    camera.fieldOfView = fov;
                    FocusOn(camera, target);
                    Place(camera, from, target);
                    camera.transform.rotation = rotation; // its own roll too, not LookAt's
                    _pinRotation = rotation;
                    string label = ShotPrefix + "cam_" + p[0].Trim();
                    Log("cameraview " + p[0].Trim() + ": camera at " + from.ToString("F3") + " looking " + (rotation * Vector3.forward).ToString("F2") +
                        ", fov " + fov.ToString("0.#") + " (recorded relative to " + heroine.name + "'s root at " + root.position.ToString("F3") + ")");
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    IEnumerator camShot = Shoot(job, camera, label);
                    while (camShot.MoveNext())
                        yield return camShot.Current;
                    if (job.Sweep.Length > 0)
                    {
                        camShot = SweepShots(job, camera, label);
                        while (camShot.MoveNext())
                            yield return camShot.Current;
                    }
                }
            }
            // 0.6.41: close views of the face
            ChaControl faceOf = heroine != null ? heroine : job.Group.Count > 0 ? job.Group[0].Character : null;
            if (job.FaceViews.Length > 0 && faceOf != null && faceOf.objHeadBone != null)
            {
                int eyeCount = FaceFrame(faceOf, out Vector3 eyes, out Vector3 front);
                Log("face of " + NameOf(faceOf.chaFile) + ": eyes " + (eyeCount > 0 ? eyeCount + " found" : "not found (head + 8 cm)") + " at " +
                    eyes.ToString("F3") + ", looking " + front.ToString("F2"));
                foreach (string v in job.FaceViews.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    float yaw = v == "left" ? 70f : v == "right" ? -70f : v == "back3l" ? 150f : v == "back3r" ? -150f : 0f;
                    Vector3 from = eyes + Quaternion.AngleAxis(yaw, Vector3.up) * front * job.FaceDist + Vector3.up * 0.02f;
                    FreeCamera(camera);
                    camera.fieldOfView = 25f;
                    FocusOn(camera, eyes);
                    Place(camera, from, eyes);
                    string label = ShotPrefix + "face_" + v;
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    IEnumerator faceShot = Shoot(job, camera, label);
                    while (faceShot.MoveNext())
                        yield return faceShot.Current;
                    if (job.Sweep.Length > 0)
                    {
                        faceShot = SweepShots(job, camera, label);
                        while (faceShot.MoveNext())
                            yield return faceShot.Current;
                    }
                }
            }
        }

        // where a character's face is and looks (level): from the head bone to the eyes - the two eye transforms the game turns
        // every frame (its EyeLookCalc's: every character has them, a mod's head too). 0.7.0: the face mesh's middle before,
        // behind the head bone on 庄方宜 ("front" was her back); the eyeballs' renderers' bounds lay at the hips (skinned, not
        // kept up). Then the face mesh, the body's forward. Returns how many eyes were found (0: the eyes guessed 8 cm over the
        // head bone). Read at a frame's end (the bones as drawn)
        internal static int FaceFrame(ChaControl c, out Vector3 eyes, out Vector3 front)
        {
            Vector3 head = c.objHeadBone != null ? c.objHeadBone.transform.position : c.transform.position + Vector3.up * 1.4f;
            eyes = Vector3.zero;
            int eyeCount = 0;
            EyeObject[] eyeObjects = c.eyeLookCtrl != null && c.eyeLookCtrl.eyeLookScript != null ? c.eyeLookCtrl.eyeLookScript.eyeObjs : null;
            if (eyeObjects != null)
                foreach (EyeObject eye in eyeObjects)
                    if (eye != null && eye.eyeTransform != null)
                    {
                        eyes += eye.eyeTransform.position;
                        eyeCount++;
                    }
            front = Vector3.zero;
            if (eyeCount > 0)
            {
                eyes /= eyeCount;
                front = Vector3.ProjectOnPlane(eyes - head, Vector3.up);
            }
            if (front.magnitude <= 0.02f && c.rendFace != null)
                front = Vector3.ProjectOnPlane(c.rendFace.bounds.center - head, Vector3.up);
            front = front.magnitude > 0.02f ? front.normalized : Vector3.ProjectOnPlane(c.transform.forward, Vector3.up).normalized;
            if (eyeCount == 0)
                eyes = head + Vector3.up * 0.08f + front * 0.05f;
            return eyeCount;
        }

        // 0.6.18 (0.6.29 its own method): the view again at each value of a bridge setting (sweep=Section|Key|v1|v2...),
        // the setting put back after; several settings at once: Section|Key|v1|v2 ; Section|Key|v1|v2 (each swept in turn)
        private IEnumerator SweepShots(Job job, Camera camera, string label)
        {
            // each setting's tag: its first six letters, or all of them (up to 24) where two settings swept here share the six
            // (skin_nipple: "Nipple relief" and "Nipple painted light off" both wrote _swNipple..., the second over the first)
            string Letters(string k, int n) => new string(k.Where(char.IsLetterOrDigit).Take(n).ToArray());
            var swept = job.Sweep.Split(';').Select(x => x.Split('|')).Where(x => x.Length > 1).Select(x => x[1].Trim()).ToList();
            foreach (string one in job.Sweep.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                string[] sweep = one.Split('|').Select(x => x.Trim()).ToArray();
                // skin line (0.6.52): sweep=Chara|Nipple type|all (or ids): every nipple type the game lists, mods' too, on the
                // women in turn, each type's overlay saved beside the shots - many types to judge the nipple relief by
                if (sweep.Length >= 3 && sweep[0] == "Chara" && sweep[1] == "Nipple type")
                {
                    IEnumerator types = NippleTypeShots(job, camera, label, sweep.Skip(2).ToArray());
                    while (types.MoveNext())
                        yield return types.Current;
                    continue;
                }
                // skin line (0.6.56): sweep=Chara|Underhair type|all (or ids / names): the pubic hair types the same way, each
                // type's overlay (_overtex2) saved, and once the body mesh's pubic area (the volumetric pubic hair's data)
                if (sweep.Length >= 3 && sweep[0] == "Chara" && sweep[1] == "Underhair type")
                {
                    IEnumerator types = UnderhairTypeShots(job, camera, label, sweep.Skip(2).ToArray());
                    while (types.MoveNext())
                        yield return types.Current;
                    continue;
                }
                // 2026-12-13 (a slider that does nothing may be the panel's connection): sweep=Panel|<label>|v1|v2: through
                // the players' settings panel as a hand on the control - found by its label among what the style in force
                // shows, the slider's range and step applied; a control not shown, greyed or text only is logged and left
                bool viaPanel = sweep.Length >= 3 && sweep[0] == "Panel";
                object panel = null;
                ConfigEntryBase key = !viaPanel && sweep.Length >= 3 ? BridgeConfig(sweep[0], sweep[1]) : null;
                if (viaPanel)
                {
                    panel = PlayersPanel(out MonoBehaviour unused);
                    var rows = (List<Dictionary<string, object>>)panel.GetType().GetMethod("Listing", Any).Invoke(panel, null);
                    Dictionary<string, object> row = rows.FirstOrDefault(r => (string)r["label"] == sweep[1] && (bool)r["shown"]);
                    key = row != null ? BridgeConfig((string)row["section"], (string)row["key"]) : null;
                    if (key == null)
                    {
                        Log(label + ": sweep: PANEL NOT SHOWN: no control '" + sweep[1] + "' in the style in force");
                        continue;
                    }
                    Log(label + ": sweep: panel control '" + sweep[1] + "' writes [" + key.Definition.Section + "] " + key.Definition.Key);
                }
                if (key == null)
                {
                    Log(label + ": sweep: the bridge setting '" + one + "' not found");
                    continue;
                }
                string sweptName = viaPanel ? "P" + key.Definition.Section.Replace(" ", "") + key.Definition.Key : sweep[1];
                object before = key.BoxedValue;
                for (int s = 2; s < sweep.Length; s++)
                {
                    // skin line: before a series, steady frames: the frame after a 4K shot (about 2 s on the wall) moves game time
                    // on by Unity's longest step, 0.33 s, at once; a liquid started then ran its first third of a second in that
                    // one step and the series' first frame came at 0.33 s (2026-11-03). The picture's accumulation settles too
                    if (job.SweepBurst)
                    {
                        float steadyAt = Time.realtimeSinceStartup + 1f;
                        while (Time.realtimeSinceStartup < steadyAt || Time.deltaTime > 0.1f)
                            yield return null;
                    }
                    try
                    {
                        if (viaPanel)
                            panel.GetType().GetMethod("SetAsPanel", Any).Invoke(panel, new object[] { sweep[1], sweep[s] });
                        else
                            key.BoxedValue = TomlTypeConverter.ConvertToValue(sweep[s], key.SettingType);
                    }
                    catch (TargetInvocationException e) { Log(label + ": sweep: PANEL REFUSED '" + sweep[1] + "' = " + sweep[s] + ": " + (e.InnerException?.Message ?? e.Message)); continue; }
                    catch (Exception e) { Log(label + ": sweep: '" + sweep[s] + "' is no value of " + sweep[1] + ": " + e.Message); continue; }
                    Log(label + ": sweep: " + sweep[1] + " = " + sweep[s] + (viaPanel ? " (the panel wrote " + key.GetSerializedValue() + ")" : ""));
                    bool shared = viaPanel || swept.Count(k => Letters(k, 6) == Letters(sweep[1], 6)) > 1;
                    string tag = label + "_sw" + Letters(sweptName, shared ? 40 : 6) + sweep[s];
                    IEnumerator shot;
                    // skin line: sweepburst=1: the series starts the moment the value is set (what it starts is the subject)
                    if (job.SweepBurst)
                    {
                        shot = Burst(job, camera, tag);
                        while (shot.MoveNext())
                            yield return shot.Current;
                        if (job.BurstOnly)
                            continue;
                    }
                    else
                        yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
                    LogChart(camera, tag);
                    shot = Shoot(job, camera, tag);
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
                key.BoxedValue = before;
                yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
            }
        }

        // skin line (0.6.52): the nipple types (ChaListDefine mt_nip: the game's and the mods') one after another on every woman in
        // the scene (fileBody.nipId + ChangeSettingNip, as the maker sets it), a shot each (label_nip<id>), the type's overlay as the
        // body material holds it saved once a run (nipple_<id>_<texture>.png, sRGB as dumped by the bridge), her own type put back
        private readonly HashSet<int> _nippleSaved = new HashSet<int>();

        private IEnumerator NippleTypeShots(Job job, Camera camera, string label, string[] values)
        {
            List<int> ids = new List<int>();
            Dictionary<int, ListInfoBase> all = null;
            try
            {
                all = Manager.Character.chaListCtrl.GetCategoryInfo(ChaListDefine.CategoryNo.mt_nip);
                if (values.Length == 1 && values[0] == "all")
                    ids = all.Keys.OrderBy(i => i).ToList();
                else
                    foreach (string v in values)
                    {
                        // 0.6.53: a mod's id is Sideloader's, given out anew each start (they moved between two runs): by the
                        // type's name where the number is none of them
                        if (int.TryParse(v, out int id) && all.ContainsKey(id))
                            ids.Add(id);
                        else
                        {
                            int byName = all.Where(kv => kv.Value != null && string.Equals((kv.Value.Name ?? "").Trim(), v, StringComparison.OrdinalIgnoreCase))
                                            .Select(kv => kv.Key).DefaultIfEmpty(int.MinValue).First();
                            if (byName != int.MinValue)
                                ids.Add(byName);
                            else
                                Log(label + ": nipple types: no type '" + v + "'");
                        }
                    }
                Log(label + ": nipple types: " + all.Count + " listed, " + ids.Count + " to shoot: " +
                    string.Join(", ", ids.Select(i => i + " " + all[i].Name).ToArray()));
            }
            catch (Exception e)
            {
                Log(label + ": nipple types: the list failed: " + e.Message);
                yield break;
            }
            ChaControl[] women = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.fileBody != null).ToArray();
            Dictionary<ChaControl, int> own = women.ToDictionary(c => c, c => c.fileBody.nipId);
            foreach (int id in ids)
            {
                foreach (ChaControl c in women)
                {
                    try { c.fileBody.nipId = id; c.ChangeSettingNip(); }
                    catch (Exception e) { Log(label + ": nipple type " + id + ": " + e.Message); }
                }
                yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
                if (_nippleSaved.Add(id))
                    SaveNippleOverlay(women.FirstOrDefault(), id, all[id].Name);
                string tag = label + "_nip" + id;
                LogChart(camera, tag);
                IEnumerator shot = Shoot(job, camera, tag);
                while (shot.MoveNext())
                    yield return shot.Current;
            }
            foreach (ChaControl c in women)
            {
                try { c.fileBody.nipId = own[c]; c.ChangeSettingNip(); }
                catch (Exception e) { Log(label + ": nipple type back: " + e.Message); }
            }
            yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
        }

        private void SaveNippleOverlay(ChaControl woman, int id, string name)
        {
            try
            {
                Material m = woman != null && woman.rendBody != null ? woman.rendBody.sharedMaterial : null;
                Texture t = m != null && m.HasProperty("_overtex1") ? m.GetTexture("_overtex1") : null;
                Log("nipple type " + id + " (" + name + "): overlay " + (t != null ? t.name + " " + t.width + "x" + t.height : "none") +
                    (m != null && m.HasProperty("_overcolor1") ? ", _overcolor1 " + m.GetColor("_overcolor1") : "") +
                    (m != null && m.HasProperty("_nipsize") ? ", _nipsize " + m.GetFloat("_nipsize").ToString("0.###") : ""));
                if (t == null)
                    return;
                RenderTexture rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false, false);
                copy.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0);
                copy.Apply(false, false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                string safe = new string(t.name.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
                File.WriteAllBytes(Path.Combine(_outDir, "nipple_" + id + "_" + safe + ".png"), copy.EncodeToPNG());
                Destroy(copy);
            }
            catch (Exception e)
            {
                Log("nipple type " + id + ": the overlay could not be saved: " + e.Message);
            }
        }

        // skin line (0.6.56): the pubic hair types (ChaListDefine mt_underhair: the game's and the mods') one after another on every
        // woman (fileBody.underhairId + ChangeSettingUnderhair, as the maker sets it), a shot each (label_uh<id>); each type's
        // overlay as the body material holds it (_overtex2: the skin shader lays it over the colour at uv2 x the vertex colour's
        // blue, in _overcolor2) saved once a run, and once the body mesh's pubic area (vertices with blue > 0: bind-pose position,
        // normal, uv0, uv2, colour; its triangles), the data the volumetric pubic hair grows from
        private readonly HashSet<int> _underhairSaved = new HashSet<int>();
        private bool _underhairMeshSaved;

        private IEnumerator UnderhairTypeShots(Job job, Camera camera, string label, string[] values)
        {
            List<int> ids = new List<int>();
            Dictionary<int, ListInfoBase> all = null;
            try
            {
                all = Manager.Character.chaListCtrl.GetCategoryInfo(ChaListDefine.CategoryNo.mt_underhair);
                if (values.Length == 1 && values[0] == "all")
                    ids = all.Keys.OrderBy(i => i).ToList();
                else
                    foreach (string v in values)
                    {
                        if (int.TryParse(v, out int id) && all.ContainsKey(id))
                            ids.Add(id);
                        else
                        {
                            int byName = all.Where(kv => kv.Value != null && string.Equals((kv.Value.Name ?? "").Trim(), v, StringComparison.OrdinalIgnoreCase))
                                            .Select(kv => kv.Key).DefaultIfEmpty(int.MinValue).First();
                            if (byName != int.MinValue)
                                ids.Add(byName);
                            else
                                Log(label + ": underhair types: no type '" + v + "'");
                        }
                    }
                Log(label + ": underhair types: " + all.Count + " listed, " + ids.Count + " to shoot: " +
                    string.Join(", ", ids.Select(i => i + " " + all[i].Name).ToArray()));
            }
            catch (Exception e)
            {
                Log(label + ": underhair types: the list failed: " + e.Message);
                yield break;
            }
            ChaControl[] women = FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.fileBody != null).ToArray();
            Dictionary<ChaControl, int> own = women.ToDictionary(c => c, c => c.fileBody.underhairId);
            if (!_underhairMeshSaved)
            {
                _underhairMeshSaved = true;
                SaveUnderhairMesh(women.FirstOrDefault());
            }
            foreach (int id in ids)
            {
                foreach (ChaControl c in women)
                {
                    try { c.fileBody.underhairId = id; c.ChangeSettingUnderhair(); }
                    catch (Exception e) { Log(label + ": underhair type " + id + ": " + e.Message); }
                }
                yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
                if (_underhairSaved.Add(id))
                    SaveUnderhairOverlay(women.FirstOrDefault(), id, all[id].Name);
                string tag = label + "_uh" + id;
                LogChart(camera, tag);
                IEnumerator shot = Shoot(job, camera, tag);
                while (shot.MoveNext())
                    yield return shot.Current;
            }
            foreach (ChaControl c in women)
            {
                try { c.fileBody.underhairId = own[c]; c.ChangeSettingUnderhair(); }
                catch (Exception e) { Log(label + ": underhair type back: " + e.Message); }
            }
            yield return new WaitForSecondsRealtime(Mathf.Max(PerShotNow(job), 2f));
        }

        private void SaveUnderhairOverlay(ChaControl woman, int id, string name)
        {
            try
            {
                Material m = woman != null && woman.rendBody != null ? woman.rendBody.sharedMaterial : null;
                Texture t = m != null && m.HasProperty("_overtex2") ? m.GetTexture("_overtex2") : null;
                Log("underhair type " + id + " (" + name + "): overlay " + (t != null ? t.name + " " + t.width + "x" + t.height : "none") +
                    (m != null && m.HasProperty("_overcolor2") ? ", _overcolor2 " + m.GetColor("_overcolor2") : "") +
                    (m != null && m.HasProperty("_overtex2") ? ", _overtex2_ST " + m.GetTextureScale("_overtex2") + " " + m.GetTextureOffset("_overtex2") : ""));
                if (t == null)
                    return;
                RenderTexture rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false, false);
                copy.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0);
                copy.Apply(false, false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                string safe = new string(t.name.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
                File.WriteAllBytes(Path.Combine(_outDir, "underhair_" + id + "_" + safe + ".png"), copy.EncodeToPNG());
                Destroy(copy);
            }
            catch (Exception e)
            {
                Log("underhair type " + id + ": the overlay could not be saved: " + e.Message);
            }
        }

        // underhair_mesh.txt: "# ..." header lines, then "v i x y z nx ny nz u0 v0 u2 v2 r g b a" for every vertex whose colour's
        // blue is above 0.01 and "t a b c" for every triangle with one of them (mesh space, bind pose)
        private void SaveUnderhairMesh(ChaControl woman)
        {
            try
            {
                var body = woman != null ? woman.rendBody as SkinnedMeshRenderer : null;
                Mesh mesh = body != null ? body.sharedMesh : null;
                if (mesh == null) { Log("underhair mesh: no skinned body mesh"); return; }
                if (!mesh.isReadable) { Log("underhair mesh: " + mesh.name + " is not readable"); return; }
                Vector3[] v = mesh.vertices;
                Vector3[] n = mesh.normals;
                Color[] col = mesh.colors;
                var uv0 = new List<Vector2>();
                var uv2 = new List<Vector2>();
                mesh.GetUVs(0, uv0);
                mesh.GetUVs(2, uv2);
                int[] tris = mesh.triangles;
                if (col.Length != v.Length || uv2.Count != v.Length)
                {
                    Log("underhair mesh: " + mesh.name + ": " + v.Length + " vertices, " + col.Length + " colours, " + uv2.Count + " uv2: not saved");
                    return;
                }
                var keep = new bool[v.Length];
                int kept = 0;
                for (int i = 0; i < v.Length; i++)
                    if (col[i].b > 0.01f) { keep[i] = true; kept++; }
                var sb = new StringBuilder();
                sb.AppendLine("# " + mesh.name + ": " + v.Length + " vertices, " + kept + " with blue > 0.01; bounds " + mesh.bounds +
                              "; renderer lossy scale " + body.transform.lossyScale + ", root bone " + (body.rootBone != null ? body.rootBone.name : "none"));
                Transform hips = body.bones.FirstOrDefault(b => b != null && b.name == "cf_j_hips");
                if (hips != null)
                    sb.AppendLine("# cf_j_hips at " + hips.position + " (world), body at " + body.transform.position + ", lossy " + hips.lossyScale);
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                for (int i = 0; i < v.Length; i++)
                {
                    if (!keep[i])
                        continue;
                    Vector3 nn = i < n.Length ? n[i] : Vector3.zero;
                    Vector2 a = i < uv0.Count ? uv0[i] : Vector2.zero;
                    sb.AppendLine(string.Format(inv, "v {0} {1:R} {2:R} {3:R} {4:0.#####} {5:0.#####} {6:0.#####} {7:0.######} {8:0.######} {9:0.######} {10:0.######} {11:0.###} {12:0.###} {13:0.###} {14:0.###}",
                        i, v[i].x, v[i].y, v[i].z, nn.x, nn.y, nn.z, a.x, a.y, uv2[i].x, uv2[i].y, col[i].r, col[i].g, col[i].b, col[i].a));
                }
                int triangles = 0;
                for (int t = 0; t + 2 < tris.Length; t += 3)
                    if (keep[tris[t]] || keep[tris[t + 1]] || keep[tris[t + 2]])
                    {
                        sb.AppendLine("t " + tris[t] + " " + tris[t + 1] + " " + tris[t + 2]);
                        triangles++;
                    }
                File.WriteAllText(Path.Combine(_outDir, "underhair_mesh.txt"), sb.ToString());
                Log("underhair mesh: " + mesh.name + ": " + kept + " vertices, " + triangles + " triangles saved");
            }
            catch (Exception e)
            {
                Log("underhair mesh: could not be saved: " + e.Message);
            }
        }

        private IEnumerator ShotsBody(Job job, Camera camera, ChaControl heroine)
        {
            foreach (Member m in job.Group)
                if (m.Character != null)
                    m.Character.SetClothesStateAll(0);
            // 2026-11-18 (the standalone line, pershot_check indoor): the clothes put on just now (a room's shoes the game had
            // taken off) are new materials the bridge takes over on its next scan pass; every picture of this run waits for a pass
            // begun after this (BotSettle.cs). The 3 s pershot hid it; with pershot=0 the first picture had the socks in the
            // game's own shader
            MarkMaterials();
            IEnumerator shot;
            // 0.6.7: Free H with chart=1: a chrome ball and a grey ball beside her chest (a ball by 忍冬's bra, to
            // tell a broken reflection from what is there to reflect)
            if (job.Chart && heroine != null && job.Shots != "group")
            {
                PlaceBalls(heroine);
                yield return new WaitForSecondsRealtime(4f);
            }
            if (job.Shots != "group")
            {
                LogChart(camera, "default"); // 0.6.8: before the shot
                shot = Shoot(job, camera, "default");
                while (shot.MoveNext())
                    yield return shot.Current;
                // 0.6.29: shots=default sweeps from its own view (a room's view as the survey saw it)
                if (job.Shots == "default" && job.Sweep.Length > 0)
                {
                    shot = SweepShots(job, camera, "default");
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
            }
            if (job.Shots == "default")
                yield break;
            FreeCamera(camera);
            if (job.Shots == "ring" && heroine != null)
            {
                Vector3 target = heroine.objHeadBone != null ? heroine.objHeadBone.transform.position + Vector3.down * 0.35f : heroine.transform.position + Vector3.up;
                Vector3 offset = camera.transform.position - target;
                // 0.6.6: with groupviews= the views asked for (left / right 70 degrees: the side, back 180; the default shot
                // is the front), else the two back-side views
                var ring = new List<KeyValuePair<string, float>>();
                if (job.GroupViews.Length > 0)
                {
                    foreach (string v in job.GroupViews.Split('|').Select(x => x.Trim()))
                        if (v == "left" || v == "right" || v == "back")
                            ring.Add(new KeyValuePair<string, float>(v, v == "left" ? 70f : v == "right" ? -70f : 180f));
                }
                else
                {
                    ring.Add(new KeyValuePair<string, float>("ringL", 120f));
                    ring.Add(new KeyValuePair<string, float>("ringR", -120f));
                }
                foreach (KeyValuePair<string, float> view in ring)
                {
                    float yaw = view.Value;
                    string label = view.Key;
                    Place(camera, target + Quaternion.AngleAxis(yaw, Vector3.up) * offset, target);
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    LogChart(camera, label); // 0.6.8: before the shot (its debug views and diagnosis move the camera)
                    shot = Shoot(job, camera, label);
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
                ClearChart();
            }
            else if (job.Shots == "group")
            {
                Vector3 centre = Vector3.zero;
                Vector3 forward = Vector3.forward;
                var heads = new List<Vector3>();
                int n = 0;
                foreach (Member m in job.Group)
                    if (m.Character != null)
                    {
                        centre += m.Character.transform.position;
                        forward = m.Character.transform.forward;
                        heads.Add(m.Character.objHeadBone != null ? m.Character.objHeadBone.transform.position : m.Character.transform.position + Vector3.up * 1.5f);
                        n++;
                    }
                centre = centre / Mathf.Max(n, 1) + Vector3.up * 1.0f;
                float width = 0.8f * Mathf.Max(n - 1, 1);
                // 0.6.7: the lighting reference beside the group, given time to join the ray-traced world
                if (job.Chart)
                {
                    _twinSwap = job.TwinSwap;
                    PlaceChart(centre, forward, width);
                    yield return new WaitForSecondsRealtime(4f);
                }
                camera.fieldOfView = 40f;
                FocusOn(camera, centre);
                // wanted views: (label, yaw from the group's front, distance, pitch)
                var wanted = new[]
                {
                    ("front", 0f, 3.2f + width * 0.6f, 8f), ("left", 70f, 3.2f + width * 0.5f, 10f), ("right", -70f, 3.2f + width * 0.5f, 10f),
                    ("back", 180f, 3.2f + width * 0.6f, 12f), ("wide", 20f, 8f + width, 18f), ("wideback", 160f, 8f + width, 22f)
                };
                // 0.6.34: when every view is walled in (the beach's toilet door, the park's corner), the last one is taken anyway
                // from closer in (a picture of the place rather than none)
                int shotViews = 0;
                string lastWanted = wanted[wanted.Length - 1].Item1;
                // 0.6.50: with groupviews= the sweep from the first view asked for (the backlit hair: back), else from the front
                string sweepView = job.GroupViews.Length > 0 ? job.GroupViews.Split('|')[0].Trim() : "front";
                foreach (var view in wanted)
                {
                    if (job.GroupViews.Length > 0 && !job.GroupViews.Split('|').Select(x => x.Trim()).Contains(view.Item1))
                        continue;
                    Vector3? chosen = ChooseView(centre, forward, heads, view.Item2, view.Item3, view.Item4, out string why);
                    string label = ShotPrefix + view.Item1;
                    if (!chosen.HasValue)
                    {
                        if (shotViews > 0 || view.Item1 != lastWanted || job.GroupViews.Length > 0)
                        {
                            Log(label + ": no view without a wall in the way (" + why + "): skipped");
                            continue;
                        }
                        Vector3 way = Quaternion.AngleAxis(view.Item2, Vector3.up) * forward;
                        chosen = centre + way * (view.Item3 * 0.45f) + Vector3.up * 1.5f;
                        Log(label + ": every view walled in (" + why + "): taken anyway from " + chosen.Value.ToString("F2"));
                    }
                    shotViews++;
                    Place(camera, chosen.Value, centre);
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    if (view.Item1 == "front")
                        ProbeView(camera, label);
                    // 0.5.8: the pinned pose (the game moves the transform back between frames)
                    Log(label + ": camera at " + _pinPosition.ToString("F2") + " (" + why + "), looking at " + centre.ToString("F2"));
                    LogChart(camera, label); // 0.6.8: before the shot (its debug views and diagnosis move the camera)
                    shot = Shoot(job, camera, label);
                    while (shot.MoveNext())
                        yield return shot.Current;
                    // 0.6.7: the same front view at other night exposures (the bridge's "Night key (lux)", put back after)
                    if (view.Item1 == "front" && job.NightKeys.Length > 0)
                    {
                        ConfigEntryBase key = BridgeConfig("Unified lighting", "Night key (lux)");
                        if (key == null)
                            Log(label + ": nightkeys: the bridge's Night key setting not found");
                        else
                        {
                            object before = key.BoxedValue;
                            foreach (string v in job.NightKeys.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
                            {
                                if (!float.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float lux))
                                    continue;
                                key.BoxedValue = lux;
                                yield return new WaitForSecondsRealtime(PerShotNow(job));
                                LogChart(camera, label + "_key" + v);
                                shot = Shoot(job, camera, label + "_key" + v);
                                while (shot.MoveNext())
                                    yield return shot.Current;
                            }
                            key.BoxedValue = before;
                        }
                    }
                    // 0.6.18: the same front view at other values of any bridge setting (e.g. the directional indirect light off)
                    if (view.Item1 == sweepView && job.Sweep.Length > 0)
                    {
                        shot = SweepShots(job, camera, label);
                        while (shot.MoveNext())
                            yield return shot.Current;
                    }
                }
                // 0.6.7: the reference only in its own shots (calibration pictures apart, never in the pictures of
                // the look): gone before the portraits
                ClearChart();
                // half-length portraits of the members named (their index in the group): 1.6 m in front of the face
                foreach (string index in job.Portraits.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
                {
                    if (!int.TryParse(index, out int i) || i < 0 || i >= job.Group.Count || job.Group[i].Character == null)
                        continue;
                    ChaControl c = job.Group[i].Character;
                    Vector3 head = c.objHeadBone != null ? c.objHeadBone.transform.position : c.transform.position + Vector3.up * 1.5f;
                    Vector3 look = head + Vector3.down * 0.25f;
                    Vector3 front = Vector3.ProjectOnPlane(c.transform.forward, Vector3.up).normalized;
                    camera.fieldOfView = 32f;
                    FocusOn(camera, look);
                    string label = ShotPrefix + "portrait_" + i;
                    Place(camera, look + front * 1.6f + Vector3.up * 0.15f, look);
                    yield return new WaitForSecondsRealtime(PerShotNow(job));
                    CheckPlaced(camera, label);
                    shot = Shoot(job, camera, label);
                    while (shot.MoveNext())
                        yield return shot.Current;
                }
            }
        }

        // what the camera sees at 8 x 4 points of the picture: the object hit (its collider), its renderer's materials and shaders
        private void ProbeView(Camera camera, string label)
        {
            var sb = new StringBuilder("probe " + label + " (x, y of the picture: object | materials):");
            var seen = new HashSet<string>();
            for (int gy = 0; gy < 4; gy++)
                for (int gx = 0; gx < 8; gx++)
                {
                    float x = (gx + 0.5f) / 8f, y = 1f - (gy + 0.5f) / 4f;
                    Ray ray = camera.ViewportPointToRay(new Vector3(x, y, 0f));
                    if (!Physics.Raycast(ray, out RaycastHit hit, 200f, ~(1 << 5), QueryTriggerInteraction.Ignore))
                        continue;
                    // the collider is often a separate object (…col, no renderer): the smallest renderer round the hit point
                    Renderer r = hit.collider.GetComponent<Renderer>();
                    if (r == null)
                    {
                        float best = float.MaxValue;
                        foreach (Renderer candidate in _probeRenderers ?? (_probeRenderers = FindObjectsOfType<MeshRenderer>()))
                        {
                            if (candidate == null || !candidate.enabled || !candidate.gameObject.activeInHierarchy)
                                continue;
                            Bounds b = candidate.bounds;
                            b.Expand(0.1f);
                            float volume = b.size.x * b.size.y * b.size.z;
                            if (b.Contains(hit.point) && volume < best)
                            {
                                best = volume;
                                r = candidate;
                            }
                        }
                    }
                    string what = hit.collider.name + (r != null ? " | " + string.Join(", ", r.sharedMaterials.Where(m => m != null)
                        .Select(m => m.name + " (" + (m.shader != null ? m.shader.name : "-") + ")").ToArray()) : " | no renderer");
                    if (seen.Add(what))
                        sb.Append("\n    ").Append(x.ToString("0.00")).Append(", ").Append((1f - y).ToString("0.00")).Append(" at ")
                          .Append(hit.distance.ToString("0.0")).Append(" m: ").Append(what);
                }
            Log(sb.ToString());
        }

        // the label's start for the time of day being shot ("" with one)
        private string ShotPrefix = "";
        private const int SightMask = ~((1 << CharacterLayer) | (1 << 5));

        // a camera position round the centre near the wanted one (yaw, distance, pitch tried a little either way) from which
        // most heads are seen through nothing and that is not inside a wall, a roof or a large object
        private Vector3? ChooseView(Vector3 centre, Vector3 forward, List<Vector3> heads, float yaw, float distance, float pitch, out string why)
        {
            Vector3? best = null;
            int bestSeen = -1;
            float bestCost = float.MaxValue;
            int needed = Mathf.Max(1, Mathf.CeilToInt(heads.Count * 0.75f));
            foreach (float dy in new[] { 0f, 15f, -15f, 30f, -30f, 45f, -45f })
                foreach (float dp in new[] { 0f, 15f, 30f })
                    foreach (float scale in new[] { 1f, 0.75f, 0.55f })
                    {
                        Vector3 direction = Quaternion.AngleAxis(yaw + dy, Vector3.up) * forward;
                        float d = distance * scale;
                        Vector3 pos = centre + direction * d + Vector3.up * (d * Mathf.Tan((pitch + dp) * Mathf.Deg2Rad));
                        if (Inside(pos))
                            continue;
                        int seen = heads.Count(h => !SightBlocked(pos, h));
                        if (SightBlocked(pos, centre))
                            seen = Mathf.Min(seen, needed - 1);
                        float cost = Mathf.Abs(dy) + dp * 0.5f + (1f - scale) * 40f;
                        if (seen > bestSeen || (seen == bestSeen && cost < bestCost))
                        {
                            bestSeen = seen;
                            bestCost = cost;
                            best = pos;
                        }
                    }
            why = "sees " + Mathf.Max(bestSeen, 0) + " of " + heads.Count + " heads";
            return bestSeen >= needed ? best : null;
        }

        // 0.6.30: only what is drawn blocks the view: the beach's and the harbour's invisible walls (colliders with no renderer,
        // keeping the player on the paths) stood round the group, and every view near it was "seeing 0 of 2 heads"
        private static bool Drawn(Collider c)
        {
            if (c == null || c.gameObject.layer == CharacterLayer)
                return false;
            if (c is TerrainCollider)
                return true;
            Renderer r = c.GetComponent<Renderer>() ?? c.GetComponentInParent<Renderer>();
            return r != null && r.enabled && r.gameObject.activeInHierarchy;
        }

        private static bool SightBlocked(Vector3 from, Vector3 to)
        {
            Vector3 d = to - from;
            float length = d.magnitude;
            if (length < 1e-3f)
                return false;
            // 0.6.31: every collider again: the maps' invisible boxes stand for their roofs (which have no collider of their own);
            // 0.6.30 let a camera through them under the hotel's roof (a picture of roof tiles)
            return Physics.Linecast(from, to, SightMask, QueryTriggerInteraction.Ignore);
        }

        // inside a collider, or inside the bounds of a large solid map object (a house: roofs often have no collider)
        private bool Inside(Vector3 pos)
        {
            if (Physics.CheckSphere(pos, 0.3f, SightMask, QueryTriggerInteraction.Ignore))
                return true;
            if (_solids == null)
            {
                _solids = new List<Bounds>();
                foreach (MeshRenderer r in FindObjectsOfType<MeshRenderer>())
                {
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r.gameObject.layer == CharacterLayer)
                        continue;
                    Material m = r.sharedMaterial;
                    string shader = m != null && m.shader != null ? m.shader.name : "";
                    Bounds b = r.bounds;
                    // trees and plants are open; flat things (ground, water) have nothing to be inside of
                    if (shader.Contains("SpeedTree") || shader.Contains("Nature") || b.size.y < 2f || b.size.x < 2f || b.size.z < 2f || b.size.x > 60f || b.size.z > 60f)
                        continue;
                    _solids.Add(b);
                }
            }
            foreach (Bounds b in _solids)
                if (b.Contains(pos))
                    return true;
            return false;
        }

        private List<Bounds> _solids;
        private Renderer[] _probeRenderers;
        private GameObject _focus;

        // the camera's depth of field (Unity's standard asset) focused on the group, wherever the camera goes
        private void FocusOn(Camera camera, Vector3 point)
        {
            if (_focus == null)
            {
                _focus = new GameObject("RtBotFocus");
                DontDestroyOnLoad(_focus);
            }
            _focus.transform.position = point;
            var done = new List<string>();
            foreach (MonoBehaviour b in camera.GetComponents<MonoBehaviour>())
            {
                if (b == null || !b.GetType().Name.Contains("DepthOfField"))
                    continue;
                FieldInfo target = b.GetType().GetField("focalTransform", Any);
                if (target != null && target.FieldType == typeof(Transform))
                {
                    target.SetValue(b, _focus.transform);
                    done.Add(b.GetType().FullName + (b.enabled ? "" : " (off)"));
                }
            }
            Log("depth of field focused on the group: " + (done.Count > 0 ? string.Join(", ", done.ToArray()) : "none found"));
            NoDepthOfField(camera);
        }

        // 0.6.2: no depth of field in the renders (they judge the lighting): the camera's image-effect depth of field off, and
        // the depth of field of every post-processing volume (PPv2) off. The main game's volume focuses on the player: the
        // pool's front view, 8.5 m from the group, came out blurred every time
        private readonly HashSet<object> _dofOff = new HashSet<object>();

        private void NoDepthOfField(Camera camera)
        {
            // 2026-11-13: a script that asked for a depth-of-field component itself (camera_effect) wants it: the live test's
            // flicker and blur under super resolution were with the game's own depth of field on, and a bot that turns it
            // off every frame cannot measure that
            if (AllowDepthOfField)
            {
                Log("depth of field left on: a script asked for it (camera_effect)");
                return;
            }
            var off = new List<string>();
            foreach (MonoBehaviour b in camera.GetComponents<MonoBehaviour>())
                if (b != null && b.enabled && b.GetType().Name.Contains("DepthOfField"))
                {
                    b.enabled = false;
                    off.Add(b.GetType().Name);
                }
            foreach (MonoBehaviour v in FindObjectsOfType<MonoBehaviour>())
            {
                if (v == null || v.GetType().FullName != "UnityEngine.Rendering.PostProcessing.PostProcessVolume")
                    continue;
                try
                {
                    object profile = v.GetType().GetField("sharedProfile", Any)?.GetValue(v);
                    PropertyInfo instanced = v.GetType().GetProperty("profile", Any);
                    if (instanced != null)
                        profile = instanced.GetValue(v, null) ?? profile;
                    if (profile == null)
                        continue;
                    var settings = profile.GetType().GetField("settings", Any)?.GetValue(profile) as System.Collections.IList;
                    if (settings == null)
                        continue;
                    foreach (object effect in settings)
                    {
                        if (effect == null || effect.GetType().Name != "DepthOfField" || _dofOff.Contains(effect))
                            continue;
                        effect.GetType().GetField("active", Any)?.SetValue(effect, false);
                        object enabled = effect.GetType().GetField("enabled", Any)?.GetValue(effect);
                        if (enabled != null)
                        {
                            enabled.GetType().GetField("overrideState", Any)?.SetValue(enabled, true);
                            enabled.GetType().GetField("value", Any)?.SetValue(enabled, false);
                        }
                        _dofOff.Add(effect);
                        off.Add("PPv2 DepthOfField on " + v.name);
                    }
                }
                catch (Exception e)
                {
                    Log("depth of field on " + v.name + " not switched off: " + e.Message);
                }
            }
            if (off.Count > 0)
                Log("depth of field off for the renders: " + string.Join(", ", off.ToArray()));
        }

        private Renderer FindWater(Vector3 near)
        {
            string[] words = { "water", "pool", "mizu", "suimen", "プール", "水" };
            Renderer best = null;
            float bestScore = 0f;
            var report = new StringBuilder("water candidates:");
            foreach (Renderer r in FindObjectsOfType<Renderer>())
            {
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r is ParticleSystemRenderer || r.gameObject.layer == CharacterLayer)
                    continue;
                Material material = r.sharedMaterial;
                string names = (r.name + " " + (material != null ? material.name + " " + (material.shader != null ? material.shader.name : "") : "")).ToLowerInvariant();
                if (!words.Any(w => names.Contains(w)))
                    continue;
                Bounds b = r.bounds;
                float area = b.size.x * b.size.z;
                // the sea around the island (kilometres) and puddles left out; water at the anchor's height and a water
                // shader preferred over a pool's tiles
                if (b.size.y > 3f || area < 4f || area > 5000f)
                    continue;
                float distance = Vector3.Distance(new Vector3(b.center.x, near.y, b.center.z), near);
                float height = Mathf.Abs(b.max.y - near.y);
                bool waterShader = material != null && material.shader != null && material.shader.name.ToLowerInvariant().Contains("water");
                float score = area / (1f + distance * 0.05f) / (1f + height) * (waterShader ? 4f : 1f);
                report.Append("\n    ").Append(r.name).Append(" | ").Append(material != null ? material.name : "-").Append(" | ")
                    .Append(material != null && material.shader != null ? material.shader.name : "-").Append(" | queue ")
                    .Append(material != null ? material.renderQueue : -1).Append(" | size ").Append(b.size.ToString("F1")).Append(" at ")
                    .Append(b.center.ToString("F1")).Append(" | score ").Append(score.ToString("F0"));
                if (score > bestScore)
                {
                    bestScore = score;
                    best = r;
                }
            }
            Log(report.ToString());
            return best;
        }

        // the main camera's image after its image effects (no UI, no IMGUI); its rows checked against a screen capture of the
        // same frame (the grab comes out upside down), saved as PNG
        // 0.5.5: after the shot named by debugshot= (its label's end, e.g. "wide"), the room's debug views from the same
        // place: the indirect light alone, the occlusion, the first light's visibility (RoomStandard, bridge 0.9.12+)
        // 0.6.39: a member sliding sideways across the picture (along the camera's right) while it is taken: the smear the
        // light's histories leave behind a moving character (on it and round it), which a still picture never shows
        private bool _sliding;

        private IEnumerator KeepSliding(Transform who, Vector3 velocity)
        {
            while (_sliding && who != null)
            {
                who.position += velocity * Time.deltaTime;
                yield return null;
            }
        }

        private IEnumerator Shoot(Job job, Camera camera, string label)
        {
            Transform slider = null;
            Vector3 slideFrom = Vector3.zero;
            if (job.Slide.Length > 0)
            {
                string[] p = job.Slide.Split('|');
                var culture = System.Globalization.CultureInfo.InvariantCulture;
                int who = p.Length > 0 ? int.Parse(p[0].Trim(), culture) : 0;
                float speed = p.Length > 1 ? float.Parse(p[1].Trim(), culture) : 0.5f;
                float seconds = p.Length > 2 ? float.Parse(p[2].Trim(), culture) : 2f;
                ChaControl c = who >= 0 && who < job.Group.Count ? job.Group[who].Character : null;
                if (c != null)
                {
                    slider = c.transform;
                    slideFrom = slider.position;
                    Vector3 right = Vector3.ProjectOnPlane(camera.transform.right, Vector3.up).normalized;
                    _sliding = true;
                    StartCoroutine(KeepSliding(slider, right * speed));
                    Log(label + ": member " + who + " sliding " + speed.ToString("0.00") + " m/s for " + seconds.ToString("0.0") + " s before the shot");
                    yield return new WaitForSecondsRealtime(seconds);
                }
                else
                    Log("slide: no member " + who);
            }
            // 2026-11-13: after the seconds, the frames and the eye too (BotSettle.cs)
            IEnumerator settle = SettleBeforeShot(label);
            while (settle.MoveNext())
                yield return settle.Current;
            IEnumerator once = ShootOnce(job, camera, label);
            while (once.MoveNext())
                yield return once.Current;
            if (slider != null)
            {
                _sliding = false;
                yield return null;
                slider.position = slideFrom;
                yield return new WaitForSecondsRealtime(2f);
            }
            if (job.DebugShot.Length == 0 || (job.DebugShot != "*" && !label.EndsWith(job.DebugShot, StringComparison.Ordinal)))
                yield break;
            // 0.6.4: 4 what surfaces mirror, 5 what they are (characters: red metal, green sheen, blue class; the room: red
            // metallic, green smoothness)
            // 0.6.5: 7 what the reflection pass's primary rays met (red smoothness, green the room, blue off the depth, magenta
            // nothing)
            // 8 what a mirror ray brings back (magenta: not finite), 9 what it met (red albedo, green the lights there, blue
            // the light around)
            string[] names = { "", "dbg_indirect", "dbg_occlusion", "dbg_light0", "dbg_reflection", "dbg_material", "dbg_reflraw", "dbg_reflhit",
                               "dbg_mirror", "dbg_mirrorhit", "dbg_reflgate", "dbg_mirrorpath", "dbg_reflnofilter", "dbg_normal", "dbg_albedo", "dbg_drawn", "dbg_dirgi", "dbg_vis123", "dbg_many", "dbg_manyspec", "dbg_surface", "dbg_hairway" };
            var only = new HashSet<int>();
            foreach (string part in job.DebugViews.Split(','))
                if (int.TryParse(part.Trim(), out int view) && view >= 1 && view <= 21)
                    only.Add(view);
            // 0.6.48: 19 the room's highlight of lights 4 - 15 and the glows; 0.6.49: 20 the characters' drawn highlight strength, smoothness, class
            for (int v = 1; v <= 21; v++) // 0.6.42: 18 lights 4 - 15 and the glows as the surface takes them; 0.6.19: 17 the visibility of lights 1 - 3; 0.6.18: 16 the directional indirect light's factor (grey = 1); 0.6.8: 13 the hits' normals (magenta: none); 0.6.14: 14 diffuse colour, 15 drawn shadow / lines / occlusion
            {
                if (only.Count > 0 && !only.Contains(v))
                    continue;
                Shader.SetGlobalVector("_KKSU_RoomDebug", new Vector4(v, 0f, 0f, 0f));
                yield return new WaitForSecondsRealtime(1f);
                once = ShootOnce(job, camera, label + "_" + names[v]);
                while (once.MoveNext())
                    yield return once.Current;
            }
            Shader.SetGlobalVector("_KKSU_RoomDebug", Vector4.zero);
            // 0.5.6: the normal picture once more from the same place (rules out the first one being taken too early)
            yield return new WaitForSecondsRealtime(1.5f);
            once = ShootOnce(job, camera, label + "_again");
            while (once.MoveNext())
                yield return once.Current;
            if (job.Panel)
            {
                IEnumerator panel = ShootPanel(job, label);
                while (panel.MoveNext())
                    yield return panel.Current;
            }
            // and the image effects one by one from here (free H and the main game alike)
            if (job.Diagnose)
            {
                IEnumerator diagnose = DiagnoseEffects(job, camera);
                while (diagnose.MoveNext())
                    yield return diagnose.Current;
            }
        }

        // 0.5.9: a burst of small pictures (960 x 540) from now on: 0, 0.1 ... 10 s, to see what the picture does right after a
        // camera cut or a scene load (black, noisy, how fast the light settles), with the bridge's meter and GPU time for each
        private static readonly float[] BurstTimes = { 0f, 0.1f, 0.2f, 0.3f, 0.5f, 0.75f, 1f, 1.5f, 2f, 3f, 4f, 5f, 6f, 8f, 10f };

        // skin line: the job's own moments (bursttimes=) and size (burstsize=); the moments in game time, the clock the liquid
        // simulation runs on (a frame that took longer on the wall moved it on by Time.deltaTime only). The frames stay on the
        // GPU until the series ends: reading one back and writing its PNG held the main thread 20-200 ms, and a 0.1 s series
        // came out uneven. Each frame's game time, wall time and frame number in the log
        private IEnumerator Burst(Job job, Camera camera, string label)
        {
            int w = Mathf.Clamp(job.BurstWidth, 64, 3840), h = Mathf.Clamp(job.BurstHeight, 36, 2160);
            float[] times = job.BurstTimes ?? BurstTimes;
            int most = Math.Max(160, Math.Min(job.BurstMost, (int)(3.0e9 / (w * h * 4.0)))); // 1920x1080 frames: 8 MB each on the GPU
            if (times.Length > most)
            {
                Log("burst " + label + ": " + times.Length + " moments, only the first " + most + " taken");
                times = times.Take(most).ToArray();
            }
            var small = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            small.Create();
            int fullId = Shader.PropertyToID("_RtBotBurstFull");
            var grab = new CommandBuffer { name = "RtBot burst" };
            // full size first, then shrunk (a blit straight into a small target takes only a corner)
            grab.GetTemporaryRT(fullId, -1, -1, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            grab.Blit(BuiltinRenderTextureType.CurrentActive, fullId);
            grab.Blit(fullId, small);
            grab.ReleaseTemporaryRT(fullId);
            camera.AddCommandBuffer(CameraEvent.AfterImageEffects, grab);
            var frames = new List<RenderTexture>();
            var gameAt = new List<float>();
            var wallAt = new List<float>();
            var frameNo = new List<int>();
            var meters = new List<Vector4>();
            var stats = new List<object>(); // 0.7.0: the plugins' statistics at each frame (BotServer.PluginStats)
            float start = Time.time, wallStart = Time.realtimeSinceStartup;
            Log("burst " + label + ": " + w + "x" + h + " at " + string.Join(" ", times.Select(t => t.ToString("0.##")).ToArray()) + " s (game time)");
            foreach (float t in times)
            {
                while (Time.time - start < t)
                    yield return null;
                yield return new WaitForEndOfFrame();
                try
                {
                    var frame = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    frame.Create();
                    Graphics.CopyTexture(small, frame);
                    frames.Add(frame);
                    gameAt.Add(Time.time - start);
                    wallAt.Add(Time.realtimeSinceStartup - wallStart);
                    frameNo.Add(Time.frameCount);
                    meters.Add(Shader.GetGlobalVector("_KKSU_Meter"));
                    stats.Add(PluginStats());
                    // 0.6.55: a mark in the game's log at the moment itself, so the liquid's statistics written next to it (every
                    // [Liquid] Statistics every (s)) can be read for that moment (tools/rtbot/semen_test.ps1's steady state)
                    Log("burst " + label + ": frame at " + (Time.time - start).ToString("0.00") + " s (game time)");
                }
                catch (Exception e)
                {
                    Log("ERROR burst " + label + " at " + t.ToString("0.00") + " s: " + e.Message);
                }
            }
            camera.RemoveCommandBuffer(CameraEvent.AfterImageEffects, grab);
            var image = new Texture2D(w, h, TextureFormat.RGB24, false, false);
            var burstRecord = new List<object>();
            for (int i = 0; i < frames.Count; i++)
            {
                try
                {
                    RenderTexture previous = RenderTexture.active;
                    RenderTexture.active = frames[i];
                    image.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    image.Apply(false);
                    RenderTexture.active = previous;
                    Flip(image);
                    string file = Path.Combine(_outDir, job.Name + "_" + label + "_burst_" + gameAt[i].ToString("00.00") + "s.png");
                    File.WriteAllBytes(file, image.EncodeToPNG());
                    burstRecord.Add(new Dictionary<string, object>
                    {
                        { "picture", Path.GetFileName(file) }, { "gameTime", gameAt[i] }, { "wallTime", wallAt[i] }, { "frame", frameNo[i] },
                        { "meter", meters[i].x }, { "exposure", meters[i].y }, { "stats", stats[i] }
                    });
                    Log("burst " + label + " t=" + gameAt[i].ToString("0.00") + " s (wall " + wallAt[i].ToString("0.00") + " s, frame " + frameNo[i] +
                        "): mean " + Mean(image).ToString("F1") + ", picture 40-90 % " + BandMean(image).ToString("0.000") + ", bridge meter " +
                        meters[i].x.ToString("0.000") + " at exposure x" + meters[i].y.ToString("0.00"));
                }
                catch (Exception e)
                {
                    Log("ERROR burst " + label + ": " + e.Message);
                }
                frames[i].Release();
                Destroy(frames[i]);
            }
            // 0.7.0: the burst's frames with the plugins' statistics at each (no more reading the game's log by time marks)
            try
            {
                WriteJson(Path.Combine(_outDir, job.Name + "_" + label + "_burst.json"), new Dictionary<string, object>
                {
                    { "job", job.Name }, { "label", label }, { "size", new List<object> { w, h } }, { "frames", burstRecord }
                });
            }
            catch (Exception e)
            {
                Log("WARNING the burst record not written: " + e.Message);
            }
            small.Release();
            Destroy(small);
            Destroy(image);
        }

        // skin line: pose=: the position set as the game's position list sets it (HSprite.OnChangePlaySelect: the selected
        // position in the flags, HSceneProc.Update calls ChangeAnimator the next frame and clears it), without waiting for her
        // voice; then the cross-fade and her animator's state, the male hidden again (ChangeAnimator shows him in positions with
        // him), a moment for the dynamic bones and clothes. Read from Assembly-CSharp's IL (notes/kks_h_position_api.md)
        private IEnumerator ChangePose(Job job, HSceneProc h, ChaControl heroine, ChaControl male)
        {
            string[] p = job.Pose.Split('/').Select(x => x.Trim()).ToArray();
            HFlag.EMode mode;
            try { mode = (HFlag.EMode)Enum.Parse(typeof(HFlag.EMode), p[0], true); }
            catch (Exception)
            {
                Log("pose '" + job.Pose + "': no mode " + p[0] + " (" + string.Join(", ", Enum.GetNames(typeof(HFlag.EMode))) + ")");
                yield break;
            }
            int id = p.Length > 1 ? int.Parse(p[1], System.Globalization.CultureInfo.InvariantCulture) : 0;
            string controller = p.Length > 2 ? p[2] : "";
            var all = Field(h, "lstAnimInfo") as List<HSceneProc.AnimationListInfo>[];
            List<HSceneProc.AnimationListInfo> list = all != null && (int)mode >= 0 && (int)mode < all.Length ? all[(int)mode] : null;
            HSceneProc.AnimationListInfo target = list?.FirstOrDefault(a => a != null && a.id == id);
            if (target == null)
            {
                Log("pose '" + job.Pose + "': no position " + id + "; " + mode + " has: " + (list == null ? "(none)" :
                    string.Join(", ", list.Where(a => a != null).Select(a => a.id + " " + a.nameAnimation + " (" + a.paramFemale?.path?.file + ")").ToArray())));
                yield break;
            }
            string file = target.paramFemale?.path?.file ?? "";
            if (controller.Length > 0 && file != controller)
                Log("pose '" + job.Pose + "': position " + id + " is " + target.nameAnimation + " (" + file + "), not " + controller +
                    " (a mod's position under that id?): taken anyway");
            HFlag flags = h.flags;
            if (flags.nowAnimationInfo != target)
            {
                flags.selectAnimationListInfo = target;
                float asked = Time.realtimeSinceStartup;
                while (flags.selectAnimationListInfo != null)
                {
                    flags.voiceWait = false;
                    if (Time.realtimeSinceStartup - asked > 10f)
                        throw new Exception("pose '" + job.Pose + "': the H scene did not take the position within 10 s");
                    yield return null;
                }
                if (flags.nowAnimationInfo != target)
                    throw new Exception("pose '" + job.Pose + "': the H scene is in " + flags.nowAnimationInfo?.nameAnimation + " instead");
            }
            float changed = Time.realtimeSinceStartup;
            while (((h.crossfade != null && h.crossfade.isProcess && !h.crossfade.isEnd) ||
                    !heroine.getAnimatorStateInfo(0).IsName(flags.nowAnimStateName)) && Time.realtimeSinceStartup - changed < 5f)
                yield return null;
            if (male != null && job.MaleSilhouette >= 0f)
                ShowSilhouette(male, job.MaleSilhouette);
            else if (male != null)
                male.visibleAll = false;
            Log("pose: " + mode + "/" + id + " " + target.nameAnimation + " (" + file + "), state " + flags.nowAnimStateName + "; heroine at " +
                heroine.transform.position.ToString("F2") + ", her hips at " + (heroine.objBodyBone != null ? heroine.objBodyBone.transform.position.ToString("F2") : "?"));
            yield return new WaitForSecondsRealtime(1.5f);
        }

        // skin line: malesilhouette=: the male shown as the game's single-colour silhouette with that alpha (its own colour kept), as
        // the H scene's display option draws him; visibleAll stays on (the liquid sees him as shown, with the silhouette flag)
        private void ShowSilhouette(ChaControl male, float alpha)
        {
            male.visibleAll = true;
            male.ChangeSimpleBodyDraw(true);
            Color colour = male.fileStatus.simpleColor;
            colour.a = Mathf.Clamp01(alpha);
            male.ChangeSimpleBodyColor(colour);
            Log("male as a silhouette: " + NameOf(male.chaFile) + ", colour " + colour + " (visibleSimple " + male.fileStatus.visibleSimple + ")");
        }

        // skin line: hmotion=: the state played by the H scene's own action processor for the current mode (lstProc[mode], as
        // HSonyu plays WLoop after its speed-up click), then every frame its speed held (HFlag.speedCalc; left alone it runs down
        // and the loop falls back to InsertIdle, HSonyu.LoopProc) and the state played again if the scene left it. Stopped by
        // the job's end (StopCoroutine). The hidden male's animator is not synced (SetPlay syncs only a visibleAll male): he is
        // no solid for the liquid, so it does not matter here
        // skin line (2026-11-03): lights= from a scene record: each light found by its path (the record's, matched from its end, so a
        // root object's different name still matches), its local turn, intensity and colour set and held every frame (the H scene
        // sets its key light from its settings) until the job's shots are done
        private IEnumerator HoldLights(Job job)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var wanted = new List<KeyValuePair<Light, string[]>>();
            foreach (string entry in job.Lights.Split('|').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                string[] p = entry.Split('@');
                if (p.Length < 4)
                {
                    Log("lights '" + entry + "': wants <path>@<qx,qy,qz,qw>@<intensity>@<r,g,b>");
                    continue;
                }
                Light found = null;
                foreach (Light l in FindObjectsOfType<Light>())
                {
                    string path = l.transform.name;
                    for (Transform t = l.transform.parent; t != null; t = t.parent)
                        path = t.name + "/" + path;
                    if (path == p[0] || path.EndsWith("/" + p[0], StringComparison.Ordinal) || p[0].EndsWith("/" + path, StringComparison.Ordinal))
                    {
                        found = l;
                        break;
                    }
                }
                Log("lights: " + p[0] + (found != null ? ": held at its recorded turn, intensity " + p[2] : ": not in this scene"));
                if (found != null)
                    wanted.Add(new KeyValuePair<Light, string[]>(found, p));
            }
            while (true)
            {
                foreach (KeyValuePair<Light, string[]> w in wanted)
                {
                    if (w.Key == null)
                        continue;
                    float[] q = w.Value[1].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray();
                    float[] c = w.Value[3].Split(',').Select(x => float.Parse(x.Trim(), culture)).ToArray();
                    if (q.Length == 4)
                        w.Key.transform.localRotation = new Quaternion(q[0], q[1], q[2], q[3]);
                    w.Key.intensity = float.Parse(w.Value[2], culture);
                    if (c.Length == 3)
                        w.Key.color = new Color(c[0], c[1], c[2], w.Key.color.a);
                    if (!w.Key.enabled)
                        w.Key.enabled = true;
                }
                yield return null;
            }
        }

        private IEnumerator HoldHMotion(Job job, HSceneProc h, ChaControl heroine)
        {
            string[] p = job.HMotion.Split('@');
            string state = p[0].Trim();
            float speed = p.Length > 1 ? Mathf.Clamp01(float.Parse(p[1].Trim(), System.Globalization.CultureInfo.InvariantCulture)) : 0.5f;
            var procs = Field(h, "lstProc") as List<HActionBase>;
            int mode = (int)h.flags.mode;
            HActionBase proc = procs != null && mode >= 0 && mode < procs.Count ? procs[mode] : null;
            if (proc == null)
            {
                Log("hmotion '" + job.HMotion + "': no action processor for mode " + h.flags.mode);
                yield break;
            }
            bool played = proc.SetPlay(state, true);
            float started = Time.realtimeSinceStartup;
            while (!heroine.getAnimatorStateInfo(0).IsName(state) && Time.realtimeSinceStartup - started < 5f)
                yield return null;
            Log("hmotion: " + h.flags.mode + " " + state + " at speed " + speed.ToString("0.00") + (played ? "" : " (SetPlay said no)") +
                ", her animator " + (heroine.getAnimatorStateInfo(0).IsName(state) ? "in it" : "not in it after 5 s"));
            int replayed = 0;
            float nextCheck = Time.realtimeSinceStartup + 1f;
            while (h != null && heroine != null)
            {
                h.flags.speedCalc = speed;
                if (Time.realtimeSinceStartup >= nextCheck)
                {
                    nextCheck = Time.realtimeSinceStartup + 1f;
                    if (!heroine.getAnimatorStateInfo(0).IsName(state) && replayed < 20)
                    {
                        replayed++;
                        Log("hmotion: the scene left " + state + " (now " + h.flags.nowAnimStateName + "): played again");
                        proc.SetPlay(state, true);
                    }
                }
                yield return null;
            }
        }

        // bursttimes=: numbers and from-to/step ranges, commas between (0-2/0.1, 3, 4)
        private static float[] ParseTimes(string value)
        {
            var culture = System.Globalization.CultureInfo.InvariantCulture;
            var times = new List<float>();
            foreach (string part in value.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0))
            {
                string[] stepped = part.Split('/');
                string[] range = stepped[0].Split('-');
                if (range.Length == 2)
                {
                    float from = float.Parse(range[0].Trim(), culture), to = float.Parse(range[1].Trim(), culture);
                    float step = stepped.Length > 1 ? float.Parse(stepped[1].Trim(), culture) : 0.5f;
                    if (step <= 0f)
                        throw new Exception("bursttimes: step " + step + " in '" + part + "'");
                    for (int k = 0; from + k * step <= to + 1e-4f; k++)
                        times.Add((float)Math.Round(from + k * step, 4));
                }
                else
                    times.Add(float.Parse(part, culture));
            }
            return times.Distinct().OrderBy(t => t).ToArray();
        }

        // 0.6.44: the screen with the bridge's panel open (panel=1). Opened by its field, not SetPanel: that would write the
        // config file on closing, with whatever set= / sweep= left in it
        private IEnumerator ShootPanel(Job job, string label)
        {
            MonoBehaviour bridge = FindObjectsOfType<MonoBehaviour>().FirstOrDefault(b => b != null && b.GetType().Name == "RtBridgePlugin");
            FieldInfo open = bridge != null ? bridge.GetType().GetField("_panelOpen", Any) : null;
            FieldInfo scroll = bridge != null ? bridge.GetType().GetField("_panelScroll", Any) : null;
            if (open == null || scroll == null)
            {
                Log("panel: the bridge's panel not found");
                yield break;
            }
            if (job.PanelAt != null && job.PanelAt.StartsWith("ui"))
            {
                IEnumerator settings = ShootSettingsPanel(job, label, bridge);
                while (settings.MoveNext())
                    yield return settings.Current;
                yield break;
            }
            open.SetValue(bridge, true);
            IEnumerable<string> parts = job.PanelAt != null ? job.PanelAt.Split(',').Select(s => "panel_" + s.Trim()) : new[] { "panel", "panel_end" };
            foreach (string part in parts)
            {
                float down = part == "panel" ? 0f : part == "panel_end" || !float.TryParse(part.Substring(6), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float at) ? 100000f : at;
                scroll.SetValue(bridge, new Vector2(0f, down));
                yield return new WaitForSecondsRealtime(1f);
                yield return new WaitForEndOfFrame();
                Texture2D screen = null;
                try
                {
                    screen = ScreenCapture.CaptureScreenshotAsTexture();
                    string file = Path.Combine(_outDir, job.Name + "_" + label + "_" + part + ".png");
                    File.WriteAllBytes(file, screen.EncodeToPNG());
                    Log(label + ": shot " + part + " -> " + Path.GetFileName(file) + " (" + screen.width + "x" + screen.height + ", the screen with the panel)");
                }
                catch (Exception e)
                {
                    Log("ERROR panel shot " + part + ": " + e.Message);
                }
                if (screen != null)
                    Destroy(screen);
            }
            open.SetValue(bridge, false);
            scroll.SetValue(bridge, Vector2.zero);
        }

        // 2026-12-12: the settings panel players use (managed/Ui/ControlPanel.cs), opened by its field: SetOpen would write the config
        private IEnumerator ShootSettingsPanel(Job job, string label, MonoBehaviour bridge)
        {
            object panel = bridge.GetType().GetField("_controlPanel", Any)?.GetValue(bridge);
            FieldInfo open = panel?.GetType().GetField("<Open>k__BackingField", Any), tab = panel?.GetType().GetField("_tab", Any),
                      search = panel?.GetType().GetField("_search", Any), scroll = panel?.GetType().GetField("_scroll", Any);
            if (open == null || tab == null || search == null)
            {
                Log("ERROR panel shot: the settings panel not found");
                yield break;
            }
            object tabWas = tab.GetValue(panel), searchWas = search.GetValue(panel);
            string what = job.PanelAt.Length > 3 ? job.PanelAt.Substring(3) : "";
            // 2026-12-13: panel=ui:skin@600: scrolled down by that much (the panel's own units)
            int at = what.LastIndexOf('@');
            float down = 0f;
            if (at >= 0 && float.TryParse(what.Substring(at + 1), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out down))
                what = what.Substring(0, at);
            if (what.Length > 0 && job.PanelAt[2] == '?')
                search.SetValue(panel, what);
            else if (what.Length > 0)
            {
                tab.SetValue(panel, what);
                search.SetValue(panel, "");
            }
            open.SetValue(panel, true);
            if (down > 0f && scroll != null)
            {
                yield return new WaitForSecondsRealtime(0.5f);
                scroll.SetValue(panel, new Vector2(0f, down));
            }
            yield return new WaitForSecondsRealtime(1f);
            yield return new WaitForEndOfFrame();
            Texture2D screen = null;
            try
            {
                screen = ScreenCapture.CaptureScreenshotAsTexture();
                string file = Path.Combine(_outDir, job.Name + "_" + label + "_ui" + (down > 0f ? "_" + down.ToString("0") : "") + ".png");
                File.WriteAllBytes(file, screen.EncodeToPNG());
                Log(label + ": shot ui -> " + Path.GetFileName(file) + " (" + screen.width + "x" + screen.height + ", the screen with the settings panel)");
            }
            catch (Exception e)
            {
                Log("ERROR panel shot ui: " + e.Message);
            }
            if (screen != null)
                Destroy(screen);
            open.SetValue(panel, false);
            tab.SetValue(panel, tabWas);
            search.SetValue(panel, searchWas);
        }

        private IEnumerator ShootOnce(Job job, Camera camera, string label)
        {
            // 0.7.0: once the first shot has shown which way up the grab comes, the rest read back asynchronously and encoded off
            // the main thread (BotServer.ShootAsync: no 2 s stall, no 0.33 s jump of game time)
            if (_flipKnown && SystemInfo.supportsAsyncGPUReadback)
            {
                IEnumerator quick = ShootAsync(job, camera, label);
                while (quick.MoveNext())
                    yield return quick.Current;
                yield break;
            }
            string file = Path.Combine(_outDir, job.Name + "_" + label + ".png");
            RenderTexture target = null;
            CommandBuffer grab = null;
            try
            {
                target = new RenderTexture(Screen.width, Screen.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                target.Create();
                grab = new CommandBuffer { name = "RtBot grab" };
                grab.Blit(BuiltinRenderTextureType.CurrentActive, target);
                camera.AddCommandBuffer(CameraEvent.AfterImageEffects, grab);
            }
            catch (Exception e)
            {
                Log("ERROR preparing shot " + label + ": " + e.Message);
            }
            yield return new WaitForEndOfFrame();
            Texture2D screen = null, image = null;
            try
            {
                screen = ScreenCapture.CaptureScreenshotAsTexture();
                if (grab != null)
                    camera.RemoveCommandBuffer(CameraEvent.AfterImageEffects, grab);
                if (target != null)
                {
                    image = new Texture2D(target.width, target.height, TextureFormat.RGB24, false, false);
                    RenderTexture previous = RenderTexture.active;
                    RenderTexture.active = target;
                    image.ReadPixels(new Rect(0, 0, target.width, target.height), 0, 0, false);
                    image.Apply(false);
                    RenderTexture.active = previous;
                }
                string note = "";
                if (image != null && screen != null && image.width == screen.width && image.height == screen.height)
                {
                    float straight = Difference(image, screen, false), flipped = Difference(image, screen, true);
                    note = " | rows vs screen: straight " + straight.ToString("F1") + ", flipped " + flipped.ToString("F1");
                    if (flipped < straight * 0.7f)
                    {
                        Flip(image);
                        note += " -> flipped";
                        _flipKnown = true; // 0.7.0: the way up the grab comes, for the asynchronous shots
                        _flipNeeded = true;
                    }
                    else if (straight < flipped * 0.7f)
                    {
                        _flipKnown = true;
                        _flipNeeded = false;
                    }
                    else if (flipped > 25f && straight > 25f)
                    {
                        // the screen does not show the game (a screensaver, another window): the grab is upside down as always
                        Flip(image);
                        note += " -> the screen is not the game (screensaver?): flipped as always";
                    }
                    // 2026-11-13 (the look line: three nearly white studio pictures saved upside down - straight 26.9, flipped 19.3,
                    // neither clearly closer): undecided, the way this session's earlier shots came
                    else if (_flipKnown && _flipNeeded)
                    {
                        Flip(image);
                        note += " -> undecided: flipped as this session's earlier shots";
                    }
                    else
                        note += _flipKnown ? " -> undecided: kept as this session's earlier shots" : " -> undecided (no earlier shot): kept";
                }
                if (image == null || Mean(image) < 0.5f)
                {
                    note += " | camera grab empty: screen capture used (with UI)";
                    image = screen;
                    screen = null;
                }
                File.WriteAllBytes(file, image.EncodeToPNG());
                WriteShotRecord(file, job, camera, label, image.width, image.height); // 0.7.0: <picture>.json beside it
                Vector4 meter = Shader.GetGlobalVector("_KKSU_Meter");
                Log("shot " + label + " -> " + Path.GetFileName(file) + " (" + image.width + "x" + image.height + ", " + UpscaleNote() + ", focus " + Application.isFocused + ", mean " + Mean(image).ToString("F1") + note +
                    " | picture 40-90 % " + BandMean(image).ToString("0.000") + ", bridge meter " + meter.x.ToString("0.000") + " at exposure x" +
                    meter.y.ToString("0.00") + ", zenith " + meter.w.ToString("0.00") + ")");
                // 0.6.28: where the camera stood for it (the camp room's default shot alone showed a white band on the ceiling)
                Log("shot " + label + ": camera at " + camera.transform.position.ToString("F2") + " looking " + camera.transform.forward.ToString("F2") +
                    ", fov " + camera.fieldOfView.ToString("0.#") + ", near " + camera.nearClipPlane.ToString("0.###") + ", far " + camera.farClipPlane.ToString("0"));
            }
            catch (Exception e)
            {
                Log("ERROR shot " + label + ": " + e);
            }
            finally
            {
                if (screen != null)
                    Destroy(screen);
                if (image != null)
                    Destroy(image);
                if (target != null)
                {
                    target.Release();
                    Destroy(target);
                }
                grab?.Release();
            }
        }

        // mean absolute difference of luminance on a 64 x 36 grid (0..255)
        private static float Difference(Texture2D a, Texture2D b, bool flipA)
        {
            float sum = 0f;
            int count = 0;
            for (int gy = 0; gy < 36; gy++)
                for (int gx = 0; gx < 64; gx++)
                {
                    int x = (gx * 2 + 1) * a.width / 128, y = (gy * 2 + 1) * a.height / 72;
                    Color ca = a.GetPixel(x, flipA ? a.height - 1 - y : y), cb = b.GetPixel(x, y);
                    sum += Mathf.Abs(ca.grayscale - cb.grayscale);
                    count++;
                }
            return sum / count * 255f;
        }

        // 0.5.7: the mean of the 40 - 90 % brightest of a 64 x 36 grid, linear (as the bridge's exposure meter measures)
        private static float BandMean(Texture2D t)
        {
            var values = new List<float>(64 * 36);
            for (int gy = 0; gy < 36; gy++)
                for (int gx = 0; gx < 64; gx++)
                {
                    Color c = t.GetPixel((gx * 2 + 1) * t.width / 128, (gy * 2 + 1) * t.height / 72);
                    values.Add(0.2126f * Mathf.GammaToLinearSpace(c.r) + 0.7152f * Mathf.GammaToLinearSpace(c.g) + 0.0722f * Mathf.GammaToLinearSpace(c.b));
                }
            values.Sort();
            int from = values.Count * 4 / 10, to = values.Count * 9 / 10;
            float sum = 0f;
            for (int i = from; i < to; i++)
                sum += values[i];
            return sum / Mathf.Max(to - from, 1);
        }

        private static float Mean(Texture2D t)
        {
            float sum = 0f;
            int count = 0;
            for (int gy = 0; gy < 36; gy++)
                for (int gx = 0; gx < 64; gx++)
                {
                    sum += t.GetPixel((gx * 2 + 1) * t.width / 128, (gy * 2 + 1) * t.height / 72).grayscale;
                    count++;
                }
            return sum / count * 255f;
        }

        private static void Flip(Texture2D t)
        {
            Color32[] pixels = t.GetPixels32();
            int w = t.width, hgt = t.height;
            var row = new Color32[w];
            for (int y = 0; y < hgt / 2; y++)
            {
                Array.Copy(pixels, y * w, row, 0, w);
                Array.Copy(pixels, (hgt - 1 - y) * w, pixels, y * w, w);
                Array.Copy(row, 0, pixels, (hgt - 1 - y) * w, w);
            }
            t.SetPixels32(pixels);
            t.Apply(false);
        }
    }
}
