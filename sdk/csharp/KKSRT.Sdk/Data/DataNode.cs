// KKS RT Bridge SDK: a format-neutral data tree. JSON and YAML files are both read into DataNode, and every node remembers
// the file, line and column it came from, so a mistake in a rule pack can be reported where it is ("rules.yaml:42:7").
// Maps keep their key order (rule order matters).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace KKSRT.Sdk.Data
{
    public enum DataKind
    {
        Null,
        Bool,
        Number,
        String,
        List,
        Map,
    }

    /// <summary>Where a node was read from (1-based line and column; 0 when not from a file).</summary>
    public sealed class SourceSpan
    {
        public static readonly SourceSpan None = new SourceSpan(null, 0, 0);

        public readonly string File;
        public readonly int Line, Column;

        public SourceSpan(string file, int line, int column)
        {
            File = file;
            Line = line;
            Column = column;
        }

        public override string ToString()
        {
            if (File == null && Line == 0)
                return "(no source)";
            string name = File == null ? "(text)" : System.IO.Path.GetFileName(File);
            return Line > 0 ? name + ":" + Line + ":" + Column : name;
        }
    }

    public sealed class DataNode
    {
        public readonly DataKind Kind;
        public readonly SourceSpan Source;
        private readonly bool _bool;
        private readonly double _number;
        private readonly string _string;
        private readonly List<DataNode> _list;
        private readonly List<KeyValuePair<string, DataNode>> _map;
        private readonly Dictionary<string, SourceSpan> _keySources;

        private DataNode(DataKind kind, SourceSpan source, bool b = false, double n = 0, string s = null)
        {
            Kind = kind;
            Source = source ?? SourceSpan.None;
            _bool = b;
            _number = n;
            _string = s;
            if (kind == DataKind.List)
                _list = new List<DataNode>();
            if (kind == DataKind.Map)
            {
                _map = new List<KeyValuePair<string, DataNode>>();
                _keySources = new Dictionary<string, SourceSpan>(StringComparer.Ordinal);
            }
        }

        public static DataNode Null(SourceSpan source = null) => new DataNode(DataKind.Null, source);
        public static DataNode Bool(bool value, SourceSpan source = null) => new DataNode(DataKind.Bool, source, b: value);
        public static DataNode Number(double value, SourceSpan source = null) => new DataNode(DataKind.Number, source, n: value);
        public static DataNode String(string value, SourceSpan source = null) => new DataNode(DataKind.String, source, s: value ?? "");
        public static DataNode NewList(SourceSpan source = null) => new DataNode(DataKind.List, source);
        public static DataNode NewMap(SourceSpan source = null) => new DataNode(DataKind.Map, source);

        public bool IsNull => Kind == DataKind.Null;
        public bool AsBool => _bool;
        public double AsNumber => _number;
        public string AsString => _string;
        public IList<DataNode> Items => _list ?? (IList<DataNode>)Array.Empty<DataNode>();
        public IList<KeyValuePair<string, DataNode>> Entries => _map ?? (IList<KeyValuePair<string, DataNode>>)Array.Empty<KeyValuePair<string, DataNode>>();
        public int Count => Kind == DataKind.List ? _list.Count : Kind == DataKind.Map ? _map.Count : 0;

        public void Add(DataNode item)
        {
            if (Kind != DataKind.List)
                throw new InvalidOperationException("not a list");
            _list.Add(item);
        }

        /// <summary>Adds a key; returns false (and leaves the map as it was) when the key is already there.</summary>
        public bool Put(string key, DataNode value, SourceSpan keySource = null)
        {
            if (Kind != DataKind.Map)
                throw new InvalidOperationException("not a map");
            if (_keySources.ContainsKey(key))
                return false;
            _map.Add(new KeyValuePair<string, DataNode>(key, value));
            _keySources[key] = keySource ?? value.Source;
            return true;
        }

        public DataNode this[string key]
        {
            get
            {
                if (Kind != DataKind.Map)
                    return null;
                foreach (KeyValuePair<string, DataNode> e in _map)
                    if (e.Key == key)
                        return e.Value;
                return null;
            }
        }

        public bool Has(string key) => Kind == DataKind.Map && _keySources.ContainsKey(key);

        public SourceSpan KeySource(string key) =>
            Kind == DataKind.Map && _keySources.TryGetValue(key, out SourceSpan s) ? s : Source;

        public string KindName => KindNameOf(Kind);

        public static string KindNameOf(DataKind kind)
        {
            switch (kind)
            {
                case DataKind.Null: return "null";
                case DataKind.Bool: return "true/false";
                case DataKind.Number: return "number";
                case DataKind.String: return "text";
                case DataKind.List: return "list";
                default: return "map";
            }
        }

        /// <summary>A short rendering for messages ("0.75", "\"tatami\"", "[3 items]").</summary>
        public string Describe()
        {
            switch (Kind)
            {
                case DataKind.Null: return "null";
                case DataKind.Bool: return _bool ? "true" : "false";
                case DataKind.Number: return FormatNumber(_number);
                case DataKind.String: return "\"" + (_string.Length > 40 ? _string.Substring(0, 40) + "…" : _string) + "\"";
                case DataKind.List: return "[" + _list.Count + " items]";
                default: return "{" + _map.Count + " keys}";
            }
        }

        public static string FormatNumber(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>Canonical JSON (keys in their order, numbers round-trip). Used to compare packs read from different formats.</summary>
        public string ToJson(bool indent = true)
        {
            var sb = new StringBuilder();
            Json.Write(this, sb, indent ? 0 : -1);
            return sb.ToString();
        }

        /// <summary>Structural equality (ignores where the nodes came from).</summary>
        public static bool SameData(DataNode a, DataNode b)
        {
            if (a == null || b == null)
                return a == b;
            if (a.Kind != b.Kind)
                return false;
            switch (a.Kind)
            {
                case DataKind.Null: return true;
                case DataKind.Bool: return a._bool == b._bool;
                case DataKind.Number: return a._number.Equals(b._number);
                case DataKind.String: return a._string == b._string;
                case DataKind.List:
                    if (a._list.Count != b._list.Count)
                        return false;
                    for (int i = 0; i < a._list.Count; i++)
                        if (!SameData(a._list[i], b._list[i]))
                            return false;
                    return true;
                default:
                    if (a._map.Count != b._map.Count)
                        return false;
                    for (int i = 0; i < a._map.Count; i++)
                        if (a._map[i].Key != b._map[i].Key || !SameData(a._map[i].Value, b._map[i].Value))
                            return false;
                    return true;
            }
        }
    }

    /// <summary>A problem found while reading or checking data, with where it is.</summary>
    public sealed class DataError
    {
        public readonly SourceSpan Source;
        public readonly string Path;   // "groups[0].rules[3].set.roughness"
        public readonly string Message;
        public readonly bool IsWarning;

        public DataError(SourceSpan source, string path, string message, bool warning = false)
        {
            Source = source ?? SourceSpan.None;
            Path = path ?? "";
            Message = message;
            IsWarning = warning;
        }

        public override string ToString() =>
            (IsWarning ? "warning: " : "error: ") + Source + (Path.Length > 0 ? " " + Path : "") + ": " + Message;
    }

    public sealed class DataException : Exception
    {
        public readonly SourceSpan Where;
        public readonly string Problem;

        public DataException(SourceSpan source, string message) : base(source + ": " + message)
        {
            Where = source;
            Problem = message;
        }
    }
}
