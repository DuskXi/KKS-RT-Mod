// KKS RT Bridge SDK: JSON reader / writer. Reads standard JSON plus two things people writing files by hand want:
// comments (// to the end of the line, /* ... */) and a comma after the last item. No third-party code; every node keeps
// its line and column. Writes canonical JSON (strict, no comments).

using System;
using System.Globalization;
using System.Text;

namespace KKSRT.Sdk.Data
{
    public static class Json
    {
        public static DataNode Parse(string text, string file = null)
        {
            var reader = new Reader(text ?? "", file);
            reader.SkipSpace();
            if (reader.AtEnd)
                throw new DataException(reader.Here(), "the file is empty");
            DataNode root = reader.ReadValue(0);
            reader.SkipSpace();
            if (!reader.AtEnd)
                throw new DataException(reader.Here(), "unexpected text after the end of the data: " + reader.Peek());
            return root;
        }

        private sealed class Reader
        {
            private readonly string _s;
            private readonly string _file;
            private int _i, _line = 1, _col = 1;

            internal Reader(string s, string file)
            {
                _s = s;
                _file = file;
                if (_s.Length > 0 && _s[0] == '﻿')
                    Advance(); // UTF-8 BOM read as a character
            }

            internal bool AtEnd => _i >= _s.Length;
            internal char Peek() => _i < _s.Length ? _s[_i] : '\0';
            internal SourceSpan Here() => new SourceSpan(_file, _line, _col);

            private void Advance()
            {
                if (_s[_i] == '\n')
                {
                    _line++;
                    _col = 1;
                }
                else
                    _col++;
                _i++;
            }

            internal void SkipSpace()
            {
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '﻿')
                        Advance();
                    else if (c == '/' && _i + 1 < _s.Length && _s[_i + 1] == '/')
                    {
                        while (_i < _s.Length && _s[_i] != '\n')
                            Advance();
                    }
                    else if (c == '/' && _i + 1 < _s.Length && _s[_i + 1] == '*')
                    {
                        SourceSpan start = Here();
                        Advance();
                        Advance();
                        while (_i < _s.Length && !(_s[_i] == '*' && _i + 1 < _s.Length && _s[_i + 1] == '/'))
                            Advance();
                        if (_i >= _s.Length)
                            throw new DataException(start, "a /* comment is never closed with */");
                        Advance();
                        Advance();
                    }
                    else if (c == '#')
                        throw new DataException(Here(), "'#' comments are YAML: in JSON write // comments (or name the file .yaml)");
                    else
                        break;
                }
            }

            internal DataNode ReadValue(int depth)
            {
                if (depth > 200)
                    throw new DataException(Here(), "nested too deep");
                SkipSpace();
                SourceSpan at = Here();
                if (AtEnd)
                    throw new DataException(at, "the data ends where a value was expected");
                char c = Peek();
                switch (c)
                {
                    case '{': return ReadMap(depth);
                    case '[': return ReadList(depth);
                    case '"': return DataNode.String(ReadString(), at);
                    case '\'':
                        throw new DataException(at, "JSON text needs double quotes (\"...\"), not single quotes");
                }
                if (c == '-' || c == '+' || (c >= '0' && c <= '9') || c == '.')
                    return ReadNumber(at);
                string word = ReadWord();
                switch (word)
                {
                    case "true": return DataNode.Bool(true, at);
                    case "false": return DataNode.Bool(false, at);
                    case "null": return DataNode.Null(at);
                    case "":
                        throw new DataException(at, "unexpected character '" + c + "'");
                    default:
                        throw new DataException(at, "unknown word '" + word + "' (text values need double quotes)");
                }
            }

            private string ReadWord()
            {
                int start = _i;
                while (_i < _s.Length && (char.IsLetterOrDigit(_s[_i]) || _s[_i] == '_'))
                    Advance();
                return _s.Substring(start, _i - start);
            }

            private DataNode ReadMap(int depth)
            {
                DataNode map = DataNode.NewMap(Here());
                Advance(); // {
                while (true)
                {
                    SkipSpace();
                    if (AtEnd)
                        throw new DataException(map.Source, "a { is never closed with }");
                    if (Peek() == '}')
                    {
                        Advance();
                        return map;
                    }
                    SourceSpan keyAt = Here();
                    if (Peek() != '"')
                        throw new DataException(keyAt, Peek() == '\'' ? "keys need double quotes, not single quotes" : "a key in double quotes was expected, found '" + Peek() + "'");
                    string key = ReadString();
                    SkipSpace();
                    if (Peek() != ':')
                        throw new DataException(Here(), "':' expected after the key \"" + key + "\"");
                    Advance();
                    DataNode value = ReadValue(depth + 1);
                    if (!map.Put(key, value, keyAt))
                        throw new DataException(keyAt, "the key \"" + key + "\" appears twice in the same map");
                    SkipSpace();
                    if (Peek() == ',')
                    {
                        Advance();
                        continue;
                    }
                    if (Peek() == '}')
                        continue;
                    throw new DataException(Here(), "',' or '}' expected after the value of \"" + key + "\"");
                }
            }

