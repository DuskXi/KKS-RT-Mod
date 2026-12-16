// KKS RT Bridge 0.11: the material system's host side. Gathers the rule packs (built into this DLL, in the rule pack
// folders, registered by plugins), builds the rule set and the resolver, and keeps one resolved description per material,
// cached until something it depends on changes (the rules, a property it read, the facts). Resolution happens when a
// material is first seen (a map loads, a character is switched), not per frame.

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;

namespace KKSRTBridge
{
    internal enum RuleSources
    {
        Normal,       // every source that is switched on
        BuiltInOnly,  // testing: only the rules compiled into the DLL
        FoldersOnly,  // testing: only the rule pack folders
        PluginsOnly,  // testing: only what plugins registered
    }

    internal sealed class MaterialEngine
    {
        internal const string ResourcePrefix = "KKSRT.Rules.";
        internal static string UserFolder => Path.Combine(Paths.ConfigPath, "kks.rtbridge.materials");

        private readonly ManualLogSource _log;
        private readonly string _bridgeVersion;
        internal ConfigEntry<bool> BuiltIn, Folders, Plugins, Check, NativePlugins;
        internal ConfigEntry<RuleSources> Only;
        internal ConfigEntry<KeyboardShortcut> InspectorKey, ReloadKey;
        internal ConfigFile Config;

        internal RuleSet Rules { get; private set; }
        internal Resolver Resolver { get; private set; }
        internal int Builds { get; private set; }
        /// <summary>Changes with every build (packs, stages, sources): every cached result is from one build.</summary>
        internal string CacheKey => Rules == null ? "" : Rules.Fingerprint + "#" + Builds;
        internal DateTime BuiltAt { get; private set; }
        internal float BuildMilliseconds { get; private set; }
        internal readonly List<string> SourceLines = new List<string>();
        private bool _dirty = true;
        private int _registryVersion = -1;

        internal readonly Dictionary<int, Entry> Entries = new Dictionary<int, Entry>();
        internal int Resolves, Hits, Revalidations;
        internal double ResolveMilliseconds; // all resolutions together (the cost of the material system, at load time)
        internal double SlowestMilliseconds;
        private readonly float[] _recent = new float[1024]; // the last resolutions' times, for the median (a mean hides GC pauses)
        private int _recentCount;

        internal float MedianMilliseconds()
        {
            int n = Math.Min(_recentCount, _recent.Length);
            if (n == 0)
                return 0f;
            var copy = new float[n];
            Array.Copy(_recent, copy, n);
            Array.Sort(copy);
            return copy[n / 2];
        }

        internal sealed class Entry
        {
            // weak: the cache must not keep a material (and its textures) alive after the game let go of it (Unity's
            // UnloadUnusedAssets counts managed references); a collected one reads as null and its entry is dropped
            private WeakReference _material;
            internal Material Material
            {
                get
                {
                    var m = _material?.Target as Material;
                    return m != null ? m : null; // a destroyed Unity object reads as null too
                }
                set => _material = value != null ? new WeakReference(value) : null;
            }
            internal readonly Dictionary<string, string> Text = new Dictionary<string, string>(StringComparer.Ordinal);
            internal readonly Dictionary<string, double> Numbers = new Dictionary<string, double>(StringComparer.Ordinal);
            internal ResolvedMaterial Resolved;
            internal string Fingerprint;
            internal float At;
            internal string Kind => Text.TryGetValue(MaterialFacts.Kind, out string k) ? k : "?";
        }

