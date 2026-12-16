// KKS RT Bridge SDK engine: resolving one material. The rule groups and the code stages run in their order; each offers
// values at its layer; the result keeps every offer with its origin (pack, file:line, rule, stage), the winner being the
// highest layer (the later within one layer).

using System;
using System.Collections.Generic;
using System.Diagnostics;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    public static class ParamValues
    {
        /// <summary>A value from a rule file for a parameter: checked against its type, clamped to its range (with a warning).</summary>
        public static ParamValue Parse(ParamInfo info, DataNode node, Func<double, double> convert, List<DataError> errors, string path)
        {
            switch (info.Type)
            {
                case ParamType.Number:
                    if (node.Kind != DataKind.Number)
                    {
                        errors.Add(new DataError(node.Source, path, "a number was expected, found " + node.KindName + " " + node.Describe()));
                        return null;
                    }
                    return ParamValue.Number(Clamp(info, convert != null ? convert(node.AsNumber) : node.AsNumber, node, errors, path));
                case ParamType.Bool:
                    if (node.Kind != DataKind.Bool)
                    {
                        errors.Add(new DataError(node.Source, path, "true or false was expected"));
                        return null;
                    }
                    return ParamValue.Bool(node.AsBool);
                case ParamType.Color3:
                case ParamType.Color4:
                {
                    int n = info.Type == ParamType.Color3 ? 3 : 4;
                    var c = new double[n];
                    if (node.Kind == DataKind.Number)
                    {
                        // one number: grey
                        for (int i = 0; i < 3; i++)
                            c[i] = Clamp(info, node.AsNumber, node, errors, path);
                        if (n == 4)
                            c[3] = 1;
                    }
                    else if (node.Kind == DataKind.List && (node.Count == n || (n == 4 && node.Count == 3)))
                    {
                        for (int i = 0; i < node.Count; i++)
                        {
                            if (node.Items[i].Kind != DataKind.Number)
                            {
                                errors.Add(new DataError(node.Items[i].Source, path + "[" + i + "]", "a number was expected"));
                                return null;
                            }
                            c[i] = Clamp(info, node.Items[i].AsNumber, node.Items[i], errors, path + "[" + i + "]");
                        }
                        if (n == 4 && node.Count == 3)
                            c[3] = 1;
                    }
                    else
                    {
                        errors.Add(new DataError(node.Source, path, "a colour was expected: [r, g, b]" + (n == 4 ? " or [r, g, b, a]" : "") + " (linear), or one number for grey"));
                        return null;
                    }
                    return n == 3 ? ParamValue.Color(c[0], c[1], c[2]) : ParamValue.Color(c[0], c[1], c[2], c[3]);
                }
                case ParamType.Text:
                    if (node.Kind != DataKind.String)
                    {
                        errors.Add(new DataError(node.Source, path, "text was expected"));
                        return null;
                    }
                    return ParamValue.OfText(node.AsString);
                case ParamType.Enum:
                    if (node.Kind != DataKind.String || Array.IndexOf(info.EnumValues, node.AsString) < 0)
                    {
                        string hint = node.Kind == DataKind.String ? Model.Closest(node.AsString, info.EnumValues) : null;
                        errors.Add(new DataError(node.Source, path, "one of " + string.Join(", ", info.EnumValues) + " was expected, found " + node.Describe() +
                                                                    (hint != null ? " (did you mean '" + hint + "'?)" : "")));
                        return null;
                    }
                    return ParamValue.OfText(node.AsString, ParamType.Enum);
                default:
                    if (info.Name == Params.AtlasParts && !AtlasParts.Check(node, errors, path))
                        return null;
                    return ParamValue.OfData(node);
            }
        }

        private static double Clamp(ParamInfo info, double v, DataNode node, List<DataError> errors, string path)
        {
            if (v < info.Min || v > info.Max)
            {
                double c = Math.Max(info.Min, Math.Min(info.Max, v));
                errors.Add(new DataError(node.Source, path, DataNode.FormatNumber(v) + " is outside " + DataNode.FormatNumber(info.Min) + " … " +
                                                            DataNode.FormatNumber(info.Max) + "; " + DataNode.FormatNumber(c) + " is used", true));
                return c;
            }
            return v;
        }

        /// <summary>Checks a value offered by code (stages, plugins). Returns the value to use (clamped), or null.</summary>
        public static ParamValue Check(ParamInfo info, ParamValue value, out string problem)
        {
            problem = null;
            if (value == null)
            {
                problem = "no value";
                return null;
            }
            bool sameKind = value.Type == info.Type || (info.Type == ParamType.Color4 && value.Type == ParamType.Color3) ||
                            (info.Type == ParamType.Enum && value.Type == ParamType.Text);
            if (!sameKind)
            {
                problem = "a " + info.Type + " was expected, got " + value.Type;
                return null;
            }
            if (info.Type == ParamType.Enum && Array.IndexOf(info.EnumValues, value.Text) < 0)
            {
                problem = "'" + value.Text + "' is not one of " + string.Join(", ", info.EnumValues);
                return null;
            }
            if (info.Type == ParamType.Enum && value.Type == ParamType.Text)
                return ParamValue.OfText(value.Text, ParamType.Enum);
            if (value.Numbers.Length == 0 || (info.Type != ParamType.Number && info.Type != ParamType.Color3 && info.Type != ParamType.Color4))
                return value;
            bool clamped = false;
            var n = new double[value.Numbers.Length];
            for (int i = 0; i < n.Length; i++)
            {
                double v = value.Numbers[i];
                if (double.IsNaN(v))
                {
                    problem = "not a number (NaN)";
                    return null;
                }
                n[i] = Math.Max(info.Min, Math.Min(info.Max, v));
                clamped |= n[i] != v;
            }
            if (!clamped)
                return value;
            problem = "clamped to " + DataNode.FormatNumber(info.Min) + " … " + DataNode.FormatNumber(info.Max);
            return n.Length == 1 ? ParamValue.Number(n[0]) : n.Length == 3 ? ParamValue.Color(n[0], n[1], n[2]) : ParamValue.Color(n[0], n[1], n[2], n.Length > 3 ? n[3] : 1);
        }
    }

    /// <summary>One region of a texture atlas with optics of its own (kksrt.atlasParts).</summary>
    [Model(Doc = "A region of a texture atlas that is a different material.")]
    public sealed class AtlasPartModel : DataModel
    {
        [Field("label", Doc = "What the region is.")] public string Label;
        [Field("rect", Required = true, Doc = "x0, y0, x1, y1 in pixels of the image as its file shows it (top-down).")] public List<double> Rect;
        [Field("size", Min = 1, Doc = "The image size the rect is in (default 1024).")] public double? Size;
        [Field("luminance", Doc = "Only texels whose sRGB luminance is within [min, max].")] public List<double> Luminance;
        [Field("blueMinusRed", Doc = "Only texels whose blue minus red is within [min, max].")] public List<double> BlueMinusRed;
        [Field("roughness", Required = true, Min = 0, Max = 1, Doc = "Roughness on the side the mesh's normal faces.")] public double Roughness;
        [Field("backRoughness", Min = 0, Max = 1, Doc = "Roughness on the back (missing: the same).")] public double? BackRoughness;
        [Field("metallic", Min = 0, Max = 1)] public double? Metallic;
        [Field("transmission", Min = 0, Max = 1)] public double? Transmission;
    }

    public static class AtlasParts
    {
        public static bool Check(DataNode node, List<DataError> errors, string path)
        {
            if (node.Kind != DataKind.List)
            {
                errors.Add(new DataError(node.Source, path, "a list of regions was expected"));
                return false;
            }
            int before = errors.Count;
            for (int i = 0; i < node.Count; i++)
            {
                AtlasPartModel part = Model.Bind<AtlasPartModel>(node.Items[i], errors, path + "[" + i + "]");
                if (part.Rect != null && part.Rect.Count != 4)
                    errors.Add(new DataError(node.Items[i].Source, path + "[" + i + "].rect", "four numbers: x0, y0, x1, y1"));
                foreach (var range in new[] { part.Luminance, part.BlueMinusRed })
                    if (range != null && range.Count != 2)
                        errors.Add(new DataError(node.Items[i].Source, path + "[" + i + "]", "a range is two numbers: [min, max]"));
            }
            for (int i = before; i < errors.Count; i++)
                if (!errors[i].IsWarning)
                    return false;
            return true;
        }

        public static List<AtlasPartModel> Read(DataNode node)
        {
            var errors = new List<DataError>();
            var parts = new List<AtlasPartModel>();
            if (node != null && node.Kind == DataKind.List)
                foreach (DataNode item in node.Items)
                    parts.Add(Model.Bind<AtlasPartModel>(item, errors));
            return parts;
        }
    }

    /// <summary>The state of one resolution (what IResolveContext sees).</summary>
    public sealed class ResolveState : IResolveContext
    {
        public readonly ResolvedMaterial Result;
        private readonly MaterialFacts _facts;
        private int _sequence;
        internal string CurrentStage, CurrentPack, CurrentRule;
        internal SourceSpan CurrentSource;

        public ResolveState(ResolvedMaterial result)
        {
            Result = result;
            _facts = result.Facts;
        }

        public bool TryGet(string param, out ParamValue value)
        {
            value = Result.Get(param);
            return value != null;
        }

        public double Number(string param, double fallback) => Result.TryGetNumber(param, out double v) ? v : fallback;

        public void Set(string param, ParamValue value, int layer, string note = null)
        {
            ParamInfo info = Params.Find(param);
            if (info == null)
            {
                Note((CurrentStage ?? "?") + ": unknown parameter '" + param + "' skipped");
                return;
            }
            ParamValue checkedValue = ParamValues.Check(info, value, out string problem);
            if (checkedValue == null)
            {
                Note((CurrentStage ?? "?") + ": " + param + ": " + problem);
                return;
            }
            if (problem != null)
                Note((CurrentStage ?? "?") + ": " + param + " " + problem);
            Add(param, checkedValue, layer, note);
        }

        internal void Add(string param, ParamValue value, int layer, string note)
        {
            if (!Result.Contributions.TryGetValue(param, out List<Contribution> list))
                Result.Contributions[param] = list = new List<Contribution>();
            list.Add(new Contribution
            {
                Layer = layer, Value = value, StageId = CurrentStage, PackId = CurrentPack, RuleId = CurrentRule, Source = CurrentSource ?? SourceSpan.None,
                Note = note, Sequence = ++_sequence,
            });
        }

        public double? Property(string name)
        {
            double? v = _facts.PropertyReader?.Invoke(name);
            // only properties the material has can change under us (another shader is another signature)
            if (v.HasValue)
            {
                List<KeyValuePair<string, double?>> read = Result.PropertiesRead;
                bool seen = false;
                for (int i = 0; i < read.Count && !seen; i++)
                    seen = read[i].Key == name;
                if (!seen)
                    read.Add(new KeyValuePair<string, double?>(name, v));
            }
            return v;
        }

        public string TextureName(string name)
        {
            string t = _facts.TextureReader?.Invoke(name);
            if (!Result.TexturesRead.Exists(p => p.Key == name))
                Result.TexturesRead.Add(new KeyValuePair<string, string>(name, t));
            return t;
        }

        public void Note(string message)
        {
            Result.Notes.Add(message);
        }
    }

    /// <summary>Reads the material's own _KKSRT_* properties (layer Material): _KKSRT_roughness, _KKSRT_class (the class's number),
    /// _KKSRT_sheenColor... A value below -0.5 (the shaders' default -1) means "not set".</summary>
    public sealed class MaterialPropertyStage : IMaterialStage
    {
        public string Id => "kksrt.material-properties";
        public int Order => 0;

        /// <summary>A fact the host may set: 0 = the material's shader declares no _KKSRT_* property (nothing to read).</summary>
        public const string DeclaresFact = "kksrtProperties";

        public bool AppliesTo(MaterialFacts facts) => facts.PropertyReader != null && (facts.Number(DeclaresFact) ?? 1) != 0;

        /// <summary>The Unity property that carries a parameter on a material: "_KKSRT_" + the name without "kksrt.", dots as "_".</summary>
        public static string PropertyName(string param) =>
            "_KKSRT_" + (param.StartsWith("kksrt.", StringComparison.Ordinal) ? param.Substring(6) : param).Replace('.', '_');

        public void Resolve(MaterialFacts facts, IResolveContext context)
        {
            foreach (ParamInfo p in Params.All)
            {
                if (p.Type == ParamType.Data || p.Type == ParamType.Text)
                    continue; // texts and structures cannot be material floats
                string prop = PropertyName(p.Name);
                if (p.Type == ParamType.Number || p.Type == ParamType.Bool || p.Type == ParamType.Enum)
                {
                    double? v = context.Property(prop);
                    if (!v.HasValue || v.Value < -0.5)
                        continue;
                    if (p.Type == ParamType.Enum)
                    {
                        int index = (int)Math.Round(v.Value);
                        if (index >= 0 && index < p.EnumValues.Length)
                            context.Set(p.Name, ParamValue.OfText(p.EnumValues[index], ParamType.Enum), Layer.Material, prop);
                        else
                            context.Note(prop + " = " + v.Value + " is not a " + p.Name + " number (0 … " + (p.EnumValues.Length - 1) + ")");
                    }
                    else
                        context.Set(p.Name, p.Type == ParamType.Bool ? ParamValue.Bool(v.Value > 0.5) : ParamValue.Number(v.Value), Layer.Material, prop);
                }
                else
                {
                    // colours: _KKSRT_x as a Color property, read as x/y/z/w floats by the host ("_KKSRT_sheenColor.r" ...)
                    double? a = context.Property(prop + ".a");
                    if (!a.HasValue || a.Value < -0.5)
                        continue;
                    double r = context.Property(prop + ".r") ?? 0, g = context.Property(prop + ".g") ?? 0, b = context.Property(prop + ".b") ?? 0;
                    context.Set(p.Name, p.Type == ParamType.Color3 ? ParamValue.Color(r, g, b) : ParamValue.Color(r, g, b, a.Value), Layer.Material, prop);
                }
            }
        }
    }

    public sealed class Resolver
    {
        public readonly RuleSet Rules;
        private readonly List<object> _steps = new List<object>();

        public Resolver(RuleSet rules, IEnumerable<IMaterialStage> stages)
        {
            Rules = rules;
            var ordered = new List<KeyValuePair<int, object>>();
            var order = new List<int>();
            foreach (CompiledGroup g in rules.Groups)
                ordered.Add(new KeyValuePair<int, object>(g.Order, g));
            if (stages != null)
                foreach (IMaterialStage s in stages)
                    ordered.Add(new KeyValuePair<int, object>(s.Order, s));
            // stable: by order, then as listed (groups before stages of the same order)
            var indexed = new List<KeyValuePair<int, KeyValuePair<int, object>>>();
            for (int i = 0; i < ordered.Count; i++)
                indexed.Add(new KeyValuePair<int, KeyValuePair<int, object>>(i, ordered[i]));
            indexed.Sort((a, b) => a.Value.Key != b.Value.Key ? a.Value.Key.CompareTo(b.Value.Key) : a.Key.CompareTo(b.Key));
            foreach (var e in indexed)
                _steps.Add(e.Value.Value);
        }

        public IEnumerable<object> Steps => _steps;

        public ResolvedMaterial Resolve(MaterialFacts facts)
        {
            Stopwatch watch = Stopwatch.StartNew();
            facts.Freeze();
            var result = new ResolvedMaterial(facts) { RuleSetVersion = Rules.Fingerprint };
            var state = new ResolveState(result);
            var eval = new EvalContext { Facts = facts, State = state };
            foreach (object step in _steps)
            {
                if (step is CompiledGroup group)
                {
                    if (group.AppliesTo(facts))
                        RunGroup(group, eval, state);
                    continue;
                }
                var stage = (IMaterialStage)step;
                try
                {
                    if (!stage.AppliesTo(facts))
                        continue;
                    state.CurrentStage = stage.Id;
                    state.CurrentPack = state.CurrentRule = null;
                    state.CurrentSource = null;
                    stage.Resolve(facts, state);
                }
                catch (Exception e)
                {
                    state.Note("stage " + stage.Id + " failed: " + e.GetType().Name + ": " + e.Message);
                    MaterialSystem.Log(1, "material stage " + stage.Id + " failed on '" + facts.Text(MaterialFacts.Material) + "': " + e);
                }
                finally
                {
                    state.CurrentStage = null;
                }
            }
            result.ResolveMilliseconds = (float)watch.Elapsed.TotalMilliseconds;
            return result;
        }

        private static void RunGroup(CompiledGroup group, EvalContext eval, ResolveState state)
        {
            eval.NamesSources = group.Names;
            if (group.Select == GroupSelect.First)
            {
                // the name sources come first: every rule against the material's name, then every rule against its texture's...
                int passes = Math.Max(1, group.Names.Length);
                for (int pass = 0; pass < passes; pass++)
                {
                    eval.NamesSource = group.Names.Length > 0 ? group.Names[pass] : null;
                    foreach (CompiledRule rule in group.Rules)
                    {
                        if (pass > 0 && !rule.UsesNames)
                            continue; // rules that do not look at names were tried in the first pass
                        eval.Detail = eval.DetailKey = eval.DetailSource = null;
                        if (!rule.When.Test(eval))
                            continue;
                        Apply(rule, eval, state);
                        eval.NamesSource = null;
                        return;
                    }
                }
                eval.NamesSource = null;
                return;
            }
            eval.NamesSource = null;
            foreach (CompiledRule rule in group.Rules)
            {
                eval.Detail = eval.DetailKey = eval.DetailSource = null;
                if (rule.When.Test(eval))
                    Apply(rule, eval, state);
            }
        }

        private static void Apply(CompiledRule rule, EvalContext eval, ResolveState state)
        {
            var hit = new RuleHit { GroupId = rule.GroupId, RuleId = rule.Id, Label = rule.Label, PackId = rule.PackId, Source = rule.Source, Detail = eval.Detail,
                           MatchedKey = eval.DetailKey, MatchedSource = eval.DetailSource };
            hit.Tags.AddRange(rule.Tags);
            state.Result.Hits.Add(hit);
            state.CurrentPack = rule.PackId;
            state.CurrentRule = rule.Id;
            foreach (ParamWrite w in rule.Writes)
            {
                state.CurrentSource = w.Source;
                state.Add(w.Param, w.Value, w.Layer, eval.Detail);
            }
            state.CurrentPack = state.CurrentRule = null;
            state.CurrentSource = null;
        }
    }
}