            private DataNode ReadList(int depth)
            {
                DataNode list = DataNode.NewList(Here());
                Advance(); // [
                while (true)
                {
                    SkipSpace();
                    if (AtEnd)
                        throw new DataException(list.Source, "a [ is never closed with ]");
                    if (Peek() == ']')
                    {
                        Advance();
                        return list;
                    }
                    list.Add(ReadValue(depth + 1));
                    SkipSpace();
                    if (Peek() == ',')
                    {
                        Advance();
                        continue;
                    }
                    if (Peek() == ']')
                        continue;
                    throw new DataException(Here(), "',' or ']' expected in the list");
                }
            }

            private string ReadString()
            {
                SourceSpan start = Here();
                Advance(); // "
                var sb = new StringBuilder();
                while (true)
                {
                    if (AtEnd)
                        throw new DataException(start, "a text value is never closed with \"");
                    char c = _s[_i];
                    if (c == '"')
                    {
                        Advance();
                        return sb.ToString();
                    }
                    if (c == '\n')
                        throw new DataException(start, "a text value runs past the end of its line (missing \"?)");
                    if (c == '\\')
                    {
                        Advance();
                        if (AtEnd)
                            break;
                        char e = _s[_i];
                        Advance();
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_i + 4 > _s.Length)
                                    throw new DataException(Here(), "\\u needs four hex digits");
                                string hex = _s.Substring(_i, 4);
                                if (!int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                    throw new DataException(Here(), "\\u needs four hex digits, found '" + hex + "'");
                                for (int k = 0; k < 4; k++)
                                    Advance();
                                sb.Append((char)code);
                                break;
                            default:
                                throw new DataException(Here(), "unknown escape \\" + e + " (a Windows path needs \\\\ or /)");
                        }
                        continue;
                    }
                    sb.Append(c);
                    Advance();
                }
                throw new DataException(start, "a text value is never closed with \"");
            }

            private DataNode ReadNumber(SourceSpan at)
            {
                int start = _i;
                while (_i < _s.Length && "+-0123456789.eE".IndexOf(_s[_i]) >= 0)
                    Advance();
                string token = _s.Substring(start, _i - start);
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) || double.IsNaN(value) || double.IsInfinity(value))
                    throw new DataException(at, "'" + token + "' is not a number");
                return DataNode.Number(value, at);
            }
        }

        // ---- writer

        /// <summary>indent &lt; 0: one line.</summary>
        public static void Write(DataNode node, StringBuilder sb, int indent)
        {
            switch (node.Kind)
            {
                case DataKind.Null: sb.Append("null"); break;
                case DataKind.Bool: sb.Append(node.AsBool ? "true" : "false"); break;
                case DataKind.Number: sb.Append(DataNode.FormatNumber(node.AsNumber)); break;
                case DataKind.String: WriteString(node.AsString, sb); break;
                case DataKind.List:
                    if (node.Count == 0)
                    {
                        sb.Append("[]");
                        break;
                    }
                    bool flat = indent < 0 || AllScalars(node);
                    sb.Append('[');
                    for (int i = 0; i < node.Count; i++)
                    {
                        if (i > 0)
                            sb.Append(flat ? ", " : ",");
                        if (!flat)
                            NewLine(sb, indent + 1);
                        Write(node.Items[i], sb, indent < 0 ? -1 : indent + 1);
                    }
                    if (!flat)
                        NewLine(sb, indent);
                    sb.Append(']');
                    break;
                default:
                    if (node.Count == 0)
                    {
                        sb.Append("{}");
                        break;
                    }
                    sb.Append('{');
                    for (int i = 0; i < node.Count; i++)
                    {
                        if (i > 0)
                            sb.Append(indent < 0 ? ", " : ",");
                        if (indent >= 0)
                            NewLine(sb, indent + 1);
                        WriteString(node.Entries[i].Key, sb);
                        sb.Append(": ");
                        Write(node.Entries[i].Value, sb, indent < 0 ? -1 : indent + 1);
                    }
                    if (indent >= 0)
                        NewLine(sb, indent);
                    sb.Append('}');
                    break;
            }
        }

        private static bool AllScalars(DataNode list)
        {
            foreach (DataNode item in list.Items)
                if (item.Kind == DataKind.List || item.Kind == DataKind.Map)
                    return false;
            return true;
        }

        private static void NewLine(StringBuilder sb, int indent)
        {
            sb.Append('\n');
            sb.Append(' ', indent * 2);
        }

        public static void WriteString(string s, StringBuilder sb)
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
    }
}
