// KKSR Probe 0.1.0 (standalone renderer, docs/standalone/系统设计.md 8.1, 渲染管线.md section 6). Reads only: writes what the
// frame is made of - engine settings, cameras and their component chains, lights, the environment, global shader values,
// every renderer with its materials, the textures they use, the characters' bones, the live scripts, the plugins and their
// settings - as JSON files, so that the same scene in the game and in the standalone renderer can be compared part by part.
//
// The same DLL goes into the game's test copy and into the renderer's instances. It does nothing until asked:
//   <session>\probe\request.json   {"id": "a1", "out": "<folder>", "sections": ["engine", ...], "thumb": 64, "maxTextures": 6000}
// where <session> is the folder after -rtbot-serve (the render bot's session) or -kksr (the renderer's host) on the command
// line, or the environment variable KKSR_PROBE_DIR. The dump is taken at the end of the next frame (the pose as drawn: KKS
// H bones read in Update are the pre-animation pose), then <session>\probe\done_<id>.json says what was written; the request
// file is deleted. Every section is optional ("sections" missing = all).
//
// What it never does: Mesh.vertices on a mesh without CPU data or in a static batch (that crashes KKS), Renderer.materials
// (instantiates), any write outside the request's folder, any change to a scene object.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;

namespace KKSR.Probe
{
    [BepInPlugin(Guid, "KKSR Probe", Version)]
    public sealed class ProbePlugin : BaseUnityPlugin
    {
        public const string Guid = "kksr.probe";
        public const string Version = "0.1.0";

        internal static readonly string[] AllSections =
            { "engine", "plugins", "configs", "cameras", "lights", "environment", "globals", "renderers", "textures", "characters", "scripts", "game" };

        private string _folder;
        private int _nextPoll;
        private bool _busy;
        private string[] _globalNames = new string[0], _keywordNames = new string[0];

        private void Awake()
        {
            _folder = FindRequestFolder();
            string here = Path.GetDirectoryName(Info.Location) ?? "";
            _globalNames = ReadList(Path.Combine(here, "globals.txt"));
            _keywordNames = ReadList(Path.Combine(here, "keywords.txt"));
            Logger.LogInfo("KKSR Probe " + Version + ": " + (_folder == null ? "no session folder (-rtbot-serve / -kksr / KKSR_PROBE_DIR): idle" :
                "requests from " + Path.Combine(_folder, "probe")) + "; " + _globalNames.Length + " global names, " + _keywordNames.Length + " keywords");
            if (_folder != null)
                StartCoroutine(InstallTimers(Path.Combine(here, "timers.txt")));
        }

        // 2026-11-17 (WP8): the load timing (Timers.cs), once the plugins are in (their controllers' OnReload resolved)
        private IEnumerator InstallTimers(string list)
        {
            yield return null;
            yield return null;
            try
            {
                Timers.Install(list, Logger);
                Phases.Install(Logger); // 2026-12-12
                TextureLedger.Install(Logger); // 2026-11-17: the asset cache's first step (read-only)
            }
            catch (Exception e)
            {
                Logger.LogWarning("KKSR Probe: load timing not set: " + e.Message);
            }
        }

        private static string[] ReadList(string path)
        {
            if (!File.Exists(path))
                return new string[0];
            return File.ReadAllLines(path).Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#")).Distinct().OrderBy(l => l, StringComparer.Ordinal).ToArray();
        }

        private static string FindRequestFolder()
        {
            string[] args = Environment.GetCommandLineArgs();
            for (int i = 0; i + 1 < args.Length; i++)
                if (args[i] == "-kksr" || args[i] == "-rtbot-serve")
                    return args[i + 1];
            string env = Environment.GetEnvironmentVariable("KKSR_PROBE_DIR");
            return string.IsNullOrEmpty(env) ? null : env;
        }

        private void Update()
        {
            if (_folder == null || _busy || Time.frameCount < _nextPoll)
                return;
            _nextPoll = Time.frameCount + 15;
            string request = Path.Combine(Path.Combine(_folder, "probe"), "request.json");
            if (!File.Exists(request))
                return;
            Dictionary<string, object> req;
            string text;
            try
            {
                text = File.ReadAllText(request, Encoding.UTF8);
                req = Json.ParseFlat(text);
                File.Delete(request);
            }
            catch (Exception e)
            {
                // a request being written: try again at the next poll; a broken one: say so once and drop it
                Logger.LogWarning("KKSR Probe: request not read: " + e.Message);
                try
                {
                    if (File.Exists(request) && (DateTime.Now - File.GetLastWriteTime(request)).TotalSeconds > 5)
                        File.Delete(request);
                }
                catch
                {
                }
                return;
            }
            _busy = true;
            StartCoroutine(Run(req));
        }

