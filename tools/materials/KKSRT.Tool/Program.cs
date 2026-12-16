// KKSRT.Tool: the material system outside the game.
//
//   KKSRT.Tool validate <pack folder or file> ...     check rule packs as the game would (exit 1 on errors)
//   KKSRT.Tool resolve <pack> ... key=value ...       what the rules give for a material (kind=map material=tatami_00 ...)
//   KKSRT.Tool effective <pack> ... [-o out.json]     the merged rule set the game would use
//   KKSRT.Tool to-json <pack folder> <out.json>       one single-file JSON pack with the same rules (for plugins)
//   KKSRT.Tool schema <out.json>                      JSON Schema of rule files (editors' completion and checking)
//   KKSRT.Tool params [-md out.md] [-h out.h]         the parameter table (Markdown for the docs, C header for the SDK)
//   KKSRT.Tool parity <rules folder> <dumps folder> --against <git ref | folder> [-o changes.txt]
//                                                     what a change of the rules changes: the same ~120000 cases (map
//                                                     names from the dumps, character classes and surfaces, atlases,
//                                                     shader families) resolved with the other rules and with these,
//                                                     every case whose result differs listed (exit 1 if any). The
//                                                     everyday check: --against master before merging a branch.
//   KKSRT.Tool parity <rules folder> <dumps folder>   the default rules against the hard-coded tables of 0.10.29 (the
//                                                     migration's proof; deliberate changes since 0.10.35 show as
//                                                     differences)
//
// It compiles managed\Materials\LegacyMaterialTables.cs, BuiltinStages.cs and MaterialHooks.Core.cs: the same code the
// game runs for these checks.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using KKSRTBridge;
using KKSRTBridge.Legacy;

namespace KKSRT.Tool
{
    internal static class Program
    {
        private static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
            if (args.Length == 0)
            {
                Console.WriteLine("KKSRT.Tool validate | resolve | effective | to-json | schema | params | parity  (see Program.cs)");
                return 2;
            }
            try
            {
                switch (args[0])
                {
                    case "validate": return Validate(args.Skip(1).ToList());
                    case "resolve": return ResolveCommand(args.Skip(1).ToList());
                    case "effective": return Effective(args.Skip(1).ToList());
                    case "to-json": return ToJson(args[1], args[2]);
                    case "schema": return Schema(args[1]);
                    case "params": return ParamsCommand(args.Skip(1).ToList());
                    case "parity":
                    {
                        var rest = args.Skip(1).ToList();
                        int against = rest.IndexOf("--against"), o = rest.IndexOf("-o");
                        string other = against >= 0 ? rest[against + 1] : null, output = o >= 0 ? rest[o + 1] : null;
                        rest = rest.Where((a, i) => !(against >= 0 && (i == against || i == against + 1)) && !(o >= 0 && (i == o || i == o + 1))).ToList();
                        return other != null ? ParityAgainst(rest[0], rest.Count > 1 ? rest[1] : null, other, output) : Parity(rest[0], rest.Count > 1 ? rest[1] : null);
                    }
                    case "bench": return Bench(args[1], args[2]);
                    default:
                        Console.WriteLine("unknown command " + args[0]);
                        return 2;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine("failed: " + e);
                return 3;
            }
        }

        // ---- packs from paths

        internal static List<PackSource> Sources(IEnumerable<string> paths)
        {
            var list = new List<PackSource>();
            foreach (string path in paths)
            {
                if (Directory.Exists(path))
                {
                    string main = new[] { "pack.yaml", "pack.yml", "pack.json", "pack.jsonc" }.Select(n => Path.Combine(path, n)).FirstOrDefault(File.Exists);
                    if (main != null)
                        list.Add(new PackSource { Origin = "folder", BasePriority = 200, Name = Path.GetFileName(path), Path = main });
                    else
                    {
                        foreach (string dir in Directory.GetDirectories(path).Where(d => !Path.GetFileName(d).StartsWith("_")).OrderBy(d => d, StringComparer.OrdinalIgnoreCase))
                            list.AddRange(Sources(new[] { dir }).Where(s => s.Path != null && Path.GetFileName(Path.GetDirectoryName(s.Path)) == Path.GetFileName(dir)));
                        foreach (string file in Directory.GetFiles(path).Where(f => DataFile.IsDataFile(f) && !Path.GetFileName(f).StartsWith("_")).OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                            list.Add(new PackSource { Origin = "folder", BasePriority = 200, Name = Path.GetFileName(file), Path = file });
                    }
                }
                else if (File.Exists(path))
                    list.Add(new PackSource { Origin = "file", BasePriority = 200, Name = Path.GetFileName(path), Path = path });
                else
                    throw new FileNotFoundException(path);
            }
            return list;
        }

        internal static Resolver MakeResolver(RuleSet rules) => new Resolver(rules, BuiltinStages.All());

        private static int Report(RuleSet rules)
        {
            foreach (PackSummary p in rules.Packs)
                Console.WriteLine((p.Loaded ? "loaded  " : "FAILED  ") + p.Id + " " + p.Version + "  [" + p.Origin + ", priority " + p.Priority + ", " + p.Rules + " rules, " +
                                  p.Files.Count + " files, " + p.Errors + " errors, " + p.Warnings + " warnings]  " + p.Location);
            foreach (string n in rules.Notes)
                Console.WriteLine("note: " + n);
            foreach (DataError e in rules.Problems)
                Console.WriteLine(e);
            Console.WriteLine(rules.Groups.Count + " groups, " + rules.RuleCount + " rules, " + rules.Shaders.Count + " shader entries, " + rules.Lights.Count + " lights, " + rules.ShaderGlobals.Count + " shader globals, " + rules.Subsurface.Count +
                              " subsurface profiles; fingerprint " + rules.Fingerprint);
            return rules.Problems.Any(e => !e.IsWarning) || rules.Packs.Any(p => !p.Loaded) ? 1 : 0;
        }

        private static int Validate(List<string> paths)
        {
            RuleSet rules = RuleSet.Build(Sources(paths), null);
            return Report(rules);
        }

        private static int Effective(List<string> args)
        {
            int o = args.IndexOf("-o");
            string output = o >= 0 ? args[o + 1] : null;
            if (o >= 0)
                args.RemoveRange(o, 2);
            RuleSet rules = RuleSet.Build(Sources(args), null);
            string json = rules.Effective().ToJson();
            if (output != null)
                File.WriteAllText(output, json + "\n", new UTF8Encoding(false));
            else
                Console.WriteLine(json);
            return 0;
        }

        private static int ResolveCommand(List<string> args)
        {
            // the packs first (one or more), then key=value facts
            List<string> packs = args.TakeWhile(a => a.IndexOf('=') < 0).ToList();
            RuleSet rules = RuleSet.Build(Sources(packs), null);
            if (Report(rules) != 0)
                return 1;
            var facts = new MaterialFacts();
            var props = new Dictionary<string, double>();
            foreach (string kv in args.Skip(packs.Count))
            {
                int eq = kv.IndexOf('=');
                string k = kv.Substring(0, eq), v = kv.Substring(eq + 1);
                if (k.StartsWith("prop:", StringComparison.Ordinal))
                    props[k.Substring(5)] = double.Parse(v, CultureInfo.InvariantCulture);
                else if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double n) && k != MaterialFacts.Material && k != MaterialFacts.Texture && k != MaterialFacts.Renderer)
                    facts.Set(k, n);
                else
                    facts.Set(k, v);
            }
            facts.PropertyReader = name => props.TryGetValue(name, out double v) ? v : (double?)null;
            ResolvedMaterial r = MakeResolver(rules).Resolve(facts);
            Console.WriteLine();
            Console.Write(r.Describe());
            return 0;
        }

