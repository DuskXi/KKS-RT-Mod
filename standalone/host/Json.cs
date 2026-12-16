// KKSR Host (copied from the probe's Json.cs, 2026-11-18): a small ordered JSON tree and its writer. No dependency
// beyond mscorlib: the probe has to load in the game and in the renderer's host alike, with nothing else installed.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace KKSR.Host
{
    // an object whose keys keep the order they were added in (the dumps are compared line by line)
    internal sealed class JObj : IEnumerable<KeyValuePair<string, object>>
    {
        private readonly List<KeyValuePair<string, object>> _items = new List<KeyValuePair<string, object>>();

        public object this[string key]
        {
            set
            {
                for (int i = 0; i < _items.Count; i++)
                    if (_items[i].Key == key)
                    {
                        _items[i] = new KeyValuePair<string, object>(key, value);
                        return;
                    }
                _items.Add(new KeyValuePair<string, object>(key, value));
            }
        }

        public void Add(string key, object value) => this[key] = value;

        public int Count => _items.Count;

        public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _items.GetEnumerator();

        IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();
    }

    internal static class Json
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        // floats to 7 significant digits: what a float holds, so the same value writes the same text on both sides
        internal static string Num(double v)
        {
            if (double.IsNaN(v))
                return "\"NaN\"";
            if (double.IsInfinity(v))
                return v > 0 ? "\"Infinity\"" : "\"-Infinity\"";
            if (v == Math.Floor(v) && Math.Abs(v) < 1e15)
                return ((long)v).ToString(Inv);
            return v.ToString("G7", Inv);
        }

        internal static void Write(string path, object value)
        {
            var sb = new StringBuilder(1 << 16);
            Append(sb, value, 0);
            sb.Append('\n');
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        internal static string Text(object value)
        {
            var sb = new StringBuilder();
            Append(sb, value, -1);
            return sb.ToString();
        }

        // indent < 0: one line
        private static void Append(StringBuilder sb, object value, int indent)
        {
            switch (value)
            {
                case null:
                    sb.Append("null");
                    return;
                case string s:
                    Str(sb, s);
                    return;
                case bool b:
                    sb.Append(b ? "true" : "false");
                    return;
                case float f:
                    sb.Append(Num(f));
                    return;
                case double d:
                    sb.Append(Num(d));
                    return;
                case int _:
                case long _:
                case uint _:
                case ulong _:
                case short _:
                case ushort _:
                case byte _:
                case sbyte _:
                    sb.Append(Convert.ToString(value, Inv));
                    return;
                case Enum e:
                    Str(sb, e.ToString());
                    return;
                case JObj o:
                    {
                        if (o.Count == 0)
                        {
                            sb.Append("{}");
                            return;
                        }
                        sb.Append('{');
                        bool first = true;
                        foreach (var kv in o)
                        {
                            if (!first)
                                sb.Append(',');
                            first = false;
                            Line(sb, indent + 1);
                            Str(sb, kv.Key);
                            sb.Append(indent < 0 ? ":" : ": ");
                            Append(sb, kv.Value, indent < 0 ? -1 : indent + 1);
                        }
                        Line(sb, indent);
                        sb.Append('}');
                        return;
                    }
                case IEnumerable list:
                    {
                        // short lists of numbers on one line (vectors, colours, matrices)
                        var items = new List<object>();
                        foreach (object x in list)
                            items.Add(x);
                        if (items.Count == 0)
                        {
                            sb.Append("[]");
                            return;
                        }
                        bool flat = indent < 0 || (items.Count <= 16 && items.TrueForAll(x => x == null || x is float || x is double || x is int || x is long || x is bool || (x is string xs && xs.Length < 40)));
                        sb.Append('[');
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (i > 0)
                                sb.Append(flat ? ", " : ",");
                            if (!flat)
                                Line(sb, indent + 1);
                            Append(sb, items[i], flat ? -1 : indent + 1);
                        }
                        if (!flat)
                            Line(sb, indent);
                        sb.Append(']');
                        return;
                    }
                default:
                    Str(sb, Convert.ToString(value, Inv));
                    return;
            }
        }

        private static void Line(StringBuilder sb, int indent)
        {
            if (indent < 0)
                return;
            sb.Append('\n');
            sb.Append(' ', indent * 2);
        }

        private static void Str(StringBuilder sb, string s)
        {
            sb.Append('"');
            foreach (char c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        // the request file: a flat object of strings, numbers and lists of strings (all the probe needs; not a full parser)
        internal static Dictionary<string, object> ParseFlat(string text)
        {
            var result = new Dictionary<string, object>();
            int i = 0;
            Skip(text, ref i);
            if (i >= text.Length || text[i] != '{')
                throw new FormatException("the request is not a JSON object");
            i++;
            while (true)
            {
                Skip(text, ref i);
                if (i < text.Length && text[i] == '}')
                    break;
                string key = ReadString(text, ref i);
                Skip(text, ref i);
                if (i >= text.Length || text[i] != ':')
                    throw new FormatException("':' expected after \"" + key + "\"");
                i++;
                Skip(text, ref i);
                result[key] = ReadValue(text, ref i);
                Skip(text, ref i);
                if (i < text.Length && text[i] == ',')
                {
                    i++;
                    continue;
                }
                if (i < text.Length && text[i] == '}')
                    break;
                throw new FormatException("',' or '}' expected");
            }
            return result;
        }

        private static object ReadValue(string t, ref int i)
        {
            char c = t[i];
            if (c == '"')
                return ReadString(t, ref i);
            if (c == '[')
            {
                i++;
                var list = new List<object>();
                while (true)
                {
                    Skip(t, ref i);
                    if (t[i] == ']')
                    {
                        i++;
                        return list;
                    }
                    list.Add(ReadValue(t, ref i));
                    Skip(t, ref i);
                    if (t[i] == ',')
                        i++;
                }
            }
            int start = i;
            while (i < t.Length && ",}] \t\r\n".IndexOf(t[i]) < 0)
                i++;
            string word = t.Substring(start, i - start);
            if (word == "true")
                return true;
            if (word == "false")
                return false;
            if (word == "null")
                return null;
            return double.Parse(word, Inv);
        }

        private static string ReadString(string t, ref int i)
        {
            if (t[i] != '"')
                throw new FormatException("string expected at " + i);
            i++;
            var sb = new StringBuilder();
            while (t[i] != '"')
            {
                if (t[i] == '\\')
                {
                    i++;
                    char e = t[i];
                    switch (e)
                    {
                        case 'n': sb.Append('\n'); break;
                        case 'r': sb.Append('\r'); break;
                        case 't': sb.Append('\t'); break;
                        case 'u': sb.Append((char)Convert.ToInt32(t.Substring(i + 1, 4), 16)); i += 4; break;
                        default: sb.Append(e); break;
                    }
                }
                else
                    sb.Append(t[i]);
                i++;
            }
            i++;
            return sb.ToString();
        }

        private static void Skip(string t, ref int i)
        {
            while (i < t.Length && char.IsWhiteSpace(t[i]))
                i++;
        }
    }

    // a small JSON reader (objects -> Dictionary<string, object>, arrays -> List<object>, numbers -> double, true / false / null)
    internal static class MiniJson
    {
        internal static object Parse(string s)
        {
            int i = 0;
            return Value(s, ref i);
        }

        private static void Skip(string s, ref int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        }

        private static object Value(string s, ref int i)
        {
            Skip(s, ref i);
            char c = s[i];
            if (c == '{')
            {
                var d = new Dictionary<string, object>();
                i++;
                Skip(s, ref i);
                if (s[i] == '}') { i++; return d; }
                while (true)
                {
                    Skip(s, ref i);
                    string k = Str(s, ref i);
                    Skip(s, ref i);
                    i++; // ':'
                    d[k] = Value(s, ref i);
                    Skip(s, ref i);
                    if (s[i++] == '}') return d;
                }
            }
            if (c == '[')
            {
                var l = new List<object>();
                i++;
                Skip(s, ref i);
                if (s[i] == ']') { i++; return l; }
                while (true)
                {
                    l.Add(Value(s, ref i));
                    Skip(s, ref i);
                    if (s[i++] == ']') return l;
                }
            }
            if (c == '"') return Str(s, ref i);
            if (string.CompareOrdinal(s, i, "true", 0, 4) == 0) { i += 4; return true; }
            if (string.CompareOrdinal(s, i, "false", 0, 5) == 0) { i += 5; return false; }
            if (string.CompareOrdinal(s, i, "null", 0, 4) == 0) { i += 4; return null; }
            int start = i;
            while (i < s.Length && "+-0123456789.eE".IndexOf(s[i]) >= 0) i++;
            return double.Parse(s.Substring(start, i - start), CultureInfo.InvariantCulture);
        }

        private static string Str(string s, ref int i)
        {
            var b = new StringBuilder();
            i++; // '"'
            while (s[i] != '"')
            {
                if (s[i] == '\\')
                {
                    i++;
                    char e = s[i];
                    if (e == 'u') { b.Append((char)Convert.ToInt32(s.Substring(i + 1, 4), 16)); i += 4; }
                    else b.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e == 'r' ? '\r' : e == 'b' ? '\b' : e == 'f' ? '\f' : e);
                }
                else
                    b.Append(s[i]);
                i++;
            }
            i++;
            return b.ToString();
        }
    }
}