        private IEnumerator Run(Dictionary<string, object> req)
        {
            yield return new WaitForEndOfFrame();
            string id = req.TryGetValue("id", out object idv) && idv != null ? Convert.ToString(idv) : DateTime.Now.ToString("HHmmss");
            var done = new JObj { { "id", id } };
            var written = new List<object>();
            var watch = Stopwatch.StartNew();
            // 2026-11-17 (the studio froze for 7 min): the renderers section goes across frames
            // (about 40 ms of work a frame, the window answering), with a cap (maxSeconds, default 120: then cut short and
            // said so), before the other sections - a coroutine cannot yield inside the try below
            JObj prepared = null;
            int thumb0 = req.TryGetValue("thumb", out object t0) && t0 is double td0 ? (int)td0 : 64;
            int maxTextures0 = req.TryGetValue("maxTextures", out object m0) && m0 is double md0 ? (int)md0 : 6000;
            var dump0 = new Dump(Logger, thumb0, maxTextures0, _globalNames, _keywordNames);
            var wanted = req.TryGetValue("sections", out object ws0) && ws0 is List<object> wl0 && wl0.Count > 0
                ? wl0.Select(x => Convert.ToString(x)).ToList() : AllSections.ToList();
            if (wanted.Contains("renderers"))
            {
                float maxSeconds = req.TryGetValue("maxSeconds", out object ms0) && ms0 is double msd ? (float)msd : 120f;
                prepared = new JObj();
                IEnumerator steps = dump0.RenderersSteps(prepared, maxSeconds, Logger);
                while (true)
                {
                    bool more;
                    try
                    {
                        more = steps.MoveNext();
                    }
                    catch (Exception e)
                    {
                        prepared = new JObj { { "error", e.ToString() } };
                        Logger.LogError("KKSR Probe: renderers: " + e);
                        break;
                    }
                    if (!more)
                        break;
                    yield return null;
                }
            }
            try
            {
                string outDir = req.TryGetValue("out", out object o) && o is string os && os.Length > 0 ? os : Path.Combine(Path.Combine(_folder, "probe"), id);
                Directory.CreateDirectory(outDir);
                var sections = req.TryGetValue("sections", out object s) && s is List<object> sl && sl.Count > 0
                    ? sl.Select(x => Convert.ToString(x)).ToArray()
                    : AllSections;
                int thumb = req.TryGetValue("thumb", out object t) && t is double td ? (int)td : 64;
                int maxTextures = req.TryGetValue("maxTextures", out object m) && m is double md ? (int)md : 6000;
                var dump = dump0;
                dump.PreparedRenderers = prepared;
                dump.Header["id"] = id;
                // the sections in their usual order, then "timing" (2026-11-17, WP8: only when asked for)
                foreach (string section in AllSections.Concat(new[] { "timing", "memory", "texload" }))
                {
                    if (!sections.Contains(section))
                        continue;
                    var sw = Stopwatch.StartNew();
                    object value;
                    try
                    {
                        value = dump.Section(section);
                    }
                    catch (Exception e)
                    {
                        value = new JObj { { "error", e.ToString() } };
                        Logger.LogError("KKSR Probe: section " + section + ": " + e);
                    }
                    string file = Path.Combine(outDir, section + ".json");
                    Json.Write(file, new JObj { { "header", dump.Header }, { section, value } });
                    written.Add(section + ".json");
                    Logger.LogInfo("KKSR Probe: " + section + " in " + sw.ElapsedMilliseconds + " ms");
                }
                if (req.TryGetValue("reset", out object rs) && rs is bool rsb && rsb)
                {
                    Timers.Snapshot(true); // the load timing from zero again (after its section was written)
                    TextureLedger.Snapshot(true);
                }
                done["ok"] = true;
                done["out"] = outDir;
            }
            catch (Exception e)
            {
                done["ok"] = false;
                done["error"] = e.ToString();
                Logger.LogError("KKSR Probe: " + e);
            }
            done["files"] = written;
            done["frame"] = Time.frameCount;
            done["seconds"] = watch.Elapsed.TotalSeconds;
            try
            {
                Json.Write(Path.Combine(Path.Combine(_folder, "probe"), "done_" + id + ".json"), done);
            }
            catch (Exception e)
            {
                Logger.LogError("KKSR Probe: done file: " + e.Message);
            }
            _busy = false;
        }
    }

    internal sealed class Dump
    {
        private readonly BepInEx.Logging.ManualLogSource _log;
        private readonly int _thumb, _maxTextures;
        private readonly string[] _globalNames, _keywordNames;
        internal readonly JObj Header;
        // textures met in materials, globals and lightmaps, written by the textures section (id = "name#width x height#format")
        private readonly Dictionary<string, Texture> _textures = new Dictionary<string, Texture>();

