// KKS RT render bot, 2026-11-12 (hang detection; docs/bot/卡死检测.md): the bot's heartbeat for the watchdog outside the
// game (run_jobs.ps1). Every second, from the main thread (Update), heartbeat.json in the session folder: the time, the frame,
// the command running (id, name, client, when it began, its limit) and how long the main thread may stand still in this step.
// Written from the main thread on purpose: a frozen main thread, a Present that never returns and a hung device all stop it.
// run_jobs.ps1 ends the game when the heartbeat is older than the allowed stall (180 s; more while a command that loads a big
// scene runs) or the command is past its limit, writes hung.json, keeps the game's log and lets the render lock go;
// kksbot.Session.call raises with the reason. A step known to block the main thread for long says so first (Heartbeat(allow)).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;

namespace KKSRtBot
{
    public partial class RtBot
    {
        private const float DefaultStall = 180f;   // s the main thread may stand still (Studio reads a 33-character scene in one go)
        private const float LoadingStall = 600f;   // while a command that loads a scene runs
        private float _nextHeartbeat, _stallAllowed = DefaultStall;
        private long _commandId;
        private string _commandName = "", _commandClient = "", _phase = "starting";
        private DateTime _commandStartUtc;
        private float _commandLimit;

        private static readonly HashSet<string> LoadingCommands = new HashSet<string>
        {
            "studioscene", "scene", "hscene", "job", "cycle", "member", "outfit", "title", "leave", "maker"
        };

        // from Update, every frame: the heartbeat once a second
        private void HeartbeatTick()
        {
            if (Time.realtimeSinceStartup < _nextHeartbeat)
                return;
            _nextHeartbeat = Time.realtimeSinceStartup + 1f;
            WriteHeartbeat();
        }

        /// <summary>The heartbeat now, the allowed stall raised to allow s for what comes next (a step known to hold the main
        /// thread: call it before the step, the next ordinary heartbeat keeps the value until the command ends).</summary>
        private void Heartbeat(float allow)
        {
            _stallAllowed = Mathf.Max(DefaultStall, allow);
            WriteHeartbeat();
        }

        private void WriteHeartbeat()
        {
            if (string.IsNullOrEmpty(_outDir))
                return;
            try
            {
                var beat = new Dictionary<string, object>
                {
                    { "unix", Unix(DateTime.UtcNow) }, { "realtime", Math.Round(Time.realtimeSinceStartup, 2) }, { "frame", Time.frameCount },
                    { "phase", _phase }, { "stallAllowed", _stallAllowed },
                    { "commandId", _commandId }, { "command", _commandName }, { "client", _commandClient },
                    { "commandStart", _commandId > 0 ? Unix(_commandStartUtc) : 0.0 }, { "commandLimit", _commandLimit }
                };
                WriteJson(Path.Combine(_outDir, "heartbeat.json"), beat);
            }
            catch (Exception)
            {
                // a heartbeat that could not be written this second: the next one tries again (the watchdog allows minutes)
            }
        }

