// KKS RT Bridge SDK: the public entry for plugins. A plugin references KKSRT.Sdk.dll (never ships its own copy) and
// registers what it brings from its Awake, in any order relative to the bridge:
//
//     MaterialSystem.RegisterRulePack("com.example.myrules", "My rules", yamlText, "yaml");
//     MaterialSystem.RegisterStage(new MyStage());
//
// The bridge picks the registrations up whenever they change (Changed event) and resolves the materials again.

using System;
using System.Collections.Generic;

namespace KKSRT.Sdk.Materials
{
    /// <summary>Code that takes part in the resolution chain (C# plugins; C / C++ plugins come in through the C ABI).</summary>
    public interface IMaterialStage
    {
        /// <summary>Unique, "prefix.name". Registering the same id again replaces the earlier stage (also a built-in one).</summary>
        string Id { get; }

        /// <summary>When it runs among the rule groups (groups default to 100; the built-in asset readers run at 200).</summary>
        int Order { get; }

        /// <summary>Cheap filter: does the stage look at this material at all?</summary>
        bool AppliesTo(MaterialFacts facts);

        void Resolve(MaterialFacts facts, IResolveContext context);
    }

    /// <summary>What a stage can do while the chain runs.</summary>
    public interface IResolveContext
    {
        /// <summary>The value the chain has so far (any layer, the winner).</summary>
        bool TryGet(string param, out ParamValue value);

        double Number(string param, double fallback);

        /// <summary>Offers a value at a layer (Layer.*). Checked against the parameter's type and range.</summary>
        void Set(string param, ParamValue value, int layer, string note = null);

        /// <summary>A material property (null: none). Read through here so the cache knows to look again when it changes.</summary>
        double? Property(string name);

        /// <summary>The name of the texture in a material property (null: none).</summary>
        string TextureName(string name);

        /// <summary>A note for the inspector and the log.</summary>
        void Note(string message);
    }

    /// <summary>
    /// An estimator guesses parameters nobody stated (from textures, names, statistics). It is a stage confined to the
    /// estimate or learned layers: a neural-network estimator later plugs in here.
    /// </summary>
    public interface IMaterialEstimator : IMaterialStage
    {
        /// <summary>Layer.Estimate (heuristics) or Layer.Learned (a trained model).</summary>
        int Layer { get; }
    }

    public sealed class RegisteredPack
    {
        public string Origin;   // who registered it (plugin GUID)
        public string Name;     // file-like name for messages
        public string Text;
        public string Format;   // "json" | "yaml"
        public string Path;     // when registered as a file
    }

    public static class MaterialSystem
    {
        /// <summary>The SDK's interface version: major changes break plugins (never planned), minor ones only add.</summary>
        public const int ApiMajor = 1, ApiMinor = 1; // 1.1 (2026-11-10): shader globals (SetShaderGlobal)
        /// <summary>The rule file format this SDK reads ("kksrt: rules/1" in every file).</summary>
        public const string RulesFormat = "rules/1";

        private static readonly object Lock = new object();
        private static readonly List<RegisteredPack> Packs = new List<RegisteredPack>();
        private static readonly Dictionary<string, IMaterialStage> Stages = new Dictionary<string, IMaterialStage>(StringComparer.Ordinal);
        private static readonly List<ISkinProfileProvider> SkinProviders = new List<ISkinProfileProvider>();
        private static readonly List<IRenderModeListener> RenderListeners = new List<IRenderModeListener>();
        private static int _version;

        /// <summary>Raised (on the caller's thread) when something was registered or removed.</summary>
        public static event Action Changed;

        /// <summary>Messages for the host's log (level 0 info, 1 warning, 2 error). Set by the host.</summary>
        public static Action<int, string> Log = (level, message) => { };

        /// <summary>The host's resolver for a material (UnityEngine.Material in the game): its resolved description. Set by the host.</summary>
        public static Func<object, ResolvedMaterial> Lookup = material => null;

        public static int Version
        {
            get
            {
                lock (Lock)
                    return _version;
            }
        }