        internal Dump(BepInEx.Logging.ManualLogSource log, int thumb, int maxTextures, string[] globalNames, string[] keywordNames)
        {
            _log = log;
            _thumb = Mathf.Clamp(thumb, 4, 512);
            _maxTextures = maxTextures;
            _globalNames = globalNames;
            _keywordNames = keywordNames;
            Header = new JObj
            {
                { "probe", ProbePlugin.Version },
                { "time", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss") },
                { "frame", Time.frameCount },
                { "process", Paths.ProcessName },
                { "product", Application.productName },
            };
        }

        internal object Section(string name)
        {
            switch (name)
            {
                case "engine": return Engine();
                case "plugins": return Plugins();
                case "configs": return Configs();
                case "cameras": return Cameras();
                case "lights": return Lights();
                case "environment": return Environment();
                case "globals": return Globals();
                case "renderers": return PreparedRenderers ?? Renderers();
                case "textures": return Textures();
                case "characters": return Characters();
                case "scripts": return Scripts();
                case "game": return GameState();
                case "timing": return Timers.Snapshot(false); // 2026-11-17 (WP8): not in the default sections
                case "memory": return MemoryAccount.Snapshot(); // 2026-11-17 (multi-instance): not in the default sections
                case "texload": return TextureLedger.Snapshot(false); // 2026-11-17 (asset cache): not in the default sections
            }
            throw new ArgumentException("no section " + name);
        }

        // 2026-11-17 (WP6): the main game's state that decides what a map shows beyond its meshes - the action points
        // (PlayerActionPoint, CheckAlive: the player's actionCount > 0, the map topic's alive and used), the time of day, which
        // player object the game holds (the bot notes the game keeps one from the previous load)
        private static object GameState()
        {
            var o = new JObj();
            try
            {
                o["saveFile"] = Manager.Game.SaveFileName;
                SaveData.WorldData w = Manager.Game.saveData;
                SaveData.Player p = Manager.Game.Player;
                o["gamePlayer"] = p == null ? null : (object)p.actionCount;
                if (w != null)
                {
                    o["cycle"] = w.cycle;
                    o["savePlayerActionCount"] = w.player == null ? null : (object)w.player.actionCount;
                    o["gamePlayerIsSavePlayer"] = ReferenceEquals(p, w.player);
                    var t = w.mapTopic;
                    if (t != null)
                    {
                        o["alive"] = t.alive.OrderBy(k => k.Key).Select(k => (object)(k.Key + ":" + k.Value)).ToList();
                        o["used"] = t.used.OrderBy(x => x).Select(x => (object)x).ToList();
                    }
                }
                Manager.PlayerAction pa = SingletonInitializer<Manager.PlayerAction>.instance;
                if (pa != null)
                {
                    o["playerActionInit"] = pa.isInit;
                    o["actionPointsShown"] = pa.dicExists == null ? null : pa.dicExists.Where(k => k.Value != null).Select(k => (object)k.Key).OrderBy(k => (int)k).ToList();
                }
            }
            catch (Exception e)
            {
                o["error"] = e.GetType().Name + ": " + e.Message;
            }
            return o;
        }

        // ---------------------------------------------------------------- values

        private static float R(float v) => float.IsNaN(v) || float.IsInfinity(v) ? v : (float)Math.Round(v, 5);
        private static object V(Vector2 v) => new object[] { R(v.x), R(v.y) };
        private static object V(Vector3 v) => new object[] { R(v.x), R(v.y), R(v.z) };
        private static object V(Vector4 v) => new object[] { R(v.x), R(v.y), R(v.z), R(v.w) };
        private static object V(Quaternion q) => new object[] { R(q.x), R(q.y), R(q.z), R(q.w) };
        private static object V(Color c) => new object[] { R(c.r), R(c.g), R(c.b), R(c.a) };
        private static object V(Rect r) => new object[] { R(r.x), R(r.y), R(r.width), R(r.height) };

        private static object V(Bounds b) => new JObj { { "center", V(b.center) }, { "size", V(b.size) } };

        // a value of any field or property, as JSON can hold it (objects by name, lists cut at 32)
        private object Value(object v, int depth = 0)
        {
            switch (v)
            {
                case null: return null;
                case string s: return s;
                case bool _: case int _: case long _: case uint _: case short _: case ushort _: case byte _: case sbyte _: case double _: return v;
                case float f: return R(f);
                case Enum e: return e.ToString();
                case Vector2 v2: return V(v2);
                case Vector3 v3: return V(v3);
                case Vector4 v4: return V(v4);
                case Quaternion q: return V(q);
                case Color c: return V(c);
                case Color32 c32: return new object[] { (int)c32.r, (int)c32.g, (int)c32.b, (int)c32.a };
                case Rect r: return V(r);
                case Bounds b: return V(b);
                case LayerMask lm: return "0x" + lm.value.ToString("X8");
                case Matrix4x4 mx: return Enumerable.Range(0, 16).Select(i => (object)R(mx[i])).ToArray();
                case Texture tex: return TextureRef(tex);
                case UnityEngine.Object uo: return uo == null ? null : uo.GetType().Name + ":" + uo.name;
                case SphericalHarmonicsL2 sh:
                    {
                        var list = new List<object>();
                        for (int ch = 0; ch < 3; ch++)
                            for (int k = 0; k < 9; k++)
                                list.Add(R(sh[ch, k]));
                        return list;
                    }
                case AnimationCurve curve: return "curve:" + curve.length + " keys";
                case IEnumerable list when depth < 2:
                    {
                        var items = new List<object>();
                        foreach (object x in list)
                        {
                            if (items.Count == 32)
                            {
                                items.Add("...");
                                break;
                            }
                            items.Add(Value(x, depth + 1));
                        }
                        return items;
                    }
            }
            return v.GetType().IsValueType ? v.ToString() : v.GetType().Name;
        }

        // the public static properties of a settings class (QualitySettings, RenderSettings ...), each guarded
        private JObj StaticProperties(Type type, params string[] skip)
        {
            var o = new JObj();
            foreach (PropertyInfo p in type.GetProperties(BindingFlags.Public | BindingFlags.Static).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                if (!p.CanRead || p.GetIndexParameters().Length > 0 || skip.Contains(p.Name) || p.GetCustomAttributes(typeof(ObsoleteAttribute), true).Length > 0)
                    continue;
                try
                {
                    o[p.Name] = Value(p.GetValue(null, null));
                }
                catch (Exception e)
                {
                    o[p.Name] = "error: " + (e.InnerException ?? e).Message;
                }
            }
            return o;
        }

        // the serialisable fields of a component (public, or private with [SerializeField]) up to Unity's own base classes
        private JObj Fields(object c)
        {
            var o = new JObj();
            for (Type t = c.GetType(); t != null && t != typeof(MonoBehaviour) && t != typeof(Behaviour) && t != typeof(Component) && t != typeof(object); t = t.BaseType)
            {
                if (t.Namespace != null && t.Namespace.StartsWith("UnityEngine", StringComparison.Ordinal) && t.Assembly == typeof(Camera).Assembly)
                    break;
                foreach (FieldInfo f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly).OrderBy(f => f.Name, StringComparer.Ordinal))
                {
                    if (f.IsNotSerialized || f.Name.Contains("k__BackingField") && !f.IsPublic)
                        continue;
                    if (!f.IsPublic && f.GetCustomAttributes(typeof(SerializeField), true).Length == 0)
                        continue;
                    if (typeof(Delegate).IsAssignableFrom(f.FieldType))
                        continue;
                    try
                    {
                        o[t == c.GetType() ? f.Name : t.Name + "." + f.Name] = Value(f.GetValue(c));
                    }
                    catch (Exception e)
                    {
                        o[f.Name] = "error: " + e.Message;
                    }
                }
            }
            return o;
        }