        private static double Unix(DateTime utc) => Math.Round((utc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds, 2);

        // the Serve loop: a command admitted / answered
        private void BeginCommand(BotCall call)
        {
            _commandId = call.Id;
            _commandName = call.Command ?? "";
            _commandClient = call.Client ?? "";
            _commandStartUtc = DateTime.UtcNow;
            _commandLimit = CommandLimit(call);
            _phase = "command";
            RayTracingWarning = null; // this command's own waits (WaitRayTracingReady)
            Heartbeat(LoadingCommands.Contains(_commandName) ? LoadingStall : DefaultStall);
        }

        private void EndCommand()
        {
            _commandId = 0;
            _commandName = _commandClient = "";
            _commandLimit = 0f;
            _phase = "serving";
            Heartbeat(DefaultStall);
        }

        // s a command may take before the watchdog ends the game: the shots by their waits, the record and wait by their own
        // arguments, the rest 10 minutes
        private static float CommandLimit(BotCall call)
        {
            switch (call.Command)
            {
                case "wait":
                    return (float)call.Num("seconds", 0) + 120f;
                case "record":
                    return (float)call.Num("timeout", 900) + 180f;
                case "burst_wait":
                    return 900f;
                case "shadercensus":
                {
                    // 2026-11-13: 10 minutes and a minute a bundle listed (a big bundle's shaders each asked of the bridge)
                    int bundles = 0;
                    try
                    {
                        foreach (string line in File.ReadAllLines(call.Str("list", ""), System.Text.Encoding.UTF8))
                            if (line.Trim().Length > 0)
                                bundles++;
                    }
                    catch (Exception)
                    {
                    }
                    return 600f + 60f * bundles;
                }
                case "shots":
                case "job":
                case "scene":
                case "hscene":
                {
                    // 10 minutes and three times every wait the text asks for (steady=, settle=, frametimes=, ...); a sweep an hour
                    string text = call.Str("text", "") ?? "";
                    float waits = 0f;
                    foreach (Match m in Regex.Matches(text, @"(?m)^\s*(steady|settle|frametimes|staybefore|pershot|scriptprofile)\s*=\s*([0-9.]+)"))
                        if (float.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                            waits += v;
                    float sweep = Regex.IsMatch(text, @"(?m)^\s*sweep\s*=") ? 3600f : 0f;
                    return 600f + 3f * waits + sweep;
                }
                default:
                    return 600f;
            }
        }

        // ---- 2026-11-12 (15d575b: the bridge starts on a thread of its own, the game rendering meanwhile without
        // rays - 1 - 3 s, about 20 s at a new build's first start, and after a scene change only once a main camera is there):
        // pictures wait for the ray tracing to be Ready (at most RayTracingWaitLimit s, then a WARNING kept for the result), so no
        // line's data quietly holds pictures without rays. Skipped when the bridge is not loaded (the vanilla comparison) or set off.
        private const float RayTracingWaitLimit = 60f;
        private const int RtStateNone = 0, RtStateReady = 1, RtStateFailed = -1, RtStateShutDown = 2; // RTBridge.cpp
        internal string RayTracingWarning; // the last wait that ran out (shots / screencap / record answer with it), null when none

        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetState();
        [System.Runtime.InteropServices.DllImport("KKS_RTBridgeNative")] private static extern int RTB_GetInitProgress(out float stepSeconds, out float totalSeconds);

        private static bool RayTracingExpected()
        {
            ConfigEntryBaseOrNull(out bool loaded, out bool enabled);
            return loaded && enabled;
        }

        private static void ConfigEntryBaseOrNull(out bool loaded, out bool enabled)
        {
            loaded = BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue("kks.rtbridge", out BepInEx.PluginInfo info) && info.Instance != null;
            BepInEx.Configuration.ConfigEntryBase entry = loaded ? BridgeConfig("General", "Enabled") : null;
            enabled = entry == null || !(entry.BoxedValue is bool b) || b;
        }

        private static string RayTracingStateText()
        {
            if (!RayTracingExpected())
                return "not expected (no bridge, or [General] Enabled off)";
            try
            {
                int state = RTB_GetState();
                switch (state)
                {
                    case RtStateReady: return "ready";
                    case RtStateFailed: return "FAILED";
                    case RtStateShutDown: return "shut down (between scenes)";
                    default:
                        int step = RTB_GetInitProgress(out float stepSeconds, out float totalSeconds);
                        return "starting (step " + step + ", " + stepSeconds.ToString("0.0") + " s in it, " + totalSeconds.ToString("0.0") + " s in all)";
                }
            }
            catch (Exception e)
            {
                return "unknown (" + e.GetType().Name + ")";
            }
        }

        /// <summary>Waits until the ray tracing is Ready (what: for the log). After a wait, 3 s more for the eye and the
        /// accumulation; at the limit a WARNING in the log and in RayTracingWarning.</summary>
        private IEnumerator WaitRayTracingReady(string what)
        {
            if (!RayTracingExpected())
                yield break;
            int state;
            try
            {
                state = RTB_GetState();
            }
            catch (Exception)
            {
                yield break; // an older bridge without the export, or the DLL not loaded: nothing to wait for
            }
            if (state == RtStateReady)
                yield break;
            float start = Time.realtimeSinceStartup;
            string first = RayTracingStateText();
            while (Time.realtimeSinceStartup - start < RayTracingWaitLimit)
            {
                yield return null;
                if (RTB_GetState() == RtStateReady)
                {
                    Log(what + ": waited " + (Time.realtimeSinceStartup - start).ToString("0.0") + " s for the ray tracing (it was " + first + ")");
                    yield return new WaitForSecondsRealtime(3f);
                    yield break;
                }
            }
            RayTracingWarning = "the ray tracing not ready after " + RayTracingWaitLimit.ToString("0") + " s (" + RayTracingStateText() +
                                "): the pictures may have no rays";
            Log("WARNING " + what + ": " + RayTracingWarning);
        }

        // a frozen main thread on purpose: what the watchdog has to catch (docs/bot/卡死检测.md)
        [BotCommand("test_freeze", Caps = "config", Doc = "TESTING ONLY: holds the game's main thread (Thread.Sleep) for this many seconds - no " +
                                                          "frame, no heartbeat: the watchdog outside the game (run_jobs.ps1) must end the game " +
                                                          "after its allowed stall (180 s) and write hung.json.")]
        [BotParam("seconds", "number", Unit = "s", Doc = "how long the main thread sleeps")]
        private IEnumerator CmdTestFreeze(BotCall call)
        {
            int seconds = (int)call.Num("seconds", 300);
            Log("test_freeze: the main thread sleeps " + seconds + " s (the watchdog must end the game)");
            _log?.Flush();
            System.Threading.Thread.Sleep(seconds * 1000);
            call.Result["slept"] = seconds;
            yield break;
        }
    }
}