        private static int ToJson(string folder, string output)
        {
            List<PackSource> sources = Sources(new[] { folder });
            RuleSet rules = RuleSet.Build(sources, null);
            if (Report(rules) != 0)
                return 1;
            // the pack's files merged into one: its pack section, then every file's groups, shaders and profiles, in order
            List<DataNode> files = rules.PackData.Values.First();
            DataNode merged = DataNode.NewMap();
            merged.Put("kksrt", DataNode.String(MaterialSystem.RulesFormat));
            DataNode groups = DataNode.NewList(), shaders = DataNode.NewList(), profiles = DataNode.NewMap();
            foreach (DataNode file in files)
            {
                if (file["pack"] != null)
                    merged.Put("pack", file["pack"]);
                if (file["groups"] != null)
                    foreach (DataNode g in file["groups"].Items)
                        groups.Add(g);
                if (file["shaders"] != null)
                    foreach (DataNode s in file["shaders"].Items)
                        shaders.Add(s);
                // every kind of profile (subsurface, the skin's, the liquid line's liquids and wetting), merged by name in order
                DataNode fileProfiles = file["profiles"];
                if (fileProfiles != null)
                    foreach (KeyValuePair<string, DataNode> kind in fileProfiles.Entries)
                    {
                        DataNode into = profiles[kind.Key];
                        if (into == null)
                        {
                            into = DataNode.NewMap();
                            profiles.Put(kind.Key, into);
                        }
                        foreach (KeyValuePair<string, DataNode> e in kind.Value.Entries)
                            into.Put(e.Key, e.Value);
                    }
            }
            if (shaders.Count > 0)
                merged.Put("shaders", shaders);
            merged.Put("groups", groups);
            if (profiles.Count > 0)
                merged.Put("profiles", profiles);
            File.WriteAllText(output, "// Generated by KKSRT.Tool to-json from " + folder.Replace('\\', '/') + ": the same rules in one JSON file.\n" + merged.ToJson() + "\n",
                              new UTF8Encoding(false));
            Console.WriteLine("wrote " + output);
            return 0;
        }

        private static int Schema(string output)
        {
            DataNode schema = RuleSchemas.Build();
            File.WriteAllText(output, schema.ToJson() + "\n", new UTF8Encoding(false));
            Console.WriteLine("wrote " + output);
            return 0;
        }

        private static int ParamsCommand(List<string> args)
        {
            int md = args.IndexOf("-md"), h = args.IndexOf("-h");
            if (md >= 0)
            {
                var sb = new StringBuilder();
                sb.Append("| 参数 | 类型 | 范围 | 单位 | 来源（glTF） | 状态 | 说明 |\n|---|---|---|---|---|---|---|\n");
                foreach (ParamInfo p in Params.All)
                    sb.Append("| `").Append(p.Name).Append("` | ").Append(p.Type).Append(" | ")
                      .Append(p.Type == ParamType.Enum ? string.Join(" / ", p.EnumValues) : p.Type == ParamType.Number || p.Type == ParamType.Color3 || p.Type == ParamType.Color4
                          ? Num(p.Min) + " … " + Num(p.Max) : "").Append(" | ").Append(p.Unit).Append(" | ").Append(p.Origin)
                      .Append(p.GltfName.Length > 0 ? " `" + p.GltfName + "`" : "").Append(" | ").Append(p.Status == ParamStatus.Active ? "生效" : "预留")
                      .Append(" | ").Append(p.DocZh).Append(" |\n");
                File.WriteAllText(args[md + 1], sb.ToString(), new UTF8Encoding(false));
                Console.WriteLine("wrote " + args[md + 1]);
            }
            if (h >= 0)
            {
                var sb = new StringBuilder();
                sb.Append("/* Generated by KKSRT.Tool params -h from KKSRT.Sdk (Params.cs). Do not edit: the names are the specification\n" +
                          "   kksrt.material/1; a name never changes meaning, new ones are only added. */\n");
                sb.Append("#ifndef KKSRT_PARAMS_H\n#define KKSRT_PARAMS_H\n\n");
                foreach (ParamInfo p in Params.All)
                    sb.Append("#define KKSRT_P_").Append(Regex.Replace(p.Name.Replace("kksrt.", "KKSRT_"), "([a-z])([A-Z])", "$1_$2").ToUpperInvariant().Replace('.', '_'))
                      .Append(" \"").Append(p.Name).Append("\"").Append(p.Status == ParamStatus.Reserved ? " /* reserved */" : "").Append('\n');
                sb.Append("\n#endif\n");
                File.WriteAllText(args[h + 1], sb.ToString(), new UTF8Encoding(false));
                Console.WriteLine("wrote " + args[h + 1]);
            }
            if (md < 0 && h < 0)
                foreach (ParamInfo p in Params.All)
                    Console.WriteLine(p.Name + "  " + p.Type + "  " + p.Status + "  " + p.Origin);
            return 0;
        }

