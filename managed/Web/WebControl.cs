// KKS RT Bridge: the local web controller's server (docs/release/发布计划.md §4; the page itself: webui\, Vue). HTTP on 127.0.0.1
// only (another machine cannot reach it; the Host header is checked against DNS rebinding), every /api call carrying the token
// made at each start (a web page open in the browser cannot drive it without it). What it offers:
//   GET  /api/info                 version, build, the page's address
//   GET  /api/settings             every setting of the plugin: section, key, type, value, default, description, range / choices
//   POST /api/set   {section,key,value}   a setting changed (as the cfg file writes it)
//   POST /api/reset {section,key}         a setting back to its default
//   GET  /api/metrics              the last minute of metrics (20 a second)
//   GET  /api/stream?t=<token>     server-sent events: "m" the newest metrics 10 times a second, "log" new log lines
//   GET  /api/logs                 the last log lines
//   GET  /api/screenshot?w=<px>    the game's picture as JPEG
// Everything that touches Unity runs on the main thread (Update), the network on threads of its own.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Web
{
    internal sealed class WebControl
    {
        internal const string Section = "Web control";
        private const int MetricsKept = 1200;     // a minute at 20 a second
        private const float MetricsEvery = 0.05f; // s
        private const int LogsKept = 2000;
        private static readonly int RoomDebugId = Shader.PropertyToID("_KKSU_RoomDebug");

        private readonly ManualLogSource _log;
        private readonly ConfigFile _config;
        private readonly MonoBehaviour _host;
        private readonly string _webRoot;
        private readonly string _version;
        private readonly bool _release;
        private readonly Func<IDictionary<string, object>> _metrics;
        private readonly ConfigEntry<bool> _enabled;
        private readonly ConfigEntry<int> _port;

        private HttpListener _listener;
        private Thread _acceptThread, _streamThread;
        private volatile bool _running;
        private int _acceptFailures;
        // 2026-11-11: the server's own check (every 10 s, a connection to its port off the main thread); two missed in a row:
        // the listener is started again on the same port (the token stays: an open page goes on working)
        private float _nextProbeAt;
        private volatile int _probeMisses;
        private volatile bool _probing;
        private int _boundPort;

        // work for the main thread
        private readonly object _workLock = new object();
        private readonly Queue<Action> _work = new Queue<Action>();

        // metrics: JSON objects, newest last
        private readonly object _metricsLock = new object();
        private readonly LinkedList<string> _metricsJson = new LinkedList<string>();
        private string _latestMetrics;
        private float _nextMetricsAt;
        private volatile int _metricsSeq;

        // logs
        private readonly LogBuffer _logs = new LogBuffer(LogsKept);

        // server-sent event clients
        private readonly object _clientsLock = new object();
        private readonly List<HttpListenerResponse> _clients = new List<HttpListenerResponse>();

        internal string Token { get; }
        internal string Url => _boundPort > 0 ? "http://127.0.0.1:" + _boundPort + "/?t=" + Token : null;

        // the dumps (Diagnostics/Dumps.cs), set by the plugin after both are made; their API below
        internal Diagnostics.Dumps Dumps;

        // the last minute of metrics (one JSON object each) and the log kept here, for the performance dumps
        internal string[] RecentMetrics()
        {
            lock (_metricsLock)
                return _metricsJson.ToArray();
        }

        internal List<object> RecentLogs() => _logs.Since(0, out _);

        internal WebControl(ConfigFile config, ManualLogSource log, MonoBehaviour host, string pluginDir, string version, bool release,
                            Func<IDictionary<string, object>> metrics)
        {
            _config = config;
            _log = log;
            _host = host;
            _webRoot = Path.GetFullPath(Path.Combine(pluginDir ?? "", "webui"));
            _version = version;
            _release = release;
            _metrics = metrics;
            _enabled = config.Bind(Section, "Enabled", true,
                "The local web controller: every setting, the metrics, the logs and the debug views in a browser on this computer " +
                "(only 127.0.0.1; its address with a token made at each start is in the log and behind the panel's button).");
            _port = config.Bind(Section, "Port", 47615, new ConfigDescription(
                "Its port on 127.0.0.1 (when it is taken: the next two, then seven more 101 apart, past the blocks of ports Windows reserves).", new AcceptableValueRange<int>(1024, 65535)));
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            Token = string.Concat(bytes.Select(b => b.ToString("x2")).ToArray());
            BepInEx.Logging.Logger.Listeners.Add(_logs);
            _enabled.SettingChanged += (s, e) =>
            {
                if (_enabled.Value)
                    Start();
                else
                    Stop();
            };
            if (_enabled.Value)
                Start();
        }

        internal void Start()
        {
            if (_running)
                return;
            // the port, the next two, then seven 101 apart: Windows reserves ports in blocks of 100 (Hyper-V, WSL; new ones at
            // each start, see netsh int ipv4 show excludedportrange), so one block takes at most one of the far ones
            foreach (int port in new[] { 0, 1, 2, 101, 202, 303, 404, 505, 606, 707 }.Select(d => 1024 + (_port.Value - 1024 + d) % (65536 - 1024)))
            {
                var listener = new HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:" + port + "/");
                try
                {
                    listener.Start();
                }
                catch (Exception e)
                {
                    _log.LogInfo("Web control: port " + port + " not available (" + e.Message + ")");
                    try { listener.Close(); } catch (Exception) { }
                    continue;
                }
                _listener = listener;
                _boundPort = port;
                _running = true;
                _acceptThread = new Thread(AcceptLoop) { IsBackground = true, Name = "KKSRT web accept" };
                _acceptThread.Start();
                _streamThread = new Thread(StreamLoop) { IsBackground = true, Name = "KKSRT web stream" };
                _streamThread.Start();
                _log.LogInfo("Web control: " + Url + (Directory.Exists(_webRoot) ? "" : " (the page is not installed: webui\\ missing; the API answers)"));
                return;
            }
            _log.LogWarning("Web control: no free port from " + _port.Value + " to " + (_port.Value + 9) + ": off");
        }

        internal void Stop()
        {
            if (!_running)
                return;
            _running = false;
            try { _listener?.Stop(); } catch (Exception) { }
            try { _listener?.Close(); } catch (Exception) { }
            _listener = null;
            _boundPort = 0;
            lock (_clientsLock)
            {
                foreach (HttpListenerResponse r in _clients)
                    try { r.Close(); } catch (Exception) { }
                _clients.Clear();
            }
        }

        private void Probe()
        {
            if (!_running || _probing || Time.unscaledTime < _nextProbeAt)
                return;
            _nextProbeAt = Time.unscaledTime + 10f;
            if (_probeMisses >= 2)
            {
                int port = _boundPort;
                _log.LogWarning("Web control: port " + port + " stopped answering; starting the server again");
                _probeMisses = 0;
                Stop();
                Start();
                return;
            }
            int target = _boundPort;
            _probing = true;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    using (var client = new System.Net.Sockets.TcpClient())
                    {
                        IAsyncResult r = client.BeginConnect(IPAddress.Loopback, target, null, null);
                        bool ok = r.AsyncWaitHandle.WaitOne(1500) && client.Connected;
                        _probeMisses = ok ? 0 : _probeMisses + 1;
                    }
                }
                catch (Exception)
                {
                    _probeMisses++;
                }
                finally
                {
                    _probing = false;
                }
            });
        }

        // ---- the main thread (the plugin's Update)

        internal void Update()
        {
            Probe();
            while (true)
            {
                Action next;
                lock (_workLock)
                {
                    if (_work.Count == 0)
                        break;
                    next = _work.Dequeue();
                }
                try
                {
                    next();
                }
                catch (Exception e)
                {
                    _log.LogWarning("Web control: " + e.Message);
                }
            }
            // 2026-11-10: sampled while the server is down too (the performance dumps take the last minute from here)
            if (Time.unscaledTime < _nextMetricsAt)
                return;
            _nextMetricsAt = Time.unscaledTime + MetricsEvery;
            var m = new Dictionary<string, object>
            {
                { "seq", ++_metricsSeq },
                { "t", Math.Round(Time.realtimeSinceStartup, 3) },
                { "frame", Time.frameCount },
                { "frameMs", Math.Round(Time.unscaledDeltaTime * 1000.0, 3) },
            };
            try
            {
                IDictionary<string, object> more = _metrics?.Invoke();
                if (more != null)
                    foreach (KeyValuePair<string, object> pair in more)
                        m[pair.Key] = pair.Value;
            }
            catch (Exception e)
            {
                m["error"] = e.Message;
            }
            string json = Json.Write(m);
            lock (_metricsLock)
            {
                _metricsJson.AddLast(json);
                while (_metricsJson.Count > MetricsKept)
                    _metricsJson.RemoveFirst();
                _latestMetrics = json;
            }
        }

        // a call made on the main thread, waited for (at most 10 s)
        private object OnMain(Func<object> call)
        {
            object result = null;
            Exception failure = null;
            using (var done = new ManualResetEvent(false))
            {
                lock (_workLock)
                    _work.Enqueue(() =>
                    {
                        try { result = call(); }
                        catch (Exception e) { failure = e; }
                        finally { done.Set(); }
                    });
                if (!done.WaitOne(10000))
                    throw new TimeoutException("the game did not answer in 10 s (paused or loading)");
            }
            if (failure != null)
                throw failure;
            return result;
        }

        // ---- the network

        private void AcceptLoop()
        {
            while (_running)
            {
                HttpListenerContext context;
                try
                {
                    context = _listener.GetContext();
                }
                catch (Exception e)
                {
                    // 2026-11-11: logged (the first few): the user's page was refused later in a session, and nothing said why
                    if (_running && _acceptFailures++ < 5)
                        _log.LogWarning("Web control: accepting a connection failed: " + e.GetType().Name + ": " + e.Message);
                    if (_running)
                        Thread.Sleep(50);
                    continue;
                }
                ThreadPool.QueueUserWorkItem(_ => Handle(context));
            }
        }

        private void Handle(HttpListenerContext context)
        {
            HttpListenerRequest request = context.Request;
            HttpListenerResponse response = context.Response;
            bool keepOpen = false;
            try
            {
                // this computer only, and asked for by its loopback name (a page under another name pointed at 127.0.0.1 is not
                // served: DNS rebinding)
                if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address) || !LoopbackHost(request.Headers["Host"]))
                {
                    Reply(response, 403, "text/plain", "forbidden");
                    return;
                }
                string path = request.Url.AbsolutePath;
                if (!path.StartsWith("/api/", StringComparison.Ordinal))
                {
                    ServeFile(response, path);
                    return;
                }
                string token = request.Headers["X-KKSRT-Token"] ?? request.QueryString["t"];
                if (!string.Equals(token, Token, StringComparison.Ordinal))
                {
                    ReplyJson(response, 401, new Dictionary<string, object> { { "error", "token" } });
                    return;
                }
                switch (path)
                {
                    case "/api/info":
                        ReplyJson(response, 200, new Dictionary<string, object>
                        {
                            { "plugin", "KKS RT Bridge" }, { "version", _version }, { "build", _release ? "release" : "development" },
                            { "url", Url }, { "unity", Application.unityVersion }
                        });
                        return;
                    case "/api/settings":
                        ReplyJson(response, 200, OnMain(Settings));
                        return;
                    case "/api/set":
                    {
                        var body = ReadBody(request);
                        string section = Str(body, "section"), key = Str(body, "key"), value = Str(body, "value");
                        ReplyJson(response, 200, OnMain(() => Set(section, key, value, false)));
                        return;
                    }
                    case "/api/reset":
                    {
                        var body = ReadBody(request);
                        string section = Str(body, "section"), key = Str(body, "key");
                        ReplyJson(response, 200, OnMain(() => Set(section, key, null, true)));
                        return;
                    }
                    case "/api/metrics":
                    {
                        string[] all;
                        lock (_metricsLock)
                            all = _metricsJson.ToArray();
                        Reply(response, 200, "application/json", "[" + string.Join(",", all) + "]");
                        return;
                    }
                    case "/api/logs":
                        ReplyJson(response, 200, _logs.Since(0, out _));
                        return;
                    case "/api/stream":
                        response.StatusCode = 200;
                        response.ContentType = "text/event-stream";
                        response.Headers["Cache-Control"] = "no-cache";
                        response.SendChunked = true;
                        WriteEvent(response, "hello", Json.Write(new Dictionary<string, object> { { "version", _version } }));
                        lock (_clientsLock)
                            _clients.Add(response);
                        keepOpen = true;
                        return;
                    case "/api/debugview":
                    {
                        // the room / characters' debug view (the shaders' _KKSU_RoomDebug.x, 0 off; docs/ARCHITECTURE.md §6), the
                        // one the render bot's debugshot= steps through. Not a setting: it is not saved and starts off.
                        int? room = null;
                        if (request.HttpMethod == "POST")
                        {
                            var body = ReadBody(request);
                            room = int.TryParse(Str(body, "room"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) ? Mathf.Clamp(r, 0, 64) : 0;
                        }
                        ReplyJson(response, 200, OnMain(() =>
                        {
                            if (room.HasValue)
                                Shader.SetGlobalVector(RoomDebugId, new Vector4(room.Value, 0f, 0f, 0f));
                            return new Dictionary<string, object> { { "room", Mathf.RoundToInt(Shader.GetGlobalVector(RoomDebugId).x) } };
                        }));
                        return;
                    }
                    case "/api/dumps":
                        ReplyJson(response, Dumps != null ? 200 : 503, Dumps != null ? Dumps.List() : NoDumps());
                        return;
                    case "/api/dumps/perf":
                    {
                        var body = ReadBody(request);
                        string note = Str(body, "note");
                        ReplyJson(response, 200, Dumps != null ? OnMain(() => Dumps.RequestPerf(note)) : NoDumps());
                        return;
                    }
                    case "/api/dumps/render":
                    {
                        var body = ReadBody(request);
                        List<int> room = Ints(body, "room"), skin = Ints(body, "skin");
                        bool textures = body.TryGetValue("textures", out object tx) && tx is bool tb && tb;
                        int settle = int.TryParse(Str(body, "settle"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int st) ? st : 0;
                        ReplyJson(response, 200, Dumps != null ? OnMain(() => Dumps.RequestRender(room, skin, textures, settle)) : NoDumps());
                        return;
                    }
                    case "/api/dumps/delete":
                    {
                        var body = ReadBody(request);
                        ReplyJson(response, 200, Dumps != null ? Dumps.Delete(Str(body, "name")) : NoDumps());
                        return;
                    }
                    case "/api/dumps/open":
                    {
                        var body = ReadBody(request);
                        ReplyJson(response, 200, Dumps != null ? Dumps.Open(Str(body, "name")) : NoDumps());
                        return;
                    }
                    case "/api/dumps/file":
                    {
                        string type = null;
                        byte[] bytes = Dumps != null ? Dumps.ReadFile(request.QueryString["name"], request.QueryString["file"], out type) : null;
                        if (bytes == null)
                            ReplyJson(response, 404, new Dictionary<string, object> { { "error", "no such file" } });
                        else
                        {
                            response.Headers["Content-Disposition"] = (type != null && type.StartsWith("image/", StringComparison.Ordinal) ? "inline" : "attachment") +
                                "; filename=\"" + request.QueryString["file"] + "\"";
                            Reply(response, 200, type, bytes);
                        }
                        return;
                    }
                    case "/api/screenshot":
                    {
                        int width = int.TryParse(request.QueryString["w"], NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ? w : 960;
                        byte[] jpeg = Screenshot(Mathf.Clamp(width, 64, 3840));
                        Reply(response, 200, "image/jpeg", jpeg);
                        return;
                    }
                    default:
                        ReplyJson(response, 404, new Dictionary<string, object> { { "error", "no " + path } });
                        return;
                }
            }
            catch (Exception e)
            {
                try { ReplyJson(response, 500, new Dictionary<string, object> { { "error", e.Message } }); } catch (Exception) { }
            }
            finally
            {
                if (!keepOpen)
                    try { response.Close(); } catch (Exception) { }
            }
        }

        private bool LoopbackHost(string host)
        {
            if (string.IsNullOrEmpty(host))
                return false;
            string name = host.Split(':')[0].Trim().ToLowerInvariant();
            return name == "127.0.0.1" || name == "localhost";
        }

        // the page's files from webui\ (none outside it)
        private void ServeFile(HttpListenerResponse response, string path)
        {
            string relative = Uri.UnescapeDataString(path).TrimStart('/');
            if (relative.Length == 0)
                relative = "index.html";
            string full = Path.GetFullPath(Path.Combine(_webRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(_webRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            {
                // a page route the page handles itself
                string index = Path.Combine(_webRoot, "index.html");
                if (!Path.HasExtension(relative) && File.Exists(index))
                    full = index;
                else
                {
                    Reply(response, Directory.Exists(_webRoot) ? 404 : 200, "text/html; charset=utf-8", Directory.Exists(_webRoot)
                        ? "not found"
                        : "<!doctype html><meta charset=utf-8><title>KKS RT Bridge</title><p>网页控制器的页面没有安装（插件目录下缺 webui）。接口照常：/api/info?t=令牌</p>");
                    return;
                }
            }
            response.Headers["Cache-Control"] = full.EndsWith("index.html", StringComparison.OrdinalIgnoreCase) ? "no-cache" : "max-age=31536000, immutable";
            Reply(response, 200, ContentType(full), File.ReadAllBytes(full));
        }

        private static string ContentType(string file)
        {
            switch (Path.GetExtension(file).ToLowerInvariant())
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json";
                case ".svg": return "image/svg+xml";
                case ".png": return "image/png";
                case ".jpg": return "image/jpeg";
                case ".woff2": return "font/woff2";
                case ".ico": return "image/x-icon";
                default: return "application/octet-stream";
            }
        }

        private static Dictionary<string, object> ReadBody(HttpListenerRequest request)
        {
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8))
                return Json.Read(reader.ReadToEnd()) as Dictionary<string, object> ?? throw new FormatException("a JSON object expected");
        }

        private static Dictionary<string, object> NoDumps() => new Dictionary<string, object> { { "error", "the dumps are not running" } };

        private static List<int> Ints(Dictionary<string, object> body, string name)
        {
            var list = new List<int>();
            if (body.TryGetValue(name, out object v) && v is List<object> items)
                foreach (object item in items)
                    if (item is double d)
                        list.Add((int)Math.Round(d));
            return list;
        }

        private static string Str(Dictionary<string, object> body, string name)
        {
            return body.TryGetValue(name, out object v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : null;
        }

        private static void Reply(HttpListenerResponse response, int status, string type, string text)
        {
            Reply(response, status, type, Encoding.UTF8.GetBytes(text));
        }

        private static void Reply(HttpListenerResponse response, int status, string type, byte[] bytes)
        {
            response.StatusCode = status;
            response.ContentType = type;
            response.ContentLength64 = bytes.Length;
            response.OutputStream.Write(bytes, 0, bytes.Length);
        }

        private static void ReplyJson(HttpListenerResponse response, int status, object value)
        {
            Reply(response, status, "application/json; charset=utf-8", Json.Write(value));
        }

        // ---- server-sent events: the newest metrics 10 times a second, new log lines as they come

        private void StreamLoop()
        {
            int lastSeq = 0;
            long logMark = 0;
            while (_running)
            {
                Thread.Sleep(100);
                HttpListenerResponse[] clients;
                lock (_clientsLock)
                    clients = _clients.ToArray();
                if (clients.Length == 0)
                {
                    _logs.Since(long.MaxValue, out logMark); // nothing to send: start from now when someone comes
                    continue;
                }
                string metrics;
                lock (_metricsLock)
                    metrics = _latestMetrics;
                List<object> lines = _logs.Since(logMark, out logMark);
                foreach (HttpListenerResponse client in clients)
                {
                    try
                    {
                        if (metrics != null && _metricsSeq != lastSeq)
                            WriteEvent(client, "m", metrics);
                        if (lines.Count > 0)
                            WriteEvent(client, "log", Json.Write(lines));
                    }
                    catch (Exception)
                    {
                        lock (_clientsLock)
                            _clients.Remove(client);
                        try { client.Close(); } catch (Exception) { }
                    }
                }
                lastSeq = _metricsSeq;
            }
        }

        private static void WriteEvent(HttpListenerResponse response, string name, string data)
        {
            byte[] bytes = Encoding.UTF8.GetBytes("event: " + name + "\ndata: " + data + "\n\n");
            response.OutputStream.Write(bytes, 0, bytes.Length);
            response.OutputStream.Flush();
        }

        // ---- settings

        private object Settings()
        {
            var list = new List<object>();
            foreach (KeyValuePair<ConfigDefinition, ConfigEntryBase> pair in _config)
            {
                ConfigEntryBase e = pair.Value;
                var item = new Dictionary<string, object>
                {
                    { "section", pair.Key.Section }, { "key", pair.Key.Key }, { "type", TypeName(e.SettingType) },
                    { "value", e.GetSerializedValue() },
                    { "default", TomlTypeConverter.ConvertToString(e.DefaultValue, e.SettingType) },
                    { "description", e.Description?.Description ?? "" }
                };
                AcceptableValueBase acceptable = e.Description?.AcceptableValues;
                if (acceptable != null)
                {
                    Type t = acceptable.GetType();
                    object min = t.GetProperty("MinValue")?.GetValue(acceptable, null), max = t.GetProperty("MaxValue")?.GetValue(acceptable, null);
                    if (min != null && max != null)
                    {
                        item["min"] = min;
                        item["max"] = max;
                    }
                    if (t.GetProperty("AcceptableValues")?.GetValue(acceptable, null) is Array values)
                        item["choices"] = values.Cast<object>().Select(v => (object)TomlTypeConverter.ConvertToString(v, e.SettingType)).ToList();
                }
                if (e.SettingType.IsEnum && !item.ContainsKey("choices"))
                    item["choices"] = Enum.GetNames(e.SettingType).Cast<object>().ToList();
                list.Add(item);
            }
            return list;
        }

        private static string TypeName(Type t)
        {
            if (t == typeof(bool)) return "bool";
            if (t == typeof(int)) return "int";
            if (t == typeof(float) || t == typeof(double)) return "float";
            if (t == typeof(string)) return "string";
            if (t.IsEnum) return "enum";
            if (t == typeof(KeyboardShortcut)) return "shortcut";
            return t.Name;
        }

        private object Set(string section, string key, string value, bool reset)
        {
            if (section == null || key == null)
                throw new ArgumentException("section and key");
            var definition = new ConfigDefinition(section, key);
            if (!_config.ContainsKey(definition))
                throw new ArgumentException("no setting " + section + " / " + key);
            ConfigEntryBase e = _config[definition];
            if (reset)
                e.BoxedValue = e.DefaultValue;
            else
                e.SetSerializedValue(value ?? "");
            return new Dictionary<string, object> { { "section", section }, { "key", key }, { "value", e.GetSerializedValue() } };
        }

        // ---- the picture: the game's frame at the end of a frame, scaled down, as JPEG

        private byte[] Screenshot(int width)
        {
            byte[] result = null;
            Exception failure = null;
            using (var done = new ManualResetEvent(false))
            {
                lock (_workLock)
                    _work.Enqueue(() => _host.StartCoroutine(CaptureAtFrameEnd(width, bytes => { result = bytes; done.Set(); }, e => { failure = e; done.Set(); })));
                if (!done.WaitOne(10000))
                    throw new TimeoutException("no frame in 10 s");
            }
            if (failure != null)
                throw failure;
            return result;
        }

        private System.Collections.IEnumerator CaptureAtFrameEnd(int width, Action<byte[]> done, Action<Exception> failed)
        {
            yield return new WaitForEndOfFrame();
            Texture2D full = null, small = null;
            RenderTexture scaled = null;
            try
            {
                full = ScreenCapture.CaptureScreenshotAsTexture();
                int height = Mathf.Max(1, Mathf.RoundToInt(full.height * (width / (float)full.width)));
                scaled = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(full, scaled);
                RenderTexture previous = RenderTexture.active;
                RenderTexture.active = scaled;
                small = new Texture2D(width, height, TextureFormat.RGB24, false, false);
                small.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                small.Apply(false);
                RenderTexture.active = previous;
                done(small.EncodeToJPG(85));
            }
            catch (Exception e)
            {
                failed(e);
            }
            finally
            {
                if (scaled != null)
                    RenderTexture.ReleaseTemporary(scaled);
                if (full != null)
                    UnityEngine.Object.Destroy(full);
                if (small != null)
                    UnityEngine.Object.Destroy(small);
            }
        }

        // ---- the log: every BepInEx log line (all sources), kept for the page

        private sealed class LogBuffer : ILogListener
        {
            private readonly int _kept;
            private readonly object _lock = new object();
            private readonly LinkedList<KeyValuePair<long, Dictionary<string, object>>> _lines = new LinkedList<KeyValuePair<long, Dictionary<string, object>>>();
            private long _next = 1;

            internal LogBuffer(int kept)
            {
                _kept = kept;
            }

            public void LogEvent(object sender, LogEventArgs e)
            {
                var line = new Dictionary<string, object>
                {
                    { "time", DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) },
                    { "level", e.Level.ToString() }, { "source", e.Source?.SourceName ?? "" }, { "text", Convert.ToString(e.Data, CultureInfo.InvariantCulture) ?? "" }
                };
                lock (_lock)
                {
                    _lines.AddLast(new KeyValuePair<long, Dictionary<string, object>>(_next++, line));
                    while (_lines.Count > _kept)
                        _lines.RemoveFirst();
                }
            }

            // the lines after mark (0: all kept); mark: the last one's number
            internal List<object> Since(long mark, out long last)
            {
                var result = new List<object>();
                lock (_lock)
                {
                    last = _next - 1;
                    if (mark == long.MaxValue)
                        return result;
                    foreach (KeyValuePair<long, Dictionary<string, object>> line in _lines)
                        if (line.Key > mark)
                            result.Add(line.Value);
                }
                return result;
            }

            public void Dispose()
            {
            }
        }
    }
}