        public static void RegisterRulePack(string origin, string name, string text, string format)
        {
            lock (Lock)
            {
                Packs.RemoveAll(p => p.Origin == origin && p.Name == name);
                Packs.Add(new RegisteredPack { Origin = origin, Name = name, Text = text, Format = format });
                _version++;
            }
            Changed?.Invoke();
        }

        public static void RegisterRulePackFile(string origin, string path)
        {
            lock (Lock)
            {
                Packs.RemoveAll(p => p.Origin == origin && p.Path == path);
                Packs.Add(new RegisteredPack { Origin = origin, Name = System.IO.Path.GetFileName(path), Path = path });
                _version++;
            }
            Changed?.Invoke();
        }

        public static void RemoveRulePacks(string origin)
        {
            lock (Lock)
            {
                Packs.RemoveAll(p => p.Origin == origin);
                _version++;
            }
            Changed?.Invoke();
        }

        public static void RegisterStage(IMaterialStage stage)
        {
            if (stage == null || string.IsNullOrEmpty(stage.Id))
                throw new ArgumentException("a stage needs an id");
            if (stage is IMaterialEstimator e && e.Layer != Layer.Estimate && e.Layer != Layer.Learned)
                throw new ArgumentException("an estimator works at Layer.Estimate or Layer.Learned");
            lock (Lock)
            {
                Stages[stage.Id] = stage;
                _version++;
            }
            Changed?.Invoke();
        }

        public static void RemoveStage(string id)
        {
            lock (Lock)
            {
                Stages.Remove(id);
                _version++;
            }
            Changed?.Invoke();
        }

        /// <summary>A plugin's own parameter ("prefix.name"). See Params.Register.</summary>
        public static bool RegisterParam(ParamInfo info, out string problem)
        {
            if (info != null && info.Name != null && info.Name.IndexOf('.') <= 0)
            {
                problem = "a plugin's parameter needs its own prefix: \"myplugin." + info.Name + "\"";
                return false;
            }
            bool ok = Params.Register(info, out problem);
            if (ok)
            {
                lock (Lock)
                    _version++;
                Changed?.Invoke();
            }
            return ok;
        }

        public static void RegisterSkinProfiles(ISkinProfileProvider provider)
        {
            lock (Lock)
            {
                SkinProviders.Add(provider);
                _version++;
            }
            Changed?.Invoke();
        }

        public static void AddRenderModeListener(IRenderModeListener listener)
        {
            lock (Lock)
                RenderListeners.Add(listener);
            listener.OnRenderContextChanged(Render);
        }

        public static void RemoveRenderModeListener(IRenderModeListener listener)
        {
            lock (Lock)
                RenderListeners.Remove(listener);
        }

        // ---- host side

        public static RenderContext Render { get; private set; } = new RenderContext();

        /// <summary>Host: the game changed mode (studio, a video capture...). Tells every listener.</summary>
        public static void SetRenderContext(RenderContext context)
        {
            Render = context ?? new RenderContext();
            IRenderModeListener[] listeners;
            lock (Lock)
                listeners = RenderListeners.ToArray();
            foreach (IRenderModeListener l in listeners)
            {
                try
                {
                    l.OnRenderContextChanged(Render);
                }
                catch (Exception e)
                {
                    Log(1, "render mode listener " + l.GetType().FullName + " failed: " + e.Message);
                }
            }
        }

        // ---- capture (dance / video recording): a recorder tells the bridge it is taking frames

        private static readonly Dictionary<string, KeyValuePair<RenderQuality, float>> Captures =
            new Dictionary<string, KeyValuePair<RenderQuality, float>>(StringComparer.Ordinal);

        /// <summary>A recording plugin is taking frames (origin: its GUID): the game's mode becomes video, with this quality
        /// and frame rate, until EndCapture. Reserved: listeners are told; the renderer does not change anything for it yet.</summary>
        public static void RequestCapture(string origin, RenderQuality quality, float framesPerSecond)
        {
            lock (Lock)
                Captures[origin ?? ""] = new KeyValuePair<RenderQuality, float>(quality, framesPerSecond);
        }

        public static void EndCapture(string origin)
        {
            lock (Lock)
                Captures.Remove(origin ?? "");
        }

