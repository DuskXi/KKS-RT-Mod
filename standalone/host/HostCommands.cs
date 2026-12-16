// KKSR Host: the host's own command channel (WP9, docs/standalone/控制反转规划.md 8.1). The probe and the bot each have theirs;
// this one is for what the host itself does (the 9A trials now; the assembly commands of 9B later).
//
//   <session>\host\inbox\<id>.json    {"id": "t1", "cmd": "playerLoop", ...}   written by tools/standalone/kksr/assemble.py
//   <session>\host\outbox\<id>.json   {"id": "t1", "ok": true, "result": {...}} or {"ok": false, "error": "..."}
//
// One command at a time, in the order of the files' names; a command may take frames (it is a coroutine), the next waits for
// it. Polled every 5 frames in Update. Nothing happens without an inbox file.
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace KKSR.Host
{
    internal static class HostCommands
    {
        // a command: its request (parsed JSON) -> a coroutine that fills the result and may throw
        internal delegate IEnumerator Handler(Dictionary<string, object> request, JObj result);

        private static readonly Dictionary<string, Handler> Handlers = new Dictionary<string, Handler>();
        private static bool _busy;
        private static int _nextPoll;

        internal static void Register(string name, Handler handler) => Handlers[name] = handler;

        internal static void Poll(MonoBehaviour host)
        {
            if (_busy || HostPlugin.Session == null || Time.frameCount < _nextPoll)
                return;
            _nextPoll = Time.frameCount + 5;
            string inbox = Path.Combine(Path.Combine(HostPlugin.Session, "host"), "inbox");
            if (!Directory.Exists(inbox))
                return;
            string file = Directory.GetFiles(inbox, "*.json").OrderBy(f => f, StringComparer.Ordinal).FirstOrDefault();
            if (file == null)
                return;
            Dictionary<string, object> request;
            try
            {
                request = MiniJson.Parse(File.ReadAllText(file)) as Dictionary<string, object>;
                File.Delete(file);
            }
            catch (IOException)
            {
                return; // still being written: next poll
            }
            _busy = true;
            host.StartCoroutine(Run(request ?? new Dictionary<string, object>(), Path.GetFileNameWithoutExtension(file)));
        }

        private static IEnumerator Run(Dictionary<string, object> request, string fileId)
        {
            string id = request.TryGetValue("id", out object i) ? Convert.ToString(i) : fileId;
            string cmd = request.TryGetValue("cmd", out object c) ? Convert.ToString(c) : "";
            var answer = new JObj { { "id", id }, { "cmd", cmd } };
            var result = new JObj();
            float started = Time.realtimeSinceStartup;
            int startFrame = Time.frameCount;
            string error = null;
            if (!Handlers.TryGetValue(cmd, out Handler handler))
                error = "no command '" + cmd + "' (known: " + string.Join(", ", Handlers.Keys.OrderBy(k => k).ToArray()) + ")";
            else
            {
                IEnumerator work = null;
                try
                {
                    work = handler(request, result);
                }
                catch (Exception e)
                {
                    error = e.ToString();
                }
                // stepped here (not StartCoroutine) so an exception in any step is caught and answered
                while (error == null && work != null)
                {
                    object step;
                    try
                    {
                        if (!work.MoveNext())
                            break;
                        step = work.Current;
                    }
                    catch (Exception e)
                    {
                        error = e.ToString();
                        break;
                    }
                    yield return step;
                }
            }
            answer["ok"] = error == null;
            if (error != null)
                answer["error"] = error;
            answer["result"] = result;
            answer["seconds"] = Math.Round(Time.realtimeSinceStartup - started, 3);
            answer["frames"] = Time.frameCount - startFrame;
            try
            {
                string outbox = Path.Combine(Path.Combine(HostPlugin.Session, "host"), "outbox");
                Directory.CreateDirectory(outbox);
                string tmp = Path.Combine(outbox, id + ".tmp");
                Json.Write(tmp, answer);
                string done = Path.Combine(outbox, id + ".json");
                if (File.Exists(done))
                    File.Delete(done);
                File.Move(tmp, done);
            }
            catch (Exception e)
            {
                HostPlugin.Log?.LogError("KKSR Host: command " + id + " answer not written: " + e.Message);
            }
            HostPlugin.Log?.LogInfo("KKSR Host: command " + id + " (" + cmd + ") " + (error == null ? "done" : "failed: " + error.Split('\n')[0]));
            _busy = false;
        }

        // request helpers
        internal static int Int(Dictionary<string, object> r, string key, int fallback) =>
            r.TryGetValue(key, out object v) && v != null ? Convert.ToInt32(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;

        internal static string Str(Dictionary<string, object> r, string key, string fallback) =>
            r.TryGetValue(key, out object v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : fallback;

        internal static List<string> Strings(Dictionary<string, object> r, string key) =>
            r.TryGetValue(key, out object v) && v is List<object> l ? l.Select(x => Convert.ToString(x)).ToList() : new List<string>();
    }
}