        private static string Num(double v) => double.IsPositiveInfinity(v) ? "∞" : double.IsNegativeInfinity(v) ? "−∞" : v.ToString("R", CultureInfo.InvariantCulture);

        // ---- parity with 0.10.29

        private sealed class DumpMaterial
        {
            internal string Renderer, Material, Shader, MainTex;
            internal readonly Dictionary<string, float> Floats = new Dictionary<string, float>();
        }

        private static List<DumpMaterial> ReadDumps(string folder)
        {
            var result = new List<DumpMaterial>();
            if (folder == null || !Directory.Exists(folder))
                return result;
            var rendererRx = new Regex(@"^  (?:on|off|ON|OFF)\s+(\S+)\s+mesh=");
            foreach (string file in Directory.GetFiles(folder, "*.txt"))
            {
                string renderer = null;
                DumpMaterial last = null;
                foreach (string line in File.ReadLines(file))
                {
                    Match m = rendererRx.Match(line);
                    if (m.Success)
                    {
                        string path = m.Groups[1].Value;
                        renderer = path.Substring(path.LastIndexOf('/') + 1);
                        continue;
                    }
                    if (renderer != null && line.StartsWith("      ", StringComparison.Ordinal) && !line.StartsWith("        ", StringComparison.Ordinal) && line.Contains(" | "))
                    {
                        string[] f = line.Trim().Split(new[] { " | " }, StringSplitOptions.None);
                        if (f.Length < 3)
                            continue;
                        var d = new DumpMaterial { Renderer = renderer, Material = f[0], Shader = f[1] };
                        string tex = f.FirstOrDefault(x => x.StartsWith("_MainTex ", StringComparison.Ordinal));
                        if (tex != null)
                        {
                            string t = tex.Substring(9);
                            int sp = t.LastIndexOf(' ');
                            d.MainTex = t == "none" ? "" : sp > 0 && Regex.IsMatch(t.Substring(sp + 1), @"^\d+x\d+$") ? t.Substring(0, sp) : t;
                        }
                        result.Add(d);
                        last = d;
                        continue;
                    }
                    if (last != null && line.TrimStart().StartsWith("floats:", StringComparison.Ordinal))
                        foreach (Match fm in Regex.Matches(line, @"(_\w+)=(-?[0-9.]+(?:[eE][-+]?\d+)?)"))
                            if (float.TryParse(fm.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float v))
                                last.Floats[fm.Groups[1].Value] = v;
                }
            }
            return result;
        }

        // resolution speed: every map material of the dumps, and every character material as a character, a few rounds
        private static int Bench(string rulesFolder, string dumps)
        {
            RuleSet rules = RuleSet.Build(Sources(new[] { rulesFolder }), null);
            Resolver resolver = MakeResolver(rules);
            List<DumpMaterial> dumped = ReadDumps(dumps);
            var watch = new System.Diagnostics.Stopwatch();
            int n = 0;
            for (int round = 0; round < 4; round++)
            {
                if (round == 1)
                {
                    watch.Reset();
                    n = 0; // round 0 warms up (the JIT)
                }
                watch.Start();
                foreach (DumpMaterial d in dumped)
                {
                    var facts = new MaterialFacts();
                    bool character = d.Shader.StartsWith("Koikano/main_", StringComparison.Ordinal) || d.Shader.StartsWith("Shader Forge/", StringComparison.Ordinal) ||
                                     d.Shader.StartsWith("xukmi/", StringComparison.Ordinal);
                    facts.Set(MaterialFacts.Kind, character ? "character" : "map").Set(MaterialFacts.Material, d.Material).Set(MaterialFacts.Texture, d.MainTex ?? "")
                         .Set(MaterialFacts.Renderer, d.Renderer).Set(MaterialFacts.Shader, d.Shader).Set(MaterialFacts.Target, "MainItemPlus").Set(MaterialFacts.Part, "other")
                         .Set(MaterialFacts.Shading, "physical").Set(MaterialPropertyStage.DeclaresFact, 0);
                    Dictionary<string, float> floats = d.Floats;
                    facts.PropertyReader = p => floats.TryGetValue(p, out float v) ? v : (double?)null;
                    resolver.Resolve(facts);
                    n++;
                }
                watch.Stop();
            }
            Console.WriteLine(n + " resolutions in " + watch.Elapsed.TotalMilliseconds.ToString("0") + " ms: " +
                              (watch.Elapsed.TotalMilliseconds * 1000 / n).ToString("0.0") + " µs each (after a warm-up round)");
            return 0;
        }

        // ---- parity against other rules (a git ref or a folder): what a change of the rules changes

