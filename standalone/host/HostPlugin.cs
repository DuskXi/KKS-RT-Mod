// KKSR Host 0.1.0 (standalone renderer, docs/standalone/系统设计.md sections 3 and 4; 开发任务书.md WP2). Runs only in an
// instance started with -kksr <session folder>; in a test copy (no -kksr) it does nothing at all.
//
// The fidelity tier's whole change to the game's flow: the game's Init scene does everything it always does (waits for the
// managers, Localize.Translate.SetupData.Load: screen size and quality level from setup.xml), and where it then asks for the
// card conversion scene (ConvertChaFileScene, which leads on to the Logo), the Title is asked for instead. Card conversion
// (it moves files under UserData: not wanted in an instance; it also collides with another game's start-up card scan) and the
// brand logo are left out; the Title runs as always (its preloads: ui, map/common, map/materials, the ramp textures ...), so the
// render bot (-rtbot-serve) serves from the title as in the game, every command as there.
// Also: the game's own saves skipped (SaveData.WorldData / GlobalData Save, AutoSave), as the bot does while it runs.
// <session>\host_ready.json: when the title was reached, the times (process start -> plugin -> title), what was changed.
using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using HarmonyLib;
using UnityEngine;

namespace KKSR.Host
{
    [BepInPlugin(Guid, "KKSR Host", Version)]
    public sealed class HostPlugin : BaseUnityPlugin
    {
        public const string Guid = "kksr.host";
        public const string Version = "0.1.0";

        internal static HostPlugin Instance;
        internal static BepInEx.Logging.ManualLogSource Log => Instance != null ? Instance.Logger : null;
        internal static string Session;
        private static bool _redirected;
        private static float _redirectAt = -1f;
        private float _awakeAt;
        private bool _ready;
        private bool _late; // -kksr-late: the mod and the bot (BepInEx\late\*) loaded only once the title is reached
        // 2026-11-17 (WP8 8c, the warm pool, depth 1): -kksr-pool with -kksr-late: at the title the instance waits, the mod
        // not yet in; <session>\attach.json (written by the launcher once it has copied the newest mod into BepInEx\late)
        // attaches them. -kksr-pool-idle <s>: the waiting instance quits after that long without a job (default 7200)
        private bool _pool, _attached2;
        private float _poolIdle = 600f, _poolSince;
        private int _nextAttachPoll;
        // 2026-11-17 (a KKS without the bot and the mod was seen waiting): while it waits the
        // pooled instance holds the render lock as a light run does (shared; -kksr-lock <path>), so every line and the user see
        // it; a heavy run queued: it quits at once; a hand-over (handover.json): the lock let go first, so the job can take it
        // even alone (a heavy job), then attach.json
        private string _lockPath, _queuePath;
        private FileStream _poolLock;
        private float _attachAt = -1f, _attachSeconds = -1f;
        private string _attached = "";
        private int _savesBlocked;

