// KKS RT render bot 0.7.0: the scripted API (2026-11-04): the bot's operations called from scripts instead of new
// bot code for every experiment, the scripts auditable (what a script will do readable at its head) and reusable; H strictly
// apart from everything else (fully undressing, H scenes, positions, motions, thrusting, ejaculation and every body fluid
// fired: its own module, its own Python class, its own documents in docs/bot_h).
//
// The game started with  -rtbot-serve <session folder>  (run_jobs.ps1 -Serve; tools\rtbot\kksbot is the Python side) waits on
// the title for commands. A command is a file  <session>\inbox\<n>.json  (n = 1, 2, 3 ... written whole, then renamed into
// place), {"id": n, "client": name, "command": name, "args": {...}}; its answer  <session>\outbox\<n>.json, {"id", "ok",
// "error", "result"}. One at a time, in order. Every command and its outcome also goes to <session>\audit.jsonl and run.log.
// No network: files only.
//
// A script first says who it is and what it will use ("hello": its file and that file's SHA-256, its modules, its
// capabilities); a command of a module or needing a capability it did not declare is refused. Modules: core (everything
// not H) and h. Capabilities: config (the bridge's settings changed, put back when the script says bye or the session ends),
// fluids (body fluids fired: h only).
//
// The commands are the methods marked [BotCommand] below; tools\rtbot\gen_api.py writes docs/bot/API.md (core) and
// docs/bot_h/API.md (h) from these marks, so the reference is the code's own.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRtBot
{
    [AttributeUsage(AttributeTargets.Method)]
    internal sealed class BotCommandAttribute : Attribute
    {
        public readonly string Name;
        public string Module = "core";
        public string Caps = "";
        public string Doc = "";

        public BotCommandAttribute(string name)
        {
            Name = name;
        }
    }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    internal sealed class BotParamAttribute : Attribute
    {
        public readonly string Name, Type;
        public string Default = "", Unit = "", Doc = "";

        public BotParamAttribute(string name, string type)
        {
            Name = name;
            Type = type;
        }
    }

    // one command as it runs: its arguments, its result, and who sent it
    internal sealed class BotCall
    {
        public long Id;
        public string Client, Command;
        public Dictionary<string, object> Args = new Dictionary<string, object>();
        public readonly Dictionary<string, object> Result = new Dictionary<string, object>();
        public string Error;

        public bool Has(string name) => Args.ContainsKey(name) && Args[name] != null;

        public string Str(string name, string fallback = null) =>
            Has(name) ? Convert.ToString(Args[name], CultureInfo.InvariantCulture) : fallback;

        public double Num(string name, double fallback) =>
            Has(name) ? Convert.ToDouble(Args[name], CultureInfo.InvariantCulture) : fallback;

        public bool Flag(string name, bool fallback) =>
            Has(name) ? (Args[name] is bool b ? b : Convert.ToString(Args[name], CultureInfo.InvariantCulture) is string t && (t == "1" || t.ToLowerInvariant() == "true")) : fallback;

        public string Need(string name)
        {
            string v = Str(name);
            if (string.IsNullOrEmpty(v))
                throw new ArgumentException("missing argument '" + name + "'");
            return v;
        }
    }

    public partial class RtBot
    {
        private static readonly string[] Modules = { "core", "h" };
        // keep (2026-11-17): a scene command with the kept scene's keys keeps it (the standalone renderer's KKSBOT_INSTANCE_KEEP)
        // keepmap (2026-12-11, WP9 9D): a main-game scene command whose keys differ from the kept scene's only in its member=
        // lines keeps the map and swaps the group (RtBot.SwapGroup; the standalone renderer's KKSBOT_INSTANCE_KEEPMAP)
        private static readonly string[] Capabilities = { "config", "fluids", "keep", "keepmap" };

        private sealed class Client
        {
            public string Name, Script, Sha256;
            public HashSet<string> Modules = new HashSet<string>(), Caps = new HashSet<string>();
            public readonly List<KeyValuePair<ConfigEntryBase, object>> Held = new List<KeyValuePair<ConfigEntryBase, object>>();
        }

        private sealed class Command
        {
            public MethodInfo Method;
            public BotCommandAttribute Mark;
            public BotParamAttribute[] Params;
        }

        private string _inbox, _outbox, _auditPath;
        private long _nextCommand = 1;
        private float _idleLimit = 600f, _lastCommandAt, _nextWaiterCheck;
        private bool _stopServing;
        // 2026-11-12 (runs kept waiting for the render queue): a run waiting for the lock leaves a mark in this
        // folder (run_jobs.ps1, rewritten every 2 s while it waits); a session with no command for YieldAfter s then ends for it
        // instead of holding the one game until its idle limit. A script sends its commands back to back, so only a session
        // left open between experiments (a script attached by hand, a forgotten one) gives way
        // 2026-12-16: under the shared state root (KKS_STATE_ROOT, which run_jobs.ps1 / launch.py hand to the game: tools\kks_paths);
        // without it there is no such folder and nothing gives way
        internal static readonly string WaitingFolder = StateRoot().Length == 0 ? "" : StateRoot() + "\\.rtbot_waiting";

        // the shared state root: KKS_STATE_ROOT, else stateRoot in %USERPROFILE%\.kksrt\paths.json (a game started by an older script)
        private static string StateRoot()
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("KKS_STATE_ROOT");
                if (string.IsNullOrEmpty(root))
                {
                    string file = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kksrt"), "paths.json");
                    if (File.Exists(file))
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(File.ReadAllText(file), "\"stateRoot\"\\s*:\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                        if (m.Success)
                            root = m.Groups[1].Value.Replace("\\\\", "\\");
                    }
                }
                return string.IsNullOrEmpty(root) ? "" : root.TrimEnd('\\', '/');
            }
            catch (Exception)
            {
                return "";
            }
        }
        private const float YieldAfter = 120f;
        private const float ReadyLimit = 300f; // 2026-11-12: the title (or the studio's scene system) within 5 minutes of the start

        private static string RunWaiting()
        {
            try
            {
                if (WaitingFolder.Length == 0 || !Directory.Exists(WaitingFolder))
                    return null;
                foreach (string mark in Directory.GetFiles(WaitingFolder, "*.txt"))
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(mark)).TotalSeconds < 30.0)
                        return File.ReadAllText(mark).Trim();
            }
            catch (Exception) { }
            return null;
        }
        private readonly Dictionary<string, Client> _clients = new Dictionary<string, Client>();
        private Dictionary<string, Command> _commands;

        private void AwakeServe(string dir)
        {
            _instance = this;
            _start = Time.realtimeSinceStartup;
            _outDir = dir;
            _quit = true;
            _timeout = 3f * 3600f;
            try
            {
                Directory.CreateDirectory(_outDir);
                _inbox = Path.Combine(_outDir, "inbox");
                _outbox = Path.Combine(_outDir, "outbox");
                Directory.CreateDirectory(_inbox);
                Directory.CreateDirectory(_outbox);
                _auditPath = Path.Combine(_outDir, "audit.jsonl");
                _log = new StreamWriter(Path.Combine(_outDir, "run.log"), true, new UTF8Encoding(false)) { AutoFlush = true };
                string session = Path.Combine(_outDir, "session.json");
                if (File.Exists(session) && MiniJson.Parse(File.ReadAllText(session, Encoding.UTF8)) is Dictionary<string, object> s)
                {
                    if (s.TryGetValue("background", out object b) && b is bool bg)
                        _background = bg;
                    if (s.TryGetValue("idle", out object idle) && idle != null)
                        _idleLimit = Convert.ToSingle(idle, CultureInfo.InvariantCulture);
                    if (s.TryGetValue("timeout", out object timeout) && timeout != null)
                        _timeout = Convert.ToSingle(timeout, CultureInfo.InvariantCulture);
                }
                _commands = new Dictionary<string, Command>();
                foreach (MethodInfo m in typeof(RtBot).GetMethods(Any))
                {
                    var mark = (BotCommandAttribute)Attribute.GetCustomAttribute(m, typeof(BotCommandAttribute));
                    if (mark != null)
                        _commands[mark.Name] = new Command { Method = m, Mark = mark, Params = (BotParamAttribute[])Attribute.GetCustomAttributes(m, typeof(BotParamAttribute)) };
                }
            }
            catch (Exception e)
            {
                Logger.LogError("render bot: session " + dir + " not usable: " + e.Message);
                enabled = false;
                return;
            }
            Log("render bot " + Version + ", serving scripts from " + _outDir + " (" + _commands.Count + " commands; idle limit " + _idleLimit.ToString("0") + " s)");
            BlockSaves();
            Camera.onPreCull += PinCamera;
            AudioListener.volume = 0f;
            Application.runInBackground = true;
            StartCoroutine(Guard(Serve()));
        }

        // 2026-11-11: the studio (CharaStudio.exe, run_jobs.ps1 -Studio): the same bot, no title there
        internal static bool InStudio => Application.productName.IndexOf("Studio", StringComparison.OrdinalIgnoreCase) >= 0;

        private IEnumerator Serve()
        {
            // 2026-11-12 (a studio left in its Init scene held the render lock for an hour, the bot waiting for it):
            // not ready within ReadyLimit s - logged, the game ended (Guard -> Finish -> its own way out); kksbot gives up likewise
            float readySince = Time.realtimeSinceStartup;
            if (InStudio)
            {
                // ready once the studio's scene system is up
                while (FindObjectOfType<Studio.Studio>() == null)
                {
                    if (Time.realtimeSinceStartup - readySince > ReadyLimit)
                    {
                        Log("ERROR not ready after " + ReadyLimit.ToString("0") + " s (the studio's scene system never came; scene " +
                            UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + "): the session ends");
                        yield break;
                    }
                    yield return null;
                }
                yield return new WaitForSecondsRealtime(3f);
            }
            else
                while (FindObjectOfType<TitleScene>() == null && !HostIdle || Loading)
                {
                    if (Time.realtimeSinceStartup - readySince > ReadyLimit)
                    {
                        Log("ERROR not ready after " + ReadyLimit.ToString("0") + " s (no title; scene " +
                            UnityEngine.SceneManagement.SceneManager.GetActiveScene().name + ", loading " + Loading + "): the session ends");
                        yield break;
                    }
                    yield return null;
                }
            yield return new WaitForSecondsRealtime(0.5f);
            ApplySessionUpscale(); // 2026-11-12: the session's super resolution (BotUpscale.cs), before the first command
            _phase = "serving";
            WriteJson(Path.Combine(_outDir, "ready.json"), new Dictionary<string, object>
            {
                { "version", Version }, { "pid", System.Diagnostics.Process.GetCurrentProcess().Id }, { "commands", _commands.Count },
                { "superResolution", UpscaleState() }
            });
            Log("title reached: ready for commands");
            _lastCommandAt = Time.realtimeSinceStartup;
            while (!_stopServing)
            {
                string file = Path.Combine(_inbox, _nextCommand + ".json");
                if (!File.Exists(file))
                {
                    if (Time.realtimeSinceStartup - _lastCommandAt > _idleLimit)
                    {
                        Log("no command for " + _idleLimit.ToString("0") + " s: the session ends");
                        break;
                    }
                    if (Time.realtimeSinceStartup - _lastCommandAt > YieldAfter && Time.realtimeSinceStartup >= _nextWaiterCheck)
                    {
                        _nextWaiterCheck = Time.realtimeSinceStartup + 2f;
                        string waiting = RunWaiting();
                        if (waiting != null)
                        {
                            Log("no command for " + (Time.realtimeSinceStartup - _lastCommandAt).ToString("0") + " s and another render run waits (" +
                                waiting + "): the session ends for it");
                            break;
                        }
                    }
                    yield return new WaitForSecondsRealtime(0.1f);
                    continue;
                }
                var call = new BotCall { Id = _nextCommand };
                _nextCommand++;
                IEnumerator run = null;
                try
                {
                    var request = MiniJson.Parse(File.ReadAllText(file, Encoding.UTF8)) as Dictionary<string, object>;
                    if (request == null)
                        throw new ArgumentException("not a JSON object");
                    call.Client = request.TryGetValue("client", out object c) ? Convert.ToString(c, CultureInfo.InvariantCulture) : "";
                    call.Command = request.TryGetValue("command", out object n) ? Convert.ToString(n, CultureInfo.InvariantCulture) : "";
                    if (request.TryGetValue("args", out object a) && a is Dictionary<string, object> args)
                        call.Args = args;
                    run = Admit(call);
                    BeginCommand(call); // 2026-11-12: the heartbeat names it, with its limit (BotWatchdog.cs)
                }
                catch (Exception e)
                {
                    call.Error = e.Message;
                }
                if (run != null)
                {
                    while (true)
                    {
                        object current;
                        try
                        {
                            if (!run.MoveNext())
                                break;
                            current = run.Current;
                        }
                        catch (Exception e)
                        {
                            Log("ERROR in " + call.Command + ": " + e);
                            call.Error = e.Message;
                            break;
                        }
                        yield return current;
                    }
                }
                TellHost("Unseen", false);
                Answer(call);
                EndCommand();
                _lastCommandAt = Time.realtimeSinceStartup;
            }
            IEnumerator last = WaitWrites();
            while (last.MoveNext())
                yield return last.Current;
            Time.captureFramerate = 0; // 2026-11-11: a capture rate a script left (capturefps)
            Time.timeScale = 1f; // (a held game a script left: timescale)
            foreach (Client client in _clients.Values.ToList())
                PutBack(client);
            _job = null;
        }

        // the command as asked, if its sender may: its module and capabilities declared ("hello" itself always)
        private IEnumerator Admit(BotCall call)
        {
            if (!_commands.TryGetValue(call.Command, out Command command))
                throw new ArgumentException("no command '" + call.Command + "' (the command list: api)");
            if (command.Mark.Name != "hello")
            {
                if (!_clients.TryGetValue(call.Client, out Client client))
                    throw new InvalidOperationException("'" + call.Client + "' has not said hello (its script, modules and capabilities)");
                if (!client.Modules.Contains(command.Mark.Module))
                    throw new InvalidOperationException(call.Command + " is in the " + command.Mark.Module + " module, which " + call.Client + " did not open");
                foreach (string cap in Caps(command.Mark.Caps))
                    if (!client.Caps.Contains(cap))
                        throw new InvalidOperationException(call.Command + " needs the capability '" + cap + "', which " + call.Client + " did not declare");
            }
            Log("command " + call.Id + " from " + call.Client + ": " + call.Command + " " + MiniJson.Write(call.Args));
            if (_scene != null && !SceneSafe.Contains(call.Command) && !_sceneTouched)
            {
                _sceneTouched = true;
                Log("the kept scene changed by " + call.Command + ": the next scene command loads it anew");
            }
            return (IEnumerator)command.Method.Invoke(this, new object[] { call });
        }

        private static IEnumerable<string> Caps(string list) => list.Split(',').Select(x => x.Trim()).Where(x => x.Length > 0);

        private void Answer(BotCall call)
        {
            var answer = new Dictionary<string, object>
            {
                { "id", call.Id }, { "ok", call.Error == null }, { "error", call.Error }, { "result", call.Result }
            };
            WriteJson(Path.Combine(_outbox, call.Id + ".json"), answer);
            var audit = new Dictionary<string, object>
            {
                { "id", call.Id }, { "time", DateTime.Now.ToString("s", CultureInfo.InvariantCulture) }, { "client", call.Client },
                { "command", call.Command }, { "args", call.Args }, { "ok", call.Error == null }, { "error", call.Error }
            };
            File.AppendAllText(_auditPath, MiniJson.Write(audit) + "\n", new UTF8Encoding(false));
            if (call.Error != null)
                Log("command " + call.Id + " refused or failed: " + call.Error);
        }

        private static void WriteJson(string path, object value)
        {
            string temp = path + ".tmp";
            File.WriteAllText(temp, MiniJson.Write(value), new UTF8Encoding(false));
            // 2026-11-13: replaced in one step (a reader never finds the file missing: the watchdog took a missing heartbeat's
            // time, 1601, for a game stood still for 426 years and ended it)
            if (File.Exists(path))
                File.Replace(temp, path, null);
            else
                File.Move(temp, path);
        }

        // the settings a script changed, back as they were
        private void PutBack(Client client)
        {
            for (int i = client.Held.Count - 1; i >= 0; i--)
            {
                client.Held[i].Key.BoxedValue = client.Held[i].Value;
                Log("put back: " + client.Held[i].Key.Definition.Key + " = " + client.Held[i].Value);
            }
            client.Held.Clear();
            if (_exposureForcedBy == client.Name)
            {
                _forcedExposure = -1f;
                _exposureForcedBy = null;
                Log("put back: the eye adapts again");
            }
            if (_rayFrameBy == client.Name)
            {
                _rayFrame = 0;
                _rayFrameBy = null;
                Log("put back: the converged still's rays begin at whatever frame they are at");
            }
            PutBackEffects(client.Name); // 2026-11-13: camera_effect's changes (BotCamera.cs)
            StopPan("bye"); // 2026-11-13: and a pan the script left running
        }

        // ---- the core module

        [BotCommand("hello", Doc = "A script's first command: who it is, and what it will use. Commands of a module it did not open, or " +
                                   "needing a capability it did not declare, are refused. The Python classes send it themselves.")]
        [BotParam("script", "string", Doc = "the script's file")]
        [BotParam("sha256", "string", Doc = "the script file's SHA-256, for the audit")]
        [BotParam("modules", "list of string", Default = "[\"core\"]", Doc = "core (everything not H); h (fully undressing, H scenes, positions, motions, body fluids)")]
        [BotParam("caps", "list of string", Default = "[]", Doc = "config (bridge settings changed for the script, put back after); fluids (body fluids fired, h only)")]
        private IEnumerator CmdHello(BotCall call)
        {
            var client = new Client { Name = call.Client, Script = call.Str("script", ""), Sha256 = call.Str("sha256", "") };
            client.Modules.Add("core");
            if (call.Args.TryGetValue("modules", out object m) && m is List<object> modules)
                foreach (object x in modules)
                {
                    string name = Convert.ToString(x, CultureInfo.InvariantCulture);
                    if (!Modules.Contains(name))
                        throw new ArgumentException("no module '" + name + "' (" + string.Join(", ", Modules) + ")");
                    client.Modules.Add(name);
                }
            if (call.Args.TryGetValue("caps", out object c) && c is List<object> caps)
                foreach (object x in caps)
                {
                    string name = Convert.ToString(x, CultureInfo.InvariantCulture);
                    if (!Capabilities.Contains(name))
                        throw new ArgumentException("no capability '" + name + "' (" + string.Join(", ", Capabilities) + ")");
                    if (name == "fluids" && !client.Modules.Contains("h"))
                        throw new ArgumentException("the capability fluids belongs to the h module");
                    client.Caps.Add(name);
                }
            if (_clients.TryGetValue(call.Client, out Client before))
                PutBack(before);
            _clients[call.Client] = client;
            Log("hello from " + call.Client + ": " + client.Script + " (sha256 " + client.Sha256 + "), modules " +
                string.Join(", ", client.Modules.ToArray()) + ", capabilities " + (client.Caps.Count > 0 ? string.Join(", ", client.Caps.ToArray()) : "none"));
            call.Result["version"] = Version;
            call.Result["modules"] = client.Modules.Cast<object>().ToList();
            call.Result["caps"] = client.Caps.Cast<object>().ToList();
            // 2026-11-13 (the check against polluted settings): the settings that decide which renderer draws the picture
            // and its whole brightness, where they are not at their clean value - a killed run left the reference path tracer on
            // and Exposure 4 behind, and three lines' pictures were judged before anyone saw it (BotRenderCheck.cs)
            List<string> dirty = RenderSettingsOffDefault();
            call.Result["renderSettingsDirty"] = dirty.ConvertAll(x => (object)x);
            if (dirty.Count > 0)
                Log("hello: WARNING the game's render settings are not clean: " + string.Join("; ", dirty.ToArray()) +
                    " (the script decides; renderclean puts them back)");
            yield break;
        }

        [BotCommand("bye", Doc = "The script is done: the settings it changed put back. The session goes on for the next script.")]
        private IEnumerator CmdBye(BotCall call)
        {
            if (_clients.TryGetValue(call.Client, out Client client))
            {
                PutBack(client);
                _clients.Remove(call.Client);
            }
            yield break;
        }

        [BotCommand("ping", Doc = "The bot's version, where the game is (title, or the scene's name) and the scripts said hello.")]
        private IEnumerator CmdPing(BotCall call)
        {
            call.Result["version"] = Version;
            call.Result["scene"] = FindObjectOfType<TitleScene>() != null ? "title" : UnityEngine.SceneManagement.SceneManager.GetActiveScene().name;
            call.Result["clients"] = _clients.Keys.Cast<object>().ToList();
            call.Result["frame"] = Time.frameCount;
            yield break;
        }

        [BotCommand("api", Doc = "Every command: its module, capabilities, parameters (the reference gen_api.py writes as documents).")]
        private IEnumerator CmdApi(BotCall call)
        {
            var list = new List<object>();
            foreach (Command c in _commands.Values.OrderBy(x => x.Mark.Module).ThenBy(x => x.Mark.Name))
                list.Add(new Dictionary<string, object>
                {
                    { "name", c.Mark.Name }, { "module", c.Mark.Module }, { "caps", c.Mark.Caps }, { "doc", c.Mark.Doc },
                    { "params", c.Params.Select(p => (object)new Dictionary<string, object> { { "name", p.Name }, { "type", p.Type }, { "default", p.Default }, { "unit", p.Unit }, { "doc", p.Doc } }).ToList() }
                });
            call.Result["commands"] = list;
            yield break;
        }

        [BotCommand("wait", Doc = "Waits this long (real time; the game runs on).")]
        [BotParam("seconds", "number", Unit = "s")]
        private IEnumerator CmdWait(BotCall call)
        {
            yield return new WaitForSecondsRealtime((float)call.Num("seconds", 1.0));
        }

        [BotCommand("title", Doc = "Back to the title (where every job starts), the scene's characters let go.")]
        private IEnumerator CmdTitle(BotCall call)
        {
            IEnumerator leave = LeaveScene();
            while (leave.MoveNext())
                yield return leave.Current;
            // 2026-12-13 (WP9 9B): the title was only where the next load began; the host's stage needs none (the maker and H
            // scenes still go there themselves)
            IEnumerator title = HostIdle ? new object[0].GetEnumerator() : ToTitle(false);
            while (title.MoveNext())
                yield return title.Current;
            DropKeptGroup();
        }

        // 2026-12-11 (WP9 9C, the standalone line): back to the title between scenes. In the game (and run_jobs) the way it
        // always was: a fade out and in, 1 s, the title loaded, 0.5 s. With -rtbot-fast (the standalone renderer's instances):
        // no fade, and the fixed waits are conditions - the request taken (the loading begun or the title there, at most 1 s),
        // the title loaded, then two frames for its Start. 4-person scene changes spent about 4 s here (12-11 log)
        private static readonly bool FastTitleOff = Environment.GetEnvironmentVariable("KKSBOT_FAST_TITLE") == "0"; // the A/B's old way

        private IEnumerator ToTitle(bool settle)
        {
            bool Fast = (RtBot.Fast || ShortWaits) && !FastTitleOff; // 2026-12-12: every instance, not the 1080p ones only
            if (FindObjectOfType<TitleScene>() == null)
            {
                Manager.Scene.LoadReserveAsyncForget(new Manager.Scene.Data { levelName = "Title", isFade = !Fast, fadeType = FadeCanvas.Fade.InOut }, false);
                if (Fast)
                {
                    float asked = Time.realtimeSinceStartup;
                    while (!Loading && FindObjectOfType<TitleScene>() == null && Time.realtimeSinceStartup - asked < 1f)
                        yield return null;
                }
                else
                    yield return new WaitForSecondsRealtime(1f);
            }
            while (FindObjectOfType<TitleScene>() == null || Loading)
                yield return null;
            if (!settle)
                yield break;
            if (Fast)
            {
                yield return null;
                yield return null;
            }
            else
                yield return new WaitForSecondsRealtime(0.5f);
        }

        [BotCommand("set", Caps = "config", Doc = "A bridge setting (its BepInEx config) changed until the script says bye (or sets it again).")]
        [BotParam("section", "string", Doc = "the config's section, e.g. Unified lighting")]
        [BotParam("key", "string", Doc = "the setting's name as the config file has it")]
        [BotParam("value", "string", Doc = "as the config file would have it")]
        private IEnumerator CmdSet(BotCall call)
        {
            string section = call.Need("section"), key = call.Need("key");
            if (FluidSetting(section, key))
                throw new InvalidOperationException(section + "|" + key + " fires body fluids: the h module's (HBot.set_fluid)");
            HoldSetting(call, section, key);
            yield break;
        }

        // 2026-12-13 (a slider that does nothing may be the panel's connection): the players' settings panel driven as a
        // hand drives it, and the web panel's address for a script to post to
        private object PlayersPanel(out MonoBehaviour bridge)
        {
            bridge = FindObjectsOfType<MonoBehaviour>().FirstOrDefault(b => b != null && b.GetType().Name == "RtBridgePlugin");
            object panel = bridge?.GetType().GetField("_controlPanel", Any)?.GetValue(bridge);
            if (panel == null)
                throw new InvalidOperationException("the bridge's settings panel is not there");
            return panel;
        }

        [BotCommand("panellist", Doc = "The players' settings panel (F7) as it stands in the rendering style in force: every control with its " +
                                       "category, label, the config entry it writes (section, key), value, default, whether the style shows " +
                                       "it (shown), whether a hand can move it (movable: not greyed), its kind of control and a slider's " +
                                       "range and step. Result: controls (a list), web (the web panel's address with its token).")]
        private IEnumerator CmdPanelList(BotCall call)
        {
            object panel = PlayersPanel(out MonoBehaviour bridge);
            var rows = (List<Dictionary<string, object>>)panel.GetType().GetMethod("Listing", Any).Invoke(panel, null);
            call.Result["controls"] = rows.Cast<object>().ToList();
            object web = bridge.GetType().GetField("_web", Any)?.GetValue(bridge);
            call.Result["web"] = web?.GetType().GetProperty("Url", Any)?.GetValue(web, null) as string ?? "";
            yield break;
        }

        [BotCommand("panelset", Caps = "config", Doc = "A setting changed through the players' settings panel as a hand on its control changes " +
                                                       "it: found by its label among what the style in force shows, a slider's range and step " +
                                                       "applied; refused with the reason when the panel shows no such control, or it is greyed, " +
                                                       "or it is text only. Held until the script says bye. Result: section, key, asked, value.")]
        [BotParam("label", "string", Doc = "the control's label as the panel shows it")]
        [BotParam("value", "string", Doc = "the value (a number, true / false, a choice's English name)")]
        private IEnumerator CmdPanelSet(BotCall call)
        {
            string label = call.Need("label"), value = call.Need("value");
            object panel = PlayersPanel(out MonoBehaviour bridge);
            var rows = (List<Dictionary<string, object>>)panel.GetType().GetMethod("Listing", Any).Invoke(panel, null);
            Dictionary<string, object> row = rows.FirstOrDefault(r => (string)r["label"] == label && (bool)r["shown"]);
            ConfigEntryBase entry = row != null ? BridgeConfig((string)row["section"], (string)row["key"]) : null;
            if (entry != null && FluidSetting(entry.Definition.Section, entry.Definition.Key))
                throw new InvalidOperationException(label + " fires body fluids: the h module's");
            object before = entry?.BoxedValue;
            Dictionary<string, object> done;
            try
            {
                done = (Dictionary<string, object>)panel.GetType().GetMethod("SetAsPanel", Any).Invoke(panel, new object[] { label, value });
            }
            catch (TargetInvocationException e)
            {
                throw new InvalidOperationException(e.InnerException?.Message ?? e.Message);
            }
            Client client = _clients[call.Client];
            if (entry != null && !client.Held.Any(h => h.Key == entry))
                client.Held.Add(new KeyValuePair<ConfigEntryBase, object>(entry, before));
            foreach (KeyValuePair<string, object> pair in done)
                call.Result[pair.Key] = pair.Value;
            yield break;
        }

        private void HoldSetting(BotCall call, string section, string key)
        {
            string value = call.Need("value");
            Client client = _clients[call.Client];
            ConfigEntryBase entry = BridgeConfig(section, key) ?? OtherPluginConfig(section, key) ??
                                    throw new ArgumentException("no bridge setting " + section + "|" + key);
            object before = entry.BoxedValue;
            entry.BoxedValue = TomlTypeConverter.ConvertToValue(value, entry.SettingType);
            if (!client.Held.Any(h => h.Key == entry))
                client.Held.Add(new KeyValuePair<ConfigEntryBase, object>(entry, before));
            call.Result["before"] = Convert.ToString(before, CultureInfo.InvariantCulture);
            call.Result["now"] = Convert.ToString(entry.BoxedValue, CultureInfo.InvariantCulture);
        }

        // ---- the h module (docs/bot_h): fully undressing, H scenes, positions, motions, thrusting, body fluids

        [BotCommand("fluid_set", Module = "h", Caps = "config,fluids", Doc = "A body-fluid setting (the liquid line's test jet, the H " +
                                                                           "liquids' tests, ejaculation) changed until the script says bye.")]
        [BotParam("section", "string", Doc = "the config's section, e.g. Liquid or Skin")]
        [BotParam("key", "string", Doc = "the setting's name, e.g. Test emitter")]
        [BotParam("value", "string", Doc = "as the config file would have it")]
        private IEnumerator CmdFluidSet(BotCall call)
        {
            string section = call.Need("section"), key = call.Need("key");
            if (!FluidSetting(section, key))
                throw new InvalidOperationException(section + "|" + key + " fires no body fluid: the core set");
            HoldSetting(call, section, key);
            yield break;
        }

        // 2026-11-17 (the standalone renderer line; docs/standalone/进度.md): the eye's adaptation stops anywhere inside its dead
        // zone, so two runs of the same shot differ by a few hundredths of a stop even with holdeye. A forced exposure (the
        // bridge's own test path, _KKSU_ForcedExposure: its eye's value replaced, everything after it as always) makes the
        // exposure part of the shot, not of its history. Put back when the script says bye or restore.
        private string _exposureForcedBy;

        // 2026-11-17 (the standalone renderer line; the bridge's test hook RTB_SetRayFrame): every
        // random number of the rays follows their frame number, counted from 0 at each fresh bridge, so two runs' stills that
        // began at different frames summed different samples - their difference was the stills' residual noise, two that began
        // close together summed nearly the same samples. The still's first frame traced at this frame number (even), the
        // histories dropped there: every run sums the same samples. Put back when the script says bye or restore.
        private string _rayFrameBy;

        [BotCommand("rayframe", Caps = "config", Doc = "The converged still's first frame traced at this ray frame number (the seed of the rays' " +
                                                       "random numbers; even, > 0; 0: as they come), until the script says bye. For stills compared run against run.")]
        [BotParam("value", "number", Doc = "the frame number (even, > 0), or 0 to let go")]
        private IEnumerator CmdRayFrame(BotCall call)
        {
            int v = (int)call.Num("value", 0.0);
            _rayFrame = v > 0 ? v & ~1 : 0;
            _rayFrameBy = v > 0 ? call.Client : null;
            Log("ray frame for the still " + (_rayFrame > 0 ? _rayFrame.ToString(CultureInfo.InvariantCulture) : "let go") + " by " + call.Client);
            yield return null;
            call.Result["rayFrame"] = _rayFrame;
        }

        [BotCommand("exposure", Caps = "config", Doc = "The eye's exposure forced to this value (the bridge's adapted exposure before its own " +
                                                      "Exposure factor; 0: the eye adapts again), until the script says bye. For repeatable stills.")]
        [BotParam("value", "number", Doc = "the adapted exposure to hold (> 0), or 0 to let go")]
        private IEnumerator CmdExposure(BotCall call)
        {
            float v = (float)call.Num("value", 0.0);
            _forcedExposure = v > 0f ? v : -1f;
            _exposureForcedBy = v > 0f ? call.Client : null;
            Log("exposure " + (v > 0f ? "forced to " + v.ToString("0.####", CultureInfo.InvariantCulture) : "let go") + " by " + call.Client);
            yield return null;
            yield return null;
            call.Result["cameraExposure"] = Shader.GetGlobalFloat("_KKSU_CameraExposure");
        }

        [BotCommand("restore", Doc = "Every setting this script changed, back as it was (bye does it too).")]
        private IEnumerator CmdRestore(BotCall call)
        {
            PutBack(_clients[call.Client]);
            yield break;
        }

        // 2026-11-12 (the look line: [Look] Converged recording): a short recording by VideoExport as a user would make it, its
        // own settings (frame rate, length by frames, no encoding: the frames kept) set for it and put back after
        [BotCommand("record", Caps = "config", Doc = "Records with VideoExport (installed in the test copy): this many frames at this frame " +
                                                     "rate, no video made (the frames kept). Its own settings are put back after. Result: " +
                                                     "the frames' folder, how many, the capture plugin, the seconds it took.")]
        [BotParam("frames", "number", Doc = "pictures to record")]
        [BotParam("fps", "number", Doc = "the recording's frame rate")]
        [BotParam("timeout", "number", Unit = "s", Doc = "longest wait for the recording")]
        private IEnumerator CmdRecord(BotCall call)
        {
            const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("VideoExport.VideoExport", false)).FirstOrDefault(t => t != null)
                        ?? throw new InvalidOperationException("VideoExport is not installed");
            UnityEngine.Object plugin = FindObjectOfType(type) ?? throw new InvalidOperationException("VideoExport is not running");
            FieldInfo Field(string name) => type.GetField(name, any) ?? throw new MissingFieldException("VideoExport." + name);
            Type limitType = type.GetNestedType("LimitDurationType", any) ?? throw new MissingMemberException("VideoExport.LimitDurationType");
            var settings = new Dictionary<string, object>
            {
                // the export frame rate too: VideoExport keeps every (_fps / _exportFps)-th frame, an integer - 30 / 60 is 0 and
                // its frame loop divides by it (the first try: DivideByZeroException)
                { "_fps", (int)call.Num("fps", 30) }, { "_exportFps", (int)call.Num("fps", 30) },
                { "_limitDuration", true }, { "_selectedLimitDuration", Enum.Parse(limitType, "Frames") },
                { "_limitDurationNumber", (float)call.Num("frames", 8) }, { "_autoGenerateVideo", false }, { "_autoDeleteImages", false },
            };
            var before = settings.Keys.ToDictionary(k => k, k => Field(k).GetValue(plugin));
            string root = (string)Field("_globalFramesFolder").GetValue(null);
            var known = new HashSet<string>(Directory.Exists(root) ? Directory.GetDirectories(root) : new string[0]);
            foreach (KeyValuePair<string, object> s in settings)
                Field(s.Key).SetValue(plugin, s.Value);
            object pluginList = Field("_screenshotPlugins").GetValue(plugin);
            int selected = (int)Field("_selectedPlugin").GetValue(plugin);
            object capturer = (pluginList as IList)?.Count > selected ? ((IList)pluginList)[selected] : null;
            call.Result["capture"] = capturer?.GetType().GetProperty("name", any)?.GetValue(capturer, null) ?? "?";
            MethodInfo isRecording = type.GetProperty("isRecording", any)?.GetGetMethod(true) ?? throw new MissingMemberException("VideoExport.isRecording");
            // left over from a recording that died (2026-11-12: the Graphics port's StopRecording postfix throws inside VideoExport's
            // frame loop - its capture frame rate stays set and its stop flag on, the next recording stops at once): cleared, noted
            int rateBefore = Time.captureFramerate;
            if (!(bool)isRecording.Invoke(plugin, null) && (bool)Field("_breakRecording").GetValue(plugin))
            {
                Field("_breakRecording").SetValue(plugin, false);
                call.Result["staleStopFlagCleared"] = true;
            }
            IEnumerator rays = WaitRayTracingReady("record"); // 2026-11-12 (BotWatchdog.cs)
            while (rays.MoveNext())
                yield return rays.Current;
            if (RayTracingWarning != null)
                call.Result["rayTracingWarning"] = RayTracingWarning;
            float start = Time.realtimeSinceStartup, timeout = (float)call.Num("timeout", 900);
            try
            {
                // another plugin's patch on RecordVideo may throw after VideoExport started its coroutine (the Graphics port's
                // RecordVideo_Postfix, 2026-11-12: a NullReferenceException in its GetDimensions): noted, the recording runs on
                string thrown = InvokeNoting(type.GetMethod("RecordVideo", any), plugin);
                if (thrown != null)
                    call.Result["recordVideoThrew"] = thrown;
                // (its first step may be held until the bridge has summed the first picture: [Look] Converged recording)
                while (!(bool)isRecording.Invoke(plugin, null) && Time.realtimeSinceStartup - start < 60f)
                    yield return null;
                while ((bool)isRecording.Invoke(plugin, null) && Time.realtimeSinceStartup - start < timeout)
                    yield return null;
                if ((bool)isRecording.Invoke(plugin, null))
                {
                    type.GetMethod("StopRecording", any)?.Invoke(plugin, null);
                    call.Result["timedOut"] = true;
                    yield return new WaitForSecondsRealtime(2f);
                }
            }
            finally
            {
                foreach (KeyValuePair<string, object> s in before)
                    Field(s.Key).SetValue(plugin, s.Value);
                if (Time.captureFramerate != rateBefore && !(bool)isRecording.Invoke(plugin, null))
                {
                    call.Result["captureRateLeftSet"] = Time.captureFramerate; // the recording died before putting it back
                    Time.captureFramerate = rateBefore;
                    Field("_breakRecording").SetValue(plugin, false);
                }
            }
            string folder = Directory.Exists(root) ? Directory.GetDirectories(root).Where(d => !known.Contains(d)).OrderBy(Directory.GetCreationTimeUtc).LastOrDefault() : null;
            call.Result["folder"] = folder ?? "";
            call.Result["frames"] = folder != null ? Directory.GetFiles(folder).Length : 0;
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - start, 1);
        }

        private static string InvokeNoting(MethodInfo method, object target)
        {
            try
            {
                method.Invoke(target, null);
                return null;
            }
            catch (TargetInvocationException e)
            {
                Exception inner = e.InnerException ?? e;
                return inner.GetType().Name + ": " + inner.Message + " (" + (inner.StackTrace ?? "").Split('\n')[0].Trim() + ")";
            }
        }

        [BotCommand("job", Doc = "Runs one block of the job file format (docs/bot/浣跨敤鎵嬪唽.md; the keys in RtBot.cs's Job) from the title: " +
                                 "the scene loaded, its shots taken, back to the title. Its H keys (mode=freeh, pose, hmotion, nude, " +
                                 "siru, malesilhouette) need the h module; set / sweep / timingsweep the config capability; a fluid " +
                                 "setting in them the fluids capability. Result: whether it ran through and the pictures it wrote.")]
        [BotParam("text", "string", Doc = "the job block's lines (name=... first)")]
        private IEnumerator CmdJob(BotCall call)
        {
            string text = call.Need("text");
            string[] lines = text.Replace("\r", "").Split('\n');
            CheckJob(lines, _clients[call.Client]);
            var jobs = new List<Job>();
            ParseJobs(lines, jobs, false);
            IEnumerator leave = LeaveScene();
            while (leave.MoveNext())
                yield return leave.Current;
            var before = new HashSet<string>(Directory.GetFiles(_outDir, "*.png"));
            var names = new List<object>();
            bool all = true;
            for (int i = 0; i < jobs.Count; i++)
            {
                var ran = new bool[1];
                IEnumerator one = RunJob(jobs[i], i + 1 < jobs.Count ? jobs[i + 1] : null, FindObjectOfType<TitleScene>() == null, ran);
                while (one.MoveNext())
                    yield return one.Current;
                names.Add(jobs[i].Name);
                all &= ran[0];
            }
            _job = null;
            IEnumerator written = WaitWrites();
            while (written.MoveNext())
                yield return written.Current;
            call.Result["ran"] = all;
            call.Result["jobs"] = names;
            call.Result["pictures"] = Directory.GetFiles(_outDir, "*.png").Where(f => !before.Contains(f)).OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => (object)Path.GetFileName(f)).ToList();
            if (RayTracingWarning != null)
                call.Result["rayTracingWarning"] = RayTracingWarning; // 2026-11-12 (BotWatchdog.cs)
        }

        private static readonly string[] HJobKeys = { "pose", "hmotion", "nude", "siru", "malesilhouette" };

        // a job block's keys against its script's declarations
        private static void CheckJob(IEnumerable<string> lines, Client client)
        {
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#", StringComparison.Ordinal) || eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant(), value = line.Substring(eq + 1).Trim();
                bool h = HJobKeys.Contains(key) && !(key == "nude" && value == "0") && !(key == "siru" && value == "-1") &&
                         !(key == "malesilhouette" && value.StartsWith("-", StringComparison.Ordinal)) || key == "mode" && value.ToLowerInvariant() == "freeh";
                if (h && !client.Modules.Contains("h"))
                    throw new InvalidOperationException("'" + line + "' is H (the h module, the Python HBot): not opened by " + client.Name);
                if (key == "set" || key == "sweep" || key == "timingsweep")
                {
                    if (!client.Caps.Contains("config"))
                        throw new InvalidOperationException("'" + key + "=' changes bridge settings: the capability config, not declared by " + client.Name);
                    foreach (string one in value.Split(';'))
                    {
                        string[] kv = one.Split('|').Select(x => x.Trim()).ToArray();
                        if (kv.Length >= 2 && FluidSetting(kv[0], kv[1]) && !(client.Modules.Contains("h") && client.Caps.Contains("fluids")))
                            throw new InvalidOperationException("'" + one.Trim() + "' fires body fluids: the h module and the capability fluids");
                    }
                }
            }
        }

        // a setting that fires body fluids (the liquid line's test jet, the H liquids' tests, ejaculation)
        private static bool FluidSetting(string section, string key)
        {
            string k = (section + "|" + key).ToLowerInvariant();
            return k.Contains("test emitter") || k.Contains("h liquids test") || k.Contains("ejaculat") || k.Contains("semen") ||
                   k.Contains("squirt") || k.Contains("urine");
        }

        // ---- 0.7.0: shots read back asynchronously and written by a worker thread (BotPng). The first shot of a session goes
        // the old way (its rows compared with a screen capture: which way up the grab comes); every one after it here
        private bool _flipKnown, _flipNeeded;
        private int _pendingWrites;
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _writeNotes = new System.Collections.Concurrent.ConcurrentQueue<string>();

        private IEnumerator ShootAsync(Job job, Camera camera, string label)
        {
            string file = Path.Combine(_outDir, job.Name + "_" + label + ".png");
            int w = Screen.width, h = Screen.height;
            var target = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            target.Create();
            var grab = new CommandBuffer { name = "RtBot grab" };
            grab.Blit(BuiltinRenderTextureType.CurrentActive, target);
            camera.AddCommandBuffer(CameraEvent.AfterImageEffects, grab);
            yield return new WaitForEndOfFrame();
            camera.RemoveCommandBuffer(CameraEvent.AfterImageEffects, grab);
            grab.Release();
            Vector4 meter = Shader.GetGlobalVector("_KKSU_Meter");
            WriteShotRecord(file, job, camera, label, w, h); // the camera and settings as the picture was taken
            Log("shot " + label + ": camera at " + camera.transform.position.ToString("F2") + " looking " + camera.transform.forward.ToString("F2") +
                ", fov " + camera.fieldOfView.ToString("0.#"));
            AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(target, 0, TextureFormat.RGBA32);
            Interlocked.Increment(ref _pendingWrites);
            while (!request.done)
                yield return null;
            if (request.hasError)
            {
                Interlocked.Decrement(ref _pendingWrites);
                target.Release();
                Destroy(target);
                Log("ERROR shot " + label + ": the asynchronous read-back failed; the next shots go the old way");
                _flipKnown = false;
                yield break;
            }
            byte[] rgba = request.GetData<byte>().ToArray();
            target.Release();
            Destroy(target);
            bool flip = _flipNeeded;
            float mean = MeanOf(rgba, w, h);
            Log("shot " + label + " -> " + Path.GetFileName(file) + " (" + w + "x" + h + ", " + UpscaleNote() + ", read back asynchronously, mean " +
                mean.ToString("F1") + ", bridge meter " + meter.x.ToString("0.000") + " at exposure x" + meter.y.ToString("0.00") + ")");
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    File.WriteAllBytes(file, BotPng.Encode(rgba, w, h, flip));
                }
                catch (Exception e)
                {
                    _writeNotes.Enqueue("ERROR writing " + Path.GetFileName(file) + ": " + e.Message);
                }
                finally
                {
                    Interlocked.Decrement(ref _pendingWrites);
                }
            });
        }

        // 0.7.0: until the picture stands still (the bot's needs: shoot when it is steady, not after fixed seconds): every 0.5 s
        // a 64 x 36 thumbnail of the camera's final image and the camera's exposure; steady when the thumbnail changed less
        // than 0.6 / 255 on average and the exposure less than 0.03 stop, twice running (the eye's adaptation, the ray tracing's
        // accumulation, cloth and hair settling all show in it), or after most seconds. Each sample at least 3 frames after the
        // last: at 1 - 3 s a frame (the skin line's semen gel run 20261104_001813 had a first job that slow, shot at x0.45 where
        // the others had x0.27) two samples half a second apart can be the same frame, read as still while the eye adapts
        private IEnumerator WaitSteady(Camera camera, float most)
        {
            const int w = 64, h = 36;
            var small = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            small.Create();
            int fullId = Shader.PropertyToID("_RtBotSteadyFull");
            var grab = new CommandBuffer { name = "RtBot steady" };
            grab.GetTemporaryRT(fullId, -1, -1, 0, FilterMode.Bilinear, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            grab.Blit(BuiltinRenderTextureType.CurrentActive, fullId);
            grab.Blit(fullId, small);
            grab.ReleaseTemporaryRT(fullId);
            camera.AddCommandBuffer(CameraEvent.AfterImageEffects, grab);
            var read = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
            float from = Time.realtimeSinceStartup, lastExposure = -1f, change = -1f;
            Color32[] last = null;
            int still = 0, frames = 0, samples = 0;
            try
            {
                while (Time.realtimeSinceStartup - from < most && still < 2)
                {
                    int frameBefore = Time.frameCount;
                    yield return new WaitForSecondsRealtime(0.5f);
                    while (Time.frameCount - frameBefore < 3 && Time.realtimeSinceStartup - from < most)
                        yield return null;
                    yield return new WaitForEndOfFrame();
                    frames += Time.frameCount - frameBefore;
                    samples++;
                    RenderTexture previous = RenderTexture.active;
                    RenderTexture.active = small;
                    read.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                    RenderTexture.active = previous;
                    Color32[] now = read.GetPixels32();
                    float exposure = Shader.GetGlobalFloat("_KKSU_CameraExposure");
                    if (last != null)
                    {
                        float sum = 0f;
                        for (int i = 0; i < now.Length; i++)
                            sum += Mathf.Abs(now[i].r - last[i].r) + Mathf.Abs(now[i].g - last[i].g) + Mathf.Abs(now[i].b - last[i].b);
                        change = sum / (now.Length * 3f);
                        bool exposureStill = lastExposure <= 0f || exposure <= 0f || Mathf.Abs(Mathf.Log(exposure / lastExposure, 2f)) < 0.03f;
                        still = change < 0.6f && exposureStill ? still + 1 : 0;
                    }
                    last = now;
                    lastExposure = exposure;
                }
            }
            finally
            {
                camera.RemoveCommandBuffer(CameraEvent.AfterImageEffects, grab);
                grab.Release();
                small.Release();
                Destroy(small);
                Destroy(read);
            }
            Log("steady " + (still >= 2 ? "after " : "NOT after ") + (Time.realtimeSinceStartup - from).ToString("0.0") + " s (last change " +
                change.ToString("0.00") + " / 255 a pixel; " + samples + " samples, " + (samples > 0 ? (frames / (float)samples).ToString("0.0") : "-") +
                " frames apart)");
        }

        // the pictures still being written, finished (before a command lists them, before the game ends)
        private IEnumerator WaitWrites()
        {
            float from = Time.realtimeSinceStartup;
            while (Volatile.Read(ref _pendingWrites) > 0 && Time.realtimeSinceStartup - from < 60f)
                yield return null;
            while (_writeNotes.TryDequeue(out string note))
                Log(note);
        }

        // the mean of a 64 x 36 grid's luminance (0..255), as Mean() of a Texture2D
        private static float MeanOf(byte[] rgba, int w, int h)
        {
            float sum = 0f;
            for (int gy = 0; gy < 36; gy++)
                for (int gx = 0; gx < 64; gx++)
                {
                    int x = (gx * 2 + 1) * w / 128, y = (gy * 2 + 1) * h / 72, i = (y * w + x) * 4;
                    sum += 0.299f * rgba[i] + 0.587f * rgba[i + 1] + 0.114f * rgba[i + 2];
                }
            return sum / (64 * 36);
        }

        // ---- 0.7.0: a bone's region of a character's body as posed this frame (call at the frame's end): the body mesh's
        // vertices that the bone or a bone under it carries over half of, baked; their middle and the 90th percentile of their
        // distance from it (a few stray vertices do not widen the view). For framing by region (bodyviews=<bone>@fit<share>)
        private readonly Dictionary<long, int[]> _regionVertices = new Dictionary<long, int[]>();
        private Mesh _regionBake;

        // the vertices the bone and the bones up to depth levels below it hold more of than any other bone does (soft parts
        // blend several bones: a breast's vertex is a third bust01, a third bust02, a third bust03 - over half would leave the
        // breast with none); bestShare: the most of any vertex they hold, for the log when none is theirs
        private static int[] RegionVertices(SkinnedMeshRenderer body, Mesh mesh, Transform bone, int depth, out float bestShare)
        {
            bestShare = 0f;
            Transform[] bones = body.bones;
            var mine = new bool[bones.Length];
            for (int b = 0; b < bones.Length; b++)
            {
                int level = 0;
                Transform t = bones[b];
                while (t != null && t != bone && level <= depth)
                {
                    t = t.parent;
                    level++;
                }
                mine[b] = t == bone && level <= depth;
            }
            BoneWeight[] weights = mesh.boneWeights;
            var picked = new List<int>();
            for (int i = 0; i < weights.Length; i++)
            {
                BoneWeight w = weights[i];
                float share = (mine[w.boneIndex0] ? w.weight0 : 0f) + (mine[w.boneIndex1] ? w.weight1 : 0f) +
                              (mine[w.boneIndex2] ? w.weight2 : 0f) + (mine[w.boneIndex3] ? w.weight3 : 0f);
                float other = Mathf.Max(Mathf.Max(mine[w.boneIndex0] ? 0f : w.weight0, mine[w.boneIndex1] ? 0f : w.weight1),
                                        Mathf.Max(mine[w.boneIndex2] ? 0f : w.weight2, mine[w.boneIndex3] ? 0f : w.weight3));
                bestShare = Mathf.Max(bestShare, share);
                if (share > 0.5f || share > 0.25f && share > other)
                    picked.Add(i);
            }
            return picked.ToArray();
        }

        private bool RegionOf(ChaControl character, Transform bone, out Vector3 centre, out float radius)
        {
            return RegionOf(character, bone, out centre, out radius, out _);
        }

        // samples: up to 24 of the region's points (spread through its vertices), for the views' visibility test
        private bool RegionOf(ChaControl character, Transform bone, out Vector3 centre, out float radius, out Vector3[] samples)
        {
            centre = bone.position;
            radius = 0f;
            samples = new Vector3[0];
            SkinnedMeshRenderer body = character.rendBody as SkinnedMeshRenderer;
            if (body == null || body.sharedMesh == null || !body.sharedMesh.isReadable)
                return false;
            Mesh mesh = body.sharedMesh;
            long key = ((long)mesh.GetInstanceID() << 32) ^ (uint)bone.GetInstanceID();
            if (!_regionVertices.TryGetValue(key, out int[] indices))
            {
                // the bone's own vertices; a bone that carries few itself (a breast's middle bone) with the bones under it. Under it
                // always would take a trunk bone's whole upper body (cf_j_spine01: the belly view showed her whole, first try)
                // (second try: a joint often skins nothing itself - its shape bone a level down does: cf_j_spine01's belly is
                // cf_s_spine01's - so the levels below are taken one at a time until the region has its vertices)
                indices = new int[0];
                float best = 0f;
                for (int depth = 0; depth <= 3 && indices.Length < 50; depth++)
                    indices = RegionVertices(body, mesh, bone, depth, out best);
                _regionVertices[key] = indices;
                if (indices.Length < 4)
                    Log("region of " + bone.name + ": " + indices.Length + " vertices (" + (Array.IndexOf(body.bones, bone) >= 0 ? "a bone of the body" :
                        "not one of the body's " + body.bones.Length + " bones") + ", at most " + best.ToString("0.00") + " of a vertex)");
            }
            if (indices.Length < 4)
                return false;
            if (_regionBake == null)
                _regionBake = new Mesh { hideFlags = HideFlags.HideAndDontSave };
            body.BakeMesh(_regionBake);
            Vector3[] baked = _regionBake.vertices;
            // BakeMesh (Unity 2019) bakes in the renderer's space with its scale applied: placed without the scale again
            Matrix4x4 place = Matrix4x4.TRS(body.transform.position, body.transform.rotation, Vector3.one);
            var points = new Vector3[indices.Length];
            Vector3 sum = Vector3.zero;
            for (int i = 0; i < indices.Length; i++)
            {
                points[i] = place.MultiplyPoint3x4(baked[indices[i]]);
                sum += points[i];
            }
            centre = sum / points.Length;
            var distances = new float[points.Length];
            for (int i = 0; i < points.Length; i++)
                distances[i] = (points[i] - centre).magnitude;
            Array.Sort(distances);
            radius = Mathf.Max(distances[(int)(distances.Length * 0.9f)], 0.01f);
            int count = Mathf.Min(24, points.Length);
            samples = new Vector3[count];
            for (int i = 0; i < count; i++)
                samples[i] = points[(int)((i + 0.5f) * points.Length / count)];
            return true;
        }

        // ---- 0.7.0: a fitted view's angle where its region is not hidden (the skin line, sonyu/1: her raised leg and its band
        // stood between the camera and the breast, the vulva). The angles round the one asked for tried in turn; for each, rays
        // from the camera's place to the region's points against the scene's characters as posed (their meshes baked into
        // colliders of a physics scene of the bot's own: nothing of the game's physics touched). The first that sees at least
        // 90 % as many points as the best does
        private UnityEngine.SceneManagement.Scene _occluderScene;

        internal static Vector3 ViewFrom(Vector3 target, float dist, Vector3 bodyFront, float yaw, float pitch)
        {
            Vector3 dir = Quaternion.AngleAxis(yaw, Vector3.up) * bodyFront;
            dir = Quaternion.AngleAxis(-pitch, Vector3.Cross(Vector3.up, dir).normalized) * dir;
            return target + dir.normalized * dist;
        }

        private List<GameObject> BuildOccluders()
        {
            if (!_occluderScene.IsValid())
                _occluderScene = UnityEngine.SceneManagement.SceneManager.CreateScene("RtBotOccluders",
                    new UnityEngine.SceneManagement.CreateSceneParameters(UnityEngine.SceneManagement.LocalPhysicsMode.Physics3D));
            var made = new List<GameObject>();
            foreach (ChaControl c in FindObjectsOfType<ChaControl>())
            {
                if (c == null || !c.gameObject.activeInHierarchy)
                    continue;
                foreach (Renderer r in c.GetComponentsInChildren<Renderer>(false))
                {
                    if (r == null || !r.enabled)
                        continue;
                    Mesh mesh = null;
                    Matrix4x4 place;
                    if (r is SkinnedMeshRenderer skinned && skinned.sharedMesh != null)
                    {
                        mesh = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                        skinned.BakeMesh(mesh);
                        // (baked in the renderer's space with its scale: placed without it again, as RegionOf)
                        place = Matrix4x4.TRS(r.transform.position, r.transform.rotation, Vector3.one);
                    }
                    else if (r is MeshRenderer && r.GetComponent<MeshFilter>() is MeshFilter filter && filter.sharedMesh != null && filter.sharedMesh.isReadable)
                    {
                        mesh = filter.sharedMesh;
                        place = r.transform.localToWorldMatrix;
                    }
                    else
                        continue;
                    var go = new GameObject("occluder " + r.name) { hideFlags = HideFlags.HideAndDontSave };
                    UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(go, _occluderScene);
                    go.transform.SetPositionAndRotation(place.MultiplyPoint3x4(Vector3.zero), place.rotation);
                    go.transform.localScale = place.lossyScale;
                    try
                    {
                        go.AddComponent<MeshCollider>().sharedMesh = mesh;
                    }
                    catch (Exception)
                    {
                        // a mesh the physics could not take: left out
                    }
                    made.Add(go);
                }
            }
            return made;
        }

        private void DropOccluders(List<GameObject> made)
        {
            foreach (GameObject go in made)
            {
                if (go == null)
                    continue;
                MeshCollider collider = go.GetComponent<MeshCollider>();
                Mesh mesh = collider != null ? collider.sharedMesh : null;
                Destroy(go);
                if (mesh != null && (mesh.hideFlags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
                    Destroy(mesh);
            }
        }

        private int VisiblePoints(PhysicsScene physics, Vector3 from, Vector3[] samples)
        {
            // both ways: a mesh's colliders are hit from its front only, and a camera inside her thigh would see every point
            // from the thigh's inside (the skin line's close views of the leg's band)
            int seen = 0;
            foreach (Vector3 s in samples)
            {
                Vector3 to = s - from;
                float length = to.magnitude;
                if (length < 0.05f)
                {
                    seen++;
                    continue;
                }
                Vector3 way = to / length;
                if (!physics.Raycast(from, way, out RaycastHit _, length - 0.03f, ~0, QueryTriggerInteraction.Ignore) &&
                    !physics.Raycast(s - way * 0.03f, -way, out RaycastHit _, length - 0.03f, ~0, QueryTriggerInteraction.Ignore))
                    seen++;
            }
            return seen;
        }

        internal void ChooseUnblocked(Vector3 target, float dist, Vector3 bodyFront, Vector3[] samples, ref float yaw, ref float pitch, string label)
        {
            if (samples == null || samples.Length == 0)
                return;
            List<GameObject> occluders = BuildOccluders();
            try
            {
                PhysicsScene physics = _occluderScene.GetPhysicsScene();
                var tried = new List<KeyValuePair<Vector2, int>>();
                foreach (float lift in new[] { 0f, 20f })
                    foreach (float turn in new[] { 0f, 20f, -20f, 40f, -40f, 60f, -60f, 90f, -90f })
                    {
                        float p = Mathf.Clamp(pitch + lift, -60f, 80f);
                        tried.Add(new KeyValuePair<Vector2, int>(new Vector2(yaw + turn, p), VisiblePoints(physics, ViewFrom(target, dist, bodyFront, yaw + turn, p), samples)));
                    }
                int best = tried.Max(t => t.Value), asked = tried[0].Value;
                KeyValuePair<Vector2, int> chosen = tried.First(t => t.Value >= 0.9f * best);
                Log(label + ": the region seen from the angle asked: " + asked + " of " + samples.Length + " points" +
                    (chosen.Key != tried[0].Key ? "; from yaw " + chosen.Key.x.ToString("0") + ", pitch " + chosen.Key.y.ToString("0") + ": " + chosen.Value +
                                                  " (best " + best + "; " + occluders.Count + " meshes as occluders)" : " (" + occluders.Count + " meshes as occluders)"));
                yaw = chosen.Key.x;
                pitch = chosen.Key.y;
            }
            finally
            {
                DropOccluders(occluders);
            }
        }

        // ---- 0.7.0: the plugins' statistics at this moment, for each picture's record and each burst frame (the bot's needs:
        // statistics aligned to the frames, not read from the game's log by time marks). The contract: a public static class
        // named BotStats in any loaded plugin, with  public static IDictionary<string, object> Snapshot()  (the ray-tracing bridge:
        // KKSRTBridge.BotStats, where its liquid and skin parts add their numbers); one entry per assembly
        private List<KeyValuePair<string, MethodInfo>> _statSources;

        private Dictionary<string, object> PluginStats()
        {
            if (_statSources == null)
            {
                _statSources = new List<KeyValuePair<string, MethodInfo>>();
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type[] types;
                    try { types = a.GetTypes(); }
                    catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                    catch (Exception) { continue; }
                    foreach (Type t in types)
                    {
                        if (t.Name != "BotStats" || !t.IsAbstract || !t.IsSealed) // a static class
                            continue;
                        MethodInfo m = t.GetMethod("Snapshot", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                        if (m != null && typeof(IDictionary<string, object>).IsAssignableFrom(m.ReturnType))
                            _statSources.Add(new KeyValuePair<string, MethodInfo>(a.GetName().Name, m));
                    }
                }
                Log("statistics from: " + (_statSources.Count > 0 ? string.Join(", ", _statSources.Select(s => s.Key).ToArray()) : "none"));
            }
            var all = new Dictionary<string, object>();
            foreach (KeyValuePair<string, MethodInfo> source in _statSources)
            {
                try
                {
                    all[source.Key] = source.Value.Invoke(null, null);
                }
                catch (Exception e)
                {
                    all[source.Key] = "error: " + (e.InnerException ?? e).Message;
                }
            }
            return all;
        }

        // 2026-12-12: the files a picture came from: the bridge's, its native part, its shaders, Graphics Port's, the bot's own; the
        // first 12 digits of their SHA-256, read once a process
        private static Dictionary<string, object> _pluginBuilds;

        private static Dictionary<string, object> PluginBuilds()
        {
            if (_pluginBuilds != null)
                return _pluginBuilds;
            var builds = new Dictionary<string, object>();
            foreach (string name in new[] { "KKS_RTBridge.dll", "KKS_RTBridgeNative.dll", "kks_unified.unity3d", "KKS_GraphicsPort.dll", "KKS_RTBot.dll" })
            {
                try
                {
                    string file = Directory.GetFiles(BepInEx.Paths.PluginPath, name, SearchOption.AllDirectories).FirstOrDefault();
                    if (file == null)
                        continue;
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    using (FileStream f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        builds[name] = BitConverter.ToString(sha.ComputeHash(f)).Replace("-", "").Substring(0, 12).ToLowerInvariant();
                }
                catch (Exception e)
                {
                    builds[name] = "unreadable: " + e.Message;
                }
            }
            return _pluginBuilds = builds;
        }

        // 2026-12-12: the scenes loaded in this process so far, and the groups swapped on the kept map since the last load
        private int _mapLoads, _sceneSwaps;

        // ---- 0.7.0: what a picture is, beside it as <picture>.json (the bot's needs, 2026-11-04: every picture with its
        // metadata, not only its name): the versions, the job and its scene, the camera, the exposure, the debug view, and every
        // bridge setting at that moment (a comparison is reproducible from its two records)
        private void WriteShotRecord(string png, Job job, Camera camera, string label, int width, int height)
        {
            try
            {
                var settings = new Dictionary<string, object>();
                var notDefault = new SortedDictionary<string, object>(StringComparer.Ordinal); // 2026-12-12
                string bridgeVersion = "";
                if (BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) && info.Instance != null)
                {
                    bridgeVersion = info.Metadata.Version.ToString();
                    foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in info.Instance.Config)
                    {
                        string value = pair.Value.GetSerializedValue();
                        settings[pair.Key.Section + "|" + pair.Key.Key] = value;
                        string byDefault = TomlTypeConverter.ConvertToString(pair.Value.DefaultValue, pair.Value.SettingType);
                        if (value != byDefault)
                            notDefault[pair.Key.Section + "|" + pair.Key.Key] = value + " (default " + byDefault + ")";
                    }
                }
                Transform t = camera != null ? camera.transform : null;
                var record = new Dictionary<string, object>
                {
                    { "picture", Path.GetFileName(png) }, { "bot", Version }, { "bridge", bridgeVersion },
                    { "time", DateTime.Now.ToString("s", CultureInfo.InvariantCulture) }, { "frame", Time.frameCount },
                    { "gameTime", Time.time }, { "job", job.Name }, { "label", label }, { "mode", job.Mode }, { "map", job.Map },
                    { "mapmatch", job.MapMatch }, { "cycle", job.Cycle }, { "heroine", job.Heroine.Card }, { "outfit", job.Heroine.Outfit },
                    { "members", job.Group.Select(m => (object)new Dictionary<string, object> { { "card", m.Card }, { "outfit", m.Outfit } }).ToList() },
                    { "size", new List<object> { width, height } },
                    { "camera", t == null ? null : new Dictionary<string, object>
                        {
                            { "position", new List<object> { t.position.x, t.position.y, t.position.z } },
                            { "forward", new List<object> { t.forward.x, t.forward.y, t.forward.z } },
                            { "fov", camera.fieldOfView }
                        } },
                    { "exposure", Shader.GetGlobalFloat("_KKSU_CameraExposure") },
                    { "eyeHeld", _holdEye }, { "debugView", Shader.GetGlobalVector("_KKSU_RoomDebug").x },
                    { "clients", _clients.Values.Select(c => (object)new Dictionary<string, object>
                        {
                            { "name", c.Name }, { "script", c.Script }, { "sha256", c.Sha256 },
                            { "changed", c.Held.Select(h => (object)(h.Key.Definition.Section + "|" + h.Key.Definition.Key + " = " + h.Key.GetSerializedValue())).ToList() }
                        }).ToList() },
                    { "settings", settings },
                    { "superResolution", UpscaleState() }, // 2026-11-12: the mode as configured and as it ran (BotUpscale.cs)
                    { "rayTracing", RayTracingStateText() }, // 2026-11-12: ready, or why not (BotWatchdog.cs)
                    { "settle", _lastSettle }, // 2026-11-13: frames and eye waited before the picture (BotSettle.cs; its label says which)
                    { "stats", PluginStats() },
                    { "builds", PluginBuilds() }, // 2026-12-12: the files behind the picture, by content (kksbot/fingerprint.py)
                    { "loads", _mapLoads }, { "keptMap", _sceneSwaps }, { "sceneReuses", _sceneReuses }, // 2026-12-12: which load of the process; group swaps on the kept map
                    { "settingsNotDefault", notDefault },
                    { "lighting", LightingState() }
                };
                WriteJson(Path.ChangeExtension(png, ".json"), record);
            }
            catch (Exception e)
            {
                Log("WARNING the record of " + Path.GetFileName(png) + " not written: " + e.Message);
            }
        }

        // 0.7.0: what lit the picture, as the shaders and Unity had it at the shot (the bot's needs: two pictures of the same
        // place lit differently - the second night of a game, its paving flat pink - told apart by their records): the
        // bridge's shader globals (its lights 0 - 3 as the shaders get them, their parameters, the glow and sky values, the
        // meter), Unity's lights on and its render settings
        private static readonly string[] LightingFloats = { "_KKSU_CameraExposure", "_KKSU_GlowScale", "_KKSU_ForcedExposure", "_KKSU_NightVision", "_KKSU_FilmCurve" }; // 2026-12-15: night vision is a float (read as a vector it was always 0)
        private static readonly string[] LightingVectors =
        {
            "_KKSU_Unified", "_KKSU_LightParams", "_KKSU_Meter", "_KKSU_SceneNits", "_KKSU_SkyUp", "_KKSU_SkyHorizon", "_KKSU_SkyGround",
            "_KKSU_SkySun", "_KKSU_SkySunColor", "_KKSU_SkyNight", "_KKSU_RoomAO"
        };

        private static List<object> Numbers(Vector4 v)
        {
            return new List<object> { v.x, v.y, v.z, v.w };
        }

        private static Dictionary<string, object> LightingState()
        {
            var state = new Dictionary<string, object>();
            foreach (string name in LightingFloats)
                state[name] = Shader.GetGlobalFloat(name);
            foreach (string name in LightingVectors)
                state[name] = Numbers(Shader.GetGlobalVector(name));
            foreach (string name in new[] { "_KKSU_LightPos", "_KKSU_LightColor", "_KKSU_LightSpot" })
            {
                Vector4[] values = Shader.GetGlobalVectorArray(name);
                if (values != null)
                    state[name] = values.Take(4).Select(v => (object)Numbers(v)).ToList();
            }
            state["unityLights"] = FindObjectsOfType<Light>().Where(l => l != null && l.isActiveAndEnabled).Select(l => (object)new Dictionary<string, object>
            {
                { "name", l.name }, { "scene", l.gameObject.scene.name }, { "type", l.type.ToString() }, { "intensity", l.intensity },
                { "color", Numbers(l.color) }, { "forward", new List<object> { l.transform.forward.x, l.transform.forward.y, l.transform.forward.z } },
                { "range", l.range }
            }).ToList();
            state["sun"] = RenderSettings.sun != null ? RenderSettings.sun.name + " (" + RenderSettings.sun.gameObject.scene.name + ")" : null;
            state["ambient"] = RenderSettings.ambientMode + " sky " + RenderSettings.ambientSkyColor + " equator " + RenderSettings.ambientEquatorColor +
                               " ground " + RenderSettings.ambientGroundColor + " intensity " + RenderSettings.ambientIntensity;
            state["fog"] = RenderSettings.fog ? RenderSettings.fogMode + " " + RenderSettings.fogColor + " " + RenderSettings.fogDensity : "off";
            state["skybox"] = RenderSettings.skybox != null ? RenderSettings.skybox.name : null;
            return state;
        }

        // ---- 0.7.0: a scene kept between commands (the main game's), shot again and again: a setting changed between two shots
        // commands is compared on the very same scene, without the 30 - 40 s of a reload

        private Job _scene;
        private Camera _sceneCamera;
        // 2026-11-17 (the standalone renderer, block 3): the kept scene's keys (its lines without name=, sorted): a scene or
        // hscene command with the very same keys while it is still there keeps it (no leave, no reload: 25 - 30 s) - the next
        // script in a session kept alive (KKSBOT_INSTANCE_KEEP=1) asks for the scene the last one left
        private string _sceneKey;
        // block 3 (the condition: nothing of one script's pictures may leak into the next's): the scene is kept
        // only while no command has changed it - every command outside SceneSafe marks it touched (a motion, a pose, the
        // fluids, nude, finish, a move ...: the next scene command loads it anew); the camera it had when it was loaded is
        // put back when it is kept for the next script (a placed view of the last one never carries over)
        private bool _sceneTouched;
        // 2026-11-17 (reuse must not break controlled experiments): a kept scene is reused only while nothing of an
        // earlier script is left in the process - every plugin's setting as it was at the load (one a script set and never put
        // back, a crashed script's, a setting changed by hand), no other script holding settings, no forced exposure, ray
        // frame, held eye or capture rate. Else the reason is logged and returned (keptRefused) and the scene is loaded anew.
        // A reuse returns how often and how long the scene has been kept and every setting changed and put back since its load
        // (keptAfter): two arms of an A/B compare only if both were fresh or both kept (docs/standalone/使用手册.md).
        private Dictionary<string, string> _sceneConfig;
        private readonly HashSet<string> _sceneChanged = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<ConfigFile> _watchedConfigs = new HashSet<ConfigFile>();
        private float _sceneLoadedAt;
        private int _sceneReuses;
        private Vector3 _sceneCamPos;
        private Quaternion _sceneCamRot;
        private float _sceneCamFov;
        private static readonly HashSet<string> SceneSafe = new HashSet<string>(StringComparer.Ordinal)
        {
            "hello", "bye", "ping", "api", "shots", "set", "restore", "exposure", "rayframe", "locate", "get", "camera_effects",
            "scene", "hscene",
        };
        // a kept Free H scene's (the h module's): its heroine, the scene, the male, the motion and lights held on
        private ChaControl _sceneHeroine, _sceneMale;
        // 2026-11-12 (look bench): the studio scene's characters, the ones shown first; who= of locate and the other per-character
        // commands picks among them (it knew only the first FindObjectsOfType gave: in cs0000916 one lying in the dark house,
        // not the girl the picture is of)
        private List<ChaControl> _studioCharacters;
        private HSceneProc _sceneH;
        private Coroutine _sceneMotion, _sceneLights;
        private bool _sceneIsH;

        // the shot keys a shots command sets; the scene's own keys (map, members, time, holds) stay as the scene command set them
        private static readonly string[] ShotKeys =
        {
            "shots", "settle", "pershot", "portraits", "views", "faceviews", "facedist", "bodyviews", "cameraviews", "groupviews",
            "nightkeys", "chart", "twinswap", "sweep", "debugshot", "debugviews", "burst", "bursttimes", "burstsize", "sweepburst",
            "burstonly", "burstsettle", "holdeye", "eyecut", "panel", "diagnose", "survey", "timing", "timingsweep", "frametimes", "scriptprofile", "dumproom", "exposuretest",
            "steady"
        };

        // a job's copy (every field; the members shared: their characters are the scene's)
        private static Job CloneJob(Job from)
        {
            var copy = new Job();
            foreach (FieldInfo f in typeof(Job).GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (f.Name == "Heroine")
                {
                    foreach (FieldInfo m in typeof(Member).GetFields(BindingFlags.Instance | BindingFlags.Public))
                        m.SetValue(copy.Heroine, m.GetValue(from.Heroine));
                    continue;
                }
                if (f.Name == "Group")
                {
                    copy.Group.AddRange(from.Group);
                    continue;
                }
                if (!f.IsInitOnly)
                    f.SetValue(copy, f.GetValue(from));
            }
            return copy;
        }

        private IEnumerator LeaveScene()
        {
            if (_scene == null)
                yield break;
            // a background burst finished first (stopped halfway it would leave its command buffer on the camera, its frames
            // on the GPU)
            float burstFrom = Time.realtimeSinceStartup;
            while (_burstRun != null && !_burstDone && Time.realtimeSinceStartup - burstFrom < 600f)
                yield return null;
            _burstRun = null;
            _job = _scene;
            _holdEye = false;
            if (_sceneMotion != null)
                StopCoroutine(_sceneMotion);
            if (_sceneLights != null)
                StopCoroutine(_sceneLights);
            PutTypesBack();
            CleanUp();
            _scene = null;
            _sceneKey = null;
            _sceneCamera = null;
            _sceneHeroine = _sceneMale = null;
            _studioCharacters = null;
            _sceneH = null;
            _sceneMotion = _sceneLights = null;
            _sceneIsH = false;
            _sceneAct = null;
            _sceneMap = null;
            _sceneAnchorSet = false;
            _job = null;
            Log("scene left");
        }

        [BotCommand("scene", Doc = "Loads a main-game scene and keeps it (until leave, title, job or another scene): the scene keys of " +
                                   "the job format (mode=action; map / mapmatch, cycle (one time of day), member=<card>|<outfit> " +
                                   "lines, place / door / near / spawn / save, facelight, settle, and the held mouth / sweat). Then " +
                                   "shots commands take its pictures; set changes between them. H scenes are the h module's.")]
        [BotParam("text", "string", Doc = "the scene's keys, one per line (name= gives the pictures' prefix)")]
        private IEnumerator CmdScene(BotCall call)
        {
            return LoadScene(call, false);
        }

        [BotCommand("hscene", Module = "h", Doc = "Loads a Free H scene and keeps it: the Free H keys of the job format (heroine, outfit, map / " +
                                                 "mapmatch, timezone, pose, hmotion, malesilhouette, nude, siru, mouth, sweat, lights, settle; " +
                                                 "docs/bot_h). Then shots, pose, motion, nude and finish work on it.")]
        [BotParam("text", "string", Doc = "the scene's keys, one per line (name= gives the pictures' prefix)")]
        private IEnumerator CmdHScene(BotCall call)
        {
            return LoadScene(call, true);
        }

        // every loaded plugin's settings (guid|section|key -> value); watched from now on, so a setting changed and put back
        // while a scene is kept is named on its reuse
        private Dictionary<string, string> ConfigState()
        {
            var state = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (PluginInfo info in BepInEx.Bootstrap.Chainloader.PluginInfos.Values)
            {
                if (info == null || info.Instance == null)
                    continue;
                ConfigFile file = info.Instance.Config;
                if (_watchedConfigs.Add(file))
                    file.SettingChanged += (sender, e) =>
                    {
                        if (_sceneKey != null)
                            _sceneChanged.Add(e.ChangedSetting.Definition.Section + "|" + e.ChangedSetting.Definition.Key);
                    };
                foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in file)
                    state[info.Metadata.GUID + "|" + pair.Key.Section + "|" + pair.Key.Key] = Convert.ToString(pair.Value.BoxedValue, CultureInfo.InvariantCulture);
            }
            return state;
        }

        // why the kept scene may not serve this script, or null
        private string KeepRefusal(string asker)
        {
            if (_sceneConfig == null)
                return "no settings recorded at its load";
            Dictionary<string, string> now = ConfigState();
            foreach (KeyValuePair<string, string> pair in now)
                if (!_sceneConfig.TryGetValue(pair.Key, out string was) || was != pair.Value)
                    return "setting " + pair.Key + " is " + pair.Value + " (at the load: " + (was ?? "none") + ")";
            if (_sceneConfig.Keys.Any(k => !now.ContainsKey(k)))
                return "a setting of its load is gone";
            foreach (KeyValuePair<string, Client> c in _clients)
                if (c.Key != asker && c.Value.Held.Count > 0)
                    return "script " + c.Key + " still holds " + c.Value.Held.Count + " setting(s)";
            if (_forcedExposure > 0f)
                return "an exposure is forced (by " + (_exposureForcedBy ?? "?") + ")";
            if (_rayFrame > 0)
                return "a ray frame is set (by " + (_rayFrameBy ?? "?") + ")";
            if (_holdEye)
                return "the eye is held";
            if (Time.captureFramerate != 0)
                return "a capture rate is set";
            return null;
        }

        // 2026-12-12 (WP9 9E): the standalone renderer's host told what scene comes (it reads the scene's assets ahead) and when it
        // stands (it keeps the list of what was asked for). Nothing in the game: no host there
        private static Type _hostPrefetch;
        private static bool _hostLooked;

        private static void TellHost(string what, params object[] args)
        {
            try
            {
                if (!_hostLooked)
                {
                    _hostLooked = true;
                    _hostPrefetch = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "KKSR.Host")?.GetType("KKSR.Host.Prefetch");
                }
                _hostPrefetch?.GetMethod(what, BindingFlags.Public | BindingFlags.Static)?.Invoke(null, args);
            }
            catch (Exception)
            {
                // only a head start: the scene loads without it
            }
        }

        private IEnumerator LoadScene(BotCall call, bool h)
        {
            string[] lines = call.Need("text").Replace("\r", "").Split('\n');
            if (h && !lines.Any(l => l.Trim().StartsWith("mode=", StringComparison.OrdinalIgnoreCase)))
                lines = lines.Concat(new[] { "mode=freeh" }).ToArray();
            CheckJob(lines, _clients[call.Client]);
            var jobs = new List<Job>();
            ParseJobs(lines.Any(l => l.Trim().StartsWith("name=", StringComparison.OrdinalIgnoreCase)) ? lines : new[] { "name=scene" }.Concat(lines), jobs, false);
            if (jobs.Count != 1)
                throw new ArgumentException("one time of day per scene (cycle=" + string.Join("|", jobs.Select(j => j.Cycle).ToArray()) + ")");
            Job job = jobs[0];
            if (!h && job.Mode != "action")
                throw new ArgumentException("scene loads the main game (mode=action); Free H scenes are H: kksbot.h.HBot.hscene");
            if (h && job.Mode != "freeh")
                throw new ArgumentException("hscene loads Free H (mode=freeh); the main game is the core scene command");
            if (!string.IsNullOrEmpty(job.Set) || !string.IsNullOrEmpty(job.Sweep))
                throw new ArgumentException("set= and sweep= belong to the set command and to shots, not to the scene");
            string key = (h ? "h|" : "a|") + string.Join("\n", lines.Select(l => l.Trim())
                .Where(l => l.Length > 0 && !l.StartsWith("name=", StringComparison.OrdinalIgnoreCase)).OrderBy(l => l, StringComparer.Ordinal).ToArray());
            // only for a script that asked (the 'keep' capability; kksbot adds it for KKSBOT_INSTANCE_KEEP=1): any other gets the
            // leave and the reload it always got - scripts reload the same scene on purpose for a fresh state (regress_slots_ab.py)
            bool asked = _clients.TryGetValue(call.Client, out Client asker) && asker.Caps.Contains("keep");
            TellHost("Coming", job.Group.Select(m => m.Card).Concat(new[] { h ? job.Heroine.Card : null }).Where(c => !string.IsNullOrEmpty(c)).ToArray(),
                     (h ? "h|" : "") + job.Map + "|" + job.MapMatch + "|" + job.Cycle);
            if (asked && _scene != null && _sceneKey == key && !_sceneTouched && _sceneIsH == h && _sceneCamera != null && (!h || _sceneH != null) && !Loading)
            {
                string refused = KeepRefusal(call.Client);
                if (refused == null)
                {
                    _pinned = null;
                    _sceneCamera.transform.SetPositionAndRotation(_sceneCamPos, _sceneCamRot);
                    _sceneCamera.fieldOfView = _sceneCamFov;
                    _sceneReuses++;
                    float age = Time.realtimeSinceStartup - _sceneLoadedAt;
                    string after = string.Join(", ", _sceneChanged.OrderBy(x => x, StringComparer.Ordinal).ToArray());
                    Log("==== " + (h ? "H scene" : "scene") + " kept from before (the same keys, untouched, every setting as at its load; its first camera put back): " +
                        "no reload; reuse " + _sceneReuses + ", " + age.ToString("0", CultureInfo.InvariantCulture) + " s since its load" +
                        (after.Length > 0 ? "; changed and put back since: " + after : ""));
                    call.Result["scene"] = job.Name;
                    call.Result["map"] = _scene.Map;
                    call.Result["members"] = _scene.Group.Count;
                    call.Result["kept"] = true;
                    call.Result["keptTimes"] = _sceneReuses;
                    call.Result["keptAge"] = Math.Round(age, 1);
                    call.Result["keptAfter"] = _sceneChanged.OrderBy(x => x, StringComparer.Ordinal).Cast<object>().ToList();
                    yield break;
                }
                Log("==== the kept scene not reused: " + refused + "; loaded anew");
                call.Result["keptRefused"] = refused;
            }
            // 2026-12-11 (WP9 9D, the standalone line): the same main-game scene with other members - the map stays, the old
            // group goes, the new one is made and placed as a fresh load places it (the anchor recorded at the map's load), then
            // the same settle. Any failure: the full reload below, as before
            else if (asked && asker.Caps.Contains("keepmap") && !h && !_sceneIsH && _scene != null && _sceneKey != null && _sceneKey != key &&
                     !_sceneTouched && _sceneCamera != null && _sceneAct != null && _sceneAnchorSet && !Loading && MapPart(_sceneKey) == MapPart(key))
            {
                string refused = KeepRefusal(call.Client);
                if (refused == null)
                {
                    _pinned = null;
                    float swapFrom = Time.realtimeSinceStartup;
                    Log("==== scene (kept map): " + job.Name + ": the map of the kept scene stays, its group of " + _scene.Group.Count + " swapped for " + job.Group.Count);
                    IEnumerator swap = SwapGroup(job);
                    Exception failed = null;
                    while (true)
                    {
                        object current;
                        try
                        {
                            if (!swap.MoveNext())
                                break;
                            current = swap.Current;
                        }
                        catch (Exception e)
                        {
                            failed = e;
                            break;
                        }
                        yield return current;
                    }
                    if (failed == null)
                    {
                        _sceneKey = key;
                        _sceneTouched = false;
                        _sceneConfig = ConfigState();
                        _sceneChanged.Clear();
                        _sceneLoadedAt = Time.realtimeSinceStartup;
                        _sceneReuses = 0;
                        _sceneSwaps++;
                        call.Result["scene"] = job.Name;
                        call.Result["map"] = job.Map;
                        call.Result["members"] = job.Group.Count;
                        call.Result["keptMap"] = true;
                        call.Result["swapSeconds"] = Math.Round(Time.realtimeSinceStartup - swapFrom, 2);
                        yield break;
                    }
                    Log("WARNING the group swap failed (" + failed + "): loaded anew");
                    call.Result["keptMapFailed"] = failed.Message;
                }
                else
                {
                    Log("==== the kept map not reused: " + refused + "; loaded anew");
                    call.Result["keptMapRefused"] = refused;
                }
            }
            IEnumerator leave = LeaveScene();
            while (leave.MoveNext())
                yield return leave.Current;
            // 2026-12-13 (WP9 9B): the host's stage stands: straight to the next scene on it (RunAction), no title between
            IEnumerator title = !h && HostIdle && MapOf(job) != null ? new object[0].GetEnumerator() : ToTitle(true);
            while (title.MoveNext())
                yield return title.Current;
            job.Stay = true;
            _job = job;
            _scene = job;
            _sceneIsH = h;
            Log("==== " + (h ? "H scene" : "scene") + " (kept): " + job.Name);
            bool loaded = false;
            _mapLoads++;
            _sceneSwaps = 0;
            TellHost("Unseen", true); // 2026-12-12 (WP9 9C): until the people stand (RtBot, "settling"), or this command is over
            IEnumerator run = h ? RunFreeH(job) : RunAction(job);
            try
            {
                while (true)
                {
                    object current;
                    try
                    {
                        if (!run.MoveNext())
                            break;
                        current = run.Current;
                    }
                    catch
                    {
                        CleanUp();
                        _scene = null;
                        _job = null;
                        throw;
                    }
                    yield return current;
                }
                loaded = _sceneCamera != null;
            }
            finally
            {
                if (!loaded && _scene != null)
                {
                    CleanUp();
                    _scene = null;
                    _job = null;
                }
            }
            if (!loaded)
                throw new InvalidOperationException("the scene did not settle");
            _sceneKey = key;
            _sceneTouched = false;
            RecordHStart(); // 2026-11-18 (WP9 9D): what the reset command puts back
            _sceneConfig = ConfigState();
            _sceneChanged.Clear();
            _sceneLoadedAt = Time.realtimeSinceStartup;
            _sceneReuses = 0;
            _sceneCamPos = _sceneCamera.transform.position;
            _sceneCamRot = _sceneCamera.transform.rotation;
            _sceneCamFov = _sceneCamera.fieldOfView;
            call.Result["scene"] = job.Name;
            call.Result["map"] = job.Map;
            call.Result["members"] = job.Group.Count;
        }

        [BotCommand("shots", Doc = "Takes pictures of the kept scene: the shot keys of the job format (shots, groupviews, views, faceviews / " +
                                   "facedist, bodyviews, cameraviews, portraits, sweep (needs config), debugshot / debugviews, burst..., " +
                                   "holdeye, settle (s before the first)). name= is the pictures' prefix. Result: the pictures written.")]
        [BotParam("text", "string", Doc = "the shot keys, one per line")]
        private IEnumerator CmdShots(BotCall call)
        {
            if (_scene == null || _sceneCamera == null)
                throw new InvalidOperationException("no scene kept: scene first");
            if (_sceneIsH && !_clients[call.Client].Modules.Contains("h"))
                throw new InvalidOperationException("the kept scene is an H scene: its pictures are the h module's");
            // 2026-11-13 (the review of 5767aca): a camera_pan still running carried on into these shots - the next mode's
            // default picture in upscale_quality came out about 20 degrees off. Shots place their own camera; the pan ends here
            StopPan("shots");
            string[] lines = call.Need("text").Replace("\r", "").Split('\n');
            CheckJob(lines, _clients[call.Client]);
            Job shot = CloneJob(_scene);
            shot.Stay = false;
            var fresh = new Job();
            foreach (string key in ShotKeys)
                ApplyKey(shot, key, null, fresh);
            shot.Settle = 0f;
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                int eq = line.IndexOf('=');
                if (line.StartsWith("#", StringComparison.Ordinal) || eq <= 0)
                    continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant(), value = line.Substring(eq + 1).Trim();
                if (key == "name")
                    shot.Name = value;
                else if (ShotKeys.Contains(key))
                    ApplyKey(shot, key, value);
                else
                    throw new ArgumentException("'" + key + "=' is the scene's, not a shot key (" + string.Join(", ", ShotKeys) + ")");
            }
            var before = new HashSet<string>(Directory.GetFiles(_outDir, "*.png"));
            _job = shot;
            ShotPrefix = "";
            try
            {
                // 2026-11-12: the ray tracing Ready before the settle and the steady wait count (BotWatchdog.cs)
                IEnumerator rays = WaitRayTracingReady("shots " + shot.Name);
                while (rays.MoveNext())
                    yield return rays.Current;
                if (shot.Settle > 0f)
                    yield return new WaitForSecondsRealtime(shot.Settle);
                if (shot.Steady > 0f)
                {
                    IEnumerator steady = WaitSteady(_sceneCamera, shot.Steady);
                    while (steady.MoveNext())
                        yield return steady.Current;
                }
                IEnumerator shots = Shots(shot, _sceneCamera, _sceneHeroine);
                while (shots.MoveNext())
                    yield return shots.Current;
            }
            finally
            {
                _holdEye = false;
                _job = _scene;
            }
            IEnumerator written = WaitWrites();
            while (written.MoveNext())
                yield return written.Current;
            call.Result["pictures"] = Directory.GetFiles(_outDir, "*.png").Where(f => !before.Contains(f)).OrderBy(f => f, StringComparer.Ordinal)
                .Select(f => (object)Path.GetFileName(f)).ToList();
            if (RayTracingWarning != null)
                call.Result["rayTracingWarning"] = RayTracingWarning; // 2026-11-12 (BotWatchdog.cs)
        }

        // a shot key back to a fresh job's value (its default)
        private static void ApplyKey(Job job, string key, string value, Job defaults)
        {
            string field = ShotKeyField(key);
            if (field == null)
                return;
            FieldInfo f = typeof(Job).GetField(field, BindingFlags.Instance | BindingFlags.Public);
            f?.SetValue(job, f.GetValue(defaults));
            if (key == "burstsize")
                job.BurstHeight = defaults.BurstHeight;
        }

        private static string ShotKeyField(string key)
        {
            switch (key)
            {
                case "shots": return "Shots";
                case "settle": return "Settle";
                case "pershot": return "PerShot";
                case "portraits": return "Portraits";
                case "views": return "Views";
                case "faceviews": return "FaceViews";
                case "facedist": return "FaceDist";
                case "bodyviews": return "BodyViews";
                case "cameraviews": return "CameraViews";
                case "groupviews": return "GroupViews";
                case "nightkeys": return "NightKeys";
                case "chart": return "Chart";
                case "twinswap": return "TwinSwap";
                case "sweep": return "Sweep";
                case "debugshot": return "DebugShot";
                case "debugviews": return "DebugViews";
                case "burst": return "Burst";
                case "bursttimes": return "BurstTimes";
                case "burstsize": return "BurstWidth";
                case "sweepburst": return "SweepBurst";
                case "burstonly": return "BurstOnly";
                case "burstsettle": return "BurstSettle";
                case "holdeye": return "HoldEye";
                case "eyecut": return "EyeCut";
                case "panel": return "Panel";
                case "diagnose": return "Diagnose";
                case "survey": return "Survey";
                case "timing": return "Timing";
                case "timingsweep": return "TimingSweep";
                case "frametimes": return "FrameTimes"; // 2026-11-11
                case "scriptprofile": return "ScriptProfile"; // 2026-11-11
                case "dumproom": return "DumpRoom";
                case "exposuretest": return "ExposureTest";
                case "steady": return "Steady";
                default: return null;
            }
        }

        private void NeedHScene()
        {
            if (_scene == null || !_sceneIsH || _sceneH == null || _sceneHeroine == null)
                throw new InvalidOperationException("no H scene kept: hscene first");
        }

        [BotCommand("pose", Module = "h", Doc = "The kept H scene's position changed as the game's position list does it (the scene may move her to " +
                                               "another H point: frame after it). Result: the animation, its state, where her hips are.")]
        [BotParam("pose", "string", Doc = "<mode>/<id>[/<female controller>], e.g. aibu/1/kha_f_01 (lying on her back), sonyu/1")]
        private IEnumerator CmdPose(BotCall call)
        {
            NeedHScene();
            _scene.Pose = call.Need("pose");
            IEnumerator pose = ChangePose(_scene, _sceneH, _sceneHeroine, _sceneMale);
            while (pose.MoveNext())
                yield return pose.Current;
            call.Result["animation"] = _sceneH.flags.nowAnimationInfo?.nameAnimation;
            call.Result["state"] = _sceneH.flags.nowAnimStateName;
            Transform hips = _sceneHeroine.objBodyBone != null ? _sceneHeroine.objBodyBone.transform : _sceneHeroine.transform;
            call.Result["hips"] = new List<object> { hips.position.x, hips.position.y, hips.position.z };
        }

        [BotCommand("motion", Module = "h", Doc = "The kept H scene's motion: the state played by its action processor and its speed held every " +
                                                 "frame (WLoop, SLoop: the insertion's loops); empty: the hold stopped.")]
        [BotParam("motion", "string", Doc = "<animator state>[@<speed 0-1>], e.g. WLoop@0.5; empty to stop holding")]
        private IEnumerator CmdMotion(BotCall call)
        {
            NeedHScene();
            if (_sceneMotion != null)
                StopCoroutine(_sceneMotion);
            _sceneMotion = null;
            _scene.HMotion = call.Str("motion", "");
            if (_scene.HMotion.Length > 0)
                _sceneMotion = StartCoroutine(HoldHMotion(_scene, _sceneH, _sceneHeroine));
            yield return new WaitForSecondsRealtime(0.5f);
            call.Result["state"] = _sceneH.flags.nowAnimStateName;
        }

        [BotCommand("nude", Module = "h", Doc = "The kept H scene's heroine fully undressed, or dressed again.")]
        [BotParam("on", "bool", Default = "true", Doc = "true: all clothes off; false: all on")]
        private IEnumerator CmdNude(BotCall call)
        {
            NeedHScene();
            bool on = call.Flag("on", true);
            _sceneHeroine.SetClothesStateAll(on ? (byte)2 : (byte)0);
            _scene.Nude = on;
            Log(on ? "heroine undressed" : "heroine dressed");
            yield return new WaitForSecondsRealtime(0.5f);
        }

        // ---- 2026-11-18 (WP9 9D, the standalone line): the kept H scene back to its load, in place. What the H commands change
        // (the position, the held motion, the clothes, the game's body fluid layers) and the liquid (LiquidApi.ResetAll, the
        // liquid line's: every particle, the wetness on every surface, the ledger and the liquid's clocks, done with the next
        // frame) put back; the scene marked untouched again, so the same hscene keys reuse it with no reload (a liquid test
        // trying one part after another: 27 s a reload). Settings a script holds stay its own (set / set_fluid until bye).
        private string _hStartPose = "", _hStartMotion = "";
        private bool _hStartNude;
        private byte[] _hStartClothes;
        private byte[] _hStartSiru;

        private void RecordHStart()
        {
            if (!_sceneIsH || _sceneH == null || _sceneHeroine == null)
                return;
            HFlag flags = _sceneH.flags;
            _hStartPose = _scene.Pose.Length > 0 ? _scene.Pose :
                flags.nowAnimationInfo != null ? flags.mode.ToString().ToLowerInvariant() + "/" + flags.nowAnimationInfo.id : "";
            _hStartMotion = _scene.HMotion;
            _hStartNude = _scene.Nude;
            _hStartClothes = (byte[])_sceneHeroine.fileStatus.clothesState.Clone();
            _hStartSiru = (byte[])_sceneHeroine.fileStatus.siruLv.Clone();
        }

        [BotCommand("reset", Module = "h", Doc = "The kept H scene back to its load, in place (no reload): the liquid reset (every particle, " +
                                                "the wetness on every surface), the game's body fluid layers, the position, the held motion " +
                                                "and the clothes as at the load; the scene counts as untouched again (the same hscene keys reuse " +
                                                "it). Then frame as after a load (shots wait by conditions). Result: what was put back.")]
        private IEnumerator CmdReset(BotCall call)
        {
            NeedHScene();
            if (_hStartClothes == null)
                throw new InvalidOperationException("the kept H scene has no recorded start (loaded by an older bot)");
            if (_sceneMotion != null)
                StopCoroutine(_sceneMotion);
            _sceneMotion = null;
            Type api = HarmonyLib.AccessTools.TypeByName("KKSRTBridge.Liquid.LiquidApi");
            MethodInfo reset = api?.GetMethod("ResetAll", BindingFlags.Public | BindingFlags.Static);
            reset?.Invoke(null, null);
            call.Result["liquid"] = reset != null;
            for (int i = 0; i < _hStartSiru.Length && i < _sceneHeroine.fileStatus.siruLv.Length; i++)
                _sceneHeroine.SetSiruFlags((ChaFileDefine.SiruParts)i, _hStartSiru[i]);
            if (_hStartPose.Length > 0)
            {
                _scene.Pose = _hStartPose;
                IEnumerator pose = ChangePose(_scene, _sceneH, _sceneHeroine, _sceneMale);
                while (pose.MoveNext())
                    yield return pose.Current;
            }
            // 11-18 (the liquid line's acceptance: the first picture after a reset had her thigh still raised): the animator's
            // move to the start pose over - no transition on her body's layer, 10 frames on (at most 5 s)
            float poseFrom = Time.realtimeSinceStartup;
            int calm = 0;
            while (calm < 10 && Time.realtimeSinceStartup - poseFrom < 5f)
            {
                Animator a = _sceneHeroine.animBody;
                calm = a != null && a.IsInTransition(0) ? 0 : calm + 1;
                yield return null;
            }
            for (int k = 0; k < _hStartClothes.Length; k++)
                _sceneHeroine.SetClothesState(k, _hStartClothes[k], false);
            _scene.Nude = _hStartNude;
            _scene.HMotion = _hStartMotion;
            if (_scene.HMotion.Length > 0)
                _sceneMotion = StartCoroutine(HoldHMotion(_scene, _sceneH, _sceneHeroine));
            if (_sceneMale != null && _scene.MaleSilhouette >= 0f)
                ShowSilhouette(_sceneMale, _scene.MaleSilhouette); // ChangeAnimator sets his drawing
            _pinned = null;
            _sceneCamera.transform.SetPositionAndRotation(_sceneCamPos, _sceneCamRot);
            _sceneCamera.fieldOfView = _sceneCamFov;
            // the eye as after a load: set at once while the scene comes back (the bridge's _KKSU_EyeSnap, 60 frames and until
            // its cut snap is over), not left within its dead zone wherever the changed scene had taken it (11-18: +0.32 stop
            // after a reset without this, against the floor of reloads 0.03 - 0.09). The liquid's reset is done meanwhile
            float snapBefore = Shader.GetGlobalFloat("_KKSU_EyeSnap");
            if (!_holdEye)
                Shader.SetGlobalFloat("_KKSU_EyeSnap", 1f);
            try
            {
                float from = Time.realtimeSinceStartup;
                for (int f = 0; f < 60 || ((BridgeStat(PluginStats(), "eyeCutSnap") ?? 0) != 0 && Time.realtimeSinceStartup - from < 5f); f++)
                    yield return null;
            }
            finally
            {
                if (!_holdEye)
                    Shader.SetGlobalFloat("_KKSU_EyeSnap", snapBefore);
            }
            _sceneTouched = false;
            Log("the kept H scene reset to its load: position " + _hStartPose + ", motion '" + _hStartMotion + "', clothes " +
                string.Join("", _hStartClothes.Select(b => b.ToString()).ToArray()) + ", fluids " + string.Join("", _hStartSiru.Select(b => b.ToString()).ToArray()) +
                (reset != null ? ", liquid reset" : ", no liquid API (older bridge)"));
            call.Result["pose"] = _hStartPose;
            call.Result["motion"] = _hStartMotion;
            call.Result["animation"] = _sceneH.flags.nowAnimationInfo?.nameAnimation;
        }

        // ClothesKind as the game numbers it (ChaFileDefine.ClothesKind)
        private static readonly string[] ClothesKinds = { "top", "bottom", "bra", "shorts", "gloves", "pantyhose", "socks", "shoes" };

        [BotCommand("clothes", Module = "h", Doc = "Pieces of a kept scene's character's clothes put in a state, as the game's clothes buttons do " +
                                                  "(ChaControl.SetClothesState): on, half (a top lifted, a bottom or shorts pulled aside - where the " +
                                                  "piece has a half state) or off. A state the piece does not have is left alone and reported. " +
                                                  "Result: each kind's state now, the kinds she wears and the kinds that have a half state.")]
        [BotParam("states", "string", Doc = "kind:state pairs, commas between; kind 0 top, 1 bottom, 2 bra, 3 shorts, 4 gloves, 5 pantyhose, " +
                                           "6 socks, 7 shoes; state 0 on, 1 half, 2 off (3: some pieces' second half state). Empty: report only")]
        [BotParam("who", "int", Default = "0", Doc = "the character (an H scene: 0 = the heroine; the main game: the member's place)")]
        private IEnumerator CmdClothes(BotCall call)
        {
            ChaControl c = SceneCharacter((int)call.Num("who", 0));
            var refused = new List<object>();
            foreach (string pair in call.Str("states", "").Split(',').Select(p => p.Trim()).Where(p => p.Length > 0))
            {
                string[] kv = pair.Split(':');
                if (kv.Length != 2 || !int.TryParse(kv[0].Trim(), out int kind) || !int.TryParse(kv[1].Trim(), out int state) ||
                    kind < 0 || kind >= ClothesKinds.Length || state < 0 || state > 3)
                    throw new ArgumentException("'" + pair + "': kind:state, kind 0 - 7, state 0 - 3");
                if (!c.IsClothes(kind))
                {
                    refused.Add(ClothesKinds[kind] + ": not worn");
                    continue;
                }
                if (!c.IsClothesStateType(kind, (byte)state))
                {
                    refused.Add(ClothesKinds[kind] + ": has no state " + state);
                    continue;
                }
                c.SetClothesState(kind, (byte)state, false);
            }
            yield return new WaitForSecondsRealtime(0.5f);
            var states = new Dictionary<string, object>();
            var worn = new List<object>();
            var half = new List<object>();
            for (int k = 0; k < ClothesKinds.Length; k++)
            {
                states[ClothesKinds[k]] = (int)c.fileStatus.clothesState[k];
                if (c.IsClothes(k))
                {
                    worn.Add(ClothesKinds[k]);
                    if (c.IsClothesStateType(k, 1))
                        half.Add(ClothesKinds[k]);
                }
            }
            Log("clothes of " + NameOf(c.chaFile) + ": " + string.Join(", ", states.Select(s => s.Key + " " + s.Value).ToArray()) +
                (refused.Count > 0 ? "; left alone: " + string.Join("; ", refused.Select(r => (string)r).ToArray()) : ""));
            call.Result["states"] = states;
            call.Result["worn"] = worn;
            call.Result["half"] = half;
            call.Result["refused"] = refused;
        }

        [BotCommand("finish", Module = "h", Caps = "fluids", Doc = "The game's own finish in the kept H scene: its action processor plays " +
                                                                  "M_OUT_Start (outside) or M_IN_Start (inside), as the game's buttons do; the " +
                                                                  "game's emitter fires as the animation passes 0.8. The male must be drawn " +
                                                                  "(malesilhouette): hidden, his animator does not follow and the emitter sits " +
                                                                  "elsewhere. The motion hold is stopped first. Result: the state played.")]
        [BotParam("inside", "bool", Default = "false", Doc = "M_IN_Start instead of M_OUT_Start")]
        private IEnumerator CmdFinish(BotCall call)
        {
            NeedHScene();
            if (_sceneMotion != null)
                StopCoroutine(_sceneMotion);
            _sceneMotion = null;
            string state = call.Flag("inside", false) ? "M_IN_Start" : "M_OUT_Start";
            var procs = Field(_sceneH, "lstProc") as List<HActionBase>;
            int mode = (int)_sceneH.flags.mode;
            HActionBase proc = procs != null && mode >= 0 && mode < procs.Count ? procs[mode] : null;
            if (proc == null)
                throw new InvalidOperationException("no action processor for mode " + _sceneH.flags.mode);
            bool played = proc.SetPlay(state, true);
            Log("finish: " + _sceneH.flags.mode + " " + state + (played ? "" : " (SetPlay said no)") +
                (_sceneMale != null && !_sceneMale.visibleAll ? " - the male is hidden: the game's emitter is not where he is drawn" : ""));
            float started = Time.realtimeSinceStartup;
            while (!_sceneHeroine.getAnimatorStateInfo(0).IsName(state) && Time.realtimeSinceStartup - started < 5f)
                yield return null;
            call.Result["state"] = state;
            call.Result["played"] = played && _sceneHeroine.getAnimatorStateInfo(0).IsName(state);
            call.Result["maleDrawn"] = _sceneMale != null && _sceneMale.visibleAll;
        }

        // ---- 0.7.0: the kept main-game scene changed in place (the bot's needs: another time of day, outfit or person without
        // leaving: a leave and a scene again is 30 s, these 2 - 15 s)

        // the kept main-game scene's map and where its hidden player stands (RunAction sets them when it keeps the scene)
        private ActionScene _sceneAct;
        private MapInfo.Param _sceneMap;
        private Vector3 _scenePlayerAt;
        private Quaternion _scenePlayerTurn;
        private int _nextMemberId = 120;

        private void NeedMainScene(string what)
        {
            if (_scene == null || _sceneIsH || _sceneAct == null || _sceneMap == null)
                throw new InvalidOperationException(what + " changes a kept main-game scene: scene first" + (_sceneIsH ? " (the kept scene is an H scene)" : ""));
        }

        [BotCommand("nextweek", Doc = "The game's next day of the week for the kept main-game scene (ActionGame.Cycle.NextWeek; no reload: " +
                                      "for what watches the day, like the liquid's dry traces). Result: the day before and now.")]
        private IEnumerator CmdNextWeek(BotCall call)
        {
            NeedMainScene("nextweek");
            call.Result["before"] = _sceneAct.Cycle.nowWeek.ToString();
            typeof(ActionGame.Cycle).GetMethod("NextWeek", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, Type.EmptyTypes, null).Invoke(_sceneAct.Cycle, null);
            yield return null;
            call.Result["week"] = _sceneAct.Cycle.nowWeek.ToString();
            Log("nextweek: " + call.Result["before"] + " -> " + call.Result["week"]);
        }

        [BotCommand("cycle", Doc = "Another time of day for the kept main-game scene: the map loaded again at that time (its sun, sky and " +
                                   "lamps), the group back where it stood. About 10 s. Result: the time now and the seconds it took.")]
        [BotParam("cycle", "string", Doc = "ActionGame.Cycle.Type: Daytime, Evening, Night, ... (the job key cycle=)")]
        [BotParam("settle", "number", Default = "2", Unit = "s", Doc = "after the reload (shots' steady= waits for the eye)")]
        private IEnumerator CmdCycle(BotCall call)
        {
            NeedMainScene("cycle");
            string name = call.Need("cycle");
            ActionGame.Cycle.Type cycle;
            try { cycle = (ActionGame.Cycle.Type)Enum.Parse(typeof(ActionGame.Cycle.Type), name.Trim(), true); }
            catch (Exception) { throw new ArgumentException("no time of day '" + name + "' (" + string.Join(", ", Enum.GetNames(typeof(ActionGame.Cycle.Type))) + ")"); }
            float from = Time.realtimeSinceStartup;
            _holdEye = false;
            IEnumerator again = ReloadForCycle(_scene, _sceneAct, _sceneMap, cycle, _scenePlayerAt, _scenePlayerTurn);
            while (again.MoveNext())
                yield return again.Current;
            _scene.Cycle = cycle.ToString();
            FaceLight(_scene);
            yield return new WaitForSecondsRealtime((float)call.Num("settle", 2.0));
            Log("cycle " + cycle + ": map " + MapSeen(_sceneAct, _sceneCamera) + (Camera.main != _sceneCamera ? "; the main camera is now another: " +
                (Camera.main != null ? Camera.main.name + " at " + Camera.main.transform.position.ToString("F1") : "none") : ""));
            call.Result["cycle"] = _sceneAct.Cycle.nowType.ToString();
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - from, 1);
        }

        // 2026-11-14 (the look line, a live test: white or black for seconds after walking into another map): the
        // main game's own map change on the kept scene, as walking through a door does (additive, the time of day kept), so
        // the eye's and the white balance's map changes can be checked as the player meets them. The group stays where it
        // was (it is the old map's); the pictures are the game's camera on the player
        [BotCommand("gomap", Doc = "The kept main-game scene's player goes to another map as through a door (the game's additive map change, " +
                                   "the time of day kept); the group stays behind. Result: the map now and the seconds it took.")]
        [BotParam("mapmatch", "string", Default = "", Doc = "a part of the map's name (as scene's mapmatch=)")]
        [BotParam("map", "int", Default = "-1", Doc = "the map's number (when no mapmatch)")]
        [BotParam("settle", "number", Default = "0", Unit = "s", Doc = "after the load")]
        private IEnumerator CmdGoMap(BotCall call)
        {
            NeedMainScene("gomap");
            string match = call.Str("mapmatch", "");
            int no = (int)call.Num("map", -1.0);
            MapInfo.Param target = match.Length > 0 ? MatchMap(_sceneAct.Map.infoDic.Values, match) :
                no >= 0 && _sceneAct.Map.infoDic.ContainsKey(no) ? _sceneAct.Map.infoDic[no] : null;
            if (target == null)
                throw new ArgumentException("no map matches '" + match + "' / " + no);
            if (string.IsNullOrEmpty(target.AssetName))
                throw new ArgumentException("map " + target.No + " " + target.MapName + " has no scene of its own: not a place to stand in");
            float from = Time.realtimeSinceStartup;
            _holdEye = false;
            int before = _sceneAct.Map.no;
            Log("gomap: from map " + before + " to " + target.No + " " + target.MapName + " (" + _sceneAct.Cycle.nowType + ")");
            _sceneAct.Player.mapNo = target.No;
            _sceneAct.Map.ChangeAsync(target.No, FadeCanvas.Fade.InOut, true);
            yield return new WaitForSecondsRealtime(1f);
            while (_sceneAct.Map.no != target.No || _sceneAct.Map.mapRoot == null || Loading)
            {
                if (Time.realtimeSinceStartup - from > 120f)
                    throw new Exception("map " + target.No + " did not load");
                yield return null;
            }
            _sceneMap = target;
            float loaded = Time.realtimeSinceStartup - from;
            yield return new WaitForSecondsRealtime((float)call.Num("settle", 0.0));
            Log("gomap: on map " + _sceneAct.Map.no + " after " + loaded.ToString("0.0") + " s");
            call.Result["map"] = _sceneAct.Map.no;
            call.Result["name"] = target.MapName;
            call.Result["seconds"] = Math.Round(loaded, 1);
        }

        [BotCommand("outfit", Doc = "Another outfit of the card for members of the kept scene (dressed fully; the H scene's heroine needs the " +
                                    "h module). Result: each one's name and outfit.")]
        [BotParam("outfit", "int", Doc = "the card's outfit: 0 plain, 1 swimsuit, 2 pajamas, 3 bath, more with MoreOutfits")]
        [BotParam("who", "int", Default = "-1", Doc = "the member's place in the group (0 = the first); -1 every member")]
        [BotParam("gameway", "int", Default = "0", Doc = "1: as the main game re-dresses an NPC on a location change (NPC.SynchroCoordinate): " +
                                                       "the reload's unload of unused assets switched off around it (VRAM line, 2026-11-13)")]
        private IEnumerator CmdOutfit(BotCall call)
        {
            if (_scene == null)
                throw new InvalidOperationException("no scene kept: scene first");
            if (_sceneIsH && !_clients[call.Client].Modules.Contains("h"))
                throw new InvalidOperationException("the kept scene is an H scene: its heroine's clothes are the h module's");
            int outfit = (int)call.Num("outfit", -1);
            if (outfit < 0)
                throw new ArgumentException("outfit: the card's outfit, 0 and up");
            int who = (int)call.Num("who", -1);
            // 2026-11-13 (VRAM line): the game's own path. NPC.SynchroCoordinate sets Character.enableCharaLoadGCClear false around
            // ChangeCoordinateTypeAndReload, so the reload skips its UnloadUnusedAssets + GC.Collect and the old clothes' composites
            // stay until some later unload; Dress leaves the flag as it is. The flag as found is reported either way.
            bool gameWay = call.Num("gameway", 0) != 0;
            bool unloadOnReload = Manager.Character.enableCharaLoadGCClear;
            call.Result["unloadOnReload"] = unloadOnReload;
            if (gameWay)
                Manager.Character.enableCharaLoadGCClear = false;
            var changed = new List<object>();
            try
            {
            if (_sceneIsH)
            {
                Dress(_sceneHeroine, outfit);
                _scene.Heroine.Outfit = outfit;
                changed.Add(NameOf(_sceneHeroine.chaFile) + ": " + OutfitName(_sceneHeroine, _sceneHeroine.fileStatus.coordinateType));
            }
            else
                for (int i = 0; i < _scene.Group.Count; i++)
                {
                    Member m = _scene.Group[i];
                    if (who >= 0 && i != who || m.Character == null)
                        continue;
                    Dress(m.Character, outfit);
                    m.Outfit = outfit;
                    changed.Add(NameOf(m.Character.chaFile) + ": " + OutfitName(m.Character, m.Character.fileStatus.coordinateType));
                }
            }
            finally
            {
                if (gameWay)
                    Manager.Character.enableCharaLoadGCClear = unloadOnReload;
            }
            if (changed.Count == 0)
                throw new ArgumentException("no member " + who + " in the kept scene");
            _solids = null;
            yield return new WaitForSecondsRealtime(1f);
            call.Result["changed"] = changed;
            call.Result["naked"] = Naked();
        }

        [BotCommand("member", Doc = "Another card in a member's place in the kept main-game scene: the member removed, the card loaded, dressed " +
                                    "and standing where she stood. Result: the name, outfit and seconds it took.")]
        [BotParam("who", "int", Doc = "the member's place in the group (0 = the first)")]
        [BotParam("card", "string", Doc = "the card's full path")]
        [BotParam("outfit", "int", Default = "the member's", Doc = "the card's outfit")]
        private IEnumerator CmdMember(BotCall call)
        {
            NeedMainScene("member");
            int who = (int)call.Num("who", -1);
            if (who < 0 || who >= _scene.Group.Count)
                throw new ArgumentException("no member " + who + " (the group has " + _scene.Group.Count + ")");
            string card = call.Need("card");
            if (!File.Exists(card))
                throw new ArgumentException("no card " + card);
            Member m = _scene.Group[who];
            int outfit = (int)call.Num("outfit", m.Outfit);
            float from = Time.realtimeSinceStartup;
            ChaFileControl file = LoadCard(card);
            if (m.Character != null)
            {
                string old = NameOf(m.Character.chaFile);
                Manager.Character.DeleteChara(m.Character, false);
                Log("member " + who + ": " + old + " removed");
            }
            m.Character = null;
            yield return null;
            ChaControl c = Manager.Character.CreateFemale(_groupRoot, _nextMemberId++, file, true);
            c.ChangeCoordinateType((ChaFileDefine.CoordinateType)Mathf.Max(outfit, 0), true);
            c.Load(false);
            while (!c.loadEnd)
            {
                if (Time.realtimeSinceStartup - from > 120f)
                    throw new Exception("the card did not finish loading in 120 s");
                yield return null;
            }
            // 2026-11-18 (WP9 9D, the standalone line): frames, not seconds - the load is over (loadEnd); the KKAPI controllers'
            // delayed reload takes a few frames; what the clothes bring in, the pictures' own settle waits for (BotSettle.cs)
            for (int f = 0; f < 10; f++)
                yield return null;
            m.Card = card;
            m.Outfit = outfit;
            m.Character = c;
            c.transform.SetPositionAndRotation(m.Position, m.Rotation);
            LogOutfits("group", c);
            Dress(c, outfit);
            StandPose(c);
            _solids = null;
            for (int f = 0; f < 10; f++)
                yield return null;
            call.Result["name"] = NameOf(c.chaFile);
            call.Result["outfit"] = OutfitName(c, c.fileStatus.coordinateType);
            call.Result["seconds"] = Math.Round(Time.realtimeSinceStartup - from, 1);
            call.Result["naked"] = Naked();
        }

        // ---- 0.7.0: a burst in the background (the bot's needs: something done while frames are taken - a sudden move, a
        // setting, a swap - at a known frame, from a script; the shots' burst= keys run a burst only inside a shots command)
        private Coroutine _burstRun;
        private bool _burstDone;
        private string _burstName;

        [BotCommand("burst_start", Doc = "Starts a burst of the kept scene from the camera as the last shots left it, in the background: the " +
                                         "command returns at once (its frame and game time), so the next commands happen during the burst. " +
                                         "burst_wait gives the frames. One burst at a time.")]
        [BotParam("name", "string", Doc = "the frames' prefix (<name>_burst_burst_<s>s.png, and <name>_burst_burst.json with each frame's number)")]
        [BotParam("times", "string", Default = "0-3/0.1", Doc = "the moments in game time, the bursttimes= format (from-to/step, commas)")]
        [BotParam("size", "string", Default = "960x540", Doc = "the frames' size, WxH")]
        private IEnumerator CmdBurstStart(BotCall call)
        {
            if (_scene == null || _sceneCamera == null)
                throw new InvalidOperationException("no scene kept: scene first");
            if (_sceneIsH && !_clients[call.Client].Modules.Contains("h"))
                throw new InvalidOperationException("the kept scene is an H scene: its pictures are the h module's");
            if (_burstRun != null && !_burstDone)
                throw new InvalidOperationException("a burst is running: burst_wait first");
            Job shot = CloneJob(_scene);
            shot.Stay = false;
            shot.Name = call.Need("name");
            ApplyKey(shot, "bursttimes", call.Str("times", "0-3/0.1"));
            ApplyKey(shot, "burstsize", call.Str("size", "960x540"));
            _burstName = shot.Name;
            _burstDone = false;
            _burstRun = StartCoroutine(RunBurst(shot));
            call.Result["frame"] = Time.frameCount;
            call.Result["gameTime"] = Time.time;
            yield break;
        }

        private IEnumerator RunBurst(Job shot)
        {
            try
            {
                IEnumerator burst = Burst(shot, _sceneCamera, "burst");
                while (burst.MoveNext())
                    yield return burst.Current;
            }
            finally
            {
                _burstDone = true;
            }
        }

        [BotCommand("burst_wait", Doc = "Waits for the burst burst_start began; its frames (file names) and the record with each frame's " +
                                        "number, game time and statistics.")]
        private IEnumerator CmdBurstWait(BotCall call)
        {
            if (_burstRun == null)
                throw new InvalidOperationException("no burst started");
            float from = Time.realtimeSinceStartup;
            while (!_burstDone && Time.realtimeSinceStartup - from < 600f)
                yield return null;
            _burstRun = null;
            string prefix = _burstName + "_burst_burst_";
            call.Result["frames"] = Directory.GetFiles(_outDir, prefix + "*.png").Select(f => (object)Path.GetFileName(f))
                .OrderBy(f => (string)f, StringComparer.Ordinal).ToList();
            call.Result["record"] = _burstName + "_burst_burst.json";
        }

        // ---- 2026-11-14 (the look line, a live test: white or black for seconds across map changes): the screen as
        // the player sees it, recorded in the background in real time - through a map's load too, which a shots command
        // cannot see (the bot waits for loads) - each frame with the exposure the bridge drew it at, whether the game was
        // loading and the map, so a transition can be watched and measured
        private Coroutine _recordRun;
        private bool _recordDone, _recordStop;
        private string _recordName;
        private readonly List<object> _recordRows = new List<object>();
        private readonly List<Dictionary<string, object>> _recordPendingFrames = new List<Dictionary<string, object>>();

        [BotCommand("record_start", Doc = "Records the screen (as shown, the game's own fades and interface included) in the background every " +
                                          "`every` seconds of real time for `seconds`; the command returns at once. record_wait gives the frames.")]
        [BotParam("name", "string", Doc = "the frames' prefix (<name>_rec_000.jpg ..., <name>_rec.json)")]
        [BotParam("seconds", "number", Default = "30", Unit = "s")]
        [BotParam("every", "number", Default = "0.25", Unit = "s")]
        [BotParam("width", "int", Default = "480", Doc = "the frames' width (the height as the screen's)")]
        private IEnumerator CmdRecordStart(BotCall call)
        {
            if (_recordRun != null && !_recordDone)
                throw new InvalidOperationException("a recording is running: record_wait first");
            _recordName = call.Need("name");
            _recordDone = false;
            _recordStop = false;
            _recordRun = StartCoroutine(RunRecord(_recordName, (float)call.Num("seconds", 30.0), (float)call.Num("every", 0.25),
                                                  Math.Max(64, (int)call.Num("width", 480.0))));
            call.Result["frame"] = Time.frameCount;
            yield break;
        }

        private IEnumerator RunRecord(string name, float seconds, float every, int width)
        {
            _recordRows.Clear();
            _recordPendingFrames.Clear();
            float from = Time.realtimeSinceStartup, next = from;
            int n = 0;
            try
            {
                while (Time.realtimeSinceStartup - from < seconds && !_recordStop)
                {
                    yield return new WaitForEndOfFrame();
                    float now = Time.realtimeSinceStartup;
                    // 2026-11-18 (the check of the bridge's asynchronous read-backs): every frame, not only the
                    // recorded ones - a read-back still pending outside a load is a frame that may show a stand-in colour
                    int pendingNow = BridgeStat(PluginStats(), "readbacksPending") ?? 0;
                    if (pendingNow > 0)
                    {
                        _recordPendingFrames.Add(new Dictionary<string, object>
                        {
                            { "frame", Time.frameCount }, { "t", Math.Round(now - from, 3) }, { "pending", pendingNow }, { "loading", Loading }
                        });
                        if (_recordPendingFrames.Count > 2000)
                            _recordPendingFrames.RemoveAt(0);
                    }
                    if (now < next)
                        continue;
                    next = now + every;
                    Texture2D screen = ScreenCapture.CaptureScreenshotAsTexture();
                    try
                    {
                        int w = width, h = Math.Max(1, screen.height * width / Math.Max(screen.width, 1));
                        RenderTexture small = RenderTexture.GetTemporary(w, h, 0);
                        Graphics.Blit(screen, small);
                        RenderTexture before = RenderTexture.active;
                        RenderTexture.active = small;
                        var image = new Texture2D(w, h, TextureFormat.RGB24, false);
                        image.ReadPixels(new Rect(0, 0, w, h), 0, 0, false);
                        image.Apply(false);
                        RenderTexture.active = before;
                        RenderTexture.ReleaseTemporary(small);
                        string file = name + "_rec_" + n.ToString("000") + ".jpg";
                        File.WriteAllBytes(Path.Combine(_outDir, file), image.EncodeToJPG(85));
                        Destroy(image);
                        _recordRows.Add(new Dictionary<string, object>
                        {
                            { "file", file }, { "t", Math.Round(now - from, 3) }, { "frame", Time.frameCount },
                            { "exposure", Shader.GetGlobalFloat("_KKSU_CameraExposure") }, { "loading", Loading },
                            { "map", _sceneAct != null && _sceneAct.Map != null ? _sceneAct.Map.no : -1 },
                            // the bridge's state for the shaders: x 1 while its rays are live, the light visibility's width
                            { "unified", Shader.GetGlobalVector("_KKSU_Unified").x }, { "lightMask", Shader.GetGlobalVector("_KKSU_LightMaskSize").x }
                        });
                        n++;
                    }
                    finally
                    {
                        Destroy(screen);
                    }
                }
            }
            finally
            {
                WriteJson(Path.Combine(_outDir, name + "_rec.json"), new Dictionary<string, object> { { "frames", _recordRows }, { "readbacksPendingFrames", new List<Dictionary<string, object>>(_recordPendingFrames) } });
                _recordPendingFrames.Clear();
                _recordDone = true;
            }
        }

        [BotCommand("record_wait", Doc = "Waits for the recording record_start began; its frames and record (<name>_rec.json: each frame's " +
                                         "time from the start, frame number, exposure, loading and map).")]
        [BotParam("stop", "int", Default = "0", Doc = "1: end the recording now instead of at its seconds")]
        private IEnumerator CmdRecordWait(BotCall call)
        {
            if (_recordRun == null)
                throw new InvalidOperationException("no recording started");
            if (call.Num("stop", 0.0) > 0.5)
                _recordStop = true;
            float from = Time.realtimeSinceStartup;
            while (!_recordDone && Time.realtimeSinceStartup - from < 900f)
                yield return null;
            _recordRun = null;
            call.Result["frames"] = _recordRows.Count;
            call.Result["record"] = _recordName + "_rec.json";
        }

        [BotCommand("move", Doc = "Moves a member of the kept main-game scene at once (this frame): by dx, dy, dz metres in the world and " +
                                  "turned by turn degrees about the vertical. Result: the frame and game time it happened at (to find it " +
                                  "in a burst's record).")]
        [BotParam("who", "int", Default = "0", Doc = "the member's place in the group")]
        [BotParam("dx", "number", Default = "0", Unit = "m")]
        [BotParam("dy", "number", Default = "0", Unit = "m")]
        [BotParam("dz", "number", Default = "0", Unit = "m")]
        [BotParam("turn", "number", Default = "0", Unit = "deg")]
        private IEnumerator CmdMove(BotCall call)
        {
            NeedMainScene("move");
            int who = (int)call.Num("who", 0);
            if (who < 0 || who >= _scene.Group.Count || _scene.Group[who].Character == null)
                throw new ArgumentException("no member " + who);
            Member m = _scene.Group[who];
            m.Position += new Vector3((float)call.Num("dx", 0), (float)call.Num("dy", 0), (float)call.Num("dz", 0));
            m.Rotation = Quaternion.AngleAxis((float)call.Num("turn", 0), Vector3.up) * m.Rotation;
            m.Character.transform.SetPositionAndRotation(m.Position, m.Rotation);
            _solids = null;
            call.Result["frame"] = Time.frameCount;
            call.Result["gameTime"] = Time.time;
            Log("member " + who + " moved to " + m.Position.ToString("F2") + " at frame " + Time.frameCount);
            yield break;
        }

        [BotCommand("locate", Doc = "Where a kept scene's character is, read at the frame's end (the pose as drawn): her eyes (the two eye " +
                                    "transforms the game turns), where her face looks (level), her root's position and forward, and the " +
                                    "bones asked for. For a script's own views (views=name:x,y,z>tx,ty,tz) and bursts.")]
        [BotParam("who", "int", Default = "0", Doc = "the member's place in the group (an H scene: 0 = the heroine; the studio: the " +
                                                    "scene's characters as studioscene lists them, the shown ones first)")]
        [BotParam("bones", "string", Default = "", Doc = "bone names, | between (e.g. cf_j_head|cf_j_spine03)")]
        private IEnumerator CmdLocate(BotCall call)
        {
            if (_sceneIsH && !_clients[call.Client].Modules.Contains("h"))
                throw new InvalidOperationException("the kept scene is an H scene: its characters are the h module's");
            ChaControl c = SceneCharacter((int)call.Num("who", 0));
            yield return new WaitForEndOfFrame();
            int eyeCount = FaceFrame(c, out Vector3 eyes, out Vector3 front);
            call.Result["name"] = NameOf(c.chaFile);
            call.Result["shown"] = c.visibleAll;
            call.Result["eyes"] = new List<object> { eyes.x, eyes.y, eyes.z };
            call.Result["eyesFound"] = eyeCount;
            call.Result["front"] = new List<object> { front.x, front.y, front.z };
            call.Result["root"] = new List<object> { c.transform.position.x, c.transform.position.y, c.transform.position.z };
            Vector3 forward = c.transform.forward;
            call.Result["forward"] = new List<object> { forward.x, forward.y, forward.z };
            var bones = new Dictionary<string, object>();
            string[] wanted = call.Str("bones", "").Split('|').Select(b => b.Trim()).Where(b => b.Length > 0).ToArray();
            if (wanted.Length > 0)
            {
                var all = c.GetComponentsInChildren<Transform>(true);
                foreach (string name in wanted)
                {
                    Transform t = all.FirstOrDefault(x => x.name == name);
                    bones[name] = t == null ? null : (object)new List<object> { t.position.x, t.position.y, t.position.z };
                }
            }
            call.Result["bones"] = bones;
        }

        // the kept scene's people wearing nothing of top, bottom, bra and shorts (an empty outfit of the card): their names.
        // Nude is H: a non-H script hears of it in the result (kksbot raises) and picks another outfit
        private List<object> Naked()
        {
            IEnumerable<ChaControl> people = _sceneIsH ? new[] { _sceneHeroine } : _scene.Group.Select(m => m.Character);
            var naked = new List<object>();
            foreach (ChaControl c in people.Where(c => c != null))
            {
                int worn = ClothesWorn(c);
                Log(NameOf(c.chaFile) + " wears " + worn + " of top, bottom, bra, shorts" + (worn == 0 ? " - WARNING naked: the card's outfit " +
                    (int)c.fileStatus.coordinateType + " is empty (nude is H; pick another outfit)" : ""));
                if (worn == 0)
                    naked.Add(NameOf(c.chaFile));
            }
            return naked;
        }

        // ---- 0.7.0: generic commands in place of one-experiment keys (the skin line's 0.6.52 nipple and 0.6.56 underhair sweeps
        // and exports): the game's lists by name (mods' ids change every start), a type set on the scene's women, any texture
        // of a character's renderer, a mesh's region by vertex colour

        private ChaControl SceneCharacter(int index)
        {
            if (_scene == null)
                throw new InvalidOperationException("no scene kept: scene (or hscene) first");
            if (_studioCharacters != null)
            {
                if (index >= 0 && index < _studioCharacters.Count && _studioCharacters[index] != null)
                    return _studioCharacters[index];
                throw new ArgumentException("no character " + index + " in the studio scene (" + _studioCharacters.Count + " there)");
            }
            if (_sceneHeroine != null && index == 0)
                return _sceneHeroine;
            if (index >= 0 && index < _scene.Group.Count && _scene.Group[index].Character != null)
                return _scene.Group[index].Character;
            throw new ArgumentException("no character " + index + " in the kept scene");
        }

        private static Dictionary<int, ListInfoBase> GameList(string category)
        {
            ChaListDefine.CategoryNo no;
            try { no = (ChaListDefine.CategoryNo)Enum.Parse(typeof(ChaListDefine.CategoryNo), category, true); }
            catch (Exception) { throw new ArgumentException("no list category '" + category + "' (ChaListDefine.CategoryNo: mt_nip, mt_underhair, ...)"); }
            return Manager.Character.chaListCtrl.GetCategoryInfo(no);
        }

        [BotCommand("list", Doc = "A list of the game's (with the mods'): every entry's id and name. Mods' ids are given out anew each start: " +
                                  "match by name.")]
        [BotParam("category", "string", Doc = "ChaListDefine.CategoryNo, e.g. mt_nip (nipple types), mt_underhair (pubic hair types)")]
        private IEnumerator CmdList(BotCall call)
        {
            Dictionary<int, ListInfoBase> all = GameList(call.Need("category"));
            call.Result["entries"] = all.OrderBy(kv => kv.Key).Select(kv => (object)new Dictionary<string, object> { { "id", kv.Key }, { "name", kv.Value?.Name ?? "" } }).ToList();
            yield break;
        }

        // the body types chara_type sets, each with the field and the call the maker uses; the women's own put back on leave
        private readonly Dictionary<string, Dictionary<ChaControl, int>> _ownTypes = new Dictionary<string, Dictionary<ChaControl, int>>();

        private static bool SetBodyType(ChaControl c, string category, int id, out int before)
        {
            switch (category.ToLowerInvariant())
            {
                case "mt_nip": before = c.fileBody.nipId; c.fileBody.nipId = id; c.ChangeSettingNip(); return true;
                case "mt_underhair": before = c.fileBody.underhairId; c.fileBody.underhairId = id; c.ChangeSettingUnderhair(); return true;
                default: before = 0; return false;
            }
        }

        [BotCommand("chara_type", Doc = "A body type set on every woman of the kept scene as the maker sets it (mt_nip: nipple type, " +
                                        "mt_underhair: pubic hair type), by id or by name; their own put back when the scene is left.")]
        [BotParam("category", "string", Doc = "mt_nip or mt_underhair")]
        [BotParam("value", "string", Doc = "the entry's id or name (list gives them)")]
        private IEnumerator CmdCharaType(BotCall call)
        {
            if (_scene == null)
                throw new InvalidOperationException("no scene kept: scene (or hscene) first");
            string category = call.Need("category"), value = call.Need("value");
            Dictionary<int, ListInfoBase> all = GameList(category);
            int id = int.TryParse(value, out int n) && all.ContainsKey(n) ? n :
                all.Where(kv => kv.Value != null && string.Equals((kv.Value.Name ?? "").Trim(), value.Trim(), StringComparison.OrdinalIgnoreCase))
                   .Select(kv => kv.Key).DefaultIfEmpty(int.MinValue).First();
            if (id == int.MinValue)
                throw new ArgumentException("no " + category + " entry '" + value + "'");
            if (!_ownTypes.TryGetValue(category, out Dictionary<ChaControl, int> own))
                _ownTypes[category] = own = new Dictionary<ChaControl, int>();
            int set = 0;
            foreach (ChaControl c in FindObjectsOfType<ChaControl>().Where(c => c != null && c.sex == 1 && c.fileBody != null))
            {
                if (!SetBodyType(c, category, id, out int before))
                    throw new ArgumentException("chara_type sets mt_nip and mt_underhair (not " + category + ")");
                if (!own.ContainsKey(c))
                    own[c] = before;
                set++;
            }
            yield return new WaitForSecondsRealtime(1f);
            call.Result["id"] = id;
            call.Result["name"] = all[id]?.Name ?? "";
            call.Result["women"] = set;
        }

        private void PutTypesBack()
        {
            foreach (KeyValuePair<string, Dictionary<ChaControl, int>> category in _ownTypes)
                foreach (KeyValuePair<ChaControl, int> c in category.Value)
                    if (c.Key != null)
                    {
                        try { SetBodyType(c.Key, category.Key, c.Value, out _); }
                        catch (Exception e) { Log("WARNING " + category.Key + " not put back: " + e.Message); }
                    }
            _ownTypes.Clear();
        }

        private Renderer CharacterRenderer(ChaControl c, string name)
        {
            if (string.IsNullOrEmpty(name) || name == "body")
                return c.rendBody;
            Renderer r = c.GetComponentsInChildren<Renderer>(true).FirstOrDefault(x => x != null && x.name.IndexOf(name, StringComparison.OrdinalIgnoreCase) >= 0);
            return r ?? throw new ArgumentException("no renderer of " + NameOf(c.chaFile) + " whose name has '" + name + "'");
        }

        [BotCommand("export_texture", Doc = "A texture of a kept scene's character's renderer saved as PNG in the session folder (as the material " +
                                            "holds it now: overlays composited by the game, cards' own textures).")]
        [BotParam("property", "string", Doc = "the material's texture property, e.g. _MainTex, _overtex1 (nipple overlay), _overtex2 (pubic hair)")]
        [BotParam("renderer", "string", Default = "body", Doc = "a part of the renderer's name; body: the body")]
        [BotParam("who", "int", Default = "0", Doc = "the character: 0 the heroine (or the group's first), 1 ... the group's next")]
        [BotParam("file", "string", Doc = "the PNG's name (default <character>_<renderer>_<property>.png)")]
        [BotParam("slot", "int", Default = "0", Doc = "the renderer's material slot (2026-11-13; beyond the submeshes: layers drawn again)")]
        private IEnumerator CmdExportTexture(BotCall call)
        {
            ChaControl c = SceneCharacter((int)call.Num("who", 0));
            Renderer r = CharacterRenderer(c, call.Str("renderer", "body"));
            string property = call.Need("property");
            Material[] slots = r.sharedMaterials;
            int slot = (int)call.Num("slot", 0);
            Material m = slot >= 0 && slot < slots.Length ? slots[slot] : null;
            Texture t = m != null && m.HasProperty(property) ? m.GetTexture(property) : null;
            if (t == null)
                throw new ArgumentException(r.name + "'s material has no texture in " + property);
            RenderTexture rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            RenderTexture before = RenderTexture.active;
            Graphics.Blit(t, rt);
            RenderTexture.active = rt;
            var copy = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false, false);
            copy.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0);
            copy.Apply(false, false);
            RenderTexture.active = before;
            RenderTexture.ReleaseTemporary(rt);
            string safe(string s) => new string(s.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
            string file = call.Str("file", safe(NameOf(c.chaFile)) + "_" + safe(r.name) + "_" + safe(property) + ".png");
            File.WriteAllBytes(Path.Combine(_outDir, file), copy.EncodeToPNG());
            Destroy(copy);
            call.Result["file"] = file;
            call.Result["texture"] = t.name;
            call.Result["size"] = new List<object> { t.width, t.height };
            yield break;
        }

        // 2026-11-13 (hair colour lost under unified shading): every renderer and material of a character as it is now - shader,
        // queue, keywords, every property the shader declares, a material property block's values - to compare two states
        [BotCommand("materials", Doc = "Every renderer of a kept scene's character with its materials as they are now (shader, queue, keywords, " +
                                       "every property the shader declares, textures with size and id, a property block's values) as a text file " +
                                       "in the session folder.")]
        [BotParam("who", "int", Default = "0", Doc = "the character: 0 the heroine (or the group's first), 1 ... the group's next")]
        [BotParam("file", "string", Doc = "the file's name (default <character>_materials.txt)")]
        private IEnumerator CmdMaterials(BotCall call)
        {
            ChaControl c = SceneCharacter((int)call.Num("who", 0));
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            var block = new MaterialPropertyBlock();
            int count = 0;
            string Value(Shader s, int i, Func<string, Vector4> vec, Func<string, float> num, Func<string, Texture> tex)
            {
                string n = s.GetPropertyName(i);
                switch (s.GetPropertyType(i))
                {
                    case ShaderPropertyType.Color:
                    case ShaderPropertyType.Vector:
                        Vector4 v = vec(n);
                        return "(" + v.x.ToString("0.###", inv) + "," + v.y.ToString("0.###", inv) + "," + v.z.ToString("0.###", inv) + "," + v.w.ToString("0.###", inv) + ")";
                    case ShaderPropertyType.Texture:
                        Texture t = tex(n);
                        return t == null ? "-" : "'" + t.name + "' " + t.width + "x" + t.height + " #" + t.GetInstanceID() +
                               (t is Texture2D t2 ? " " + t2.format : t is RenderTexture rt ? " RT " + rt.format + (rt.sRGB ? " sRGB" : " linear") : "");
                    default:
                        return num(n).ToString("0.####", inv);
                }
            }
            foreach (Renderer r in c.GetComponentsInChildren<Renderer>(true))
            {
                if (r == null || r is ParticleSystemRenderer)
                    continue;
                count++;
                sb.Append("renderer '").Append(r.name).Append("' ").Append(r.GetType().Name).Append(" enabled ").Append(r.enabled)
                  .Append(" active ").Append(r.gameObject.activeInHierarchy).Append(" layer ").Append(r.gameObject.layer);
                bool hasBlock = r.HasPropertyBlock();
                sb.Append(hasBlock ? " BLOCK" : "").AppendLine();
                if (hasBlock)
                    r.GetPropertyBlock(block);
                Material[] materials = r.sharedMaterials;
                for (int k = 0; k < materials.Length; k++)
                {
                    Material m = materials[k];
                    if (m == null)
                    {
                        sb.Append("  [").Append(k).AppendLine("] null");
                        continue;
                    }
                    Shader s = m.shader;
                    sb.Append("  [").Append(k).Append("] '").Append(m.name).Append("' #").Append(m.GetInstanceID()).Append(" shader '")
                      .Append(s != null ? s.name : "null").Append("' queue ").Append(m.renderQueue).Append(" keywords [")
                      .Append(string.Join(" ", m.shaderKeywords ?? new string[0])).AppendLine("]");
                    if (s == null)
                        continue;
                    sb.Append("     ");
                    for (int i = 0; i < s.GetPropertyCount(); i++)
                        sb.Append(s.GetPropertyName(i)).Append('=').Append(Value(s, i, m.GetVector, m.GetFloat, m.GetTexture)).Append(' ');
                    // the bridge's own per-material values (set by the takeover, not declared by the shaders)
                    if (s.name.StartsWith("KKSUnified/", StringComparison.Ordinal))
                    {
                        // (a value set with SetFloat reads back only through GetFloat, one set with SetVector only through GetVector)
                        Vector4 tint = m.GetVector("_KKSU_Tint");
                        sb.Append("_KKSU_Tint=(").Append(tint.x.ToString("0.###", inv)).Append(',').Append(tint.y.ToString("0.###", inv)).Append(',')
                          .Append(tint.z.ToString("0.###", inv)).Append(',').Append(tint.w.ToString("0.###", inv)).Append(") ");
                        foreach (string n in new[] { "_KKSU_Pbr", "_KKSU_PbrMetal", "_KKSU_PbrSmooth", "_KKSU_Class", "_KKSU_Sclera" })
                            sb.Append(n).Append('=').Append(m.GetFloat(n).ToString("0.###", inv)).Append(' ');
                    }
                    sb.AppendLine();
                    if (hasBlock && !block.isEmpty)
                    {
                        sb.Append("     block: ");
                        for (int i = 0; i < s.GetPropertyCount(); i++)
                        {
                            string n = s.GetPropertyName(i);
                            string bv = Value(s, i, block.GetVector, block.GetFloat, block.GetTexture);
                            if (bv != "(0,0,0,0)" && bv != "0" && bv != "-")
                                sb.Append(n).Append('=').Append(bv).Append(' ');
                        }
                        sb.AppendLine();
                    }
                }
            }
            string safe(string s) => new string(s.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
            string file = call.Str("file", safe(NameOf(c.chaFile)) + "_materials.txt");
            File.WriteAllText(Path.Combine(_outDir, file), sb.ToString(), new UTF8Encoding(false));
            call.Result["file"] = file;
            call.Result["renderers"] = count;
            yield break;
        }

        [BotCommand("mesh_census", Doc = "How many Mesh objects with a name are loaded (Resources.FindObjectsOfTypeAll: scene and asset copies alike), " +
                                         "to see copies made at run time being destroyed; eyes=: the kept scene's character's eyes held at an opening (0 closed).")]
        [BotParam("name", "string", Default = "cf_O_face", Doc = "the mesh's exact name")]
        [BotParam("eyes", "number", Default = "-1", Doc = "0..1: the eyes' largest opening, blinking off; below 0: left alone")]
        [BotParam("who", "int", Default = "0")]
        private IEnumerator CmdMeshCensus(BotCall call)
        {
            string name = call.Str("name", "cf_O_face");
            int count = 0;
            foreach (Mesh m in Resources.FindObjectsOfTypeAll<Mesh>())
                if (m != null && m.name == name)
                    count++;
            call.Result["name"] = name;
            call.Result["count"] = count;
            float eyes = (float)call.Num("eyes", -1);
            ChaControl c = _scene != null ? SceneCharacter((int)call.Num("who", 0)) : null;
            if (c != null)
            {
                // the head the card uses (a third-party head: an id outside the game's own list) and its face mesh
                call.Result["headId"] = c.fileFace != null ? c.fileFace.headId : -1;
                var face = c.rendFace as SkinnedMeshRenderer;
                call.Result["faceMesh"] = face != null && face.sharedMesh != null ? face.sharedMesh.name + " " + face.sharedMesh.vertexCount : "none";
            }
            if (eyes >= 0f && c != null)
            {
                c.ChangeEyesBlinkFlag(false);
                c.ChangeEyesOpenMax(Mathf.Clamp01(eyes));
                call.Result["eyes"] = eyes;
            }
            yield break;
        }

        private GameObject _greyCard;

        [BotCommand("greycard", Doc = "A matte grey card in the scene (a quad, Unity's Standard shader: albedo as given, no gloss, no metal; lit and " +
                                      "shadowed as any prop): what a known reflectance reads beside the character. One card: a second call moves it; " +
                                      "remove=1 takes it away. Result: its renderer's bounds and the shader its material has now.")]
        [BotParam("pos", "string", Doc = "x,y,z of its centre in the scene (m)")]
        [BotParam("rot", "string", Default = "0,0,0", Doc = "x,y,z degrees; at 0 its lit face looks along -z")]
        [BotParam("size", "number", Default = "0.2", Unit = "m", Doc = "its side")]
        [BotParam("albedo", "number", Default = "0.18", Doc = "linear reflectance")]
        [BotParam("colour", "string", Default = "", Doc = "r,g,b linear reflectance instead of albedo (a card of a known colour, a skin tone)")]
        [BotParam("remove", "int", Default = "0")]
        private IEnumerator CmdGreyCard(BotCall call)
        {
            if (call.Num("remove", 0) > 0.5)
            {
                if (_greyCard != null)
                    UnityEngine.Object.Destroy(_greyCard);
                _greyCard = null;
                call.Result["removed"] = true;
                yield break;
            }
            if (_greyCard == null)
            {
                _greyCard = GameObject.CreatePrimitive(PrimitiveType.Quad);
                _greyCard.name = "KKSBot_GreyCard";
                // the game's cameras draw its own layers only: the card goes on the map's
                int layer = LayerMask.NameToLayer("Map");
                _greyCard.layer = layer >= 0 ? layer : 11;
                Collider collider = _greyCard.GetComponent<Collider>();
                if (collider != null)
                    UnityEngine.Object.Destroy(collider);
                var material = new Material(Shader.Find("Standard")) { name = "KKSBot_GreyCard" };
                _greyCard.GetComponent<MeshRenderer>().sharedMaterial = material;
            }
            float albedo = Mathf.Clamp01((float)call.Num("albedo", 0.18));
            Material card = _greyCard.GetComponent<MeshRenderer>().sharedMaterial;
            card.color = new Color(albedo, albedo, albedo, 1f).gamma; // the property is sRGB-encoded
            string colour = call.Str("colour", "");
            if (!string.IsNullOrEmpty(colour))
            {
                Vector3 c = GreyCardTriple(colour);
                card.color = new Color(Mathf.Clamp01(c.x), Mathf.Clamp01(c.y), Mathf.Clamp01(c.z), 1f).gamma;
            }
            if (card.HasProperty("_Glossiness"))
                card.SetFloat("_Glossiness", 0f);
            if (card.HasProperty("_Metallic"))
                card.SetFloat("_Metallic", 0f);
            float size = Mathf.Max(0.01f, (float)call.Num("size", 0.2));
            _greyCard.transform.position = GreyCardTriple(call.Str("pos", "0,0,0"));
            _greyCard.transform.rotation = Quaternion.Euler(GreyCardTriple(call.Str("rot", "0,0,0")));
            _greyCard.transform.localScale = new Vector3(size, size, 1f);
            yield return null;
            yield return null;
            Bounds bounds = _greyCard.GetComponent<MeshRenderer>().bounds;
            call.Result["centre"] = bounds.center.x.ToString("0.###") + "," + bounds.center.y.ToString("0.###") + "," + bounds.center.z.ToString("0.###");
            call.Result["shader"] = card.shader != null ? card.shader.name : "none";
            call.Result["albedo"] = albedo;
            call.Result["layer"] = LayerMask.LayerToName(_greyCard.layer) + " " + _greyCard.layer;
            call.Result["visible"] = _greyCard.GetComponent<MeshRenderer>().isVisible;
        }

        private static Vector3 GreyCardTriple(string text)
        {
            string[] parts = (text ?? "").Split(',');
            Vector3 v = Vector3.zero;
            for (int i = 0; i < 3 && i < parts.Length; i++)
                v[i] = float.Parse(parts[i].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            return v;
        }

        [BotCommand("export_mesh", Doc = "A region of a kept scene's character's mesh (its vertices whose colour channel is above a threshold, and " +
                                         "the triangles with one of them), bind pose, mesh space: \"v i x y z nx ny nz u0 v0 u2 v2 r g b a\" and " +
                                         "\"t a b c\" lines (0.6.56's underhair_mesh.txt, for any channel and renderer).")]
        [BotParam("channel", "string", Default = "b", Doc = "the vertex colour's r, g, b or a")]
        [BotParam("threshold", "number", Default = "0.01")]
        [BotParam("renderer", "string", Default = "body", Doc = "a part of the renderer's name; body: the body")]
        [BotParam("who", "int", Default = "0")]
        [BotParam("file", "string", Doc = "the file's name (default <character>_<renderer>_<channel>.txt)")]
        private IEnumerator CmdExportMesh(BotCall call)
        {
            ChaControl c = SceneCharacter((int)call.Num("who", 0));
            Renderer r = CharacterRenderer(c, call.Str("renderer", "body"));
            Mesh mesh = r is SkinnedMeshRenderer s ? s.sharedMesh : r.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || !mesh.isReadable)
                throw new ArgumentException(r.name + ": no readable mesh");
            string channel = call.Str("channel", "b").ToLowerInvariant();
            float threshold = (float)call.Num("threshold", 0.01);
            Vector3[] v = mesh.vertices;
            Vector3[] nrm = mesh.normals;
            Color[] col = mesh.colors;
            var uv0 = new List<Vector2>();
            var uv2 = new List<Vector2>();
            mesh.GetUVs(0, uv0);
            mesh.GetUVs(2, uv2);
            // 2026-12-14: threshold below 0 takes every vertex, also of a mesh without vertex colours (faces: written as 0 0 0 0)
            if (col.Length != v.Length)
            {
                if (threshold >= 0f)
                    throw new ArgumentException(mesh.name + " has no vertex colours");
                col = new Color[v.Length];
                for (int i = 0; i < col.Length; i++)
                    col[i] = new Color(0f, 0f, 0f, 0f);
            }
            var keep = new bool[v.Length];
            int kept = 0;
            for (int i = 0; i < v.Length; i++)
            {
                float x = channel == "r" ? col[i].r : channel == "g" ? col[i].g : channel == "a" ? col[i].a : col[i].b;
                if (x > threshold)
                {
                    keep[i] = true;
                    kept++;
                }
            }
            var inv = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("# " + mesh.name + " (" + r.name + " of " + NameOf(c.chaFile) + "): " + v.Length + " vertices, " + kept + " with " + channel + " > " +
                          threshold.ToString(inv) + "; bounds " + mesh.bounds + "; lossy scale " + r.transform.lossyScale);
            for (int i = 0; i < v.Length; i++)
            {
                if (!keep[i])
                    continue;
                Vector3 nn = i < nrm.Length ? nrm[i] : Vector3.zero;
                Vector2 a = i < uv0.Count ? uv0[i] : Vector2.zero, b = i < uv2.Count ? uv2[i] : Vector2.zero;
                sb.AppendLine(string.Format(inv, "v {0} {1:R} {2:R} {3:R} {4:0.#####} {5:0.#####} {6:0.#####} {7:0.######} {8:0.######} {9:0.######} {10:0.######} {11:0.###} {12:0.###} {13:0.###} {14:0.###}",
                    i, v[i].x, v[i].y, v[i].z, nn.x, nn.y, nn.z, a.x, a.y, b.x, b.y, col[i].r, col[i].g, col[i].b, col[i].a));
            }
            int[] tris = mesh.triangles;
            int triangles = 0;
            for (int t = 0; t + 2 < tris.Length; t += 3)
                if (keep[tris[t]] || keep[tris[t + 1]] || keep[tris[t + 2]])
                {
                    sb.AppendLine("t " + tris[t] + " " + tris[t + 1] + " " + tris[t + 2]);
                    triangles++;
                }
            string safe(string x) => new string(x.Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());
            string file = call.Str("file", safe(NameOf(c.chaFile)) + "_" + safe(r.name) + "_" + channel + ".txt");
            File.WriteAllText(Path.Combine(_outDir, file), sb.ToString());
            call.Result["file"] = file;
            call.Result["vertices"] = kept;
            call.Result["triangles"] = triangles;
            yield break;
        }

        [BotCommand("leave", Doc = "Leaves the kept scene (its characters let go) and goes back to the title.")]
        private IEnumerator CmdLeave(BotCall call)
        {
            IEnumerator leave = LeaveScene();
            while (leave.MoveNext())
                yield return leave.Current;
            IEnumerator title = CmdTitle(call);
            while (title.MoveNext())
                yield return title.Current;
        }

        [BotCommand("studioscene", Doc = "The studio only (run_jobs.ps1 -Studio): loads a scene file and keeps it for shots (shots=default: " +
                                         "the studio's camera as the scene left it). Result: the scene's name, how many characters it " +
                                         "has and each one's name and whether it is shown (people), in the order who= counts them " +
                                         "(locate and the other per-character commands): the shown ones first.")]
        [BotParam("path", "string", Doc = "the scene's .png, relative to UserData/Studio/scene, or a full path")]
        [BotParam("settle", "number", Doc = "the most s to wait after loading (default 10): it ends sooner once the bridge has taken " +
                                            "the new scene's materials over and taken nothing more for 2 s (at least 3 s)")]
        private IEnumerator CmdStudioScene(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studioscene is the studio's (Session(studio=True))");
            string path = call.Need("path");
            string full = Path.IsPathRooted(path) ? path : Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "Studio"),
                                                                          Path.Combine("scene", path));
            if (!File.Exists(full))
                throw new FileNotFoundException("no studio scene " + full);
            float settle = call.Args.TryGetValue("settle", out object s) ? Convert.ToSingle(s, CultureInfo.InvariantCulture) : 10f;
            var studio = FindObjectOfType<Studio.Studio>();
            if (studio == null)
                throw new InvalidOperationException("the studio is not up");
            Log("==== studio scene (kept): " + full);
            float loadedAt = Time.unscaledTime;
            // 2026-11-12: the studio's own way, as its load button does: LoadSceneCoroutine, which waits for the scene's map.
            // LoadScene (the synchronous one, used until now) releases the old map and asks for the new one in the same frame:
            // after a scene with a map the new one never came (the old one still unloading), and every scene loaded after a
            // scene with a map was pictured on black, its own lighting gone (the magic circle once in its classroom, once in
            // the dark; the pool once by the minshuku, once in the void)
            yield return studio.StartCoroutine(studio.LoadSceneCoroutine(full));
            var map = FindObjectOfType<Studio.Map>();
            float mapWait = Time.realtimeSinceStartup;
            while (map != null && map.isLoading && Time.realtimeSinceStartup - mapWait < 30f)
                yield return null;
            int wantedMap = studio.sceneInfo != null ? studio.sceneInfo.map : -1;
            if (map != null && wantedMap >= 0 && map.no != wantedMap)
                Log("WARNING: the scene's map " + wantedMap + " did not come (the studio shows map " + map.no + ")");
            else if (wantedMap >= 0)
                Log("map " + wantedMap + " loaded");
            // 2026-11-12: the lines queue for one game, and a fixed 20 s a scene was most of a run: ready once the bridge has taken
            // the new scene's materials over (its _KKSU_LastTakeover, the time of the last material it took over) and nothing for 2 s
            float started = Time.realtimeSinceStartup;
            while (Time.realtimeSinceStartup - started < settle)
            {
                float last = Shader.GetGlobalFloat("_KKSU_LastTakeover");
                if (Time.realtimeSinceStartup - started >= 3f && last >= loadedAt && Time.unscaledTime - last >= 2f)
                    break;
                yield return null;
            }
            Log("studio scene settled after " + (Time.realtimeSinceStartup - started).ToString("0.0", CultureInfo.InvariantCulture) + " s (the most " +
                settle.ToString("0", CultureInfo.InvariantCulture) + ")");
            var job = new Job { Name = Path.GetFileNameWithoutExtension(full), Stay = true };
            _job = job;
            _scene = job;
            _sceneIsH = false;
            _sceneCamera = Camera.main;
            // the shown characters first (a scene hides some: visibleAll off), in the order Unity gives them (a stable sort)
            _studioCharacters = FindObjectsOfType<ChaControl>().OrderBy(c => c.visibleAll ? 0 : 1).ToList();
            _sceneHeroine = _studioCharacters.FirstOrDefault();
            if (_sceneCamera == null)
                throw new InvalidOperationException("the studio has no main camera");
            call.Result["scene"] = job.Name;
            call.Result["characters"] = _studioCharacters.Count;
            StudioLightReadback(call); // 2026-12-14: where the character light points in the scene as loaded
            call.Result["people"] = _studioCharacters.Select(c => (object)new Dictionary<string, object> {
                ["name"] = NameOf(c.chaFile), ["shown"] = c.visibleAll }).ToList();
            Log("studio scene's characters (who= in that order): " + string.Join(", ", _studioCharacters.Select((c, i) =>
                i + " " + NameOf(c.chaFile) + (c.visibleAll ? "" : " (hidden)")).ToArray()));
        }

        // 2026-12-13 (to hold the variables still, the card author's picture may be made again with the game's own
        // rendering and the shader the author used - the same card in a like pose and scene - which also gives what a picture
        // alone does not): a kept studio scene's character becomes another card, or takes one of the studio's poses
        [BotCommand("studiocard", Doc = "The studio only, after studioscene: one of the scene's characters becomes another card (the studio's own " +
                                        "change of character: the pose, the place and the scene stay), and / or takes one of the studio's poses. " +
                                        "Result: the character's name, the pose in force (group, category, no).")]
        [BotParam("who", "int", Doc = "the character, as studioscene lists them (default 0)")]
        [BotParam("card", "string", Doc = "the card's .png, relative to UserData/chara/female, or a full path; none: the card stays")]
        [BotParam("anime", "string", Doc = "a pose of the studio's list as group,category,no; none: the pose stays")]
        [BotParam("outfit", "int", Doc = "the coordinate the character wears, 0 - 6; none: as the card comes")]
        [BotParam("settle", "number", Doc = "s to wait after the change (default 6)")]
        private IEnumerator CmdStudioCard(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studiocard is the studio's (Session(studio=True))");
            if (_studioCharacters == null || _studioCharacters.Count == 0)
                throw new InvalidOperationException("no studio scene with a character is kept (studioscene first)");
            int who = call.Args.TryGetValue("who", out object w) ? Convert.ToInt32(w, CultureInfo.InvariantCulture) : 0;
            if (who < 0 || who >= _studioCharacters.Count)
                throw new InvalidOperationException("the scene has " + _studioCharacters.Count + " characters, who=" + who);
            ChaControl cha = _studioCharacters[who];
            Studio.OCIChar oci = Studio.Studio.Instance.dicObjectCtrl.Values.OfType<Studio.OCIChar>().FirstOrDefault(o => o.charInfo == cha);
            if (oci == null)
                throw new InvalidOperationException("the studio does not hold character " + who + " as one of its own");
            float settle = call.Args.TryGetValue("settle", out object s) ? Convert.ToSingle(s, CultureInfo.InvariantCulture) : 6f;
            if (call.Args.TryGetValue("card", out object c) && !string.IsNullOrEmpty(Convert.ToString(c)))
            {
                string card = Convert.ToString(c);
                string full = Path.IsPathRooted(card) ? card : Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "chara"),
                                                                              Path.Combine("female", card));
                if (!File.Exists(full))
                    throw new FileNotFoundException("no card " + full);
                Log("==== studio character " + who + " becomes " + full);
                oci.ChangeChara(full);
                yield return null;
            }
            if (call.Args.TryGetValue("outfit", out object fit) && fit != null)
            {
                oci.SetCoordinateInfo((ChaFileDefine.CoordinateType)Convert.ToInt32(fit, CultureInfo.InvariantCulture), true);
                yield return new WaitForSecondsRealtime(2f);
            }
            if (call.Args.TryGetValue("anime", out object a) && !string.IsNullOrEmpty(Convert.ToString(a)))
            {
                int[] n = Convert.ToString(a).Split(',').Select(x => int.Parse(x.Trim(), CultureInfo.InvariantCulture)).ToArray();
                if (n.Length != 3)
                    throw new InvalidOperationException("anime is group,category,no");
                oci.LoadAnime(n[0], n[1], n[2]);
                Log("studio character " + who + " takes pose " + n[0] + "," + n[1] + "," + n[2]);
            }
            yield return new WaitForSecondsRealtime(settle);
            call.Result["name"] = NameOf(cha.chaFile);
            call.Result["anime"] = oci.oiCharInfo.animeInfo.group + "," + oci.oiCharInfo.animeInfo.category + "," + oci.oiCharInfo.animeInfo.no;
        }

        [BotCommand("studiosave", Doc = "The studio only: saves the open scene the studio's own way (a new file in UserData/Studio/scene), then " +
                                        "moves it into UserData/Studio/scene/_kksrt_test. Result: the file.")]
        private IEnumerator CmdStudioSave(BotCall call)
        {
            if (!InStudio)
                throw new InvalidOperationException("studiosave is the studio's");
            var studio = FindObjectOfType<Studio.Studio>();
            if (studio == null)
                throw new InvalidOperationException("the studio is not up");
            string folder = Path.Combine(Path.Combine(Path.Combine(Paths.GameRootPath, "UserData"), "Studio"), "scene");
            var before = new HashSet<string>(Directory.GetFiles(folder, "*.png"));
            studio.SaveScene();
            yield return new WaitForSecondsRealtime(2f);
            string made = Directory.GetFiles(folder, "*.png").FirstOrDefault(f => !before.Contains(f));
            if (made == null)
                throw new InvalidOperationException("no new scene file in " + folder);
            string test = Path.Combine(folder, "_kksrt_test");
            Directory.CreateDirectory(test);
            string moved = Path.Combine(test, Path.GetFileName(made));
            File.Move(made, moved);
            Log("studio scene saved: " + moved);
            call.Result["file"] = moved;
        }

        [BotCommand("timescale", Doc = "Unity's Time.timeScale: 0 holds the game (animation, physics, the liquid) while pictures go on " +
                                       "- the liquid line's stills of one state under several views; 1 as usual (and at the session's end).")]
        [BotParam("scale", "number", Doc = "0 - 1")]
        private IEnumerator CmdTimeScale(BotCall call)
        {
            float scale = Mathf.Clamp01((float)Convert.ToDouble(call.Need("scale"), CultureInfo.InvariantCulture));
            Time.timeScale = scale;
            call.Result["timeScale"] = Time.timeScale;
            yield break;
        }

        [BotCommand("capturefps", Doc = "Unity's fixed capture frame rate (Time.captureFramerate), as a frame-by-frame recorder such as " +
                                        "VideoExport sets it while it records; 0 ends it (and the session's end).")]
        [BotParam("fps", "number", Doc = "frames per second, 0 off")]
        private IEnumerator CmdCaptureFps(BotCall call)
        {
            int fps = Convert.ToInt32(Convert.ToDouble(call.Need("fps"), CultureInfo.InvariantCulture));
            Time.captureFramerate = Math.Max(0, fps);
            call.Result["captureFramerate"] = Time.captureFramerate;
            yield break;
        }

        [BotCommand("quit", Doc = "Ends the session: every script's settings put back, the game ended through its own way out.")]
        private IEnumerator CmdQuit(BotCall call)
        {
            _stopServing = true;
            yield break;
        }
    }

    // a small JSON reader and writer (objects as Dictionary<string, object>, arrays as List<object>, numbers as double)
    internal static class MiniJson
    {
        public static object Parse(string text)
        {
            int i = 0;
            object value = ReadValue(text, ref i);
            Skip(text, ref i);
            if (i != text.Length)
                throw new FormatException("JSON: text after the value at " + i);
            return value;
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i]))
                i++;
        }

        private static object ReadValue(string s, ref int i)
        {
            Skip(s, ref i);
            if (i >= s.Length)
                throw new FormatException("JSON: unexpected end");
            char c = s[i];
            if (c == '{')
            {
                var o = new Dictionary<string, object>();
                i++;
                Skip(s, ref i);
                if (i < s.Length && s[i] == '}')
                {
                    i++;
                    return o;
                }
                while (true)
                {
                    Skip(s, ref i);
                    string key = ReadString(s, ref i);
                    Skip(s, ref i);
                    if (i >= s.Length || s[i] != ':')
                        throw new FormatException("JSON: ':' expected at " + i);
                    i++;
                    o[key] = ReadValue(s, ref i);
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',')
                    {
                        i++;
                        continue;
                    }
                    if (i < s.Length && s[i] == '}')
                    {
                        i++;
                        return o;
                    }
                    throw new FormatException("JSON: ',' or '}' expected at " + i);
                }
            }
            if (c == '[')
            {
                var a = new List<object>();
                i++;
                Skip(s, ref i);
                if (i < s.Length && s[i] == ']')
                {
                    i++;
                    return a;
                }
                while (true)
                {
                    a.Add(ReadValue(s, ref i));
                    Skip(s, ref i);
                    if (i < s.Length && s[i] == ',')
                    {
                        i++;
                        continue;
                    }
                    if (i < s.Length && s[i] == ']')
                    {
                        i++;
                        return a;
                    }
                    throw new FormatException("JSON: ',' or ']' expected at " + i);
                }
            }
            if (c == '"')
                return ReadString(s, ref i);
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "true", 0, 4) == 0)
            {
                i += 4;
                return true;
            }
            if (s.Length - i >= 5 && string.CompareOrdinal(s, i, "false", 0, 5) == 0)
            {
                i += 5;
                return false;
            }
            if (s.Length - i >= 4 && string.CompareOrdinal(s, i, "null", 0, 4) == 0)
            {
                i += 4;
                return null;
            }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0)
                i++;
            if (start == i)
                throw new FormatException("JSON: unexpected '" + c + "' at " + i);
            return double.Parse(s.Substring(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string ReadString(string s, ref int i)
        {
            if (i >= s.Length || s[i] != '"')
                throw new FormatException("JSON: string expected at " + i);
            i++;
            var b = new StringBuilder();
            while (i < s.Length && s[i] != '"')
            {
                char c = s[i++];
                if (c != '\\')
                {
                    b.Append(c);
                    continue;
                }
                char e = s[i++];
                switch (e)
                {
                    case 'n': b.Append('\n'); break;
                    case 'r': b.Append('\r'); break;
                    case 't': b.Append('\t'); break;
                    case 'b': b.Append('\b'); break;
                    case 'f': b.Append('\f'); break;
                    case 'u': b.Append((char)Convert.ToInt32(s.Substring(i, 4), 16)); i += 4; break;
                    default: b.Append(e); break;
                }
            }
            i++;
            return b.ToString();
        }

        public static string Write(object value)
        {
            var b = new StringBuilder();
            WriteValue(b, value);
            return b.ToString();
        }

        private static void WriteValue(StringBuilder b, object v)
        {
            switch (v)
            {
                case null: b.Append("null"); break;
                case string s: WriteString(b, s); break;
                case bool f: b.Append(f ? "true" : "false"); break;
                case IDictionary<string, object> o:
                    b.Append('{');
                    bool first = true;
                    foreach (KeyValuePair<string, object> kv in o)
                    {
                        if (!first)
                            b.Append(',');
                        first = false;
                        WriteString(b, kv.Key);
                        b.Append(':');
                        WriteValue(b, kv.Value);
                    }
                    b.Append('}');
                    break;
                case IEnumerable e:
                    b.Append('[');
                    bool firstItem = true;
                    foreach (object x in e)
                    {
                        if (!firstItem)
                            b.Append(',');
                        firstItem = false;
                        WriteValue(b, x);
                    }
                    b.Append(']');
                    break;
                case float fl: b.Append(fl.ToString("R", CultureInfo.InvariantCulture)); break;
                case double d: b.Append(d.ToString("R", CultureInfo.InvariantCulture)); break;
                case IFormattable n: b.Append(n.ToString(null, CultureInfo.InvariantCulture)); break;
                default: WriteString(b, v.ToString()); break;
            }
        }

        private static void WriteString(StringBuilder b, string s)
        {
            b.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': b.Append("\\\""); break;
                    case '\\': b.Append("\\\\"); break;
                    case '\n': b.Append("\\n"); break;
                    case '\r': b.Append("\\r"); break;
                    case '\t': b.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            b.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            b.Append(c);
                        break;
                }
            }
            b.Append('"');
        }
    }
}
