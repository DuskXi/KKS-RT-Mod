// A BepInEx preloader patcher for the standalone renderer's own program (standalone/app/kksr_app.cpp): KKSR.exe is, to the plugins,
// the game whose library it runs. 24 of their DLLs name the process they are for ([BepInProcess("KoikatsuSunshine")], our own mod
// too), and BepInEx takes that name from the exe. Patches no assembly; in any other process it does nothing.
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Logging;
using Mono.Cecil;

namespace KKSR.App
{
    public static class ProcessName
    {
        public static IEnumerable<string> TargetDLLs { get { yield break; } }

        public static void Patch(AssemblyDefinition assembly)
        {
        }

        // before the chainloader reads the name
        public static void Initialize()
        {
            string own = Paths.ProcessName, game = own == "KKSR" ? "KoikatsuSunshine" : own == "KKSRStudio" ? "CharaStudio" : null;
            if (game == null)
                return;
            typeof(Paths).GetProperty("ProcessName", BindingFlags.Public | BindingFlags.Static).GetSetMethod(true).Invoke(null, new object[] { game });
            Logger.CreateLogSource("KKSR App").LogInfo("KKSR: the program " + own + ".exe runs " + game + " as a library (plugins see " + Paths.ProcessName + ")");
        }
    }
}