        // ---------------------------------------------------------------- paths

        private static readonly Dictionary<Transform, string> PathCache = new Dictionary<Transform, string>();

        // scene:/root/child/... ; a name that repeats among earlier siblings gets #n (its index among those of that name)
        internal static string PathOf(Transform t)
        {
            if (t == null)
                return null;
            if (PathCache.TryGetValue(t, out string cached))
                return cached;
            string name = t.name;
            int same = 0;
            Transform parent = t.parent;
            if (parent != null)
            {
                for (int i = 0; i < t.GetSiblingIndex(); i++)
                    if (parent.GetChild(i).name == name)
                        same++;
            }
            else
            {
                foreach (GameObject root in t.gameObject.scene.IsValid() ? t.gameObject.scene.GetRootGameObjects() : new GameObject[0])
                {
                    if (root.transform == t)
                        break;
                    if (root.name == name)
                        same++;
                }
            }
            string own = same > 0 ? name + "#" + same : name;
            string path = parent != null ? PathOf(parent) + "/" + own : t.gameObject.scene.name + ":/" + own;
            PathCache[t] = path;
            return path;
        }

        // objects of a type in loaded scenes (and DontDestroyOnLoad), active or not; never assets or hidden editor objects
        private static List<T> SceneObjects<T>() where T : Component
        {
            var list = new List<T>();
            foreach (T c in Resources.FindObjectsOfTypeAll<T>())
            {
                if (c == null || (c.hideFlags & (HideFlags.HideAndDontSave)) == HideFlags.HideAndDontSave)
                    continue;
                if (!c.gameObject.scene.IsValid())
                    continue;
                list.Add(c);
            }
            PathCache.Clear();
            return list.OrderBy(c => PathOf(c.transform), StringComparer.Ordinal).ToList();
        }

        // ---------------------------------------------------------------- sections

        private JObj Engine()
        {
            var o = new JObj
            {
                { "unity", Application.unityVersion },
                { "product", Application.productName },
                { "colorSpace", QualitySettings.activeColorSpace },
                { "graphicsDevice", SystemInfo.graphicsDeviceType },
                { "graphicsDeviceName", SystemInfo.graphicsDeviceName },
                { "qualityLevel", QualitySettings.GetQualityLevel() },
                { "qualityNames", QualitySettings.names },
                { "quality", StaticProperties(typeof(QualitySettings), "names") },
                { "graphicsSettings", StaticProperties(typeof(GraphicsSettings)) },
                { "screen", new JObj { { "width", Screen.width }, { "height", Screen.height }, { "fullScreenMode", Screen.fullScreenMode }, { "dpi", Screen.dpi } } },
                { "time", StaticProperties(typeof(Time), "frameCount", "renderedFrameCount", "time", "unscaledTime", "realtimeSinceStartup", "deltaTime", "unscaledDeltaTime", "smoothDeltaTime", "timeSinceLevelLoad", "fixedTime", "fixedUnscaledTime", "fixedUnscaledDeltaTime", "unscaledTimeAsDouble", "timeAsDouble", "fixedTimeAsDouble") },
                { "physics", new JObj { { "gravity", V(Physics.gravity) }, { "defaultContactOffset", R(Physics.defaultContactOffset) } } },
                { "targetFrameRate", Application.targetFrameRate },
                { "runInBackground", Application.runInBackground },
            };
            var layers = new JObj();
            for (int i = 0; i < 32; i++)
                layers[i.ToString()] = LayerMask.LayerToName(i);
            o["layers"] = layers;
            var scenes = new List<object>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene s = SceneManager.GetSceneAt(i);
                scenes.Add(new JObj { { "name", s.name }, { "path", s.path }, { "buildIndex", s.buildIndex }, { "loaded", s.isLoaded }, { "active", s == SceneManager.GetActiveScene() }, { "roots", s.rootCount } });
            }
            o["scenes"] = scenes;
            string boot = Path.Combine(Application.dataPath, "boot.config");
            o["bootConfig"] = File.Exists(boot) ? File.ReadAllLines(boot).Where(l => l.Trim().Length > 0).ToArray() : null;
            o["commandLine"] = System.Environment.GetCommandLineArgs().Skip(1).ToArray();
            return o;
        }

