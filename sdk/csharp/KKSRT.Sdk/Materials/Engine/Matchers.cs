// KKS RT Bridge SDK engine: text matching and comparisons used by rule conditions.
//
// "words" is the default for names (materials, textures, renderers are named in romanised Japanese, "kabe00", "m_ks_tatami"):
// a key with a digit or "_" in it is a piece of the name (found anywhere); any other key must be a whole word of the name,
// or, when it has five letters or more, a part of one. Words are the name split at _ ( ) [ ] . - and spaces, trailing
// digits removed ("kabe00" -> "kabe"). So "ami" (a grill) no longer matches inside "tatami", nor "hana" (flowers) inside
// "hanare" (an annex) - both happened before 0.9.72.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials.Engine
{
    public enum TextOp
    {
        Words,
        Contains,
        Equals,
        StartsWith,
        Glob,
        Regex,
    }

    public sealed class TextMatcher
    {
        public TextOp Op;
        public string[] Keys = new string[0];
        public bool CaseSensitive;
        private Regex[] _regex;
        private bool[] _piece; // words: the key has a digit or "_": a piece of the name, found anywhere

        private static readonly char[] Separators = { '_', ' ', '(', ')', '[', ']', '.', '-' };

        public static List<string> Words(string name)
        {
            var words = new List<string>();
            foreach (string part in name.ToLowerInvariant().Split(Separators, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = part.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
                if (w.Length > 0)
                    words.Add(w);
            }
            return words;
        }

        public void Prepare()
        {
            if (!CaseSensitive && Op != TextOp.Regex)
                for (int i = 0; i < Keys.Length; i++)
                    Keys[i] = Keys[i].ToLowerInvariant();
            _piece = new bool[Keys.Length];
            for (int i = 0; i < Keys.Length; i++)
                _piece[i] = Keys[i].IndexOf('_') >= 0 || Keys[i].IndexOfAny(Digits) >= 0;
            if (Op == TextOp.Glob || Op == TextOp.Regex)
            {
                _regex = new Regex[Keys.Length];
                for (int i = 0; i < Keys.Length; i++)
                {
                    string pattern = Op == TextOp.Glob ? "^" + Regex.Escape(Keys[i]).Replace("\\*", ".*").Replace("\\?", ".") + "$" : Keys[i];
                    _regex[i] = new Regex(pattern, (CaseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant);
                }
            }
        }

        /// <summary>The key that matched, or null. words: the name's words (Words(name)), passed in so a caller can reuse them.</summary>
        /// <summary>lowered: value.ToLowerInvariant() when the caller has it already (the engine keeps it per fact).</summary>
        public string Match(string value, List<string> words = null, string lowered = null)
        {
            if (value == null)
                return null;
            string v = CaseSensitive || Op == TextOp.Regex ? value : lowered ?? value.ToLowerInvariant();
            for (int i = 0; i < Keys.Length; i++)
            {
                string key = Keys[i];
                switch (Op)
                {
                    case TextOp.Words:
                        if (_piece[i])
                        {
                            if (v.Contains(key))
                                return key;
                            break;
                        }
                        foreach (string w in words ?? Words(value))
                            if (w == key || (key.Length >= 5 && w.Contains(key)))
                                return key;
                        break;
                    case TextOp.Contains:
                        if (v.Contains(key))
                            return key;
                        break;
                    case TextOp.Equals:
                        if (v == key)
                            return key;
                        break;
                    case TextOp.StartsWith:
                        if (v.StartsWith(key, StringComparison.Ordinal))
                            return key;
                        break;
                    case TextOp.Glob:
                    case TextOp.Regex:
                        if (_regex[i].IsMatch(value))
                            return key;
                        break;
                }
            }
            return null;
        }

        private static readonly char[] Digits = "0123456789".ToCharArray();

        public override string ToString() => Op.ToString().ToLowerInvariant() + " [" + string.Join(", ", Keys) + "]";

        /// <summary>A string, a list of strings, or { words | contains | equals | startsWith | glob | regex: ..., caseSensitive: bool }.</summary>
        public static TextMatcher Parse(DataNode node, TextOp defaultOp, List<DataError> errors, string path)
        {
            var m = new TextMatcher { Op = defaultOp };
            if (node.Kind == DataKind.String || node.Kind == DataKind.List)
                m.Keys = Strings(node, errors, path);
            else if (node.Kind == DataKind.Map)
            {
                bool found = false;
                foreach (KeyValuePair<string, DataNode> e in node.Entries)
                {
                    TextOp? op = null;
                    switch (e.Key)
                    {
                        case "words": op = TextOp.Words; break;
                        case "contains": op = TextOp.Contains; break;
                        case "equals": op = TextOp.Equals; break;
                        case "startsWith": op = TextOp.StartsWith; break;
                        case "glob": op = TextOp.Glob; break;
                        case "regex": op = TextOp.Regex; break;
                        case "caseSensitive":
                            if (e.Value.Kind != DataKind.Bool)
                                errors.Add(new DataError(e.Value.Source, path + ".caseSensitive", "true or false was expected"));
                            else
                                m.CaseSensitive = e.Value.AsBool;
                            continue;
                        default:
                            string hint = Model.Closest(e.Key, new[] { "words", "contains", "equals", "startsWith", "glob", "regex", "caseSensitive" });
                            errors.Add(new DataError(node.KeySource(e.Key), path + "." + e.Key, "unknown way to match text" + (hint != null ? " (did you mean '" + hint + "'?)" : "")));
                            continue;
                    }
                    if (found)
                    {
                        errors.Add(new DataError(node.KeySource(e.Key), path, "one way to match per condition (use any: [...] for several)"));
                        continue;
                    }
                    found = true;
                    m.Op = op.Value;
                    m.Keys = Strings(e.Value, errors, path + "." + e.Key);
                }
                if (!found)
                    errors.Add(new DataError(node.Source, path, "say how to match: words, contains, equals, startsWith, glob or regex"));
            }
            else
                errors.Add(new DataError(node.Source, path, "text or a list of texts was expected, found " + node.KindName));
            try
            {
                m.Prepare();
            }
            catch (ArgumentException e)
            {
                errors.Add(new DataError(node.Source, path, "not a valid pattern: " + e.Message));
                m.Keys = new string[0];
            }
            return m;
        }

        public static string[] Strings(DataNode node, List<DataError> errors, string path)
        {
            var list = new List<string>();
            if (node.Kind == DataKind.String)
                list.Add(node.AsString);
            else if (node.Kind == DataKind.List)
            {
                for (int i = 0; i < node.Count; i++)
                {
                    DataNode item = node.Items[i];
                    if (item.Kind == DataKind.String)
                        list.Add(item.AsString);
                    else if (item.Kind == DataKind.Number)
                        list.Add(DataNode.FormatNumber(item.AsNumber));
                    else
                        errors.Add(new DataError(item.Source, path + "[" + i + "]", "text was expected, found " + item.KindName));
                }
            }
            else
                errors.Add(new DataError(node.Source, path, "text or a list of texts was expected, found " + node.KindName));
            return list.ToArray();
        }
    }

    /// <summary>"&gt; 0.5", "&gt;= 0.75", "&lt; 0.5", "== 1", "!= 0", "exists", "missing", or a plain number (== it), true / false.</summary>
    public sealed class Comparison
    {
        public string Op = "==";
        public double Value;

        public bool Test(double? actual)
        {
            switch (Op)
            {
                case "exists": return actual.HasValue;
                case "missing": return !actual.HasValue;
            }
            if (!actual.HasValue)
                return false;
            double a = actual.Value;
            switch (Op)
            {
                case ">": return a > Value;
                case ">=": return a >= Value;
                case "<": return a < Value;
                case "<=": return a <= Value;
                case "!=": return a != Value;
                default: return a == Value;
            }
        }

        public override string ToString() => Op == "exists" || Op == "missing" ? Op : Op + " " + Model.Number(Value);

        private static readonly Regex Rx = new Regex(@"^\s*(>=|<=|==|!=|>|<|=)?\s*([-+]?[0-9]*\.?[0-9]+([eE][-+]?[0-9]+)?)\s*$");

        public static Comparison Parse(DataNode node, List<DataError> errors, string path)
        {
            switch (node.Kind)
            {
                case DataKind.Number: return new Comparison { Value = node.AsNumber };
                case DataKind.Bool: return new Comparison { Value = node.AsBool ? 1 : 0, Op = node.AsBool ? "!=" : "==" };
                case DataKind.String:
                    string s = node.AsString.Trim();
                    if (s == "exists" || s == "missing")
                        return new Comparison { Op = s };
                    Match m = Rx.Match(s);
                    if (m.Success)
                        return new Comparison
                        {
                            Op = m.Groups[1].Success ? (m.Groups[1].Value == "=" ? "==" : m.Groups[1].Value) : "==",
                            Value = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        };
                    break;
            }
            errors.Add(new DataError(node.Source, path, "a comparison was expected (\"> 0.5\", \"<= 1\", \"== 0\", exists, missing, or a number), found " + node.Describe()));
            return null;
        }
    }
}
