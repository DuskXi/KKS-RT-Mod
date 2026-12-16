// KKS RT Bridge SDK engine: rule packs read, ordered, merged and compiled into one rule set. Built once when the packs
// change (start, a reload, a plugin registering one); materials are then resolved against it and the results cached.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    /// <summary>Where a pack comes from: its main file (by path or as text) and how its includes are read.</summary>
    public sealed class PackSource
    {
        public string Origin;           // "builtin", "folder", "plugin:<guid>", "file"
        public int BasePriority;        // when the pack does not say (built-in 0, mods 100, the player's folder 200)
        public string Name;             // main file name, for messages
        public string Path;             // main file on disk (includes relative to it), or null
        public string Text;             // main file's text when not on disk
        public string Format;           // json | yaml (null: from the name)
        public Func<string, string> ReadInclude; // for packs not on disk (embedded): include name -> text, null if missing

        public override string ToString() => Origin + ":" + (Path ?? Name);
    }

    public sealed class ParamWrite
    {
        public string Param;
        public ParamValue Value;
        public int Layer;
        public SourceSpan Source;
    }

    public sealed class CompiledRule
    {
        public string Id, Label, Doc, PackId, GroupId;
        public SourceSpan Source = SourceSpan.None;
        public Condition When;
        public bool UsesNames;
        public readonly List<ParamWrite> Writes = new List<ParamWrite>();
        public readonly List<string> Tags = new List<string>();
        public RuleModel Model;
    }

    public sealed class CompiledGroup
    {
        public string Id, Label, Doc, PackId;
        public GroupApplies Applies = GroupApplies.Any;
        public GroupSelect Select = GroupSelect.First;
        public string[] Names = { MaterialFacts.Material, MaterialFacts.Texture, MaterialFacts.Renderer };
        public int Order = 100;
        public int Index; // definition order
        public readonly List<CompiledRule> Rules = new List<CompiledRule>();

        public bool AppliesTo(MaterialFacts facts)
        {
            if (Applies == GroupApplies.Any)
                return true;
            string kind = facts.Text(MaterialFacts.Kind);
            return Applies == GroupApplies.Map ? kind == "map" : Applies == GroupApplies.Character ? kind == "character" : kind == "item";
        }
    }

    public sealed class PackSummary
    {
        public string Id, Name, Version, Origin, Location, Format;
        public int Priority, Rules, Errors, Warnings;
        public bool Loaded;
        /// <summary>A hash of the pack's file names and texts (two copies of the same pack have the same one).</summary>
        public string Fingerprint = "";
        internal readonly StringBuilder Content = new StringBuilder();
        public readonly List<string> Files = new List<string>();
    }

    public sealed class RuleSet
    {
        public readonly List<CompiledGroup> Groups = new List<CompiledGroup>();
        public readonly Dictionary<string, ShaderEntryModel> Shaders = new Dictionary<string, ShaderEntryModel>(StringComparer.Ordinal);
        public readonly Dictionary<string, string> ShaderPacks = new Dictionary<string, string>(StringComparer.Ordinal);
        public readonly Dictionary<string, SubsurfaceProfileModel> Subsurface = new Dictionary<string, SubsurfaceProfileModel>(StringComparer.Ordinal);
        /// <summary>The skin's regions by bone (stage 2, the skin line), merged by name.</summary>
        public readonly Dictionary<string, SkinRegionModel> SkinRegions = new Dictionary<string, SkinRegionModel>(StringComparer.Ordinal);
        /// <summary>The superficial veins (stage 2, the skin line), merged by name.</summary>
        public readonly Dictionary<string, SkinVeinModel> SkinVeins = new Dictionary<string, SkinVeinModel>(StringComparer.Ordinal);
        /// <summary>The vein networks' patterns (stage 2, the skin line), merged by name.</summary>
        public readonly Dictionary<string, SkinVeinPatternModel> SkinVeinPatterns = new Dictionary<string, SkinVeinPatternModel>(StringComparer.Ordinal);
        /// <summary>Where the skin turns into mucosa, by the mesh's shape (stage 2, the skin line), merged by name.</summary>
        public readonly Dictionary<string, SkinMucosaModel> SkinMucosa = new Dictionary<string, SkinMucosaModel>(StringComparer.Ordinal);
        /// <summary>Liquid types (the liquid line), merged by name; the order they were first defined in is kept (LiquidOrder).</summary>
        public readonly Dictionary<string, LiquidModel> Liquids = new Dictionary<string, LiquidModel>(StringComparer.Ordinal);
        public readonly List<string> LiquidOrder = new List<string>();
        /// <summary>How surfaces take liquid (the liquid line), merged by name, first definition order in WettingOrder.</summary>
        public readonly Dictionary<string, WettingModel> Wetting = new Dictionary<string, WettingModel>(StringComparer.Ordinal);
        public readonly List<string> WettingOrder = new List<string>();
        /// <summary>Lights the packs add to maps (rules/1.1), merged by id.</summary>
        public readonly List<CompiledLight> Lights = new List<CompiledLight>();
        /// <summary>Shader global properties the packs set (rules/1.2), merged by id.</summary>
        public readonly List<CompiledShaderGlobal> ShaderGlobals = new List<CompiledShaderGlobal>();
        public readonly List<PackSummary> Packs = new List<PackSummary>();
        public readonly List<DataError> Problems = new List<DataError>();
        /// <summary>Things worth knowing that are not problems (a pack overriding another).</summary>
        public readonly List<string> Notes = new List<string>();
        /// <summary>A short fingerprint of the rule set (changes when anything in the packs changes).</summary>
        public string Fingerprint = "";
        public int RuleCount;

        /// <summary>The canonical form of every loaded file, merged per pack (for comparing packs written in different formats).</summary>
        public readonly Dictionary<string, List<DataNode>> PackData = new Dictionary<string, List<DataNode>>(StringComparer.Ordinal);

        public CompiledGroup Group(string id) => Groups.Find(g => g.Id == id);

        /// <summary>Shader entries are kept per use: the same shader can be an eye white's on one renderer and an iris's on another.</summary>
        public static string ShaderKey(ShaderUse use, string shader) => use.ToString().ToLowerInvariant() + "|" + shader;

        public ShaderEntryModel ShaderFor(ShaderUse use, string shader) =>
            shader != null && Shaders.TryGetValue(ShaderKey(use, shader), out ShaderEntryModel e) ? e : null;

        // ---- loading

        private sealed class LoadedPack
        {
            internal PackSummary Summary;
            internal PackInfoModel Info;
            internal readonly List<RuleFileModel> Files = new List<RuleFileModel>();
            internal int Sequence;
        }

        public static RuleSet Build(IEnumerable<PackSource> sources, string bridgeVersion)
        {
            var set = new RuleSet();
            var loaded = new List<LoadedPack>();
            int sequence = 0;
            var fingerprint = new StringBuilder();
            foreach (PackSource source in sources)
            {
                LoadedPack pack = Load(source, set, bridgeVersion, fingerprint);
                if (pack == null)
                    continue;
                pack.Sequence = sequence++;
                loaded.Add(pack);
            }
            // lower priority first; the same priority in the order found
            loaded.Sort((a, b) => a.Summary.Priority != b.Summary.Priority ? a.Summary.Priority.CompareTo(b.Summary.Priority) : a.Sequence.CompareTo(b.Sequence));
            var seenIds = new Dictionary<string, PackSummary>(StringComparer.Ordinal);
            foreach (LoadedPack pack in loaded)
            {
                if (seenIds.TryGetValue(pack.Summary.Id, out PackSummary earlier))
                    set.Notes.Add("pack '" + pack.Summary.Id + "' from " + pack.Summary.Location + " (" + pack.Summary.Origin + ") overrides the one from " +
                                  earlier.Location + " (" + earlier.Origin + ") rule by rule" + (pack.Summary.Fingerprint == earlier.Fingerprint ? "; their files are identical" : ""));
                seenIds[pack.Summary.Id] = pack.Summary;
                set.Merge(pack);
            }
            int index = 0;
            foreach (CompiledGroup g in set.Groups)
            {
                g.Index = index++;
                set.RuleCount += g.Rules.Count;
            }
            set.Fingerprint = Hash(fingerprint.ToString());
            return set;
        }

        private static string Hash(string s)
        {
            ulong h = 14695981039346656037UL;
            foreach (char c in s)
            {
                h ^= c;
                h *= 1099511628211UL;
            }
            return h.ToString("x16").Substring(0, 10);
        }

        private static LoadedPack Load(PackSource source, RuleSet set, string bridgeVersion, StringBuilder fingerprint)
        {
            var summary = new PackSummary { Origin = source.Origin, Location = source.Path ?? source.Name, Priority = source.BasePriority, Id = source.Name };
            set.Packs.Add(summary);
            var errors = new List<DataError>();
            var pack = new LoadedPack { Summary = summary };
            RuleFileModel main = ReadFile(source, null, errors, fingerprint, set, summary);
            if (main == null)
            {
                Report(set, summary, errors);
                return null;
            }
            pack.Info = main.Pack;
            if (main.Pack == null)
            {
                errors.Add(new DataError(main.Source, "pack", "the pack's main file needs a pack: section (id, name, version)"));
                Report(set, summary, errors);
                return null;
            }
            summary.Id = main.Pack.Id ?? summary.Id;
            summary.Name = main.Pack.Name ?? summary.Id;
            summary.Version = main.Pack.Version ?? "";
            if (main.Pack.Priority.HasValue)
                summary.Priority = main.Pack.Priority.Value;
            if (main.Pack.Naming != null && Params.FindDialect(main.Pack.Naming) == null)
                errors.Add(new DataError(main.Pack.Source, "pack.naming", "naming '" + main.Pack.Naming + "' is not known to this bridge (it knows gltf); names are read as glTF", true));
            if (main.Pack.Requires != null && main.Pack.Requires.TryGetValue("bridge", out string needed) && bridgeVersion != null && !VersionSatisfies(bridgeVersion, needed))
            {
                errors.Add(new DataError(main.Pack.Source, "pack.requires.bridge", "needs KKS RT Bridge " + needed + " (this is " + bridgeVersion + "); the pack is not loaded"));
                Report(set, summary, errors);
                return null;
            }
            pack.Files.Add(main);
            if (main.Include != null)
                foreach (string include in main.Include)
                {
                    RuleFileModel file = ReadFile(source, include, errors, fingerprint, set, summary);
                    if (file == null)
                        continue;
                    if (file.Pack != null)
                        errors.Add(new DataError(file.Pack.Source, "pack", "an included file's pack: section is ignored (the main file names the pack)", true));
                    if (file.Include != null && file.Include.Count > 0)
                        errors.Add(new DataError(file.Source, "include", "included files cannot include further files", true));
                    pack.Files.Add(file);
                }
            summary.Loaded = true;
            summary.Fingerprint = Hash(summary.Content.ToString());
            Report(set, summary, errors);
            return pack;
        }

        private static void Report(RuleSet set, PackSummary summary, List<DataError> errors)
        {
            foreach (DataError e in errors)
            {
                if (e.IsWarning)
                    summary.Warnings++;
                else
                    summary.Errors++;
                set.Problems.Add(e);
            }
        }

        private static RuleFileModel ReadFile(PackSource source, string include, List<DataError> errors, StringBuilder fingerprint, RuleSet set, PackSummary summary)
        {
            string name = include ?? source.Name ?? System.IO.Path.GetFileName(source.Path);
            string path = null, text;
            try
            {
                if (include == null)
                {
                    path = source.Path;
                    text = source.Text ?? File.ReadAllText(source.Path);
                }
                else if (source.Path != null)
                {
                    if (include.Contains("..") || System.IO.Path.IsPathRooted(include))
                    {
                        errors.Add(new DataError(null, "include", "'" + include + "': includes must be inside the pack's folder"));
                        return null;
                    }
                    path = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(source.Path) ?? "", include);
                    text = File.ReadAllText(path);
                }
                else
                {
                    text = source.ReadInclude?.Invoke(include);
                    if (text == null)
                    {
                        errors.Add(new DataError(null, "include", "'" + include + "' is not part of " + source.Name));
                        return null;
                    }
                }
            }
            catch (Exception e)
            {
                errors.Add(new DataError(new SourceSpan(path ?? name, 0, 0), "", "could not read the file: " + e.Message));
                return null;
            }
            summary.Files.Add(path ?? name);
            fingerprint.Append(name).Append('\u0001').Append(text).Append('\u0002');
            summary.Content.Append(include ?? "main").Append('\u0001').Append(text.Replace("\r\n", "\n")).Append('\u0002');
            string format = include == null && source.Format != null ? source.Format : DataFile.FormatOf(path ?? name);
            if (summary.Format == null)
                summary.Format = format;
            DataNode root;
            try
            {
                root = DataFile.Parse(text, path ?? name, format);
            }
            catch (DataException e)
            {
                errors.Add(new DataError(e.Where, "", e.Problem));
                return null;
            }
            RuleFileModel model = Model.Bind<RuleFileModel>(root, errors);
            if (model.Format != null)
            {
                string version = model.Format.Substring("rules/".Length);
                int dot = version.IndexOf('.');
                int major = int.Parse(dot >= 0 ? version.Substring(0, dot) : version);
                if (major != 1)
                {
                    errors.Add(new DataError(root.Source, "kksrt", "this file is rules/" + version + "; this bridge reads rules/1. " +
                                                                 (major > 1 ? "A newer KKS RT Bridge is needed." : "")));
                    return null;
                }
            }
            else
                return null;
            string key = summary.Origin + "|" + summary.Location;
            if (!set.PackData.TryGetValue(key, out List<DataNode> data))
                set.PackData[key] = data = new List<DataNode>();
            data.Add(root);
            return model;
        }

        /// <summary>"&gt;=0.11.0", "&gt;0.10", "0.11.2" (exactly), "*" any.</summary>
        public static bool VersionSatisfies(string actual, string needed)
        {
            needed = (needed ?? "").Trim();
            if (needed.Length == 0 || needed == "*")
                return true;
            string op = needed.StartsWith(">=", StringComparison.Ordinal) ? ">=" : needed.StartsWith(">", StringComparison.Ordinal) ? ">" :
                        needed.StartsWith("<=", StringComparison.Ordinal) ? "<=" : needed.StartsWith("<", StringComparison.Ordinal) ? "<" : "==";
            string v = needed.Substring(op == "==" ? 0 : op.Length).Trim();
            int c = CompareVersions(actual, v);
            switch (op)
            {
                case ">=": return c >= 0;
                case ">": return c > 0;
                case "<=": return c <= 0;
                case "<": return c < 0;
                default: return c == 0;
            }
        }

        public static int CompareVersions(string a, string b)
        {
            string[] x = (a ?? "0").Split('.', '-', '+'), y = (b ?? "0").Split('.', '-', '+');
            for (int i = 0; i < 3; i++)
            {
                int xi = i < x.Length && int.TryParse(x[i], out int p) ? p : 0;
                int yi = i < y.Length && int.TryParse(y[i], out int q) ? q : 0;
                if (xi != yi)
                    return xi.CompareTo(yi);
            }
            return 0;
        }

        // ---- merging

        // rules/1.2: the scope of the pack being merged (pack.scope), taken by every rule it compiles (null: none)
        private Condition _scope;

        private void Merge(LoadedPack pack)
        {
            string packId = pack.Summary.Id;
            Dialect dialect = Params.FindDialect(pack.Info?.Naming ?? "gltf") ?? Params.FindDialect("gltf");
            _scope = null;
            if (pack.Info?.Scope != null)
            {
                int before = Problems.Count;
                _scope = Conditions.Compile(pack.Info.Scope, Problems, "pack.scope");
                Count(pack.Summary, before);
                if (_scope == null)
                    return; // a scope that does not compile: none of the pack (unscoped it would reach every material)
                MergeScoped(pack, packId, dialect);
                _scope = null;
                return;
            }
            foreach (RuleFileModel file in pack.Files)
            {
                if (file.Groups != null)
                    foreach (GroupModel gm in file.Groups)
                        MergeGroup(gm, packId, dialect, pack.Summary);
                if (file.Shaders != null)
                    foreach (ShaderEntryModel s in file.Shaders)
                    {
                        if (s.Shader == null)
                            continue;
                        string key = ShaderKey(s.Use ?? ShaderUse.Character, s.Shader);
                        if (s.Disabled)
                        {
                            Shaders.Remove(key);
                            ShaderPacks.Remove(key);
                        }
                        else
                        {
                            Shaders[key] = s;
                            ShaderPacks[key] = packId;
                        }
                    }
                if (file.Lights != null)
                    foreach (LightModel lm in file.Lights)
                    {
                        if (lm.Id == null)
                            continue;
                        int at = Lights.FindIndex(l => l.Id == lm.Id);
                        if (lm.Disabled)
                        {
                            if (at >= 0)
                                Lights.RemoveAt(at);
                            continue;
                        }
                        int before = Problems.Count;
                        CompiledLight light = RuleLights.Compile(lm, packId, Problems);
                        Count(pack.Summary, before);
                        if (light == null)
                            continue;
                        if (at >= 0)
                            Lights[at] = light;
                        else
                            Lights.Add(light);
                    }
                if (file.ShaderGlobals != null)
                    foreach (ShaderGlobalModel gm in file.ShaderGlobals)
                    {
                        if (gm.Id == null)
                            continue;
                        int at = ShaderGlobals.FindIndex(g => g.Id == gm.Id);
                        if (gm.Disabled)
                        {
                            if (at >= 0)
                                ShaderGlobals.RemoveAt(at);
                            continue;
                        }
                        int before = Problems.Count;
                        CompiledShaderGlobal global = RuleShaderGlobals.Compile(gm, packId, Problems);
                        Count(pack.Summary, before);
                        if (global == null)
                            continue;
                        if (at >= 0)
                            ShaderGlobals[at] = global;
                        else
                            ShaderGlobals.Add(global);
                    }
                if (file.Profiles?.Subsurface != null)
                    foreach (KeyValuePair<string, SubsurfaceProfileModel> p in file.Profiles.Subsurface)
                    {
                        p.Value.Name = p.Key;
                        Subsurface[p.Key] = p.Value;
                    }
                // the skin's regions (stage 2, the skin line): a later pack's region of the same name replaces the earlier
                if (file.Profiles?.SkinRegions != null)
                    foreach (KeyValuePair<string, SkinRegionModel> p in file.Profiles.SkinRegions)
                    {
                        p.Value.Name = p.Key;
                        SkinRegions[p.Key] = p.Value;
                    }
                if (file.Profiles?.SkinVeins != null)
                    foreach (KeyValuePair<string, SkinVeinModel> p in file.Profiles.SkinVeins)
                    {
                        p.Value.Name = p.Key;
                        SkinVeins[p.Key] = p.Value;
                    }
                if (file.Profiles?.SkinVeinPatterns != null)
                    foreach (KeyValuePair<string, SkinVeinPatternModel> p in file.Profiles.SkinVeinPatterns)
                    {
                        p.Value.Name = p.Key;
                        SkinVeinPatterns[p.Key] = p.Value;
                    }
                if (file.Profiles?.SkinMucosa != null)
                    foreach (KeyValuePair<string, SkinMucosaModel> p in file.Profiles.SkinMucosa)
                    {
                        p.Value.Name = p.Key;
                        SkinMucosa[p.Key] = p.Value;
                    }
                // the liquid line: a later pack's liquid / wetting of the same name replaces the earlier (its index stays)
                if (file.Profiles?.Liquids != null)
                    foreach (KeyValuePair<string, LiquidModel> p in file.Profiles.Liquids)
                    {
                        p.Value.Name = p.Key;
                        if (!Liquids.ContainsKey(p.Key))
                            LiquidOrder.Add(p.Key);
                        Liquids[p.Key] = p.Value;
                    }
                if (file.Profiles?.Wetting != null)
                    foreach (KeyValuePair<string, WettingModel> p in file.Profiles.Wetting)
                    {
                        p.Value.Name = p.Key;
                        if (!Wetting.ContainsKey(p.Key))
                            WettingOrder.Add(p.Key);
                        Wetting[p.Key] = p.Value;
                    }
            }
        }

        private void MergeGroup(GroupModel gm, string packId, Dialect dialect, PackSummary summary)
        {
            CompiledGroup group = Group(gm.Id);
            bool fresh = group == null;
            if (fresh)
            {
                group = new CompiledGroup { Id = gm.Id, PackId = packId };
                Groups.Add(group);
            }
            if (gm.Label != null) group.Label = gm.Label;
            if (gm.Doc != null) group.Doc = gm.Doc;
            if (gm.Applies.HasValue) group.Applies = gm.Applies.Value;
            if (gm.Select.HasValue) group.Select = gm.Select.Value;
            if (gm.Order.HasValue) group.Order = gm.Order.Value;
            if (gm.Names != null && gm.Names.Count > 0)
            {
                var names = new List<string>();
                foreach (string n in gm.Names)
                {
                    if (n == MaterialFacts.Material || n == MaterialFacts.Texture || n == MaterialFacts.Renderer || n == MaterialFacts.Map)
                        names.Add(n);
                    else
                        Problems.Add(new DataError(gm.Source, gm.Id + ".names", "'" + n + "' is not a name source (material, texture, renderer, map)"));
                }
                group.Names = names.ToArray();
            }
            if (gm.Rules == null)
                return;
            // this pack's new rules go before the earlier packs' rules (later packs win), in their own order; a rule with an
            // earlier pack's id replaces it where it stands
            foreach (RuleModel rm in gm.Rules)
            {
                if (rm.Id == null)
                    continue;
                int existing = group.Rules.FindIndex(r => r.Id == rm.Id);
                if (rm.Disabled)
                {
                    if (existing >= 0)
                        group.Rules.RemoveAt(existing);
                    continue;
                }
                int before = Problems.Count;
                CompiledRule rule = Compile(rm, group, packId, dialect);
                Count(summary, before);
                if (rule == null)
                    continue;
                summary.Rules++;
                if (existing >= 0 && rm.Before == null && rm.After == null)
                {
                    group.Rules[existing] = rule;
                    continue;
                }
                if (existing >= 0)
                    group.Rules.RemoveAt(existing);
                string anchor = rm.Before ?? rm.After;
                if (anchor != null)
                {
                    int at = group.Rules.FindIndex(r => r.Id == anchor);
                    if (at < 0)
                    {
                        Problems.Add(new DataError(rm.Source, gm.Id + "." + rm.Id, "'" + anchor + "' (before / after) is not a rule of this group; put first", true));
                        summary.Warnings++;
                        at = 0;
                    }
                    else if (rm.After != null)
                        at++;
                    group.Rules.Insert(at, rule);
                    continue;
                }
                // the start of the earlier packs' block (all of it this pack's so far: at the end)
                int insertAt = group.Rules.FindIndex(r => r.PackId != packId);
                group.Rules.Insert(insertAt < 0 ? group.Rules.Count : insertAt, rule);
            }
        }

        // a scoped pack (rules/1.2, pack.scope: a card's own pack): its rules only, each taking the scope; the rest of it is about
        // every material or the scene, which one card's pack must not change
        private void MergeScoped(LoadedPack pack, string packId, Dialect dialect)
        {
            foreach (RuleFileModel file in pack.Files)
            {
                if (file.Groups != null)
                    foreach (GroupModel gm in file.Groups)
                        MergeGroup(gm, packId, dialect, pack.Summary);
                string ignored = (file.Shaders != null ? " shaders" : "") + (file.Lights != null ? " lights" : "") +
                                 (file.ShaderGlobals != null ? " shaderGlobals" : "") + (file.Profiles != null ? " profiles" : "");
                if (ignored.Length > 0)
                {
                    Problems.Add(new DataError(pack.Info.Source, "pack.scope", "a scoped pack's" + ignored + " are not used (they are not one material's)", true));
                    pack.Summary.Warnings++;
                }
            }
        }

        // problems found while compiling a pack's rules count on that pack (validate and the log show them per pack)
        private void Count(PackSummary summary, int from)
        {
            for (int i = from; i < Problems.Count; i++)
            {
                if (Problems[i].IsWarning)
                    summary.Warnings++;
                else
                    summary.Errors++;
            }
        }

        private CompiledRule Compile(RuleModel rm, CompiledGroup group, string packId, Dialect dialect)
        {
            var errors = new List<DataError>();
            string path = group.Id + "." + rm.Id;
            var rule = new CompiledRule
            {
                Id = rm.Id, Label = rm.Label ?? rm.Id, Doc = rm.Doc, PackId = packId, GroupId = group.Id, Source = rm.Source, Model = rm,
            };
            if (rm.Tags != null)
                rule.Tags.AddRange(rm.Tags);
            rule.When = Conditions.Compile(rm.When, errors, path + ".when");
            if (_scope != null && rule.When != null)
            {
                var scoped = new AllCondition();
                scoped.Parts.Add(_scope);
                scoped.Parts.Add(rule.When);
                rule.When = scoped;
            }
            CompileWrites(rm.Set, Layer.Set, rule, dialect, errors, path + ".set");
            CompileWrites(rm.Default, Layer.Default, rule, dialect, errors, path + ".default");
            CompileWrites(rm.Force, Layer.Force, rule, dialect, errors, path + ".force");
            Problems.AddRange(errors);
            if (rule.When == null)
                return null;
            rule.UsesNames = rule.When.UsesNames;
            return rule;
        }

        private static void CompileWrites(DataNode map, int layer, CompiledRule rule, Dialect dialect, List<DataError> errors, string path)
        {
            if (map == null || map.IsNull)
                return;
            if (map.Kind != DataKind.Map)
            {
                errors.Add(new DataError(map.Source, path, "a map of parameter: value was expected"));
                return;
            }
            foreach (KeyValuePair<string, DataNode> e in map.Entries)
            {
                string name = e.Key;
                Func<double, double> convert = null;
                ParamInfo info = Params.Find(name);
                if (info == null && dialect != null && dialect.TryTranslate(name, out string canonical, out convert))
                    info = Params.Find(name = canonical);
                if (info == null)
                {
                    string hint = Model.Closest(e.Key, ParamNames());
                    errors.Add(new DataError(map.KeySource(e.Key), path + "." + e.Key,
                        "unknown parameter" + (hint != null ? " (did you mean '" + hint + "'?)" : "") +
                        (e.Key.IndexOf('.') > 0 ? " (from a plugin that is not installed?)" : "") + "; skipped", true));
                    continue;
                }
                ParamValue value = ParamValues.Parse(info, e.Value, convert, errors, path + "." + e.Key);
                if (value != null)
                    rule.Writes.Add(new ParamWrite { Param = name, Value = value, Layer = layer, Source = e.Value.Source });
            }
        }

        private static IEnumerable<string> ParamNames()
        {
            foreach (ParamInfo p in Params.All)
                yield return p.Name;
        }

        // ---- export

        /// <summary>The merged, effective rules as one canonical pack (what the bridge actually uses), for checking and diffing.</summary>
        public DataNode Effective()
        {
            DataNode root = DataNode.NewMap();
            root.Put("kksrt", DataNode.String(MaterialSystem.RulesFormat));
            DataNode packs = DataNode.NewList();
            foreach (PackSummary p in Packs)
            {
                DataNode pn = DataNode.NewMap();
                pn.Put("id", DataNode.String(p.Id ?? ""));
                pn.Put("version", DataNode.String(p.Version ?? ""));
                pn.Put("priority", DataNode.Number(p.Priority));
                pn.Put("origin", DataNode.String(p.Origin ?? ""));
                pn.Put("loaded", DataNode.Bool(p.Loaded));
                packs.Add(pn);
            }
            root.Put("x-packs", packs);
            DataNode groups = DataNode.NewList();
            foreach (CompiledGroup g in Groups)
            {
                DataNode gn = DataNode.NewMap();
                gn.Put("id", DataNode.String(g.Id));
                gn.Put("applies", DataNode.String(g.Applies.ToString().ToLowerInvariant()));
                gn.Put("select", DataNode.String(g.Select.ToString().ToLowerInvariant()));
                DataNode names = DataNode.NewList();
                foreach (string n in g.Names)
                    names.Add(DataNode.String(n));
                gn.Put("names", names);
                gn.Put("order", DataNode.Number(g.Order));
                DataNode rules = DataNode.NewList();
                foreach (CompiledRule r in g.Rules)
                {
                    DataNode rn = DataNode.NewMap();
                    rn.Put("id", DataNode.String(r.Id));
                    rn.Put("label", DataNode.String(r.Label ?? r.Id));
                    rn.Put("x-pack", DataNode.String(r.PackId ?? ""));
                    rn.Put("x-when", DataNode.String(r.When.Describe()));
                    foreach (int layer in new[] { Layer.Default, Layer.Set, Layer.Force })
                    {
                        DataNode writes = DataNode.NewMap();
                        foreach (ParamWrite w in r.Writes)
                            if (w.Layer == layer)
                                writes.Put(w.Param, w.Value.ToData());
                        if (writes.Count > 0)
                            rn.Put(layer == Layer.Default ? "default" : layer == Layer.Set ? "set" : "force", writes);
                    }
                    if (r.Tags.Count > 0)
                    {
                        DataNode tags = DataNode.NewList();
                        foreach (string t in r.Tags)
                            tags.Add(DataNode.String(t));
                        rn.Put("tags", tags);
                    }
                    rules.Add(rn);
                }
                gn.Put("rules", rules);
                groups.Add(gn);
            }
            root.Put("groups", groups);
            DataNode shaders = DataNode.NewList();
            foreach (KeyValuePair<string, ShaderEntryModel> s in Shaders)
            {
                DataNode sn = DataNode.NewMap();
                sn.Put("shader", DataNode.String(s.Value.Shader));
                sn.Put("to", DataNode.String(s.Value.To));
                sn.Put("use", DataNode.String((s.Value.Use ?? ShaderUse.Character).ToString().ToLowerInvariant()));
                if (s.Value.Family != null)
                    sn.Put("family", DataNode.String(s.Value.Family));
                shaders.Add(sn);
            }
            root.Put("shaders", shaders);
            if (Lights.Count > 0)
            {
                DataNode lights = DataNode.NewList();
                foreach (CompiledLight l in Lights)
                {
                    DataNode ln = DataNode.NewMap();
                    ln.Put("id", DataNode.String(l.Id));
                    ln.Put("label", DataNode.String(l.Label));
                    ln.Put("x-pack", DataNode.String(l.PackId ?? ""));
                    ln.Put("x-when", DataNode.String(l.When.Describe()));
                    ln.Put("x-light", DataNode.String(l.Describe()));
                    lights.Add(ln);
                }
                root.Put("lights", lights);
            }
            if (ShaderGlobals.Count > 0)
            {
                DataNode globals = DataNode.NewList();
                foreach (CompiledShaderGlobal g in ShaderGlobals)
                {
                    DataNode gn = DataNode.NewMap();
                    gn.Put("id", DataNode.String(g.Id));
                    gn.Put("label", DataNode.String(g.Label));
                    gn.Put("x-pack", DataNode.String(g.PackId ?? ""));
                    gn.Put("x-when", DataNode.String(g.When.Describe()));
                    gn.Put("x-set", DataNode.String(g.Describe()));
                    globals.Add(gn);
                }
                root.Put("shaderGlobals", globals);
            }
            // the liquid line: liquid types and wetting profiles as merged (in index order: the order first defined)
            if (Liquids.Count > 0 || Wetting.Count > 0)
            {
                DataNode profiles = DataNode.NewMap();
                if (Liquids.Count > 0)
                {
                    DataNode liquids = DataNode.NewMap();
                    foreach (string name in LiquidOrder)
                        if (Liquids.TryGetValue(name, out LiquidModel m))
                            liquids.Put(name, m.Raw ?? DataNode.NewMap());
                    profiles.Put("liquids", liquids);
                }
                if (Wetting.Count > 0)
                {
                    DataNode wetting = DataNode.NewMap();
                    foreach (string name in WettingOrder)
                        if (Wetting.TryGetValue(name, out WettingModel w))
                            wetting.Put(name, w.Raw ?? DataNode.NewMap());
                    profiles.Put("wetting", wetting);
                }
                root.Put("profiles", profiles);
            }
            return root;
        }
    }
}