        private static string Sha256(string path)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    return BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").ToLowerInvariant();
            }
            catch (Exception e)
            {
                return "error: " + e.Message;
            }
        }

        private JObj Plugins()
        {
            var list = new List<object>();
            foreach (var kv in Chainloader.PluginInfos.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                PluginInfo p = kv.Value;
                list.Add(new JObj
                {
                    { "guid", kv.Key },
                    { "name", p.Metadata?.Name },
                    { "version", p.Metadata?.Version?.ToString() },
                    { "file", p.Location == null ? null : Path.GetFileName(p.Location) },
                    { "folder", p.Location == null ? null : Path.GetFileName(Path.GetDirectoryName(p.Location)) },
                    { "sha256", p.Location == null ? null : Sha256(p.Location) },
                    { "loaded", p.Instance != null },
                    { "enabled", p.Instance != null && p.Instance.enabled },
                });
            }
            // assemblies loaded without a plugin of their own (libraries, the game's) - their versions decide behaviour too
            var assemblies = new List<object>();
            foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies().OrderBy(a => a.GetName().Name, StringComparer.Ordinal))
            {
                string location;
                try
                {
                    location = a.Location;
                }
                catch
                {
                    location = "";
                }
                assemblies.Add(new JObj { { "name", a.GetName().Name }, { "version", a.GetName().Version?.ToString() }, { "file", string.IsNullOrEmpty(location) ? null : Path.GetFileName(location) },
                    { "sha256", string.IsNullOrEmpty(location) ? null : Sha256(location) } });
            }
            return new JObj { { "plugins", list }, { "assemblies", assemblies } };
        }

        private JObj Configs()
        {
            var o = new JObj();
            foreach (var kv in Chainloader.PluginInfos.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                ConfigFile cfg = kv.Value.Instance?.Config;
                if (cfg == null)
                    continue;
                var entries = new JObj();
                foreach (var e in cfg.Keys.OrderBy(k => k.Section + "|" + k.Key, StringComparer.Ordinal))
                {
                    try
                    {
                        entries[e.Section + "|" + e.Key] = cfg[e].GetSerializedValue();
                    }
                    catch (Exception ex)
                    {
                        entries[e.Section + "|" + e.Key] = "error: " + ex.Message;
                    }
                }
                if (entries.Count > 0)
                    o[kv.Key] = entries;
            }
            return o;
        }

        private List<object> Cameras()
        {
            var list = new List<object>();
            foreach (Camera c in SceneObjects<Camera>())
            {
                var o = new JObj
                {
                    { "path", PathOf(c.transform) },
                    { "main", c == Camera.main },
                    { "tag", c.tag },
                    { "layer", c.gameObject.layer },
                    { "active", c.gameObject.activeInHierarchy },
                    { "enabled", c.enabled },
                    { "clearFlags", c.clearFlags },
                    { "background", V(c.backgroundColor) },
                    { "fov", R(c.fieldOfView) },
                    { "orthographic", c.orthographic },
                    { "orthographicSize", R(c.orthographicSize) },
                    { "near", R(c.nearClipPlane) },
                    { "far", R(c.farClipPlane) },
                    { "depth", R(c.depth) },
                    { "rect", V(c.rect) },
                    { "renderingPath", c.renderingPath },
                    { "actualRenderingPath", c.actualRenderingPath },
                    { "allowHDR", c.allowHDR },
                    { "allowMSAA", c.allowMSAA },
                    { "forceIntoRenderTexture", c.forceIntoRenderTexture },
                    { "cullingMask", "0x" + c.cullingMask.ToString("X8") },
                    { "depthTextureMode", c.depthTextureMode },
                    { "useOcclusionCulling", c.useOcclusionCulling },
                    { "targetTexture", c.targetTexture == null ? null : c.targetTexture.name + " " + c.targetTexture.width + "x" + c.targetTexture.height + " " + c.targetTexture.format + " aa" + c.targetTexture.antiAliasing },
                    { "position", V(c.transform.position) },
                    { "rotation", V(c.transform.rotation) },
                    { "pixelSize", new object[] { c.pixelWidth, c.pixelHeight } },
                };
                var buffers = new JObj();
                foreach (CameraEvent e in Enum.GetValues(typeof(CameraEvent)))
                {
                    CommandBuffer[] cbs = c.GetCommandBuffers(e);
                    if (cbs.Length > 0)
                        buffers[e.ToString()] = cbs.Select(b => (object)(b.name + " (" + b.sizeInBytes + " B)")).ToList();
                }
                o["commandBuffers"] = buffers;
                o["components"] = Components(c.gameObject);
                list.Add(o);
            }
            return list;
        }

        // the components of an object in their order on it (an image effect chain is that order), each with its fields
        private List<object> Components(GameObject go)
        {
            var list = new List<object>();
            foreach (Component comp in go.GetComponents<Component>())
            {
                if (comp == null)
                {
                    list.Add(new JObj { { "type", "(missing script)" } });
                    continue;
                }
                var o = new JObj { { "type", comp.GetType().FullName } };
                if (comp is Behaviour b)
                    o["enabled"] = b.enabled;
                if (comp is MonoBehaviour mb)
                {
                    o["assembly"] = mb.GetType().Assembly.GetName().Name;
                    o["fields"] = Fields(mb);
                }
                list.Add(o);
            }
            return list;
        }

        private List<object> Lights()
        {
            var list = new List<object>();
            foreach (Light l in SceneObjects<Light>())
            {
                var o = new JObj
                {
                    { "path", PathOf(l.transform) },
                    { "parent", PathOf(l.transform.parent) },
                    { "layer", l.gameObject.layer },
                    { "active", l.gameObject.activeInHierarchy },
                    { "enabled", l.enabled },
                    { "type", l.type },
                    { "color", V(l.color) },
                    { "intensity", R(l.intensity) },
                    { "range", R(l.range) },
                    { "spotAngle", R(l.spotAngle) },
                    { "shadows", l.shadows },
                    { "shadowStrength", R(l.shadowStrength) },
                    { "shadowBias", R(l.shadowBias) },
                    { "shadowNormalBias", R(l.shadowNormalBias) },
                    { "shadowNearPlane", R(l.shadowNearPlane) },
                    { "shadowResolution", l.shadowResolution },
                    { "cullingMask", "0x" + l.cullingMask.ToString("X8") },
                    { "renderMode", l.renderMode },
                    { "bakeType", l.bakingOutput.lightmapBakeType },
                    { "bounceIntensity", R(l.bounceIntensity) },
                    { "colorTemperature", R(l.colorTemperature) },
                    { "useColorTemperature", l.useColorTemperature },
                    { "cookie", l.cookie == null ? null : l.cookie.name },
                    { "position", V(l.transform.position) },
                    { "rotation", V(l.transform.rotation) },
                };
                var buffers = new JObj();
                foreach (LightEvent e in Enum.GetValues(typeof(LightEvent)))
                {
                    CommandBuffer[] cbs = l.GetCommandBuffers(e);
                    if (cbs.Length > 0)
                        buffers[e.ToString()] = cbs.Select(b => (object)(b.name + " (" + b.sizeInBytes + " B)")).ToList();
                }
                o["commandBuffers"] = buffers;
                o["components"] = Components(l.gameObject);
                list.Add(o);
            }
            return list;
        }

        private JObj Environment()
        {
            var o = new JObj { { "renderSettings", StaticProperties(typeof(RenderSettings)) } };
            Material sky = RenderSettings.skybox;
            o["skyboxMaterial"] = sky == null ? null : MaterialInfo(sky);
            LightmapData[] maps = LightmapSettings.lightmaps;
            o["lightmapsMode"] = LightmapSettings.lightmapsMode;
            o["lightmaps"] = maps == null ? new List<object>() : maps.Select(m => (object)new JObj
            {
                { "color", TextureRef(m.lightmapColor) },
                { "dir", TextureRef(m.lightmapDir) },
                { "shadowMask", TextureRef(m.shadowMask) },
            }).ToList();
            LightProbes probes = LightmapSettings.lightProbes;
            o["lightProbes"] = probes == null ? 0 : probes.count;
            o["reflectionProbes"] = SceneObjects<ReflectionProbe>().Select(p => (object)new JObj
            {
                { "path", PathOf(p.transform) }, { "active", p.gameObject.activeInHierarchy }, { "enabled", p.enabled }, { "mode", p.mode }, { "refreshMode", p.refreshMode },
                { "importance", p.importance }, { "intensity", R(p.intensity) }, { "boxProjection", p.boxProjection }, { "size", V(p.size) }, { "position", V(p.transform.position) },
                { "resolution", p.resolution }, { "hdr", p.hdr }, { "cullingMask", "0x" + p.cullingMask.ToString("X8") }, { "texture", TextureRef(p.texture) },
            }).ToList();
            o["projectors"] = SceneObjects<Projector>().Select(p => (object)new JObj
            {
                { "path", PathOf(p.transform) }, { "active", p.gameObject.activeInHierarchy }, { "enabled", p.enabled }, { "material", p.material == null ? null : MaterialInfo(p.material) },
            }).ToList();
            return o;
        }

        private JObj Globals()
        {
            var o = new JObj();
            var values = new JObj();
            foreach (string name in _globalNames)
            {
                var v = new JObj();
                Texture t = Shader.GetGlobalTexture(name);
                if (t != null)
                    v["texture"] = TextureRef(t);
                Vector4 vec = Shader.GetGlobalVector(name);
                if (vec != Vector4.zero)
                    v["vector"] = V(vec);
                float f = Shader.GetGlobalFloat(name);
                if (f != 0f)
                    v["float"] = R(f);
                try
                {
                    Vector4[] arr = Shader.GetGlobalVectorArray(name);
                    if (arr != null && arr.Length > 0)
                        v["vectors"] = arr.Select(a => V(a)).ToList();
                }
                catch
                {
                }
                try
                {
                    float[] farr = Shader.GetGlobalFloatArray(name);
                    if (farr != null && farr.Length > 0)
                        v["floats"] = farr.Select(a => (object)R(a)).ToList();
                }
                catch
                {
                }
                if (v.Count > 0)
                    values[name] = v;
            }
            o["values"] = values;
            o["keywords"] = _keywordNames.Where(Shader.IsKeywordEnabled).ToArray();
            o["globalMaximumLOD"] = Shader.globalMaximumLOD;
            o["globalRenderPipeline"] = Shader.globalRenderPipeline;
            return o;
        }

        // ---------------------------------------------------------------- renderers and materials

        private string TextureRef(Texture t)
        {
            if (t == null)
                return null;
            string id = t.name + "#" + t.width + "x" + t.height + "#" + TextureFormatOf(t);
            if (!_textures.ContainsKey(id))
                _textures[id] = t;
            return id;
        }

        private static string TextureFormatOf(Texture t)
        {
            switch (t)
            {
                case Texture2D t2: return t2.format.ToString();
                case RenderTexture rt: return "RT-" + rt.format;
                case Cubemap cm: return "Cube-" + cm.format;
                default: return t.GetType().Name;
            }
        }

        private JObj MaterialInfo(Material m)
        {
            var o = new JObj
            {
                { "name", m.name },
                { "shader", m.shader == null ? null : m.shader.name },
                { "renderQueue", m.renderQueue },
                { "keywords", m.shaderKeywords.OrderBy(k => k, StringComparer.Ordinal).ToArray() },
                { "passes", m.passCount },
            };
            var props = new JObj();
            Shader s = m.shader;
            if (s != null)
            {
                int n = s.GetPropertyCount();
                for (int i = 0; i < n; i++)
                {
                    string name = s.GetPropertyName(i);
                    if (!m.HasProperty(name))
                        continue;
                    switch (s.GetPropertyType(i))
                    {
                        case ShaderPropertyType.Color:
                            props[name] = V(m.GetColor(name));
                            break;
                        case ShaderPropertyType.Vector:
                            props[name] = V(m.GetVector(name));
                            break;
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range:
                            props[name] = R(m.GetFloat(name));
                            break;
                        case ShaderPropertyType.Texture:
                            Texture t = m.GetTexture(name);
                            props[name] = t == null ? null : (object)new JObj { { "tex", TextureRef(t) }, { "scale", V(m.GetTextureScale(name)) }, { "offset", V(m.GetTextureOffset(name)) } };
                            break;
                    }
                }
            }
            // properties a material holds that its shader does not declare (set by code: the mod's _KKSU_* on materials)
            foreach (string name in m.GetTexturePropertyNames())
                if (!(props.Any(kv => kv.Key == name)))
                {
                    Texture t = m.GetTexture(name);
                    if (t != null)
                        props["~" + name] = TextureRef(t);
                }
            o["properties"] = props;
            return o;
        }

        internal JObj PreparedRenderers;

        // the renderers section's work spread over frames (see Run): yields after about 40 ms, stops after maxSeconds
        internal IEnumerator RenderersSteps(JObj into, float maxSeconds, BepInEx.Logging.ManualLogSource log)
        {
            var all = SceneObjects<Renderer>().ToList();
            var whole = Stopwatch.StartNew();
            var slice = Stopwatch.StartNew();
            var list = new List<object>();
            var materialsSeen = new Dictionary<Material, int>();
            var materials = new List<object>();
            int done = 0;
            bool cut = false;
            foreach (Renderer r in all)
            {
                if (whole.Elapsed.TotalSeconds > maxSeconds)
                {
                    cut = true;
                    break;
                }
                if (slice.ElapsedMilliseconds > 40)
                {
                    yield return null;
                    slice.Reset();
                    slice.Start();
                }
                if (r == null)
                    continue;
                list.Add(RendererInfo(r, materialsSeen, materials));
                done++;
            }
            into["renderers"] = list;
            into["materials"] = materials;
            if (cut)
            {
                into["truncated"] = true;
                into["of"] = all.Count;
                log.LogWarning("KKSR Probe: renderers cut short after " + maxSeconds.ToString("0") + " s: " + done + " of " + all.Count);
            }
        }

        private JObj RendererInfo(Renderer r, Dictionary<Material, int> materialsSeen, List<object> materials)
        {
            var o = new JObj
            {
                { "path", PathOf(r.transform) },
                { "type", r.GetType().Name },
                { "layer", r.gameObject.layer },
                { "active", r.gameObject.activeInHierarchy },
                { "enabled", r.enabled },
                { "forceRenderingOff", r.forceRenderingOff },
                { "shadowCasting", r.shadowCastingMode },
                { "receiveShadows", r.receiveShadows },
                { "sortingOrder", r.sortingOrder },
                { "lightmapIndex", r.lightmapIndex },
                { "staticBatch", r.isPartOfStaticBatch },
                { "bounds", V(r.bounds) },
            };
            ChaControl owner = FindOwnerInactive(r.transform);
            o["character"] = owner == null ? null : PathOf(owner.transform);
            Mesh mesh = null;
            if (r is SkinnedMeshRenderer smr)
            {
                mesh = smr.sharedMesh;
                o["bones"] = smr.bones == null ? 0 : smr.bones.Length;
                o["rootBone"] = smr.rootBone == null ? null : smr.rootBone.name;
                o["quality"] = smr.quality;
                o["updateWhenOffscreen"] = smr.updateWhenOffscreen;
                if (mesh != null && mesh.blendShapeCount > 0)
                {
                    var weights = new JObj();
                    for (int i = 0; i < mesh.blendShapeCount; i++)
                    {
                        float w = smr.GetBlendShapeWeight(i);
                        if (Math.Abs(w) > 1e-4f)
                            weights[mesh.GetBlendShapeName(i)] = R(w);
                    }
                    o["blendShapes"] = weights;
                }
            }
            else if (r is MeshRenderer)
            {
                MeshFilter mf = r.GetComponent<MeshFilter>();
                mesh = mf == null ? null : mf.sharedMesh;
            }
            else if (r is ParticleSystemRenderer psr)
                o["renderMode"] = psr.renderMode;
            if (mesh != null)
                o["mesh"] = MeshInfo(mesh, r.isPartOfStaticBatch);
            var mats = new List<object>();
            foreach (Material m in r.sharedMaterials)
            {
                if (m == null)
                {
                    mats.Add(null);
                    continue;
                }
                if (!materialsSeen.TryGetValue(m, out int index))
                {
                    index = materials.Count;
                    materialsSeen[m] = index;
                    JObj info = MaterialInfo(m);
                    info["index"] = index;
                    materials.Add(info);
                }
                mats.Add(index);
            }
            o["materials"] = mats;
            return o;
        }

        private JObj Renderers()
        {
            var list = new List<object>();
            var materialsSeen = new Dictionary<Material, int>();
            var materials = new List<object>();
            foreach (Renderer r in SceneObjects<Renderer>())
                list.Add(RendererInfo(r, materialsSeen, materials));
            return new JObj { { "renderers", list }, { "materials", materials } };
        }

        private static ChaControl FindOwnerInactive(Transform t)
        {
            for (; t != null; t = t.parent)
            {
                ChaControl c = t.GetComponent<ChaControl>();
                if (c != null)
                    return c;
            }
            return null;
        }

        private static JObj MeshInfo(Mesh mesh, bool staticBatch)
        {
            var o = new JObj
            {
                { "name", mesh.name },
                { "vertices", mesh.vertexCount },
                { "subMeshes", mesh.subMeshCount },
                { "readable", mesh.isReadable },
                { "blendShapes", mesh.blendShapeCount },
                { "bounds", V(mesh.bounds) },
            };
            // never Mesh.vertices on a mesh without CPU data or in a static batch: that crashes KKS (room meshes)
            if (mesh.isReadable && !staticBatch && mesh.vertexCount > 0 && mesh.vertexCount < 400000)
            {
                try
                {
                    using (var sha = SHA1.Create())
                    {
                        Vector3[] v = mesh.vertices;
                        var bytes = new byte[v.Length * 12];
                        for (int i = 0; i < v.Length; i++)
                        {
                            Buffer.BlockCopy(BitConverter.GetBytes(v[i].x), 0, bytes, i * 12, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(v[i].y), 0, bytes, i * 12 + 4, 4);
                            Buffer.BlockCopy(BitConverter.GetBytes(v[i].z), 0, bytes, i * 12 + 8, 4);
                        }
                        sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
                        int[] tri = mesh.triangles;
                        var tb = new byte[tri.Length * 4];
                        Buffer.BlockCopy(tri, 0, tb, 0, tb.Length);
                        sha.TransformFinalBlock(tb, 0, tb.Length);
                        o["hash"] = BitConverter.ToString(sha.Hash, 0, 8).Replace("-", "").ToLowerInvariant();
                    }
                }
                catch (Exception e)
                {
                    o["hash"] = "error: " + e.Message;
                }
            }
            return o;
        }

        // ---------------------------------------------------------------- textures

        private List<object> Textures()
        {
            // every texture the other sections referred to; if only this section was asked for, walk the renderers first
            if (_textures.Count == 0)
            {
                Renderers();
                Environment();
                Globals();
            }
            var list = new List<object>();
            RenderTexture rt = RenderTexture.GetTemporary(_thumb, _thumb, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var read = new Texture2D(_thumb, _thumb, TextureFormat.RGBA32, false, true);
            RenderTexture before = RenderTexture.active;
            int hashed = 0;
            try
            {
                foreach (var kv in _textures.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    Texture t = kv.Value;
                    var o = new JObj { { "id", kv.Key } };
                    if (t == null)
                    {
                        o["destroyed"] = true;
                        list.Add(o);
                        continue;
                    }
                    o["type"] = t.GetType().Name;
                    o["dimension"] = t.dimension;
                    o["filter"] = t.filterMode;
                    o["wrap"] = t.wrapMode;
                    o["aniso"] = t.anisoLevel;
                    o["mipBias"] = R(t.mipMapBias);
                    if (t is Texture2D t2)
                    {
                        o["mips"] = t2.mipmapCount;
                        o["readable"] = t2.isReadable;
                    }
                    else if (t is RenderTexture r)
                    {
                        o["mips"] = r.useMipMap;
                        o["sRGB"] = r.sRGB;
                        o["antiAliasing"] = r.antiAliasing;
                    }
                    // a thumbnail's bytes: the same picture in both programs hashes the same; a change anywhere coarser than a
                    // thumbnail texel shows. Only 2D textures (cubes, arrays and 3D are listed, not hashed)
                    if (t.dimension == TextureDimension.Tex2D && hashed < _maxTextures)
                    {
                        try
                        {
                            Graphics.Blit(t, rt);
                            RenderTexture.active = rt;
                            read.ReadPixels(new Rect(0, 0, _thumb, _thumb), 0, 0, false);
                            read.Apply(false, false);
                            byte[] px = read.GetRawTextureData();
                            using (var sha = SHA1.Create())
                                o["hash"] = BitConverter.ToString(sha.ComputeHash(px), 0, 8).Replace("-", "").ToLowerInvariant();
                            double r0 = 0, g0 = 0, b0 = 0, a0 = 0;
                            for (int i = 0; i < px.Length; i += 4)
                            {
                                r0 += px[i];
                                g0 += px[i + 1];
                                b0 += px[i + 2];
                                a0 += px[i + 3];
                            }
                            double n = px.Length / 4 * 255.0;
                            o["mean"] = new object[] { R((float)(r0 / n)), R((float)(g0 / n)), R((float)(b0 / n)), R((float)(a0 / n)) };
                            hashed++;
                        }
                        catch (Exception e)
                        {
                            o["hash"] = "error: " + e.Message;
                        }
                    }
                    list.Add(o);
                }
            }
            finally
            {
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                UnityEngine.Object.Destroy(read);
            }
            return list;
        }

        // ---------------------------------------------------------------- characters and scripts

        private List<object> Characters()
        {
            var list = new List<object>();
            foreach (ChaControl c in SceneObjects<ChaControl>())
            {
                var o = new JObj
                {
                    { "path", PathOf(c.transform) },
                    { "active", c.gameObject.activeInHierarchy },
                    { "name", c.fileParam?.fullname },
                    { "card", c.chaFile?.charaFileName },
                    { "sex", (int)c.sex },
                    { "chaID", c.chaID },
                    { "loadNo", c.loadNo },
                    { "hiPoly", c.hiPoly },
                    { "loadEnd", c.loadEnd },
                    { "visibleAll", c.visibleAll },
                    { "coordinateType", c.fileStatus?.coordinateType },
                    { "clothesState", c.fileStatus?.clothesState?.Select(b => (object)(int)b).ToList() },
                    { "position", V(c.transform.position) },
                    { "rotation", V(c.transform.rotation) },
                };
                GameObject bones = c.objBodyBone;
                if (bones != null)
                {
                    var b = new JObj();
                    string rootPath = PathOf(bones.transform);
                    foreach (Transform t in bones.GetComponentsInChildren<Transform>(true))
                    {
                        string p = PathOf(t);
                        string key = p.Length > rootPath.Length ? p.Substring(rootPath.Length + 1) : ".";
                        b[key] = new object[] { V(t.localPosition), V(t.localRotation), V(t.localScale) };
                    }
                    o["bones"] = b;
                }
                o["components"] = c.GetComponents<MonoBehaviour>().Where(m => m != null).Select(m => (object)(m.GetType().FullName + (m.enabled ? "" : " (off)"))).ToList();
                list.Add(o);
            }
            return list;
        }

        private JObj Scripts()
        {
            // live MonoBehaviours by type: what runs in this frame, and how many of each (finds systems one side lacks)
            var counts = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
            foreach (MonoBehaviour m in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (m == null || !m.gameObject.scene.IsValid())
                    continue;
                string key = m.GetType().FullName + " [" + m.GetType().Assembly.GetName().Name + "]";
                if (!counts.TryGetValue(key, out int[] c))
                    counts[key] = c = new int[3];
                c[0]++;
                if (m.gameObject.activeInHierarchy)
                    c[1]++;
                if (m.isActiveAndEnabled)
                    c[2]++;
            }
            var o = new JObj();
            foreach (var kv in counts)
                o[kv.Key] = new JObj { { "objects", kv.Value[0] }, { "active", kv.Value[1] }, { "running", kv.Value[2] } };
            return o;
        }
    }
}
