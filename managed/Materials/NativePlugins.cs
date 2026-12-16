// KKS RT Bridge 0.11: native (C / C++) plugins of the material system. Loads every *.kksrt.dll under BepInEx\plugins,
// calls its kksrt_plugin_main with the host's function table -- the C ABI of sdk\cpp\include\kksrt\kksrt_material.h,
// 1.0 -- and turns what it registers into the SDK's registrations: rule packs (MaterialSystem.RegisterRulePack, origin
// = the plugin's id), stages (NativeStage : IMaterialStage, MaterialSystem.RegisterStage) and parameters
// (MaterialSystem.RegisterParam).
//
// The game never comes down from this side: a DLL that does not load, has no entry point, returns non-zero, wants
// another major version or throws is logged and skipped (what it registered during kksrt_plugin_main is dropped); every
// function the plugin calls catches everything (an exception must not unwind into native frames) and answers with a
// KKSRT_Result. A crash inside the plugin's own code cannot be caught.
//
// Memory: the host tables, their delegates (static fields and the Loaded list: the GC must never collect what a native
// pointer refers to) and the parameter descriptions live as long as the process, bounded by the number of plugins and
// parameters; strings handed out during a stage callback are freed when the callback returns; nothing grows per
// resolution. No Unity types here: the offline test compiles this file with stand-ins for BepInEx's Paths and
// ManualLogSource.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;

namespace KKSRTBridge
{
    internal static class NativePlugins
    {
        /// <summary>The C ABI this host implements (kksrt_material.h KKSRT_API_MAJOR / KKSRT_API_MINOR).</summary>
        internal const int ApiMajor = 1, ApiMinor = 0;
        internal const string Suffix = ".kksrt.dll";
        private const string EntryPoint = "kksrt_plugin_main";

        // KKSRT_Result
        private const int Ok = 0, NotFound = 1, Clamped = 2;
        private const int EArgument = -1, EUnknownParam = -2, EType = -3, EValue = -4, EState = -5, EHost = -6;
        private const uint HasMin = 1, HasMax = 2;

        private const int MaxText = 64 * 1024 * 1024; // a rule pack, a JSON value
        private const int MaxName = 64 * 1024;        // names, keys, notes, log lines
        private const int MaxDepth = 32;              // nested callbacks (a stage making another material resolve)
        private const int MaxFolderDepth = 16;
        private const int MaxHostErrors = 50;         // host-side failures logged before going quiet
        private const uint LoadWithAlteredSearchPath = 0x8; // the plugin's own DLLs are found next to it

        private static readonly object Lock = new object();
        private static readonly List<Plugin> Loaded = new List<Plugin>();  // every plugin whose entry point ran: kept for good
        private static readonly HashSet<string> Tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, NativeStage> Stages = new Dictionary<string, NativeStage>(StringComparer.Ordinal);
        private static readonly Dictionary<ParamInfo, ParamInfoNative> Described = new Dictionary<ParamInfo, ParamInfoNative>();
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, false);
        private static Action<int, string> _log = (level, message) => { };
        private static IntPtr _hostVersion;
        private static int _hostErrors;
        private static long _nextFrame;
        private static int _liveStrings;

        /// <summary>Strings handed to plugins during callbacks and not yet freed (0 between callbacks; for tests).</summary>
        internal static int LiveCallbackStrings => Interlocked.CompareExchange(ref _liveStrings, 0, 0);

        // ---- the C ABI's structures (x64 sizes checked in CheckLayout, the same as kksrt_material.h's static checks)