        internal MaterialEngine(ManualLogSource log, ConfigFile config, string bridgeVersion)
        {
            _log = log;
            _bridgeVersion = bridgeVersion;
            Config = config;
            BuiltIn = config.Bind("Materials", "Built-in rules", true,
                "0.11: the default rule pack compiled into the bridge (rules\\kksrt-default): what the maps' materials are made of, the " +
                "character material classes, the shader families. Off: only the rule pack folders and plugins (for testing a pack).");
            Folders = config.Bind("Materials", "Rule pack folders", true,
                "0.11: rule packs from BepInEx\\config\\kks.rtbridge.materials (your own, priority 200) and BepInEx\\plugins\\*\\kksrt-rules " +
                "(mods', priority 100). Later packs override earlier ones rule by rule.");
            Plugins = config.Bind("Materials", "Plugin rules and stages", true,
                "0.11: rule packs and resolution stages other plugins register through KKSRT.Sdk (C#) or the C ABI (C / C++).");
            NativePlugins = config.Bind("Materials", "Native plugins", true,
                "0.11: load C / C++ plugins (*.kksrt.dll exporting kksrt_plugin_main) from BepInEx\\plugins.");
            Only = config.Bind("Materials", "Only these sources (testing)", RuleSources.Normal,
                "0.11: for A / B tests of the loading paths: BuiltInOnly, FoldersOnly or PluginsOnly ignore the switches above.");
            Check = config.Bind("Materials", "Check against the old tables", false,
                "0.11: compare every result with the hard-coded tables of 0.10.29 (managed\\Materials\\LegacyMaterialTables.cs) and log " +
                "each difference ('Materials parity:' lines). For verifying that the default rules changed nothing.");
            InspectorKey = config.Bind("Materials", "Material inspector", new KeyboardShortcut(KeyCode.I, KeyCode.LeftControl, KeyCode.LeftShift),
                "0.11: shows what a surface is made of: click it; every parameter with the layer, rule and file:line it came from.");
            ReloadKey = config.Bind("Materials", "Reload rule packs", new KeyboardShortcut(KeyCode.R, KeyCode.LeftControl, KeyCode.LeftShift),
                "0.11: reads the rule packs again and applies them to every material in the scene.");
            config.SettingChanged += (s, a) =>
            {
                if (a.ChangedSetting == BuiltIn || a.ChangedSetting == Folders || a.ChangedSetting == Plugins || a.ChangedSetting == Only)
                    _dirty = true;
            };
            MaterialSystem.Changed += () => _dirty = true;
        }

        internal bool UseBuiltIn => Only.Value == RuleSources.Normal ? BuiltIn.Value : Only.Value == RuleSources.BuiltInOnly;
        internal bool UseFolders => Only.Value == RuleSources.Normal ? Folders.Value : Only.Value == RuleSources.FoldersOnly;
        internal bool UsePlugins => Only.Value == RuleSources.Normal ? Plugins.Value : Only.Value == RuleSources.PluginsOnly;

        internal void MarkDirty() => _dirty = true;

        /// <summary>Rebuilds when something changed; true when it did (the caller then applies the rules again).</summary>
        internal bool EnsureBuilt()
        {
            if (!_dirty && Rules != null && _registryVersion == MaterialSystem.Version)
                return false;
            Build();
            return true;
        }

        private void Build()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            _dirty = false;
            _registryVersion = MaterialSystem.Version;
            var sources = new List<PackSource>();
            SourceLines.Clear();
            _builtInIds.Clear();
            if (UseBuiltIn)
                sources.AddRange(BuiltInPacks());
            if (UseFolders)
                sources.AddRange(FolderPacks());
            if (UsePlugins)
                foreach (RegisteredPack p in MaterialSystem.RegisteredPacks())
                    sources.Add(new PackSource
                    {
                        Origin = "plugin:" + p.Origin, BasePriority = 100, Name = p.Name, Path = p.Path, Text = p.Path == null ? p.Text : null,
                        Format = p.Format,
                    });
            RuleSet rules = RuleSet.Build(sources, _bridgeVersion);
            var stages = new Dictionary<string, IMaterialStage>(StringComparer.Ordinal);
            foreach (IMaterialStage s in BuiltinStages.All())
                stages[s.Id] = s;
            if (UsePlugins)
                foreach (IMaterialStage s in MaterialSystem.RegisteredStages())
                    stages[s.Id] = s; // a plugin's stage with a built-in's id replaces it
            Rules = rules;
            Resolver = new Resolver(rules, stages.Values);
            Builds++;
            BuiltAt = DateTime.Now;
            BuildMilliseconds = (float)watch.Elapsed.TotalMilliseconds;
            var sb = new StringBuilder("Materials: rule set ").Append(rules.Fingerprint).Append(" built in ").Append(BuildMilliseconds.ToString("0.0")).Append(" ms: ");
            foreach (PackSummary p in rules.Packs)
                sb.Append(p.Id).Append(p.Loaded ? "" : " (NOT LOADED)").Append(" [").Append(p.Origin).Append(", priority ").Append(p.Priority).Append(", ")
                  .Append(p.Rules).Append(" rules").Append(p.Errors > 0 ? ", " + p.Errors + " errors" : "").Append(p.Warnings > 0 ? ", " + p.Warnings + " warnings" : "").Append("]; ");
            sb.Append(rules.Groups.Count).Append(" groups, ").Append(rules.RuleCount).Append(" rules, ").Append(rules.Shaders.Count).Append(" shader entries, ")
              .Append(stages.Count).Append(" stages (").Append(string.Join(", ", new List<string>(stages.Keys).ToArray())).Append(')');
            if (!UseBuiltIn || !UseFolders || !UsePlugins)
                sb.Append("; sources: built-in ").Append(UseBuiltIn ? "on" : "off").Append(", folders ").Append(UseFolders ? "on" : "off").Append(", plugins ").Append(UsePlugins ? "on" : "off");
            _log.LogInfo(sb.ToString());
            foreach (string note in rules.Notes)
                _log.LogInfo("Materials: " + note);
            foreach (DataError e in rules.Problems)
            {
                if (e.IsWarning)
                    _log.LogWarning("Materials: " + e);
                else
                    _log.LogError("Materials: " + e);
            }
        }