        /// <summary>Host: the strongest capture request (offline over capture), if any.</summary>
        public static bool TryGetCapture(out RenderQuality quality, out float framesPerSecond, out string origin)
        {
            quality = RenderQuality.Interactive;
            framesPerSecond = 0f;
            origin = null;
            lock (Lock)
                foreach (KeyValuePair<string, KeyValuePair<RenderQuality, float>> c in Captures)
                    if (origin == null || c.Value.Key > quality)
                    {
                        origin = c.Key;
                        quality = c.Value.Key;
                        framesPerSecond = c.Value.Value;
                    }
            return origin != null;
        }

        // ---- API 1.1: shader global properties set by plugins, over the bridge's own values and the packs' shaderGlobals:
        // (rules/1.2). The bridge sets them every frame just before each camera renders, so they hold whatever the bridge or
        // a pack set first. Names: docs/materials/着色器参数手册.md.

        public sealed class ShaderGlobalOverride
        {
            public string Origin, Name;
            /// <summary>Float: one value. Vector: four, null where the value before stays.</summary>
            public double?[] Values;
            public bool IsVector;
        }

        private static readonly Dictionary<string, ShaderGlobalOverride> GlobalOverrides = new Dictionary<string, ShaderGlobalOverride>(StringComparer.Ordinal);

        /// <summary>Bumped on every change of the plugins' shader globals.</summary>
        public static int ShaderGlobalsVersion { get; private set; }

        /// <summary>Sets a shader global property every frame: one value sets a float, two to four a vector (the rest 0).</summary>
        public static void SetShaderGlobal(string origin, string name, params double[] values)
        {
            if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(name) || values == null || values.Length < 1 || values.Length > 4)
                throw new ArgumentException("origin, name and one to four values");
            var o = new ShaderGlobalOverride { Origin = origin, Name = name, IsVector = values.Length > 1 };
            o.Values = o.IsVector ? new double?[4] : new double?[1];
            for (int i = 0; i < o.Values.Length; i++)
                o.Values[i] = i < values.Length ? values[i] : 0.0;
            Put(o);
        }

        /// <summary>Sets single components of a vector property; null components stay as they were set before.</summary>
        public static void SetShaderGlobalComponents(string origin, string name, double? x, double? y, double? z, double? w)
        {
            if (string.IsNullOrEmpty(origin) || string.IsNullOrEmpty(name))
                throw new ArgumentException("origin and name");
            Put(new ShaderGlobalOverride { Origin = origin, Name = name, IsVector = true, Values = new[] { x, y, z, w } });
        }

        /// <summary>Stops setting one (name) or every (null) shader global of a plugin; the bridge's own value comes back.</summary>
        public static void ClearShaderGlobals(string origin, string name = null)
        {
            lock (Lock)
            {
                var keys = new List<string>();
                foreach (KeyValuePair<string, ShaderGlobalOverride> p in GlobalOverrides)
                    if (p.Value.Origin == origin && (name == null || p.Value.Name == name))
                        keys.Add(p.Key);
                foreach (string key in keys)
                    GlobalOverrides.Remove(key);
                if (keys.Count > 0)
                    ShaderGlobalsVersion++;
            }
        }

        /// <summary>The plugins' shader globals, by plugin then name.</summary>
        public static List<ShaderGlobalOverride> ShaderGlobalOverrides()
        {
            lock (Lock)
            {
                var list = new List<ShaderGlobalOverride>(GlobalOverrides.Values);
                list.Sort((a, b) => string.CompareOrdinal(a.Origin + "\u0001" + a.Name, b.Origin + "\u0001" + b.Name));
                return list;
            }
        }

        private static void Put(ShaderGlobalOverride o)
        {
            lock (Lock)
            {
                GlobalOverrides[o.Origin + "\u0001" + o.Name] = o;
                ShaderGlobalsVersion++;
            }
        }

        public static List<RegisteredPack> RegisteredPacks()
        {
            lock (Lock)
                return new List<RegisteredPack>(Packs);
        }

        public static List<IMaterialStage> RegisteredStages()
        {
            lock (Lock)
                return new List<IMaterialStage>(Stages.Values);
        }

        public static List<ISkinProfileProvider> RegisteredSkinProviders()
        {
            lock (Lock)
                return new List<ISkinProfileProvider>(SkinProviders);
        }
    }
}