        private void Awake()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "-kksr")
                    Session = args[i + 1];
            if (Session == null)
            {
                Logger.LogInfo("KKSR Host " + Version + ": not an instance (no -kksr): idle");
                enabled = false;
                return;
            }
            Instance = this;
            _awakeAt = Time.realtimeSinceStartup;
            _late = Array.IndexOf(args, "-kksr-late") >= 0;
            _pool = _late && Array.IndexOf(args, "-kksr-pool") >= 0;
            for (int i = 0; i + 1 < args.Length; i++)
            {
                if (args[i] == "-kksr-pool-idle" && float.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float idle))
                    _poolIdle = idle;
                if (args[i] == "-kksr-lock")
                    _lockPath = args[i + 1];
            }
            if (_pool && _lockPath != null)
            {
                _queuePath = Path.Combine(Path.GetDirectoryName(_lockPath) ?? "", ".rtbot_queue");
                try
                {
                    _poolLock = new FileStream(_lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                }
                catch (Exception e)
                {
                    Logger.LogWarning("KKSR Host: the render lock not taken for the pool (" + e.Message + "): a heavy run holds it; quitting");
                    Application.Quit();
                }
            }
            var harmony = new Harmony(Guid);
            harmony.Patch(AccessTools.Method(typeof(Manager.Scene), nameof(Manager.Scene.LoadReserve)),
                prefix: new HarmonyMethod(typeof(HostPlugin), nameof(LoadReservePrefix)));
            var skip = new HarmonyMethod(typeof(HostPlugin), nameof(SkipSave));
            foreach (Type type in new[] { typeof(SaveData.WorldData), typeof(SaveData.GlobalData) })
                foreach (MethodInfo m in type.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if ((m.Name == "Save" || m.Name == "AutoSave") && !m.IsAbstract && !m.ContainsGenericParameters)
                    {
                        harmony.Patch(m, prefix: skip);
                        _savesBlocked++;
                    }
            Logger.LogInfo("KKSR Host " + Version + ": instance session " + Session + "; Init -> Title (no card conversion, no logo); " +
                           _savesBlocked + " save functions skipped");
            TexCache.Install(Logger); // 2026-11-17: only with KKSR_TEXCACHE set (TexCache.cs)
            Bc7Cache.Install(Logger); // 2026-11-18 (WP9 9E): only with KKSR_TEXCACHE and KKSR_BC7CACHE=1 (Bc7Cache.cs)
            AssetRepeat.Install(Logger); // 2026-11-18 (WP9 9E): only with KKSR_ASSET_REPEAT=1 (Loader/AssetRepeat.cs)
            Residency.Install(Logger); // 2026-11-18 (WP9 item 3): only with KKSR_RESIDENT=1 (Loader/Residency.cs)
            NoFade.Install(Logger); // 2026-12-12 (WP9 9C): KKSR_NO_FADE=1 (Clock/NoFade.cs)
            KksLib.Maps.Install(Logger); // 2026-12-13 (WP9 9B): KKSR_LIB=1 (KksLib/Maps.cs)
            CardAhead.Install(Logger); // 2026-12-12 (WP9 9E): KKSR_CARD_AHEAD=1 (Loader/CardAhead.cs)
            Prefetch.Install(Logger); // 2026-12-12 (WP9 9E): the trial commands only so far (Loader/Prefetch.cs)
            NoRenderWhileLoading.Install(Logger); // 2026-11-18 (WP9 9C): only with KKSR_NORENDER_LOAD=1 (Clock/NoRenderWhileLoading.cs)
            QuietAudio.Install(Logger); // 2026-11-18 (WP9 9E): the maps' sounds and music not read (Loader/QuietAudio.cs)
            LoopTrials.Register(); // 2026-11-18: WP9 trials T1, T2 on the host's command channel (HostCommands.cs)
            FreeHTrial.Register(); // 2026-11-18: WP9 trial T4 (direct Free H)
            BundleTrial.Register(); // 2026-11-18: WP9 trial T6 (what is slow inside LoadAsset)
            BundleCount.Register(); // 2026-11-18: WP9 item 3, what stays loaded between scenes
            ObjectCensus.Register(); // 2026-11-18: the reload leak, what is alive grouped
            Holders.Register(); // 2026-11-18: the reload leak, which managed fields hold Unity objects
            Ledger.Register(); // 2026-11-18: the reload leak, the bridge's own video memory by module
            LoaderTrial.Register(); // 2026-11-18: WP9 trial T7 (textures made on worker threads, standalone\loader)
            KksLib.Quit.Register(); // 2026-12-13 (WP9 stage 2): the program asks the game to end (KksLib/Quit.cs)
            Settle.Register(); // 2026-11-18: WP9 9C, a scene settled by conditions (Clock/Settle.cs)
            StudioTreeTrial.Register(); // 2026-11-18: WP9 9F trial (the workspace tree inactive while a scene loads)
            Mute();
            StartCoroutine(InstallMeNormal());
        }

        // 2026-11-18: an instance makes no sound. Unity's listener volume (the whole
        // process's audio, after the game's own mixer) at 0 - the test copy's, RT2's and the system's settings untouched; held
        // every 300 frames in case anything sets it back. KKSR_SOUND=1: the sound kept (a check that listens)
        private static string _lastRepeats;
        private static readonly bool Muted = Environment.GetEnvironmentVariable("KKSR_SOUND") != "1";

        private void Mute()
        {
            if (!Muted)
                return;
            AudioListener.volume = 0f;
            Logger.LogInfo("KKSR Host: muted (AudioListener.volume 0; KKSR_SOUND=1 keeps the sound)");
        }

        // 2026-11-17: Material Editor's normal-map check (MeNormalCheck.cs, only with KKSR_ME_NORMAL=1), once the plugins are in
        private IEnumerator InstallMeNormal()
        {
            yield return null;
            yield return null;
            MeNormalCheck.Install(Logger);
        }

        // the Init scene's one request: ConvertChaFileScene -> Title (first time only; nothing else is touched)
        private static bool LoadReservePrefix(Manager.Scene.Data data)
        {
            if (_redirected || data == null || data.levelName != "ConvertChaFileScene")
                return true;
            _redirected = true;
            _redirectAt = Time.realtimeSinceStartup;
            if (KksLib.Library.Wanted && Instance != null) // 2026-12-13 (WP9 9B): no title at all (KksLib/Library.cs)
            {
                Instance.StartCoroutine(KksLib.Library.Open(Instance.Logger));
                return false;
            }
            data.levelName = "Title";
            Instance?.Logger.LogInfo("KKSR Host: Init asked for ConvertChaFileScene: the Title instead");
            return true;
        }

        private static bool SkipSave() => false;

        // docs/standalone/系统设计.md section 4: the mod and the bot loaded into a process that has reached the title. Each
        // plugin type of each DLL under BepInEx\late\<folder>\ (Assembly.LoadFrom: the mod finds its native DLL and shader
        // bundle beside its own file) is added to BepInEx's manager object; BaseUnityPlugin's constructor registers the
        // plugin's info in Chainloader.PluginInfos when it is not there (BepInEx's way for plugins loaded after the chainloader).
        // Order: libraries first (no plugin type), then the mod, then the bot.
        private void Attach()
        {
            var watch = Stopwatch.StartNew();
            _attachAt = Time.realtimeSinceStartup;
            string late = Path.Combine(Paths.BepInExRootPath, "late");
            var names = new System.Collections.Generic.List<string>();
            if (!Directory.Exists(late))
            {
                Logger.LogError("KKSR Host: -kksr-late but no " + late);
                return;
            }
            string[] order = { "KKS_RTBridge", "KKS_RTBot" };
            var folders = Directory.GetDirectories(late).OrderBy(d =>
            {
                int i = Array.IndexOf(order, Path.GetFileName(d));
                return i < 0 ? 99 : i;
            }).ToList();
            foreach (string folder in folders)
            {
                var assemblies = new System.Collections.Generic.List<Assembly>();
                foreach (string dll in Directory.GetFiles(folder, "*.dll"))
                {
                    try
                    {
                        // managed assemblies only: the native bridge and vendor DLLs beside them are loaded by the mod itself
                        AssemblyName.GetAssemblyName(dll);
                    }
                    catch (BadImageFormatException)
                    {
                        continue;
                    }
                    assemblies.Add(Assembly.LoadFrom(dll));
                }
                foreach (Assembly a in assemblies)
                {
                    Type[] types;
                    try
                    {
                        types = a.GetTypes();
                    }
                    catch (ReflectionTypeLoadException e)
                    {
                        types = e.Types.Where(t => t != null).ToArray();
                    }
                    foreach (Type t in types)
                    {
                        if (!typeof(BaseUnityPlugin).IsAssignableFrom(t) || t.IsAbstract || t.GetCustomAttributes(typeof(BepInPlugin), false).Length == 0)
                            continue;
                        try
                        {
                            var plugin = (BaseUnityPlugin)BepInEx.Bootstrap.Chainloader.ManagerObject.AddComponent(t);
                            // BaseUnityPlugin builds its PluginInfo but leaves Chainloader.PluginInfos alone: other plugins (the
                            // bot finds the bridge's settings there; soft dependencies) look it up by GUID
                            if (plugin != null && plugin.Info != null && plugin.Info.Metadata != null)
                                BepInEx.Bootstrap.Chainloader.PluginInfos[plugin.Info.Metadata.GUID] = plugin.Info;
                            names.Add(t.FullName);
                            Logger.LogInfo("KKSR Host: attached " + t.FullName + " from " + Path.GetFileName(a.Location));
                        }
                        catch (Exception e)
                        {
                            Logger.LogError("KKSR Host: " + t.FullName + " not attached: " + e);
                        }
                    }
                }
            }
            _attachSeconds = (float)watch.Elapsed.TotalSeconds;
            _attached = string.Join(", ", names.ToArray());
        }

        private void Update()
        {
            HostCommands.Poll(this); // 2026-11-18 (WP9): <session>\host\inbox
            NoRenderWhileLoading.Tick();
            Bc7Cache.Tick();
            if (Muted && Time.frameCount % 300 == 0 && AudioListener.volume != 0f)
                AudioListener.volume = 0f;
            if (Time.frameCount % 300 == 0)
                TexCache.Tick();
            if (Time.frameCount % 600 == 0)
            {
                string repeats = (AssetRepeat.Line() ?? "") + (QuietAudio.Skipped > 0 ? "; quiet audio: " + QuietAudio.Skipped + " clips not read" : "") +
                                 (Residency.On ? "; " + Residency.Line() : "") + (NoFade.Line() != null ? "; " + NoFade.Line() : "") + (Prefetch.Line() != null ? "; " + Prefetch.Line() : "") + (CardAhead.On ? "; " + CardAhead.Line() : "");
                if (repeats.Length == 0)
                    repeats = null;
                if (repeats != null && repeats != _lastRepeats)
                {
                    _lastRepeats = repeats;
                    Logger.LogInfo("KKSR Host: " + repeats);
                }
            } // 2026-11-17: the cache's accounting written out every 300 frames (an instance is ended, not quit)
            if (_ready && _pool && !_attached2)
            {
                PoolWait();
                return;
            }
            if (_ready || Session == null)
                return;
            if (FindObjectOfType<TitleScene>() == null && !KksLib.Library.Idle || Manager.Scene.IsNowLoading || Manager.Scene.IsNowLoadingFade)
                return;
            _ready = true;
            float now = Time.realtimeSinceStartup;
            _poolSince = now;
            if (_late && !_pool)
                Attach();
            double sinceProcess = -1;
            try
            {
                sinceProcess = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalSeconds;
            }
            catch
            {
            }
            var text = new StringBuilder();
            text.Append("{\n");
            text.Append("  \"host\": \"" + Version + "\",\n");
            text.Append("  \"pid\": " + Process.GetCurrentProcess().Id + ",\n");
            text.Append("  \"title\": true,\n");
            text.Append("  \"pool\": " + (_pool ? "true" : "false") + ",\n");
            text.Append("  \"secondsSinceProcessStart\": " + sinceProcess.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ",\n");
            text.Append("  \"secondsAtPlugin\": " + _awakeAt.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ",\n");
            text.Append("  \"secondsAtRedirect\": " + _redirectAt.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ",\n");
            text.Append("  \"secondsAtTitle\": " + now.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + ",\n");
            text.Append("  \"redirected\": " + (_redirected ? "true" : "false") + ",\n");
            text.Append("  \"savesBlocked\": " + _savesBlocked + ",\n");
            text.Append("  \"qualityLevel\": " + QualitySettings.GetQualityLevel() + ",\n");
            text.Append("  \"screen\": [" + Screen.width + ", " + Screen.height + "]\n");
            text.Append("}\n");
            try
            {
                Directory.CreateDirectory(Session);
                File.WriteAllText(Path.Combine(Session, "host_ready.json"), text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Logger.LogError("KKSR Host: host_ready.json: " + e.Message);
            }
            Logger.LogInfo("KKSR Host: title reached " + now.ToString("0.0") + " s after the engine started (" + sinceProcess.ToString("0.0") + " s after the process)" +
                           (_pool ? "; waiting in the pool for attach.json" : ""));
        }

        private void ReleasePoolLock()
        {
            if (_poolLock == null)
                return;
            try
            {
                _poolLock.Dispose();
            }
            catch
            {
            }
            _poolLock = null;
        }

        // a live ticket in the render lock's queue without load=light (run_jobs.ps1's queue: <ticks>_<pid>.txt)
        private bool HeavyQueued()
        {
            try
            {
                if (_queuePath == null || !Directory.Exists(_queuePath))
                    return false;
                foreach (string f in Directory.GetFiles(_queuePath, "*.txt"))
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    int us = name.LastIndexOf('_');
                    if (us < 0 || !int.TryParse(name.Substring(us + 1), out int pid))
                        continue;
                    try
                    {
                        if (Process.GetProcessById(pid).HasExited)
                            continue;
                    }
                    catch (ArgumentException)
                    {
                        continue; // its owner is gone
                    }
                    if (!File.ReadAllText(f).Contains("load=light"))
                        return true;
                }
            }
            catch
            {
            }
            return false;
        }

        // the warm pool: waiting at the title until the launcher hands over a job (attach.json), then the mod and the bot
        private void PoolWait()
        {
            if (Time.frameCount < _nextAttachPoll)
                return;
            _nextAttachPoll = Time.frameCount + 10;
            string handover = Path.Combine(Session, "handover.json");
            if (File.Exists(handover))
            {
                ReleasePoolLock();
                try
                {
                    File.Delete(handover);
                    File.WriteAllText(Path.Combine(Session, "released.json"), "{}\n");
                }
                catch
                {
                }
            }
            string request = Path.Combine(Session, "attach.json");
            if (!File.Exists(request))
            {
                if (Time.realtimeSinceStartup - _poolSince > _poolIdle)
                {
                    Logger.LogInfo("KKSR Host: no job in " + _poolIdle.ToString("0") + " s in the pool: quitting");
                    ReleasePoolLock();
                    Application.Quit();
                }
                else if (_poolLock != null && HeavyQueued())
                {
                    Logger.LogInfo("KKSR Host: a heavy run is queued for the render lock: leaving the pool");
                    ReleasePoolLock();
                    Application.Quit();
                }
                return;
            }
            ReleasePoolLock();
            try
            {
                File.Delete(request);
            }
            catch
            {
            }
            _attached2 = true;
            float waited = Time.realtimeSinceStartup - _poolSince;
            Attach();
            try
            {
                File.WriteAllText(Path.Combine(Session, "attached.json"),
                    "{\n  \"waitedS\": " + waited.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                    ",\n  \"attachS\": " + _attachSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) +
                    ",\n  \"attached\": \"" + _attached.Replace("\"", "'") + "\"\n}\n", new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Logger.LogError("KKSR Host: attached.json: " + e.Message);
            }
            Logger.LogInfo("KKSR Host: job handed over after " + waited.ToString("0.0") + " s in the pool: attached in " + _attachSeconds.ToString("0.00") + " s");
        }
    }
}