        // ---- pack sources

        private List<PackSource> BuiltInPacks()
        {
            var result = new List<PackSource>();
            Assembly self = typeof(MaterialEngine).Assembly;
            var byPack = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string name in self.GetManifestResourceNames())
            {
                if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
                    continue;
                string rest = name.Substring(ResourcePrefix.Length); // "kksrt-default/pack.yaml"
                int slash = rest.IndexOf('/');
                if (slash <= 0)
                    continue;
                string pack = rest.Substring(0, slash);
                if (!byPack.TryGetValue(pack, out List<string> files))
                    byPack[pack] = files = new List<string>();
                files.Add(rest.Substring(slash + 1));
            }
            foreach (KeyValuePair<string, List<string>> pack in byPack)
            {
                string main = pack.Value.Contains("pack.yaml") ? "pack.yaml" : pack.Value.Contains("pack.json") ? "pack.json" : null;
                if (main == null)
                    continue;
                string prefix = ResourcePrefix + pack.Key + "/";
                string text = ReadResource(self, prefix + main);
                string id = PackId(text);
                if (id != null)
                    _builtInIds.Add(id);
                result.Add(new PackSource
                {
                    Origin = "builtin", BasePriority = 0, Name = "builtin:" + pack.Key + "/" + main, Text = text,
                    Format = DataFile.FormatOf(main), ReadInclude = include => ReadResource(self, prefix + include),
                });
                SourceLines.Add("built-in " + pack.Key + " (" + pack.Value.Count + " files)");
            }
            return result;
        }

        // 2026-11-11: a copy of a built-in pack under the same id in a folder (the default pack's example copy the installer put in
        // config, an older version's) is not loaded while the built-in rules are on: loaded as one's own pack (priority 200) it
        // overrode the newer built-in rules entry by entry, silently (the skin's measured colours never applied on the test copy).
        // One's own changes go in a pack with its own id (pack.yaml says so)
        private readonly HashSet<string> _builtInIds = new HashSet<string>(StringComparer.Ordinal);
        private static readonly System.Text.RegularExpressions.Regex PackIdLine =
            new System.Text.RegularExpressions.Regex(@"^pack:\s*$[\s\S]*?^\s+id:\s*([^\s#]+)", System.Text.RegularExpressions.RegexOptions.Multiline);

        private static string PackId(string text)
        {
            if (string.IsNullOrEmpty(text))
                return null;
            System.Text.RegularExpressions.Match m = PackIdLine.Match(text);
            return m.Success ? m.Groups[1].Value.Trim('"', '\'') : null;
        }

        private static string ReadResource(Assembly assembly, string name)
        {
            using (Stream s = assembly.GetManifestResourceStream(name))
            {
                if (s == null)
                    return null;
                using (var r = new StreamReader(s, Encoding.UTF8))
                    return r.ReadToEnd();
            }
        }

        private List<PackSource> FolderPacks()
        {
            var result = new List<PackSource>();
            try
            {
                Directory.CreateDirectory(UserFolder);
                AddFolder(result, UserFolder, 200, "folder");
                if (Directory.Exists(Paths.PluginPath))
                    foreach (string dir in Directory.GetDirectories(Paths.PluginPath, "kksrt-rules", SearchOption.AllDirectories))
                        AddFolder(result, dir, 100, "mod");
            }
            catch (Exception e)
            {
                _log.LogWarning("Materials: looking for rule packs failed: " + e.Message);
            }
            return result;
        }

        // a folder of packs: each subfolder with pack.yaml / pack.json, and each loose file with a pack: section. Names starting
        // with "_" are skipped (a pack set aside by renaming it, the inspector's _effective_rules.json export)
        private void AddFolder(List<PackSource> result, string folder, int priority, string origin)
        {
            var dirs = new List<string>(Directory.GetDirectories(folder));
            dirs.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string dir in dirs)
            {
                if (Path.GetFileName(dir).StartsWith("_", StringComparison.Ordinal))
                    continue;
                string main = null;
                foreach (string candidate in new[] { "pack.yaml", "pack.yml", "pack.json", "pack.jsonc" })
                    if (File.Exists(Path.Combine(dir, candidate)))
                    {
                        main = Path.Combine(dir, candidate);
                        break;
                    }
                if (main == null)
                    continue;
                if (_builtInIds.Count > 0)
                {
                    string id = null;
                    try
                    {
                        id = PackId(File.ReadAllText(main));
                    }
                    catch (Exception)
                    {
                    }
                    if (id != null && _builtInIds.Contains(id))
                    {
                        _log.LogWarning("Materials: " + main + " has the built-in pack's id " + id + ": a copy of it, not loaded (the built-in rules are " +
                                        "newer). To change the default rules, copy the folder and give the pack its own id.");
                        SourceLines.Add(origin + " " + main + " (skipped: the built-in pack's id)");
                        continue;
                    }
                }
                result.Add(new PackSource { Origin = origin, BasePriority = priority, Name = Path.GetFileName(dir) + "/" + Path.GetFileName(main), Path = main });
                SourceLines.Add(origin + " " + main);
            }
            var files = new List<string>(Directory.GetFiles(folder));
            files.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (string file in files)
                if (DataFile.IsDataFile(file) && !Path.GetFileName(file).StartsWith("_", StringComparison.Ordinal))
                {
                    result.Add(new PackSource { Origin = origin, BasePriority = priority, Name = Path.GetFileName(file), Path = file });
                    SourceLines.Add(origin + " " + file);
                }
        }

        // ---- resolving, cached

        internal Entry EntryFor(Material material, bool create)
        {
            int id = material.GetInstanceID();
            if (Entries.TryGetValue(id, out Entry e) && e.Material == material)
                return e;
            if (!create)
                return null;
            e = new Entry { Material = material };
            Entries[id] = e;
            return e;
        }

        /// <summary>The entry's resolved description, resolved again if anything it read changed.</summary>
        internal ResolvedMaterial Resolve(Entry e)
        {
            EnsureBuilt();
            if (e.Resolved != null && e.Fingerprint == CacheKey && StillValid(e))
            {
                Hits++;
                return e.Resolved;
            }
            if (e.Resolved != null)
                Revalidations++;
            MaterialFacts facts = UnityFacts.Build(e);
            e.Resolved = Resolver.Resolve(facts);
            facts.UnityObject = null; // only for the stages while resolving: the cached result holds no material
            ResolveMilliseconds += e.Resolved.ResolveMilliseconds;
            SlowestMilliseconds = Math.Max(SlowestMilliseconds, e.Resolved.ResolveMilliseconds);
            _recent[_recentCount++ % _recent.Length] = e.Resolved.ResolveMilliseconds;
            e.Fingerprint = CacheKey;
            e.At = Time.unscaledTime;
            Resolves++;
            return e.Resolved;
        }

        private static bool StillValid(Entry e)
        {
            Material m = e.Material;
            if (m == null)
                return false;
            foreach (KeyValuePair<string, double?> p in e.Resolved.PropertiesRead)
            {
                double? now = UnityFacts.ReadProperty(m, p.Key);
                if (now != p.Value)
                    return false;
            }
            foreach (KeyValuePair<string, string> t in e.Resolved.TexturesRead)
                if (UnityFacts.ReadTexture(m, t.Key) != t.Value)
                    return false;
            return e.Resolved.Facts.Text(MaterialFacts.Shader) == (m.shader != null ? m.shader.name : "");
        }

        internal void Forget(Material material) => Entries.Remove(material.GetInstanceID());

        internal void DropDead()
        {
            var dead = new List<int>();
            foreach (KeyValuePair<int, Entry> e in Entries)
                if (e.Value.Material == null)
                    dead.Add(e.Key);
            foreach (int id in dead)
                Entries.Remove(id);
        }
    }
}
