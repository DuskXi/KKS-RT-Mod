// KKS RT Bridge SDK engine: rule conditions ("when:"). All keys of a when-map must hold. A condition the engine does not
// know makes the rule inactive (with a warning) rather than ignored: ignoring it would make the rule apply too widely.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    public sealed class EvalContext
    {
        public MaterialFacts Facts;
        public ResolveState State;
        /// <summary>The name source a "names" condition looks at in this pass (null: try every source of the group in order).</summary>
        public string NamesSource;
        public string[] NamesSources = { MaterialFacts.Material, MaterialFacts.Texture, MaterialFacts.Renderer };
        public string Detail, DetailKey, DetailSource;
        private readonly Dictionary<string, List<string>> _words = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _lower = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>A fact's text in lower case, made once per resolution.</summary>
        public string LowerOf(string key, string value)
        {
            if (!_lower.TryGetValue(key, out string l) || l == null)
                _lower[key] = l = value.ToLowerInvariant();
            return l;
        }

        public List<string> WordsOf(string key, string value)
        {
            if (!_words.TryGetValue(key, out List<string> w) || w == null)
                _words[key] = w = TextMatcher.Words(value);
            return w;
        }
    }

    public abstract class Condition
    {
        public abstract bool Test(EvalContext c);
        public virtual bool UsesNames => false;
        public abstract string Describe();
    }

    internal sealed class AllCondition : Condition
    {
        internal readonly List<Condition> Parts = new List<Condition>();

        public override bool Test(EvalContext c)
        {
            foreach (Condition p in Parts)
                if (!p.Test(c))
                    return false;
            return true;
        }

        public override bool UsesNames => Parts.Exists(p => p.UsesNames);
        public override string Describe() => Parts.Count == 0 ? "always" : string.Join(" and ", Parts.ConvertAll(p => p.Describe()).ToArray());
    }

    internal sealed class AnyCondition : Condition
    {
        internal readonly List<Condition> Parts = new List<Condition>();

        public override bool Test(EvalContext c)
        {
            foreach (Condition p in Parts)
                if (p.Test(c))
                    return true;
            return false;
        }

        public override bool UsesNames => Parts.Exists(p => p.UsesNames);
        public override string Describe() => "(" + string.Join(" or ", Parts.ConvertAll(p => p.Describe()).ToArray()) + ")";
    }

    internal sealed class NotCondition : Condition
    {
        internal Condition Part;
        public override bool Test(EvalContext c) => !Part.Test(c);
        public override bool UsesNames => Part.UsesNames;
        public override string Describe() => "not " + Part.Describe();
    }

    internal sealed class NamesCondition : Condition
    {
        internal TextMatcher Matcher;

        public override bool Test(EvalContext c)
        {
            if (c.NamesSource != null)
                return TestSource(c, c.NamesSource);
            foreach (string source in c.NamesSources)
                if (TestSource(c, source))
                    return true;
            return false;
        }

        private bool TestSource(EvalContext c, string source)
        {
            string value = c.Facts.Text(source);
            if (string.IsNullOrEmpty(value))
                return false;
            string key = Matcher.Match(value, c.WordsOf(source, value), c.LowerOf(source, value));
            if (key == null)
                return false;
            c.Detail = "by '" + key + "' in the " + source;
            c.DetailKey = key;
            c.DetailSource = source;
            return true;
        }

        public override bool UsesNames => true;
        public override string Describe() => "names " + Matcher;
    }

    internal sealed class TextFactCondition : Condition
    {
        internal string Key;
        internal TextMatcher Matcher;

        public override bool Test(EvalContext c)
        {
            string value = c.Facts.Text(Key);
            return value != null && Matcher.Match(value, Matcher.Op == TextOp.Words ? c.WordsOf(Key, value) : null, c.LowerOf(Key, value)) != null;
        }

        public override string Describe() => Key + " " + Matcher;
    }

    internal sealed class NumberFactCondition : Condition
    {
        internal string Key;
        internal Comparison Compare;
        public override bool Test(EvalContext c) => Compare.Test(c.Facts.Number(Key));
        public override string Describe() => Key + " " + Compare;
    }

    internal sealed class PropertyCondition : Condition
    {
        internal string Name;
        internal Comparison Compare;
        public override bool Test(EvalContext c) => Compare.Test(c.State.Property(Name));
        public override string Describe() => "property " + Name + " " + Compare;
    }

    internal sealed class KeywordCondition : Condition
    {
        internal string[] Keywords;

        public override bool Test(EvalContext c)
        {
            foreach (string k in Keywords)
                if (!c.Facts.HasKeyword(k))
                    return false;
            return true;
        }

        public override string Describe() => "keywords " + string.Join(" ", Keywords);
    }

    internal sealed class ParamCondition : Condition
    {
        internal string Param;
        internal TextMatcher Matcher;
        internal Comparison Compare;

        public override bool Test(EvalContext c)
        {
            if (!c.State.TryGet(Param, out ParamValue v))
                return Compare != null && Compare.Op == "missing";
            if (Matcher != null)
                return v.Text != null && Matcher.Match(v.Text) != null;
            return Compare.Test(v.Numbers.Length > 0 ? v.X : (double?)null);
        }

        public override string Describe() => Param + " " + (Matcher != null ? Matcher.ToString() : Compare.ToString());
    }

    internal sealed class TaggedCondition : Condition
    {
        internal string Tag;
        public override bool Test(EvalContext c) => c.State.Result.HasTag(Tag);
        public override string Describe() => "tagged " + Tag;
    }

    public static class Conditions
    {
        private static readonly HashSet<string> WordKeys = new HashSet<string> { MaterialFacts.Material, MaterialFacts.Texture, MaterialFacts.Renderer, MaterialFacts.Map };
        private static readonly HashSet<string> TextKeys = new HashSet<string>
        {
            MaterialFacts.Kind, MaterialFacts.Shader, MaterialFacts.OriginalShader, MaterialFacts.Family, MaterialFacts.Target, MaterialFacts.Material,
            MaterialFacts.Texture, MaterialFacts.Renderer, MaterialFacts.Part, MaterialFacts.Map, MaterialFacts.Mod, MaterialFacts.Shading, MaterialFacts.Mode,
            MaterialFacts.Time, MaterialFacts.MapAsset, MaterialFacts.Card,
        };
        private static readonly HashSet<string> FlagKeys = new HashSet<string> { MaterialFacts.Overlay, MaterialFacts.Night, MaterialFacts.Indoors };
        private static readonly HashSet<string> NumberKeys = new HashSet<string> { MaterialFacts.MapNo, MaterialFacts.Queue };
        private static readonly string[] AllKeys =
        {
            "names", "kind", "shader", "originalShader", "family", "target", "material", "texture", "renderer", "part", "map", "mod", "shading", "mode",
            "mapNo", "queue", "overlay", "props", "asset", "fact", "keyword", "class", "param", "tagged", "any", "all", "not",
            "time", "night", "indoors", "mapAsset", "card",
        };

        /// <summary>Compiles a when-map. Returns null when the rule must be inactive (an unknown condition); errors say why.</summary>
        public static Condition Compile(DataNode when, List<DataError> errors, string path)
        {
            var all = new AllCondition();
            if (when == null || when.IsNull)
                return all;
            if (when.Kind != DataKind.Map)
            {
                errors.Add(new DataError(when.Source, path, "conditions are a map (key: value), found " + when.KindName));
                return null;
            }
            bool ok = true;
            foreach (KeyValuePair<string, DataNode> e in when.Entries)
            {
                string p = path + "." + e.Key;
                Condition part = CompileOne(e.Key, e.Value, errors, p, when);
                if (part == null)
                    ok = false;
                else
                    all.Parts.Add(part);
            }
            return ok ? all : null;
        }

        private static Condition CompileOne(string key, DataNode value, List<DataError> errors, string path, DataNode parent)
        {
            int before = errors.Count;
            Condition result = null;
            switch (key)
            {
                case "names":
                    result = new NamesCondition { Matcher = TextMatcher.Parse(value, TextOp.Words, errors, path) };
                    break;
                case "overlay":
                case "night":
                case "indoors":
                    if (value.Kind != DataKind.Bool)
                        errors.Add(new DataError(value.Source, path, "true or false was expected"));
                    else
                        result = new NumberFactCondition { Key = key, Compare = new Comparison { Op = value.AsBool ? "!=" : "==", Value = 0 } };
                    break;
                case "props":
                case "asset":
                {
                    if (value.Kind != DataKind.Map)
                    {
                        errors.Add(new DataError(value.Source, path, "a map of name: comparison was expected"));
                        break;
                    }
                    var all = new AllCondition();
                    foreach (KeyValuePair<string, DataNode> e in value.Entries)
                    {
                        Comparison c = Comparison.Parse(e.Value, errors, path + "." + e.Key);
                        if (c == null)
                            continue;
                        if (key == "props")
                            all.Parts.Add(new PropertyCondition { Name = e.Key, Compare = c });
                        else
                            all.Parts.Add(new NumberFactCondition { Key = "asset." + e.Key, Compare = c });
                    }
                    result = all;
                    break;
                }
                case "fact":
                {
                    if (value.Kind != DataKind.Map)
                    {
                        errors.Add(new DataError(value.Source, path, "a map of fact: test was expected"));
                        break;
                    }
                    var all = new AllCondition();
                    foreach (KeyValuePair<string, DataNode> e in value.Entries)
                    {
                        bool numeric = e.Value.Kind == DataKind.Number || e.Value.Kind == DataKind.Bool ||
                                       (e.Value.Kind == DataKind.String && LooksLikeComparison(e.Value.AsString));
                        if (numeric)
                        {
                            Comparison c = Comparison.Parse(e.Value, errors, path + "." + e.Key);
                            if (c != null)
                                all.Parts.Add(new NumberFactCondition { Key = e.Key, Compare = c });
                        }
                        else
                            all.Parts.Add(new TextFactCondition { Key = e.Key, Matcher = TextMatcher.Parse(e.Value, TextOp.Glob, errors, path + "." + e.Key) });
                    }
                    result = all;
                    break;
                }
                case "keyword":
                    result = new KeywordCondition { Keywords = TextMatcher.Strings(value, errors, path) };
                    break;
                case "class":
                    result = new ParamCondition { Param = Params.Class, Matcher = TextMatcher.Parse(value, TextOp.Equals, errors, path) };
                    break;
                case "param":
                {
                    if (value.Kind != DataKind.Map)
                    {
                        errors.Add(new DataError(value.Source, path, "a map of parameter: test was expected"));
                        break;
                    }
                    var all = new AllCondition();
                    foreach (KeyValuePair<string, DataNode> e in value.Entries)
                    {
                        ParamInfo info = Params.Find(e.Key);
                        if (info == null)
                        {
                            errors.Add(new DataError(parent.KeySource(e.Key), path + "." + e.Key, "unknown parameter; the rule stays inactive", true));
                            return null;
                        }
                        if (info.Type == ParamType.Text || info.Type == ParamType.Enum)
                            all.Parts.Add(new ParamCondition { Param = e.Key, Matcher = TextMatcher.Parse(e.Value, TextOp.Equals, errors, path + "." + e.Key) });
                        else
                        {
                            Comparison c = Comparison.Parse(e.Value, errors, path + "." + e.Key);
                            if (c != null)
                                all.Parts.Add(new ParamCondition { Param = e.Key, Compare = c });
                        }
                    }
                    result = all;
                    break;
                }
                case "tagged":
                {
                    var any = new AnyCondition();
                    foreach (string t in TextMatcher.Strings(value, errors, path))
                        any.Parts.Add(new TaggedCondition { Tag = t });
                    result = any;
                    break;
                }
                case "any":
                case "all":
                {
                    if (value.Kind != DataKind.List)
                    {
                        errors.Add(new DataError(value.Source, path, "a list of condition maps was expected"));
                        break;
                    }
                    Condition group = key == "any" ? (Condition)new AnyCondition() : new AllCondition();
                    for (int i = 0; i < value.Count; i++)
                    {
                        Condition c = Compile(value.Items[i], errors, path + "[" + i + "]");
                        if (c == null)
                            return null;
                        if (group is AnyCondition a)
                            a.Parts.Add(c);
                        else
                            ((AllCondition)group).Parts.Add(c);
                    }
                    result = group;
                    break;
                }
                case "not":
                {
                    Condition c = Compile(value, errors, path);
                    if (c == null)
                        return null;
                    result = new NotCondition { Part = c };
                    break;
                }
                default:
                    if (TextKeys.Contains(key))
                        result = new TextFactCondition { Key = key, Matcher = TextMatcher.Parse(value, WordKeys.Contains(key) ? TextOp.Words : TextOp.Glob, errors, path) };
                    else if (NumberKeys.Contains(key))
                    {
                        Comparison c = Comparison.Parse(value, errors, path);
                        if (c != null)
                            result = new NumberFactCondition { Key = key, Compare = c };
                    }
                    else
                    {
                        string hint = Model.Closest(key, AllKeys);
                        errors.Add(new DataError(parent.KeySource(key), path,
                            "unknown condition" + (hint != null ? " (did you mean '" + hint + "'?)" : "") + "; the rule stays inactive (a newer bridge may know it)", true));
                        return null;
                    }
                    break;
            }
            if (errors.Count > before)
            {
                for (int i = before; i < errors.Count; i++)
                    if (!errors[i].IsWarning)
                        return null;
            }
            return result;
        }

        private static bool LooksLikeComparison(string s)
        {
            s = s.Trim();
            return s == "exists" || s == "missing" || s.StartsWith(">", StringComparison.Ordinal) || s.StartsWith("<", StringComparison.Ordinal) ||
                   s.StartsWith("==", StringComparison.Ordinal) || s.StartsWith("!=", StringComparison.Ordinal);
        }
    }
}
