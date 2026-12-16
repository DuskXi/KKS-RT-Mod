// KKSR Host (WP9 stage 2, 2026-12-13): the host's command "quit" - the program (standalone/app/kksr_app.cpp) asks for it when the
// script that started it has gone. A window's close (WM_CLOSE) was not enough: the game holds a plain quit with its "quit?"
// dialog, and the process was ended 30 s later from outside (app_life_check.py). Now: the bot stops serving - the settings the
// dead script held are put back and it leaves through the game's own way out (ExitDialog.GameEnd), as after its "quit" command;
// with no bot, that way out at once.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace KKSR.Host.KksLib
{
    internal static class Quit
    {
        internal static void Register() => HostCommands.Register("quit", Run);

        private static IEnumerator Run(Dictionary<string, object> request, JObj result)
        {
            Type type = Type.GetType("KKSRtBot.RtBot, KKS_RTBot");
            UnityEngine.Object bot = type != null ? UnityEngine.Object.FindObjectOfType(type) : null;
            FieldInfo stop = type?.GetField("_stopServing", BindingFlags.Instance | BindingFlags.NonPublic);
            string way;
            if (bot != null && stop != null)
            {
                stop.SetValue(bot, true);
                way = "the bot stops serving: the settings put back, then the game's own way out";
            }
            else
            {
                way = "no bot: the game's own way out";
                ExitDialog.GameEnd(false);
            }
            result["way"] = way;
            BepInEx.Logging.Logger.CreateLogSource("KKSR Host").LogInfo("KKSR Host: asked to quit by the program - " + way);
            yield break;
        }
    }
}