        private static int ParityAgainst(string rulesFolder, string dumps, string against, string output)
        {
            bool fromGit = !Directory.Exists(against);
            string otherFolder = fromGit ? RulesAt(rulesFolder, against) : against;
            RuleSet now, then;
            try
            {
                now = RuleSet.Build(Sources(new[] { rulesFolder }), null);
                then = RuleSet.Build(Sources(new[] { otherFolder }), null);
            }
            finally
            {
                if (fromGit) // the copy taken from git has been read; nothing else needs it
                    try { Directory.Delete(otherFolder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            Console.WriteLine("these rules:");
            if (Report(now) != 0)
                return 2;
            Console.WriteLine("the other rules (" + against + "):");
            Report(then);
            // the rule set's fingerprint includes folder names and line endings (a checkout has CRLF, git show gives LF);
            // the packs' own fingerprints do not, so they tell whether the rule files are the same text
            string Packs(RuleSet r) => string.Join(" ", r.Packs.Select(p => p.Id + "=" + p.Fingerprint).OrderBy(s => s, StringComparer.Ordinal).ToArray());
            Console.WriteLine(Packs(now) == Packs(then) ? "rule files: the same text as " + against + " (line endings and folder names aside)"
                                                         : "rule files: not the same text as " + against + " (" + Packs(then) + " -> " + Packs(now) + ")");
            List<DumpMaterial> dumped = ReadDumps(dumps);
            Console.WriteLine(dumped.Count + " materials in the dumps");
            Dictionary<string, string> a = Results(then, dumped), b = Results(now, dumped);
            var changes = new List<string>();
            var perKind = new SortedDictionary<string, int[]>(StringComparer.Ordinal);
            var kinds = new Dictionary<string, int>(StringComparer.Ordinal); // what changed, summed up
            foreach (string key in a.Keys.Union(b.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                string kind = key.Substring(0, key.IndexOf('|'));
                if (!perKind.TryGetValue(kind, out int[] count))
                    perKind[kind] = count = new int[2];
                count[0]++;
                a.TryGetValue(key, out string x);
                b.TryGetValue(key, out string y);
                if (x == y)
                    continue;
                count[1]++;
                changes.Add(key + "\n    was: " + (x ?? "(no case)") + "\n    now: " + (y ?? "(no case)"));
                string what = kind + ": " + Delta(x, y);
                kinds.TryGetValue(what, out int n);
                kinds[what] = n + 1;
            }
            foreach (KeyValuePair<string, int[]> k in perKind)
                Console.WriteLine(k.Key + ": " + k.Value[0] + " cases, " + k.Value[1] + " changed");
            if (kinds.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("what changed (cases):");
                foreach (KeyValuePair<string, int> k in kinds.OrderByDescending(k => k.Value).Take(40))
                    Console.WriteLine("  " + k.Value.ToString().PadLeft(6) + "  " + k.Key);
                if (kinds.Count > 40)
                    Console.WriteLine("  ... " + (kinds.Count - 40) + " more kinds");
                Console.WriteLine();
            }
            foreach (string c in changes.Take(output == null ? 40 : 10))
                Console.WriteLine(c);
            if (changes.Count > 40 && output == null)
                Console.WriteLine("... " + (changes.Count - 40) + " more (-o file to list them all)");
            if (output != null)
            {
                File.WriteAllText(output, string.Join("\n", changes) + "\n", new UTF8Encoding(false));
                Console.WriteLine("all " + changes.Count + " changes written to " + output);
            }
            Console.WriteLine();
            Console.WriteLine(changes.Count == 0 ? "SAME as " + against + ": " + a.Count + " cases" : changes.Count + " of " + b.Count + " cases changed against " + against +
                              " (check each is meant)");
            return changes.Count == 0 ? 0 : 1;
        }

        /// <summary>The rule pack folder as it is at a git ref, copied into a temporary folder.</summary>
        private static string RulesAt(string rulesFolder, string gitRef)
        {
            string full = Path.GetFullPath(rulesFolder), root = full;
            while (root != null && !File.Exists(Path.Combine(root, ".git")) && !Directory.Exists(Path.Combine(root, ".git")))
                root = Path.GetDirectoryName(root);
            if (root == null)
                throw new Exception(rulesFolder + " is not inside a git repository (give a folder to compare with instead)");
            string rel = full.Substring(root.Length).TrimStart('\\', '/').Replace('\\', '/');
            string temp = Path.Combine(Path.GetTempPath(), "kksrt_against_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            foreach (string file in Git(root, "ls-tree -r --name-only " + gitRef + " -- " + rel).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                string target = Path.Combine(temp, file.Substring(rel.Length).TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.WriteAllText(target, Git(root, "show " + gitRef + ":" + file), new UTF8Encoding(false));
            }
            if (!Directory.Exists(temp))
                throw new Exception(rel + " does not exist at " + gitRef);
            return temp;
        }

        private static string Git(string root, string arguments)
        {
            var info = new System.Diagnostics.ProcessStartInfo("git", "-C \"" + root + "\" " + arguments)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                StandardOutputEncoding = new UTF8Encoding(false),
            };
            using (var p = System.Diagnostics.Process.Start(info))
            {
                string text = p.StandardOutput.ReadToEnd();
                string error = p.StandardError.ReadToEnd();
                p.WaitForExit();
                if (p.ExitCode != 0)
                    throw new Exception("git " + arguments + ": " + error.Trim());
                return text;
            }
        }

        // a change in a few words: parameters added (+), removed (-), changed (old -> new), rules matched instead
        private static string Delta(string was, string now)
        {
            Dictionary<string, string> a = Values(was), b = Values(now);
            var parts = new List<string>();
            foreach (string k in b.Keys.Where(k => k != "|rules").OrderBy(k => k, StringComparer.Ordinal))
                if (!a.ContainsKey(k))
                    parts.Add("+" + k + "=" + b[k]);
                else if (a[k] != b[k])
                    parts.Add(k + ": " + a[k] + " -> " + b[k]);
            foreach (string k in a.Keys.Where(k => k != "|rules" && !b.ContainsKey(k)).OrderBy(k => k, StringComparer.Ordinal))
                parts.Add("-" + k);
            a.TryGetValue("|rules", out string ra);
            b.TryGetValue("|rules", out string rb);
            if (ra != rb)
                parts.Add("rules " + (ra ?? "-") + " -> " + (rb ?? "-"));
            return parts.Count == 0 ? "(case added or removed)" : string.Join("; ", parts.ToArray());
        }

        private static Dictionary<string, string> Values(string outcome)
        {
            var d = new Dictionary<string, string>(StringComparer.Ordinal);
            if (outcome == null)
                return d;
            int bar = outcome.IndexOf("| rules ", StringComparison.Ordinal);
            string values = bar >= 0 ? outcome.Substring(0, bar) : outcome;
            if (bar >= 0)
                d["|rules"] = outcome.Substring(bar + 8);
            // "name=value " pairs; a value may hold spaces inside [ ]
            int i = 0;
            while (i < values.Length)
            {
                int eq = values.IndexOf('=', i);
                if (eq < 0)
                    break;
                string name = values.Substring(i, eq - i).Trim();
                int end = eq + 1;
                if (end < values.Length && values[end] == '[')
                    end = values.IndexOf(']', end) + 1;
                else
                    while (end < values.Length && values[end] != ' ')
                        end++;
                d[name] = values.Substring(eq + 1, Math.Max(0, end - eq - 1));
                i = end + 1;
            }
            return d;
        }

        // every case's result as text: each parameter's winning value and the rules that matched (so a new parameter, a
        // changed value or a renamed rule all show)
        private static string Outcome(ResolvedMaterial r)
        {
            var sb = new StringBuilder();
            foreach (string name in r.Contributions.Keys.OrderBy(n => n, StringComparer.Ordinal))
            {
                ParamValue v = r.Get(name);
                string text = v == null ? "-" : v.Type == ParamType.Data ? "#" + (v.Data != null ? v.Data.ToJson(false).GetHashCode().ToString("x8") : "null") : v.ToString();
                sb.Append(name).Append('=').Append(text).Append(' ');
            }
            sb.Append("| rules ").Append(string.Join(",", r.Hits.Select(h => h.RuleId).ToArray()));
            return sb.ToString();
        }

        private static Dictionary<string, string> Results(RuleSet rules, List<DumpMaterial> dumped)
        {
            Resolver resolver = MakeResolver(rules);
            var results = new Dictionary<string, string>(StringComparer.Ordinal);
            // map materials: every name triple from the dumps, and every key of the 0.10.29 table in a made-up name
            var triples = new HashSet<string>(StringComparer.Ordinal);
            foreach (DumpMaterial d in dumped)
                triples.Add(d.Material + "\u0001" + (d.MainTex ?? "") + "\u0001" + d.Renderer);
            foreach (LegacyMaterialTables.Optic o in LegacyMaterialTables.Optics)
                foreach (string k in o.Keys)
                    foreach (string t in new[] { "m_" + k + "_00\u0001\u0001", "x\u0001t_" + k + "00\u0001", "x\u0001\u0001o_" + k })
                        triples.Add(t);
            foreach (string t in triples)
            {
                string[] n = t.Split('\u0001');
                var facts = new MaterialFacts();
                facts.Set(MaterialFacts.Kind, "map").Set(MaterialFacts.Material, n[0]).Set(MaterialFacts.Texture, n[1]).Set(MaterialFacts.Renderer, n[2]);
                results["map|" + n[0] + " / " + n[1] + " / " + n[2]] = Outcome(resolver.Resolve(facts));
            }
            // shader families: every entry of either rule set, and every shader in the dumps
            foreach (ShaderUse use in Enum.GetValues(typeof(ShaderUse)))
                foreach (string shader in dumped.Select(d => d.Shader).Concat(rules.Shaders.Values.Select(e => e.Shader)).Distinct())
                {
                    ShaderEntryModel e = rules.ShaderFor(use, shader);
                    if (e != null)
                        results["shader|" + use.ToString().ToLowerInvariant() + " " + shader] = e.To + " (" + (e.Family ?? "-") + ")";
                }
            // character materials: the dumps' names (and some made-up ones) in every role, with the facts the rules test
            var names = new List<string>(dumped.Where(d => !d.Shader.StartsWith("Standard", StringComparison.Ordinal)).Select(d => d.Material).Distinct())
            {
                "gem", "Jewel_01", "crystal", "m_glass", "宝石の飾り", "metal_belt", "金属", "leather_shoes", "皮革", "plain", "cf_m_tang", "cf_m_tooth",
            };
            var targets = LegacyMaterialTables.Mapping.Values.Concat(LegacyMaterialTables.PbrMapping.Values).Concat(new[] { "EyePlus", "SkinPlusTess", "HairFrontPlus" }).Distinct().ToList();
            var shaders = new List<string> { "Shader Forge/main_opaque", "Az/Standard", "Az/StandardHair", "Az/StandardClothAlpha", "xukmi/HairPlus", "KKUTS", "MatCapStockings" };
            foreach (string name in names.Take(300))
                foreach (string target in targets)
                    foreach (int roles in new[] { 0, 1, 3 })
                        foreach (double? seeThrough in new double?[] { null, 0.1, 0.5 })
                            foreach (string shading in new[] { "physical", "anime" })
                            {
                                bool face = (roles & 2) != 0, skin = (roles & 1) != 0;
                                string shader = shaders[name.Length % shaders.Count];
                                var facts = new MaterialFacts();
                                facts.Set(MaterialFacts.Kind, "character").Set(MaterialFacts.Material, name).Set(MaterialFacts.Target, target)
                                     .Set(MaterialFacts.Part, face ? "face" : skin ? "body" : "other").Set(MaterialFacts.OriginalShader, shader)
                                     .Set(MaterialFacts.Overlay, false).Set(MaterialFacts.Shading, shading);
                                if (seeThrough.HasValue)
                                    facts.Set("asset.seeThrough", seeThrough.Value);
                                results["character|" + name + " / " + target + " / " + (face ? "face" : skin ? "body" : "other") + " / see-through " +
                                        (seeThrough.HasValue ? seeThrough.Value.ToString("0.0") : "-") + " / " + shading] = Outcome(resolver.Resolve(facts));
                            }
            // PBR cards' facts
            float[] metals = { 0f, 0.4999f, 0.5f, 1f }, smooths = { 0f, 0.7499f, 0.75f, 0.9f };
            foreach (string name in names.Take(40))
                foreach (string shader in shaders.Where(sh => sh.StartsWith("Az/", StringComparison.Ordinal)))
                    foreach (float m in metals)
                        foreach (float sm in smooths)
                            foreach (bool map in new[] { false, true })
                            {
                                var facts = new MaterialFacts();
                                facts.Set(MaterialFacts.Kind, "character").Set(MaterialFacts.Material, name).Set(MaterialFacts.Target, "MainItemPlus")
                                     .Set(MaterialFacts.Part, "other").Set(MaterialFacts.OriginalShader, shader).Set(MaterialFacts.Family, "pbr")
                                     .Set("asset.metallic", m).Set("asset.smoothness", sm).Set("asset.metallicMap", map).Set(MaterialFacts.Shading, "physical");
                                results["character pbr|" + name + " / " + shader + " / m " + m + " s " + sm + (map ? " map" : "")] = Outcome(resolver.Resolve(facts));
                            }
            // the surfaces for the rays: every class in both shadings under the material properties the asset readers read
            int index = 0;
            foreach (SurfaceCase sc in SurfaceCases())
            {
                index++;
                foreach (int cls in Enumerable.Range(0, 8))
                    foreach (bool physical in new[] { true, false })
                    {
                        var facts = new MaterialFacts();
                        facts.Set(MaterialFacts.Kind, "character").Set(MaterialFacts.Material, "x").Set(MaterialFacts.Target, "MainItemPlus").Set(MaterialFacts.Part, "other")
                             .Set(MaterialFacts.Shading, physical ? "physical" : "anime").Set("classSlot", cls);
                        SurfaceCase c = sc;
                        facts.PropertyReader = q => q == "texid:_LineMask" ? (c.HasLineMask ? 1 : (double?)null) : q == "texid:_KKSU_MetalMap" ? 2 :
                                               c.Props.TryGetValue(q, out double v) ? (float)v : (double?)null;
                        BuiltinStages.TextureHasMetal = (f, prop) => prop == "_LineMask" ? c.HasLineMask && c.LineMaskHasMetal : prop == "_KKSU_MetalMap" && c.MetalMapHasMetal;
                        results["surface|class " + cls + (physical ? " physical" : " anime") + " / " + sc] = Outcome(resolver.Resolve(facts));
                    }
            }
            return results;
        }

        private static int _checked, _differ;

        private static void Check(bool same, string what)
        {
            _checked++;
            if (same)
                return;
            _differ++;
            if (_differ <= 40)
                Console.WriteLine("DIFFERENT " + what);
        }

        private static int Parity(string rulesFolder, string dumps)
        {
            RuleSet rules = RuleSet.Build(Sources(new[] { rulesFolder }), null);
            if (Report(rules) != 0)
                return 1;
            Resolver resolver = MakeResolver(rules);
            List<DumpMaterial> dumped = ReadDumps(dumps);
            Console.WriteLine(dumped.Count + " materials in the dumps");

            // 1. map optics: every name triple from the dumps, and every key of the old table in a made-up name
            var triples = new List<string[]>();
            foreach (DumpMaterial d in dumped)
                triples.Add(new[] { d.Material, d.MainTex ?? "", d.Renderer });
            foreach (LegacyMaterialTables.Optic o in LegacyMaterialTables.Optics)
                foreach (string k in o.Keys)
                {
                    triples.Add(new[] { "m_" + k + "_00", "", "" });
                    triples.Add(new[] { "x", "t_" + k + "00", "" });
                    triples.Add(new[] { "x", "", "o_" + k });
                    triples.Add(new[] { k.ToUpperInvariant() + "01 (Instance)", "", "" });
                    triples.Add(new[] { "y" + k + "z", "", "" });
                }
            triples.Add(new[] { "o_ks_m01_hanare00", "", "" });
            triples.Add(new[] { "m_tatami_00", "", "" });
            triples.Add(new[] { "renga", "", "gril" });
            int before = _checked, beforeDiff = _differ, matched = 0;
            foreach (string[] t in triples)
            {
                var facts = new MaterialFacts();
                facts.Set(MaterialFacts.Kind, "map").Set(MaterialFacts.Material, t[0]).Set(MaterialFacts.Texture, t[1]).Set(MaterialFacts.Renderer, t[2]);
                ResolvedMaterial r = resolver.Resolve(facts);
                MaterialHooks.MapOptic now = MaterialHooks.ToMapOptic(r, t[0], 0.5f);
                LegacyMaterialTables.Optic old = LegacyMaterialTables.FindOptic(t[0], t[1], t[2], out string key, out string where);
                if (old != null)
                    matched++;
                Check(now == null ? old == null : now.Same(old, key, where),
                      "map optics for " + string.Join(" / ", t) + ": rules " + (now?.ToString() ?? "unknown") + ", 0.10.29 " + (old == null ? "unknown" : old.Name + " by '" + key + "' in " + where));
            }
            Console.WriteLine("map optics: " + (_checked - before) + " name triples (" + matched + " matched a material), " + (_differ - beforeDiff) + " different");

            // 2. atlas regions
            before = _checked;
            beforeDiff = _differ;
            var textures = new HashSet<string>(dumped.Select(d => d.MainTex ?? "")) { "t_ks_m01_door00_00", "T_KS_R07_DOOR00E", "t_ks_r07_door00" };
            foreach (string tex in textures)
            {
                var facts = new MaterialFacts();
                facts.Set(MaterialFacts.Kind, "map").Set(MaterialFacts.Material, "x").Set(MaterialFacts.Texture, tex);
                ResolvedMaterial r = resolver.Resolve(facts);
                Contribution c = r.At(Params.AtlasParts, Layer.Set);
                MaterialHooks.AtlasPart[] now = c != null ? MaterialHooks.Parts(c.Value, rules.Fingerprint) : null;
                LegacyMaterialTables.OpticPart[] old = LegacyMaterialTables.PartsFor(tex);
                bool same = (now == null) == (old == null);
                if (same && now != null)
                {
                    same = now.Length == old.Length;
                    for (int i = 0; same && i < now.Length; i++)
                    {
                        same = now[i].Name == old[i].Name;
                        for (int k = 0; same && k < 12; k++)
                            same = now[i].Values[k] == old[i].Values[k];
                    }
                }
                Check(same, "atlas regions of " + tex);
            }
            Console.WriteLine("atlas regions: " + (_checked - before) + " textures, " + (_differ - beforeDiff) + " different");

            // 3. shader families
            before = _checked;
            beforeDiff = _differ;
            CompareTable(rules, LegacyMaterialTables.Mapping, ShaderUse.Character, true);
            CompareTable(rules, LegacyMaterialTables.PbrMapping, ShaderUse.Pbr, true);
            CompareTable(rules, LegacyMaterialTables.EyeMapping, ShaderUse.Eye, false);
            CompareTable(rules, LegacyMaterialTables.ScleraShaders.ToDictionary(s => s, s => "KKSUnified/EyeWPlus"), ShaderUse.Sclera, false);
            foreach (string shader in dumped.Select(d => d.Shader).Distinct())
                foreach (bool sclera in new[] { false, true })
                {
                    bool had = LegacyMaterialTables.EyeTarget(shader, sclera, out string oldEye);
                    ShaderEntryModel e = (sclera ? rules.ShaderFor(ShaderUse.Sclera, shader) : null) ?? rules.ShaderFor(ShaderUse.Eye, shader);
                    Check(had == (e != null) && oldEye == e?.To, "eye target of " + shader + (sclera ? " (eye white)" : ""));
                }
            Console.WriteLine("shader families: " + (_checked - before) + " entries, " + (_differ - beforeDiff) + " different");

            // 4. character classes
            before = _checked;
            beforeDiff = _differ;
            var names = new List<string>(dumped.Select(d => d.Material).Distinct())
            {
                "gem", "Jewel_01", "crystal", "m_glass", "宝石の飾り", "metal_belt", "金属", "leather_shoes", "皮革", "plain", "MetalGlass", "LEATHER",
            };
            var targets = LegacyMaterialTables.Mapping.Values.Concat(LegacyMaterialTables.PbrMapping.Values).Concat(new[] { "EyePlus", "SkinPlusTess", "HairFrontPlus" }).Distinct().ToList();
            var shaders = new List<string> { "Shader Forge/main_opaque", "Az/Standard", "Az/StandardHair", "Az/StandardClothAlpha", "xukmi/HairPlus", "KKUTS" };
            float[] metals = { 0f, 0.3f, 0.4999f, 0.5f, 1f }, smooths = { 0f, 0.5f, 0.7499f, 0.75f, 0.9f };
            foreach (string name in names.Take(400))
                foreach (string target in targets)
                    foreach (int roles in new[] { 0, 1, 3 })
                        foreach (double? ramp in new double?[] { null, 0, 1 })
                            ClassCase(resolver, name, target, (roles & 2) != 0, (roles & 1) != 0, ramp, shaders[name.Length % shaders.Count], false, false, 0f, 0f);
            foreach (string name in names.Take(60))
                foreach (string target in new[] { "MainItemPlus", "MainItemAlphaPlus" })
                    foreach (string shader in shaders)
                        foreach (float m in metals)
                            foreach (float s in smooths)
                                foreach (bool map in new[] { false, true })
                                    ClassCase(resolver, name, target, false, false, null, shader, true, map, m, s);
            Console.WriteLine("character classes: " + (_checked - before) + " cases, " + (_differ - beforeDiff) + " different");

            // 5. character surfaces for the rays
            before = _checked;
            beforeDiff = _differ;
            foreach (int cls in Enumerable.Range(0, 8))
                foreach (bool physical in new[] { true, false })
                    foreach (SurfaceCase sc in SurfaceCases())
                        SurfaceCheck(resolver, cls, physical, sc);
            Console.WriteLine("character surfaces: " + (_checked - before) + " cases, " + (_differ - beforeDiff) + " different");

            // 6. the same pack as JSON gives the same rules
            before = _checked;
            beforeDiff = _differ;
            string temp = Path.Combine(Path.GetTempPath(), "kksrt_parity_" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(temp);
            try
            {
                string json = Path.Combine(temp, "default-rules.json");
                ToJsonQuiet(rulesFolder, json);
                RuleSet fromJson = RuleSet.Build(Sources(new[] { json }), null);
                string a = rules.Effective().ToJson(), b = fromJson.Effective().ToJson();
                // the pack list differs only by where it was read from
                Check(StripPacks(a) == StripPacks(b), "the JSON form of the pack merges into different rules");
                Check(fromJson.Problems.Count(p => !p.IsWarning) == 0, "the JSON form has errors");
            }
            finally
            {
                Directory.Delete(temp, true);
            }
            Console.WriteLine("YAML vs JSON: " + (_checked - before) + " checks, " + (_differ - beforeDiff) + " different");

            Console.WriteLine();
            Console.WriteLine(_differ == 0 ? "PARITY OK: " + _checked + " checks, all as in 0.10.29" : "PARITY FAILED: " + _differ + " of " + _checked + " checks differ");
            return _differ == 0 ? 0 : 1;
        }

        private static string StripPacks(string effective) => Regex.Replace(effective, "\"x-packs\": \\[.*?\\],\\s*\"groups\"", "\"groups\"", RegexOptions.Singleline);

        private static void ToJsonQuiet(string folder, string output)
        {
            TextWriter keep = Console.Out;
            Console.SetOut(TextWriter.Null);
            try
            {
                ToJson(folder, output);
            }
            finally
            {
                Console.SetOut(keep);
            }
        }

        private static void CompareTable(RuleSet rules, Dictionary<string, string> old, ShaderUse use, bool strip)
        {
            foreach (KeyValuePair<string, string> o in old)
            {
                ShaderEntryModel e = rules.ShaderFor(use, o.Key);
                string now = e?.To;
                if (strip && now != null && now.StartsWith("KKSUnified/", StringComparison.Ordinal))
                    now = now.Substring("KKSUnified/".Length);
                Check(now == o.Value, use + " shader " + o.Key + ": rules " + (now ?? "none") + ", 0.10.29 " + o.Value);
            }
            foreach (ShaderEntryModel e in rules.Shaders.Values)
                if ((e.Use ?? ShaderUse.Character) == use)
                    Check(old.ContainsKey(e.Shader), use + " shader " + e.Shader + " is new in the rules");
        }

        private static void ClassCase(Resolver resolver, string name, string target, bool face, bool skin, double? ramp, string originalShader,
                                      bool pbr, bool map, float metallic, float smoothness)
        {
            var facts = new MaterialFacts();
            facts.Set(MaterialFacts.Kind, "character").Set(MaterialFacts.Material, name).Set(MaterialFacts.Target, target)
                 .Set(MaterialFacts.Part, face ? "face" : skin ? "body" : "other").Set(MaterialFacts.OriginalShader, originalShader).Set(MaterialFacts.Overlay, false);
            if (pbr)
                facts.Set(MaterialFacts.Family, "pbr").Set("asset.metallic", metallic).Set("asset.smoothness", smoothness).Set("asset.metallicMap", map);
            facts.PropertyReader = p => p == "_AnotherRampFull" ? ramp : null;
            ResolvedMaterial r = resolver.Resolve(facts);
            int now = MaterialHooks.ClassIndex(r);
            bool pbrHair = pbr && originalShader.IndexOf("Hair", StringComparison.OrdinalIgnoreCase) >= 0;
            int old = LegacyMaterialTables.ClassFor(name, target, face, skin, ramp.HasValue && (float)ramp.Value > 0.5f, pbr, pbrHair, map, metallic, smoothness);
            Check(now == old, "class of " + name + " / " + target + (face ? " face" : skin ? " body" : "") + (pbr ? " pbr m" + metallic + " s" + smoothness + (map ? " map" : "") : "") +
                              " ramp " + ramp + ": rules " + Params.Classes[now] + ", 0.10.29 " + Params.Classes[old]);
        }

        private sealed class SurfaceCase
        {
            internal readonly Dictionary<string, double> Props = new Dictionary<string, double>();
            internal bool MetalMapHasMetal, LineMaskHasMetal, HasLineMask;
            public override string ToString() => string.Join(" ", Props.Select(p => p.Key + "=" + p.Value)) + (HasLineMask ? " linemask" + (LineMaskHasMetal ? "+metal" : "") : "") +
                                                 (MetalMapHasMetal ? " metalmap+metal" : "");
        }

        private static IEnumerable<SurfaceCase> SurfaceCases()
        {
            yield return new SurfaceCase();
            // PBR
            foreach (double metal in new[] { -1.0, 0, 0.3, 1 })
                foreach (double? smooth in new double?[] { null, 0, 0.42, 0.95 })
                    foreach (bool any in new[] { false, true })
                        foreach (double pbrFlag in new[] { 0.0, 1 })
                        {
                            var c = new SurfaceCase { MetalMapHasMetal = any };
                            c.Props["_KKSU_Pbr"] = pbrFlag;
                            c.Props["_KKSU_PbrMetal"] = metal;
                            if (smooth.HasValue)
                                c.Props["_KKSU_PbrSmooth"] = smooth.Value;
                            c.Props["_UseKKMetal"] = 1; // must be ignored while the PBR branch applies
                            yield return c;
                        }
            // Koikatsu metal mask / Vanilla Plus reflection
            foreach (double kk in new[] { 0.0, 1 })
                foreach (double? blend in new double?[] { null, 0, 0.005, 0.5, 1.2 })
                    foreach (double? ramp in new double?[] { null, 0, 1 })
                        foreach (int line in new[] { 0, 1, 2 })
                            foreach (double? reflective in new double?[] { null, 0.1, 0.6, 0.99 })
                            {
                                var c = new SurfaceCase { HasLineMask = line > 0, LineMaskHasMetal = line == 2 };
                                c.Props["_UseKKMetal"] = kk;
                                if (blend.HasValue) c.Props["_ReflectiveBlend"] = blend.Value;
                                if (ramp.HasValue) c.Props["_AnotherRampFull"] = ramp.Value;
                                if (reflective.HasValue) c.Props["_Reflective"] = reflective.Value;
                                yield return c;
                            }
        }

        private static void SurfaceCheck(Resolver resolver, int cls, bool physical, SurfaceCase sc)
        {
            var facts = new MaterialFacts();
            facts.Set(MaterialFacts.Kind, "character").Set(MaterialFacts.Material, "x").Set(MaterialFacts.Target, "MainItemPlus").Set(MaterialFacts.Part, "other")
                 .Set(MaterialFacts.Shading, physical ? "physical" : "anime").Set("classSlot", cls);
            facts.PropertyReader = p =>
            {
                if (p == "texid:_LineMask")
                    return sc.HasLineMask ? 1 : (double?)null;
                if (p == "texid:_KKSU_MetalMap")
                    return 2;
                return sc.Props.TryGetValue(p, out double v) ? (float)v : (double?)null;
            };
            BuiltinStages.TextureHasMetal = (f, prop) => prop == "_LineMask" ? sc.HasLineMask && sc.LineMaskHasMetal : prop == "_KKSU_MetalMap" && sc.MetalMapHasMetal;
            ResolvedMaterial r = resolver.Resolve(facts);
            MaterialHooks.SurfaceOf(r, out float smoothness, out float metallic);
            double Get(string k, out bool has)
            {
                has = sc.Props.TryGetValue(k, out double v);
                return (float)v;
            }
            var m = new LegacyMaterialTables.SurfaceInputs();
            m.HasPbr = Get("_KKSU_Pbr", out bool hp) > 0.5f && hp && sc.Props.ContainsKey("_KKSU_PbrMetal");
            m.PbrMetal = (float)Get("_KKSU_PbrMetal", out _);
            m.PbrSmooth = (float)Get("_KKSU_PbrSmooth", out m.HasPbrSmooth);
            m.MetalMapHasMetal = () => sc.MetalMapHasMetal;
            m.UseKKMetal = (float)Get("_UseKKMetal", out m.HasUseKKMetal);
            m.ReflectiveBlend = (float)Get("_ReflectiveBlend", out m.HasReflectiveBlend);
            m.AnotherRampFull = (float)Get("_AnotherRampFull", out m.HasAnotherRampFull);
            m.HasLineMask = sc.HasLineMask;
            m.LineMaskHasMetal = () => sc.LineMaskHasMetal;
            m.Reflective = (float)Get("_Reflective", out m.HasReflective);
            LegacyMaterialTables.CharacterSurface(cls, physical, m, out float oldSmooth, out float oldMetal);
            Check(oldSmooth == smoothness && oldMetal == metallic, "surface class " + cls + (physical ? " physical " : " anime ") + sc + ": rules s" + smoothness.ToString("R") +
                  " m" + metallic.ToString("R") + ", 0.10.29 s" + oldSmooth.ToString("R") + " m" + oldMetal.ToString("R"));
        }
    }
}