        [StructLayout(LayoutKind.Sequential)]
        private struct PluginInfoNative
        {
            public uint StructSize;
            public int ApiMajor, ApiMinor, Reserved0;
            public IntPtr Id, Name, Version;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ParamInfoNative
        {
            public uint StructSize;
            public int Type, Status;
            public uint Flags;
            public double Min, Max, Default0, Default1, Default2, Default3;
            public int DefaultCount, Components;
            public IntPtr Name, Unit, Since, Origin, GltfName, Doc, DocZh, DefaultText, EnumValues;
            public int EnumCount, Reserved0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct StageDescNative
        {
            public uint StructSize;
            public int Order;
            public IntPtr Id, User, Applies, Resolve, Destroy;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HostNative
        {
            public uint StructSize;
            public int ApiMajor, ApiMinor, Reserved0;
            public IntPtr HostVersion;
            public IntPtr Log, RegisterRulePack, RegisterStage, RemoveStage, RegisterParam, ParamCount, ParamInfo, ParamFind;
            public IntPtr FactsText, FactsNumber, FactsKeyword, Property, TextureName;
            public IntPtr GetNumber, GetColor, GetText, GetJson, SetNumber, SetColor, SetText, SetJson, Note;
        }

        // what 1.0 plugins must at least pass (later versions append: these never grow)
        private static readonly int StageDescMinimum = Marshal.OffsetOf(typeof(StageDescNative), "Destroy").ToInt32() + IntPtr.Size;
        private static readonly int ParamInfoMinimum = Marshal.OffsetOf(typeof(ParamInfoNative), "Reserved0").ToInt32() + 4;
        private static readonly int PluginInfoMinimum = Marshal.OffsetOf(typeof(PluginInfoNative), "Reserved0").ToInt32();

        // ---- function pointer types (cdecl, both directions)

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PluginMainFn(IntPtr host, IntPtr info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AppliesFn(IntPtr user, IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResolveFn(IntPtr user, IntPtr ctx);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void DestroyFn(IntPtr user);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void LogFn(int level, IntPtr text);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int RegisterRulePackFn(IntPtr name, IntPtr text, IntPtr format);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PointerFn(IntPtr p);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CountFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ParamInfoFn(int index, IntPtr info);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CtxTextFn(IntPtr ctx, IntPtr key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CtxNumberFn(IntPtr ctx, IntPtr key, IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CtxKeyFn(IntPtr ctx, IntPtr key);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetColorFn(IntPtr ctx, IntPtr param, IntPtr rgba, IntPtr components);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetNumberFn(IntPtr ctx, IntPtr param, double value, int layer, IntPtr note);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetColorFn(IntPtr ctx, IntPtr param, IntPtr rgba, int components, int layer, IntPtr note);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SetTextFn(IntPtr ctx, IntPtr param, IntPtr text, int layer, IntPtr note);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void NoteFn(IntPtr ctx, IntPtr text);

        // the functions every plugin's table shares (static: never collected)
        private static readonly CountFn ParamCountDelegate = HostParamCount;
        private static readonly ParamInfoFn ParamInfoDelegate = HostParamInfo;
        private static readonly PointerFn ParamFindDelegate = HostParamFind;
        private static readonly CtxTextFn FactsTextDelegate = HostFactsText;
        private static readonly CtxNumberFn FactsNumberDelegate = HostFactsNumber;
        private static readonly CtxKeyFn FactsKeywordDelegate = HostFactsKeyword;
        private static readonly CtxNumberFn PropertyDelegate = HostProperty;
        private static readonly CtxTextFn TextureNameDelegate = HostTextureName;
        private static readonly CtxNumberFn GetNumberDelegate = HostGetNumber;
        private static readonly GetColorFn GetColorDelegate = HostGetColor;
        private static readonly CtxTextFn GetTextDelegate = HostGetText;
        private static readonly CtxTextFn GetJsonDelegate = HostGetJson;
        private static readonly SetNumberFn SetNumberDelegate = HostSetNumber;
        private static readonly SetColorFn SetColorDelegate = HostSetColor;
        private static readonly SetTextFn SetTextDelegate = HostSetText;
        private static readonly SetTextFn SetJsonDelegate = HostSetJson;
        private static readonly NoteFn NoteDelegate = HostNote;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr LoadLibraryExW(string path, IntPtr file, uint flags);

        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true, SetLastError = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool FreeLibrary(IntPtr module);

        // the byte length of a NUL-terminated string (returns 0 for a bad pointer instead of faulting)
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern int lstrlenA(IntPtr text);

        private sealed class Plugin
        {
            internal string Path, File;     // File: the DLL's name without .kksrt.dll (the label until the plugin names itself)
            internal string Id, Name, Version;
            internal IntPtr Module, Table;
            internal IntPtr InfoBlock;      // during kksrt_plugin_main: its KKSRT_PluginInfo (it may have named itself already)
            internal bool Committed;        // its entry point returned 0 and it was accepted: registrations go straight through
            internal bool Rejected;         // skipped: registrations are refused
            internal readonly List<PendingPack> PendingPacks = new List<PendingPack>();
            internal readonly List<NativeStage> PendingStages = new List<NativeStage>();
            // what its table points at (kept here so the GC never collects it)
            internal PluginMainFn Main;
            internal LogFn LogDelegate;
            internal RegisterRulePackFn RegisterRulePackDelegate;
            internal PointerFn RegisterStageDelegate, RemoveStageDelegate, RegisterParamDelegate;

            internal string Label => Id ?? EarlyId() ?? File;

            // the id the plugin wrote into its info so far (its own thread is inside kksrt_plugin_main: the block is valid)
            private string EarlyId()
            {
                PluginInfoNative info;
                return InfoBlock != IntPtr.Zero && ReadSized(InfoBlock, PluginInfoMinimum, out info) ? Clean(ReadUtf8(info.Id, MaxName)) : null;
            }
        }

        private sealed class PendingPack
        {
            internal string Name, Text, Format;
        }

        // ---- loading

        /// <summary>Loads the native plugins under BepInEx\plugins that were not loaded yet. bridgeVersion is what plugins see
        /// as host_version.</summary>
        internal static void LoadAll(ManualLogSource log, string bridgeVersion = null)
        {
            Action<int, string> sink = (level, message) =>
            {
                if (log == null)
                    return;
                if (level >= 2)
                    log.LogError(message);
                else if (level == 1)
                    log.LogWarning(message);
                else
                    log.LogInfo(message);
            };
            string folder;
            try
            {
                folder = BepInEx.Paths.PluginPath;
            }
            catch (Exception e)
            {
                sink(2, "Materials: native plugins: BepInEx has no plugin folder: " + e.Message);
                return;
            }
            LoadFrom(folder, sink, bridgeVersion);
        }

        /// <summary>Loads every *.kksrt.dll under folder (recursively) not loaded yet.</summary>
        internal static void LoadFrom(string folder, Action<int, string> log, string bridgeVersion)
        {
            if (log != null)
                _log = log;
            try
            {
                if (!CheckLayout())
                    return;
                if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
                {
                    Log(0, "Materials: native plugins: no folder " + folder);
                    return;
                }
                var files = new List<string>();
                Find(folder, files, 0);
                files.Sort(StringComparer.OrdinalIgnoreCase);
                int accepted = 0, skipped = 0;
                foreach (string file in files)
                {
                    string full = Path.GetFullPath(file);
                    lock (Lock)
                        if (!Tried.Add(full))
                            continue;
                    if (LoadOne(full, bridgeVersion))
                        accepted++;
                    else
                        skipped++;
                }
                if (files.Count == 0)
                    Log(0, "Materials: native plugins: none (*" + Suffix + ") under " + folder);
                else
                    Log(skipped > 0 ? 1 : 0, "Materials: native plugins: " + accepted + " loaded, " + skipped + " skipped (C ABI " + ApiMajor + "." + ApiMinor + ")");
            }
            catch (Exception e)
            {
                Log(2, "Materials: native plugins: loading failed: " + e);
            }
        }

        private static void Find(string folder, List<string> found, int depth)
        {
            string[] files, dirs;
            try
            {
                files = Directory.GetFiles(folder, "*" + Suffix);
                dirs = depth < MaxFolderDepth ? Directory.GetDirectories(folder) : new string[0];
            }
            catch (Exception e)
            {
                Log(1, "Materials: native plugins: cannot look in " + folder + ": " + e.Message);
                return;
            }
            foreach (string f in files)
                if (f.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase)) // "*.kksrt.dll" also matches ".dllx" (8.3 names)
                    found.Add(f);
            foreach (string d in dirs)
                Find(d, found, depth + 1);
        }

        private static bool CheckLayout()
        {
            int host = Marshal.SizeOf(typeof(HostNative)), info = Marshal.SizeOf(typeof(PluginInfoNative)),
                param = Marshal.SizeOf(typeof(ParamInfoNative)), stage = Marshal.SizeOf(typeof(StageDescNative));
            if (IntPtr.Size == 8 && host == 200 && info == 40 && param == 152 && stage == 48)
                return true;
            Log(2, "Materials: native plugins: the C ABI structures do not have the 64-bit layout of kksrt_material.h (host " + host + ", info " + info +
                   ", param " + param + ", stage " + stage + ", pointer " + IntPtr.Size + "); no native plugin is loaded");
            return false;
        }

        private static bool LoadOne(string path, string bridgeVersion)
        {
            string file = Path.GetFileName(path);
            var p = new Plugin { Path = path, File = file.Substring(0, file.Length - Suffix.Length) };
            IntPtr module = LoadLibraryExW(path, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (module == IntPtr.Zero)
            {
                int error = Marshal.GetLastWin32Error();
                Log(2, "Materials: native plugin " + file + " skipped: " +
                       (error == 193 ? "not a 64-bit DLL" : error == 126 ? "a DLL it needs is missing (error 126)" : "LoadLibrary error " + error) + " (" + path + ")");
                return false;
            }
            IntPtr entry = GetProcAddress(module, EntryPoint);
            if (entry == IntPtr.Zero)
            {
                Log(2, "Materials: native plugin " + file + " skipped: it does not export " + EntryPoint + " (extern \"C\", see kksrt_material.h)");
                FreeLibrary(module); // none of its code but DllMain has run
                return false;
            }
            p.Module = module;
            p.Main = (PluginMainFn)Marshal.GetDelegateForFunctionPointer(entry, typeof(PluginMainFn));
            p.Table = BuildTable(p, bridgeVersion);
            lock (Lock)
                Loaded.Add(p); // for good: the plugin may keep the table, and its DLL is never unloaded

            // the plugin's KKSRT_PluginInfo: 40 bytes kept with the plugin (never freed, so a log call from one of its threads
            // that peeks at it while kksrt_plugin_main returns cannot touch freed memory)
            int size = Marshal.SizeOf(typeof(PluginInfoNative));
            IntPtr infoBlock = Marshal.AllocHGlobal(size);
            Marshal.Copy(new byte[size], 0, infoBlock, size);
            Marshal.WriteInt32(infoBlock, 0, size);
            p.InfoBlock = infoBlock;
            int rc;
            try
            {
                rc = p.Main(p.Table, infoBlock);
            }
            catch (Exception e)
            {
                Reject(p, EntryPoint + " failed: " + e.GetType().Name + ": " + e.Message);
                return false;
            }
            PluginInfoNative info;
            if (!ReadSized(infoBlock, PluginInfoMinimum, out info))
                info = default(PluginInfoNative);
            p.Id = Clean(ReadUtf8(info.Id, MaxName));
            p.Name = Clean(ReadUtf8(info.Name, MaxName));
            p.Version = Clean(ReadUtf8(info.Version, MaxName));
            p.InfoBlock = IntPtr.Zero; // named from here on (Id), no more peeking

            if (rc != 0)
            {
                Reject(p, EntryPoint + " returned " + rc);
                return false;
            }
            if (info.ApiMajor != ApiMajor)
            {
                Reject(p, info.ApiMajor == 0
                    ? "it did not fill KKSRT_PluginInfo (api_major 0)"
                    : "it was built for C ABI " + info.ApiMajor + "." + info.ApiMinor + ", this bridge has " + ApiMajor + "." + ApiMinor);
                return false;
            }
            if (p.Id == null)
                p.Id = p.File;
            lock (Lock)
            {
                Plugin same = Loaded.Find(o => o != p && o.Committed && o.Id == p.Id);
                if (same != null)
                {
                    string other = same.Path;
                    p.Id = null;
                    Reject(p, "another plugin already has the id " + same.Id + " (" + other + ")");
                    return false;
                }
            }
            if (info.ApiMinor > ApiMinor)
                Log(0, "Materials: native plugin " + p.Id + " was built for C ABI 1." + info.ApiMinor + ", this bridge has 1." + ApiMinor +
                       ": functions newer than that are missing (it must check KKSRT_HOST_HAS)");
            Commit(p);
            return true;
        }

        private static string Clean(string s) => string.IsNullOrEmpty(s) ? null : s.Trim();

        private static void Commit(Plugin p)
        {
            List<PendingPack> packs;
            List<NativeStage> stages;
            lock (Lock)
            {
                p.Committed = true;
                packs = new List<PendingPack>(p.PendingPacks);
                stages = new List<NativeStage>(p.PendingStages);
                p.PendingPacks.Clear();
                p.PendingStages.Clear();
            }
            foreach (PendingPack pack in packs)
                MaterialSystem.RegisterRulePack(p.Id, pack.Name, pack.Text, pack.Format);
            foreach (NativeStage stage in stages)
                Publish(stage);
            var ids = new List<string>();
            foreach (NativeStage s in stages)
                ids.Add(s.Id + " @" + s.Order);
            Log(0, "Materials: native plugin " + p.Id + (p.Version != null ? " " + p.Version : "") + (p.Name != null ? " (" + p.Name + ")" : "") + " loaded from " +
                   p.Path + ": " + packs.Count + " rule pack(s), " + stages.Count + " stage(s)" + (ids.Count > 0 ? " [" + string.Join(", ", ids.ToArray()) + "]" : ""));
        }

        private static void Reject(Plugin p, string why)
        {
            List<NativeStage> stages;
            lock (Lock)
            {
                p.Rejected = true;
                p.PendingPacks.Clear();
                stages = new List<NativeStage>(p.PendingStages);
                p.PendingStages.Clear();
            }
            foreach (NativeStage s in stages)
                s.Retire(true);
            Log(2, "Materials: native plugin " + p.Label + " (" + p.Path + ") skipped: " + why +
                   (stages.Count > 0 ? "; its " + stages.Count + " stage(s) and rule packs dropped" : ""));
        }

        private static void Publish(NativeStage stage)
        {
            NativeStage old;
            lock (Lock)
            {
                Stages.TryGetValue(stage.Id, out old);
                Stages[stage.Id] = stage;
            }
            MaterialSystem.RegisterStage(stage);
            if (old != null && old != stage)
            {
                old.Retire(old.User != stage.User);
                if (old.Plugin != stage.Plugin)
                    Log(0, "Materials: native plugin " + stage.Plugin.Label + "'s stage " + stage.Id + " replaces " + old.Plugin.Label + "'s");
            }
        }

        private static IntPtr BuildTable(Plugin p, string bridgeVersion)
        {
            lock (Lock)
                if (_hostVersion == IntPtr.Zero)
                    _hostVersion = Permanent(bridgeVersion ?? "");
            p.LogDelegate = (level, text) => HostLog(p, level, text);
            p.RegisterRulePackDelegate = (name, text, format) => HostRegisterRulePack(p, name, text, format);
            p.RegisterStageDelegate = desc => HostRegisterStage(p, desc);
            p.RemoveStageDelegate = id => HostRemoveStage(p, id);
            p.RegisterParamDelegate = info => HostRegisterParam(p, info);
            var t = new HostNative
            {
                StructSize = (uint)Marshal.SizeOf(typeof(HostNative)),
                ApiMajor = ApiMajor,
                ApiMinor = ApiMinor,
                HostVersion = _hostVersion,
                Log = Fn(p.LogDelegate),
                RegisterRulePack = Fn(p.RegisterRulePackDelegate),
                RegisterStage = Fn(p.RegisterStageDelegate),
                RemoveStage = Fn(p.RemoveStageDelegate),
                RegisterParam = Fn(p.RegisterParamDelegate),
                ParamCount = Fn(ParamCountDelegate),
                ParamInfo = Fn(ParamInfoDelegate),
                ParamFind = Fn(ParamFindDelegate),
                FactsText = Fn(FactsTextDelegate),
                FactsNumber = Fn(FactsNumberDelegate),
                FactsKeyword = Fn(FactsKeywordDelegate),
                Property = Fn(PropertyDelegate),
                TextureName = Fn(TextureNameDelegate),
                GetNumber = Fn(GetNumberDelegate),
                GetColor = Fn(GetColorDelegate),
                GetText = Fn(GetTextDelegate),
                GetJson = Fn(GetJsonDelegate),
                SetNumber = Fn(SetNumberDelegate),
                SetColor = Fn(SetColorDelegate),
                SetText = Fn(SetTextDelegate),
                SetJson = Fn(SetJsonDelegate),
                Note = Fn(NoteDelegate),
            };
            IntPtr table = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(HostNative))); // for good, like the delegates
            Marshal.StructureToPtr(t, table, false);
            return table;
        }

        private static IntPtr Fn(Delegate d) => Marshal.GetFunctionPointerForDelegate(d);

        // ---- logging

        private static void Log(int level, string message)
        {
            try
            {
                _log(level, message);
            }
            catch (Exception)
            {
                // a log sink failing must not take a plugin call down with it
            }
        }

        private static int HostFailed(string function, Exception e)
        {
            if (Interlocked.Increment(ref _hostErrors) <= MaxHostErrors)
                Log(2, "Materials: native plugins: the host's " + function + " failed: " + e);
            return EHost;
        }

        // ---- the per-plugin functions

        private static void HostLog(Plugin p, int level, IntPtr text)
        {
            try
            {
                Log(level < 0 ? 0 : level > 2 ? 2 : level, "Materials: native plugin " + p.Label + ": " + (ReadUtf8(text, MaxName) ?? ""));
            }
            catch (Exception e)
            {
                HostFailed("log", e);
            }
        }

        private static int HostRegisterRulePack(Plugin p, IntPtr namePtr, IntPtr textPtr, IntPtr formatPtr)
        {
            try
            {
                if (p.Rejected)
                    return EState;
                string name = ReadUtf8(namePtr, MaxName), text = ReadUtf8(textPtr, MaxText), format = ReadUtf8(formatPtr, MaxName);
                if (string.IsNullOrEmpty(name) || text == null)
                    return EArgument;
                string normalized = Format(format, name);
                if (normalized == null)
                {
                    Log(1, "Materials: native plugin " + p.Label + ": rule pack " + name + ": the format is \"yaml\" or \"json\", not \"" + format + "\"");
                    return EArgument;
                }
                try
                {
                    DataFile.Parse(text, name, normalized);
                }
                catch (Exception e)
                {
                    Log(2, "Materials: native plugin " + p.Label + ": rule pack " + name + " does not parse: " + e.Message);
                    return EValue;
                }
                bool now;
                lock (Lock)
                {
                    now = p.Committed;
                    if (!now)
                    {
                        p.PendingPacks.RemoveAll(x => x.Name == name);
                        p.PendingPacks.Add(new PendingPack { Name = name, Text = text, Format = normalized });
                    }
                }
                if (now)
                    MaterialSystem.RegisterRulePack(p.Id, name, text, normalized);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("register_rule_pack", e);
            }
        }

        private static string Format(string format, string name)
        {
            if (string.IsNullOrEmpty(format))
                return DataFile.FormatOf(name);
            switch (format.Trim().ToLowerInvariant())
            {
                case "yaml":
                case "yml":
                    return "yaml";
                case "json":
                case "jsonc":
                    return "json";
                default:
                    return null;
            }
        }

        private static int HostRegisterStage(Plugin p, IntPtr descPtr)
        {
            try
            {
                if (p.Rejected)
                    return EState;
                StageDescNative d;
                if (descPtr == IntPtr.Zero || !ReadSized(descPtr, StageDescMinimum, out d))
                    return EArgument;
                string id = Clean(ReadUtf8(d.Id, MaxName));
                if (id == null || d.Resolve == IntPtr.Zero)
                {
                    Log(1, "Materials: native plugin " + p.Label + ": register_stage: a stage needs an id and a resolve function");
                    return EArgument;
                }
                var stage = new NativeStage(p, id, d.Order, d.User, d.Applies, d.Resolve, d.Destroy);
                NativeStage replaced = null;
                bool now;
                lock (Lock)
                {
                    now = p.Committed;
                    if (!now)
                    {
                        int i = p.PendingStages.FindIndex(x => x.Id == id);
                        if (i >= 0)
                        {
                            replaced = p.PendingStages[i];
                            p.PendingStages[i] = stage;
                        }
                        else
                            p.PendingStages.Add(stage);
                    }
                }
                if (replaced != null)
                    replaced.Retire(replaced.User != stage.User);
                if (now)
                    Publish(stage);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("register_stage", e);
            }
        }

        private static int HostRemoveStage(Plugin p, IntPtr idPtr)
        {
            try
            {
                string id = Clean(ReadUtf8(idPtr, MaxName));
                if (id == null)
                    return EArgument;
                NativeStage stage = null;
                bool published = false;
                lock (Lock)
                {
                    int i = p.PendingStages.FindIndex(x => x.Id == id);
                    NativeStage live;
                    if (i >= 0)
                    {
                        stage = p.PendingStages[i];
                        p.PendingStages.RemoveAt(i);
                    }
                    else if (Stages.TryGetValue(id, out live) && live.Plugin == p)
                    {
                        stage = live;
                        Stages.Remove(id);
                        published = true;
                    }
                }
                if (stage == null)
                    return NotFound;
                // only if it is still ours there (a C# plugin may have registered a stage with the same id since)
                if (published && MaterialSystem.RegisteredStages().Exists(x => ReferenceEquals(x, stage)))
                    MaterialSystem.RemoveStage(id);
                stage.Retire(true);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("remove_stage", e);
            }
        }

        private static int HostRegisterParam(Plugin p, IntPtr infoPtr)
        {
            try
            {
                if (p.Rejected)
                    return EState;
                ParamInfoNative n;
                if (infoPtr == IntPtr.Zero || !ReadSized(infoPtr, ParamInfoMinimum, out n))
                    return EArgument;
                string name = Clean(ReadUtf8(n.Name, MaxName));
                if (name == null || name.IndexOf('.') <= 0)
                {
                    Log(1, "Materials: native plugin " + p.Label + ": register_param: '" + name + "' needs a prefix of its own (\"myplugin.name\")");
                    return EArgument;
                }
                if (n.Type < (int)ParamType.Number || n.Type > (int)ParamType.Data || n.Status < (int)ParamStatus.Active || n.Status > (int)ParamStatus.Reserved)
                    return EArgument;
                var type = (ParamType)n.Type;
                double min = (n.Flags & HasMin) != 0 ? n.Min : double.NegativeInfinity, max = (n.Flags & HasMax) != 0 ? n.Max : double.PositiveInfinity;
                if (double.IsNaN(min) || double.IsNaN(max) || min > max)
                    return EArgument;
                int count = Math.Max(0, Math.Min(4, n.DefaultCount));
                double[] all = { n.Default0, n.Default1, n.Default2, n.Default3 };
                var defaults = new double[count];
                for (int i = 0; i < count; i++)
                {
                    if (double.IsNaN(all[i]))
                        return EArgument;
                    defaults[i] = all[i];
                }
                string[] values = null;
                if (type == ParamType.Enum)
                {
                    values = ReadStrings(n.EnumValues, n.EnumCount);
                    if (values == null || values.Length == 0)
                    {
                        Log(1, "Materials: native plugin " + p.Label + ": register_param: the enum " + name + " needs its values");
                        return EArgument;
                    }
                }
                ParamInfo existing = Params.Find(name);
                if (existing != null)
                    return existing.Type == type ? Ok : EType;
                var info = new ParamInfo
                {
                    Name = name, Type = type, Status = (ParamStatus)n.Status, Min = min, Max = max, Default = defaults,
                    DefaultText = ReadUtf8(n.DefaultText, MaxName), Unit = ReadUtf8(n.Unit, MaxName) ?? "",
                    Since = Clean(ReadUtf8(n.Since, MaxName)) ?? "1.0", Origin = Clean(ReadUtf8(n.Origin, MaxName)) ?? p.Label,
                    GltfName = ReadUtf8(n.GltfName, MaxName) ?? "", EnumValues = values, Doc = ReadUtf8(n.Doc, MaxName) ?? "",
                    DocZh = ReadUtf8(n.DocZh, MaxName) ?? "",
                };
                string problem;
                if (!MaterialSystem.RegisterParam(info, out problem))
                {
                    Log(1, "Materials: native plugin " + p.Label + ": register_param " + name + ": " + problem);
                    return Params.Find(name) != null ? EType : EArgument;
                }
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("register_param", e);
            }
        }

        // ---- the parameter table

        private static int HostParamCount()
        {
            try
            {
                return Params.All.Count;
            }
            catch (Exception e)
            {
                HostFailed("param_count", e);
                return 0;
            }
        }

        private static int HostParamInfo(int index, IntPtr result)
        {
            try
            {
                if (result == IntPtr.Zero)
                    return EArgument;
                uint capacity = (uint)Marshal.ReadInt32(result);
                if (capacity < 4)
                    return EArgument;
                IList<ParamInfo> all = Params.All;
                if (index < 0 || index >= all.Count)
                    return NotFound;
                WriteSized(result, Describe(all[index]), capacity);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("param_info", e);
            }
        }

        private static int HostParamFind(IntPtr namePtr)
        {
            try
            {
                string name = ReadUtf8(namePtr, MaxName);
                if (string.IsNullOrEmpty(name))
                    return -1;
                IList<ParamInfo> all = Params.All;
                for (int i = 0; i < all.Count; i++)
                    if (all[i].Name == name)
                        return i;
                return -1;
            }
            catch (Exception e)
            {
                HostFailed("param_find", e);
                return -1;
            }
        }

        // a parameter's description with its strings, made once (parameters are never removed or changed)
        private static ParamInfoNative Describe(ParamInfo info)
        {
            lock (Described)
            {
                ParamInfoNative n;
                if (Described.TryGetValue(info, out n))
                    return n;
                bool ranged = info.Type == ParamType.Number || info.Type == ParamType.Bool || info.Type == ParamType.Color3 || info.Type == ParamType.Color4;
                double[] d = info.Default ?? new double[0];
                n = new ParamInfoNative
                {
                    Type = (int)info.Type,
                    Status = (int)info.Status,
                    Flags = (ranged && !double.IsNegativeInfinity(info.Min) ? HasMin : 0) | (ranged && !double.IsPositiveInfinity(info.Max) ? HasMax : 0),
                    Min = ranged ? info.Min : double.NegativeInfinity,
                    Max = ranged ? info.Max : double.PositiveInfinity,
                    Default0 = d.Length > 0 ? d[0] : 0,
                    Default1 = d.Length > 1 ? d[1] : 0,
                    Default2 = d.Length > 2 ? d[2] : 0,
                    Default3 = d.Length > 3 ? d[3] : 0,
                    DefaultCount = Math.Min(4, d.Length),
                    Components = info.Components,
                    Name = Permanent(info.Name),
                    Unit = Permanent(info.Unit ?? ""),
                    Since = Permanent(info.Since ?? "1.0"),
                    Origin = Permanent(info.Origin ?? ""),
                    GltfName = Permanent(info.GltfName ?? ""),
                    Doc = Permanent(info.Doc ?? ""),
                    DocZh = Permanent(info.DocZh ?? ""),
                    DefaultText = info.DefaultText != null ? Permanent(info.DefaultText) : IntPtr.Zero,
                };
                if (info.EnumValues != null && info.EnumValues.Length > 0)
                {
                    n.EnumValues = Marshal.AllocHGlobal(info.EnumValues.Length * IntPtr.Size);
                    for (int i = 0; i < info.EnumValues.Length; i++)
                        Marshal.WriteIntPtr(n.EnumValues, i * IntPtr.Size, Permanent(info.EnumValues[i]));
                    n.EnumCount = info.EnumValues.Length;
                }
                Described[info] = n;
                return n;
            }
        }

        // ---- resolution callbacks: the ctx handle is a frame on this thread's stack of running callbacks

        private sealed class Frame
        {
            internal long Id;
            internal IntPtr Handle;
            internal MaterialFacts Facts;
            internal IResolveContext Context; // null while applies runs
            internal NativeStage Stage;
            internal readonly List<IntPtr> Strings = new List<IntPtr>();
            internal readonly Dictionary<string, IntPtr> Interned = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        }

        [ThreadStatic] private static List<Frame> _frames;
        [ThreadStatic] private static int _depth;
        [ThreadStatic] private static byte[] _buffer;

        private static Frame Enter(NativeStage stage, MaterialFacts facts, IResolveContext context)
        {
            List<Frame> frames = _frames ?? (_frames = new List<Frame>());
            if (_depth >= MaxDepth)
                return null;
            if (_depth == frames.Count)
                frames.Add(new Frame());
            Frame f = frames[_depth++];
            f.Id = Interlocked.Increment(ref _nextFrame);
            f.Handle = new IntPtr(f.Id);
            f.Facts = facts;
            f.Context = context;
            f.Stage = stage;
            return f;
        }

        private static void Leave(Frame f)
        {
            foreach (IntPtr s in f.Strings)
                Marshal.FreeHGlobal(s);
            Interlocked.Add(ref _liveStrings, -f.Strings.Count);
            f.Strings.Clear();
            f.Interned.Clear();
            f.Id = 0;
            f.Handle = IntPtr.Zero;
            f.Facts = null;
            f.Context = null;
            f.Stage = null;
            _depth--;
        }

        // the frame a ctx stands for: only while its callback runs, only on its thread
        private static Frame Current(IntPtr ctx)
        {
            List<Frame> frames = _frames;
            if (frames == null || ctx == IntPtr.Zero)
                return null;
            long id = ctx.ToInt64();
            for (int i = _depth - 1; i >= 0; i--)
                if (frames[i].Id == id)
                    return frames[i];
            return null;
        }

        // a string for the plugin, freed when the callback returns (the same text twice: the same pointer)
        private static IntPtr FrameString(Frame f, string s)
        {
            if (s == null)
                return IntPtr.Zero;
            IntPtr p;
            if (f.Interned.TryGetValue(s, out p))
                return p;
            p = AllocUtf8(s);
            f.Strings.Add(p);
            Interlocked.Increment(ref _liveStrings);
            f.Interned[s] = p;
            return p;
        }

        private static IntPtr HostFactsText(IntPtr ctx, IntPtr key)
        {
            try
            {
                Frame f = Current(ctx);
                string k = f != null ? ReadUtf8(key, MaxName) : null;
                return k != null ? FrameString(f, f.Facts.Text(k)) : IntPtr.Zero;
            }
            catch (Exception e)
            {
                HostFailed("facts_text", e);
                return IntPtr.Zero;
            }
        }

        private static int HostFactsNumber(IntPtr ctx, IntPtr key, IntPtr result)
        {
            try
            {
                Frame f = Current(ctx);
                if (f == null)
                    return EState;
                string k = ReadUtf8(key, MaxName);
                if (k == null)
                    return EArgument;
                double? v = f.Facts.Number(k);
                if (!v.HasValue)
                    return NotFound;
                WriteDouble(result, 0, v.Value);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("facts_number", e);
            }
        }

        private static int HostFactsKeyword(IntPtr ctx, IntPtr keyword)
        {
            try
            {
                Frame f = Current(ctx);
                if (f == null)
                    return EState;
                string k = ReadUtf8(keyword, MaxName);
                if (k == null)
                    return EArgument;
                return f.Facts.HasKeyword(k) ? Ok : NotFound;
            }
            catch (Exception e)
            {
                return HostFailed("facts_keyword", e);
            }
        }

        private static int HostProperty(IntPtr ctx, IntPtr name, IntPtr result)
        {
            try
            {
                Frame f = Current(ctx);
                if (f == null || f.Context == null)
                    return EState;
                string n = ReadUtf8(name, MaxName);
                if (string.IsNullOrEmpty(n))
                    return EArgument;
                double? v = f.Context.Property(n);
                if (!v.HasValue)
                    return NotFound;
                WriteDouble(result, 0, v.Value);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("property", e);
            }
        }

        private static IntPtr HostTextureName(IntPtr ctx, IntPtr property)
        {
            try
            {
                Frame f = Current(ctx);
                string n = f != null && f.Context != null ? ReadUtf8(property, MaxName) : null;
                return !string.IsNullOrEmpty(n) ? FrameString(f, f.Context.TextureName(n)) : IntPtr.Zero;
            }
            catch (Exception e)
            {
                HostFailed("texture_name", e);
                return IntPtr.Zero;
            }
        }

        // the frame, the parameter's name and its description for get_* / set_* (or the result code why not)
        private static int Target(IntPtr ctx, IntPtr param, bool write, out Frame f, out ParamInfo info)
        {
            info = null;
            f = Current(ctx);
            if (f == null || f.Context == null)
                return EState;
            string name = ReadUtf8(param, MaxName);
            if (string.IsNullOrEmpty(name))
                return EArgument;
            info = Params.Find(name);
            if (info == null)
            {
                if (write)
                    f.Context.Note(f.Stage.Id + ": unknown parameter '" + name + "' skipped");
                return EUnknownParam;
            }
            return Ok;
        }

        private static int HostGetNumber(IntPtr ctx, IntPtr param, IntPtr result)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, false, out f, out info);
                if (r != Ok)
                    return r;
                if (info.Type != ParamType.Number && info.Type != ParamType.Bool)
                    return EType;
                ParamValue v;
                if (!f.Context.TryGet(info.Name, out v) || v.Numbers.Length == 0)
                    return NotFound;
                WriteDouble(result, 0, v.X);
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("get_number", e);
            }
        }

        private static int HostGetColor(IntPtr ctx, IntPtr param, IntPtr rgba, IntPtr components)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, false, out f, out info);
                if (r != Ok)
                    return r;
                if (info.Type != ParamType.Color3 && info.Type != ParamType.Color4)
                    return EType;
                ParamValue v;
                if (!f.Context.TryGet(info.Name, out v) || v.Numbers.Length < 3)
                    return NotFound;
                for (int i = 0; i < 4; i++)
                    WriteDouble(rgba, i * 8, i < v.Numbers.Length ? v.Numbers[i] : 1.0);
                if (components != IntPtr.Zero)
                    Marshal.WriteInt32(components, Math.Min(4, v.Numbers.Length));
                return Ok;
            }
            catch (Exception e)
            {
                return HostFailed("get_color", e);
            }
        }

        private static IntPtr HostGetText(IntPtr ctx, IntPtr param)
        {
            try
            {
                Frame f;
                ParamInfo info;
                ParamValue v;
                if (Target(ctx, param, false, out f, out info) != Ok || (info.Type != ParamType.Text && info.Type != ParamType.Enum) || !f.Context.TryGet(info.Name, out v))
                    return IntPtr.Zero;
                return FrameString(f, v.Text);
            }
            catch (Exception e)
            {
                HostFailed("get_text", e);
                return IntPtr.Zero;
            }
        }

        private static IntPtr HostGetJson(IntPtr ctx, IntPtr param)
        {
            try
            {
                Frame f;
                ParamInfo info;
                ParamValue v;
                if (Target(ctx, param, false, out f, out info) != Ok || !f.Context.TryGet(info.Name, out v))
                    return IntPtr.Zero;
                return FrameString(f, v.ToData().ToJson(false));
            }
            catch (Exception e)
            {
                HostFailed("get_json", e);
                return IntPtr.Zero;
            }
        }

        // checks a value (for the result code) and offers it; ResolveState.Set checks again, clamps and notes the clamp
        private static int Offer(Frame f, ParamInfo info, ParamValue value, int layer, IntPtr note)
        {
            string problem;
            if (ParamValues.Check(info, value, out problem) == null)
            {
                f.Context.Note(f.Stage.Id + ": " + info.Name + ": " + problem);
                return EValue;
            }
            f.Context.Set(info.Name, value, layer, ReadUtf8(note, MaxName));
            return problem != null ? Clamped : Ok;
        }

        private static int HostSetNumber(IntPtr ctx, IntPtr param, double value, int layer, IntPtr note)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, true, out f, out info);
                if (r != Ok)
                    return r;
                if (info.Type != ParamType.Number && info.Type != ParamType.Bool)
                    return EType;
                if (double.IsNaN(value))
                    return EValue;
                return Offer(f, info, info.Type == ParamType.Bool ? ParamValue.Bool(value != 0.0) : ParamValue.Number(value), layer, note);
            }
            catch (Exception e)
            {
                return HostFailed("set_number", e);
            }
        }

        private static int HostSetColor(IntPtr ctx, IntPtr param, IntPtr rgba, int components, int layer, IntPtr note)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, true, out f, out info);
                if (r != Ok)
                    return r;
                if (rgba == IntPtr.Zero || (components != 3 && components != 4))
                    return EArgument;
                if (info.Type != ParamType.Color3 && info.Type != ParamType.Color4)
                    return EType;
                var c = new double[4];
                c[3] = 1.0;
                for (int i = 0; i < components; i++)
                {
                    c[i] = BitConverter.Int64BitsToDouble(Marshal.ReadInt64(rgba, i * 8));
                    if (double.IsNaN(c[i]))
                        return EValue;
                }
                ParamValue v = info.Type == ParamType.Color3 ? ParamValue.Color(c[0], c[1], c[2]) : ParamValue.Color(c[0], c[1], c[2], c[3]);
                return Offer(f, info, v, layer, note);
            }
            catch (Exception e)
            {
                return HostFailed("set_color", e);
            }
        }

        private static int HostSetText(IntPtr ctx, IntPtr param, IntPtr text, int layer, IntPtr note)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, true, out f, out info);
                if (r != Ok)
                    return r;
                string s = ReadUtf8(text, MaxText);
                if (s == null)
                    return EArgument;
                if (info.Type != ParamType.Text && info.Type != ParamType.Enum)
                    return EType;
                return Offer(f, info, ParamValue.OfText(s, info.Type), layer, note);
            }
            catch (Exception e)
            {
                return HostFailed("set_text", e);
            }
        }

        private static int HostSetJson(IntPtr ctx, IntPtr param, IntPtr json, int layer, IntPtr note)
        {
            try
            {
                Frame f;
                ParamInfo info;
                int r = Target(ctx, param, true, out f, out info);
                if (r != Ok)
                    return r;
                string text = ReadUtf8(json, MaxText);
                if (text == null)
                    return EArgument;
                DataNode node;
                try
                {
                    node = Json.Parse(text, f.Stage.Id);
                }
                catch (Exception e)
                {
                    f.Context.Note(f.Stage.Id + ": " + info.Name + ": " + e.Message);
                    return EValue;
                }
                // read like a rule file's value: type checked, clamped with a warning, atlas regions checked
                var errors = new List<DataError>();
                ParamValue v = ParamValues.Parse(info, node, null, errors, info.Name);
                bool clamped = false;
                foreach (DataError e in errors)
                {
                    f.Context.Note(f.Stage.Id + ": " + e.Message);
                    clamped |= e.IsWarning;
                }
                if (v == null)
                    return EValue;
                f.Context.Set(info.Name, v, layer, ReadUtf8(note, MaxName));
                return clamped ? Clamped : Ok;
            }
            catch (Exception e)
            {
                return HostFailed("set_json", e);
            }
        }

        private static void HostNote(IntPtr ctx, IntPtr text)
        {
            try
            {
                Frame f = Current(ctx);
                if (f != null && f.Context != null)
                {
                    string s = ReadUtf8(text, MaxName);
                    if (s != null)
                        f.Context.Note(f.Stage.Id + ": " + s);
                }
            }
            catch (Exception e)
            {
                HostFailed("note", e);
            }
        }

        // ---- a plugin's stage

        private sealed class NativeStage : IMaterialStage
        {
            internal readonly Plugin Plugin;
            internal readonly IntPtr User;
            private readonly string _id;
            private readonly int _order;
            private readonly AppliesFn _applies;
            private readonly ResolveFn _resolve;
            private readonly DestroyFn _destroy;
            private readonly object _gate = new object();
            private int _active, _failures;
            private volatile bool _retired;
            private bool _destroyPending, _destroyed;

            internal NativeStage(Plugin plugin, string id, int order, IntPtr user, IntPtr applies, IntPtr resolve, IntPtr destroy)
            {
                Plugin = plugin;
                _id = id;
                _order = order;
                User = user;
                _applies = applies != IntPtr.Zero ? (AppliesFn)Marshal.GetDelegateForFunctionPointer(applies, typeof(AppliesFn)) : null;
                _resolve = (ResolveFn)Marshal.GetDelegateForFunctionPointer(resolve, typeof(ResolveFn));
                _destroy = destroy != IntPtr.Zero ? (DestroyFn)Marshal.GetDelegateForFunctionPointer(destroy, typeof(DestroyFn)) : null;
            }

            public string Id => _id;
            public int Order => _order;

            public bool AppliesTo(MaterialFacts facts)
            {
                if (_retired)
                    return false;
                if (_applies == null)
                    return true;
                Frame f = Begin(facts, null);
                if (f == null)
                    return false;
                try
                {
                    return _applies(User, f.Handle) != 0;
                }
                catch (Exception e)
                {
                    Failed("applies", e);
                    return false;
                }
                finally
                {
                    End(f);
                }
            }

            public void Resolve(MaterialFacts facts, IResolveContext context)
            {
                if (_retired || context == null)
                    return;
                Frame f = Begin(facts, context);
                if (f == null)
                    return;
                try
                {
                    _resolve(User, f.Handle);
                }
                catch (Exception e)
                {
                    Failed("resolve", e);
                }
                finally
                {
                    End(f);
                }
            }

            private Frame Begin(MaterialFacts facts, IResolveContext context)
            {
                Frame f = Enter(this, facts, context);
                if (f == null)
                {
                    Failed("a callback", new InvalidOperationException("callbacks nested deeper than " + MaxDepth));
                    return null;
                }
                Interlocked.Increment(ref _active);
                return f;
            }

            private void End(Frame f)
            {
                Leave(f);
                if (Interlocked.Decrement(ref _active) != 0)
                    return;
                bool destroy;
                lock (_gate)
                {
                    destroy = _destroyPending && !_destroyed;
                    if (destroy)
                        _destroyed = true;
                }
                if (destroy)
                    CallDestroy();
            }

            /// <summary>Out of the chain for good; destroy (if asked) once none of its callbacks runs.</summary>
            internal void Retire(bool destroy)
            {
                bool now;
                lock (_gate)
                {
                    _retired = true;
                    if (!destroy || _destroy == null || _destroyed)
                        return;
                    _destroyPending = true;
                    now = Interlocked.CompareExchange(ref _active, 0, 0) == 0;
                    if (now)
                        _destroyed = true;
                }
                if (now)
                    CallDestroy();
            }

            private void CallDestroy()
            {
                try
                {
                    _destroy(User);
                }
                catch (Exception e)
                {
                    Log(2, "Materials: native plugin " + Plugin.Label + ": stage " + _id + ": destroy failed: " + e.Message);
                }
            }

            private void Failed(string where, Exception e)
            {
                int n = Interlocked.Increment(ref _failures);
                Log(2, "Materials: native plugin " + Plugin.Label + ": stage " + _id + ": " + where + " failed: " + e.GetType().Name + ": " + e.Message);
                if (n == 3)
                {
                    _retired = true;
                    Log(2, "Materials: native plugin " + Plugin.Label + ": stage " + _id + " switched off after 3 failures");
                }
            }
        }

        // ---- memory helpers

        private static byte[] Buffer(int size)
        {
            byte[] b = _buffer;
            if (b == null || b.Length < size)
            {
                int n = 256;
                while (n < size)
                    n *= 2;
                _buffer = b = new byte[n];
            }
            return b;
        }

        /// <summary>A NUL-terminated UTF-8 string from the plugin (null for NULL), read now; at most max bytes.</summary>
        private static string ReadUtf8(IntPtr text, int max)
        {
            if (text == IntPtr.Zero)
                return null;
            int n = lstrlenA(text);
            if (n <= 0)
                return "";
            if (n > max)
                n = max;
            byte[] b = Buffer(n);
            Marshal.Copy(text, b, 0, n);
            return Utf8.GetString(b, 0, n);
        }

        private static string[] ReadStrings(IntPtr array, int count)
        {
            if (array == IntPtr.Zero || count <= 0 || count > 4096)
                return null;
            var values = new string[count];
            for (int i = 0; i < count; i++)
            {
                values[i] = ReadUtf8(Marshal.ReadIntPtr(array, i * IntPtr.Size), MaxName);
                if (string.IsNullOrEmpty(values[i]))
                    return null;
            }
            return values;
        }

        private static IntPtr AllocUtf8(string s)
        {
            int n = Utf8.GetByteCount(s);
            byte[] b = Buffer(n);
            Utf8.GetBytes(s, 0, s.Length, b, 0);
            IntPtr p = Marshal.AllocHGlobal(n + 1);
            Marshal.Copy(b, 0, p, n);
            Marshal.WriteByte(p, n, 0);
            return p;
        }

        // for the life of the process (host_version, parameter descriptions): bounded, made once each
        private static IntPtr Permanent(string s) => AllocUtf8(s ?? "");

        private static void WriteDouble(IntPtr p, int offset, double v)
        {
            if (p != IntPtr.Zero)
                Marshal.WriteInt64(p, offset, BitConverter.DoubleToInt64Bits(v));
        }

        /// <summary>A struct the plugin wrote: the fields both sides know, the rest zero. False when struct_size is below minimum.</summary>
        private static bool ReadSized<T>(IntPtr p, int minimum, out T value) where T : struct
        {
            value = default(T);
            int size = Marshal.SizeOf(typeof(T));
            uint declared = (uint)Marshal.ReadInt32(p);
            if (declared < minimum)
                return false;
            int n = declared < size ? (int)declared : size;
            var bytes = new byte[size];
            Marshal.Copy(p, bytes, 0, n);
            GCHandle pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                value = (T)Marshal.PtrToStructure(pin.AddrOfPinnedObject(), typeof(T));
            }
            finally
            {
                pin.Free();
            }
            return true;
        }

        /// <summary>Writes a struct into the plugin's: at most capacity bytes, then struct_size = the bytes written.</summary>
        private static void WriteSized(IntPtr p, object value, uint capacity)
        {
            int size = Marshal.SizeOf(value.GetType());
            int n = capacity < size ? (int)capacity : size;
            var bytes = new byte[size];
            GCHandle pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                Marshal.StructureToPtr(value, pin.AddrOfPinnedObject(), false);
            }
            finally
            {
                pin.Free();
            }
            Marshal.Copy(bytes, 0, p, n);
            Marshal.WriteInt32(p, 0, n);
        }
    }
}
