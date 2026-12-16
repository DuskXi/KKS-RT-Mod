// KKS RT Bridge SDK: YAML files into the same DataNode tree as JSON (YamlDotNet 18, MIT, does the parsing).
//
// Plain (unquoted) values are typed by the YAML 1.2 core schema only: true / false, null / ~, numbers. YAML 1.1's
// "yes", "no", "on", "off" stay text (Norway's country code "no" does not turn into false), and a key that should be a
// switch reports "write true or false" instead of silently reading the wrong thing.

using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace KKSRT.Sdk.Data
{
    public static class Yaml
    {
        private static readonly Regex IntRx = new Regex(@"^[-+]?[0-9]+$");
        private static readonly Regex HexRx = new Regex(@"^0x[0-9a-fA-F]+$");
        private static readonly Regex FloatRx = new Regex(@"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$");

        public static DataNode Parse(string text, string file = null)
        {
            var stream = new YamlStream();
            try
            {
                stream.Load(new StringReader(text ?? ""));
            }
            catch (YamlException e)
            {
                string message = e.InnerException != null && e.InnerException.Message.IndexOf("same key", StringComparison.OrdinalIgnoreCase) >= 0
                    ? "a key appears twice in the same map"
                    : Clean(e.Message);
                throw new DataException(new SourceSpan(file, (int)e.Start.Line, (int)e.Start.Column), message);
            }
            catch (ArgumentException e) when (e.Message.IndexOf("same key", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new DataException(new SourceSpan(file, 0, 0), "a key appears twice in the same map");
            }
            if (stream.Documents.Count == 0)
                throw new DataException(new SourceSpan(file, 1, 1), "the file is empty");
            if (stream.Documents.Count > 1)
                throw new DataException(Span(stream.Documents[1].RootNode, file), "only one YAML document per file (a second '---' starts another)");
            return Convert(stream.Documents[0].RootNode, file, 0);
        }

        // YamlDotNet's messages start with "(Line: 3, Col: 5, Idx: 20) - (Line: ...): "
        private static string Clean(string message)
        {
            int cut = message.IndexOf("): ", StringComparison.Ordinal);
            return cut >= 0 && message.StartsWith("(", StringComparison.Ordinal) ? message.Substring(cut + 3) : message;
        }

        private static SourceSpan Span(YamlNode node, string file) => new SourceSpan(file, (int)node.Start.Line, (int)node.Start.Column);

        private static DataNode Convert(YamlNode node, string file, int depth)
        {
            if (depth > 200)
                throw new DataException(Span(node, file), "nested too deep");
            SourceSpan at = Span(node, file);
            switch (node)
            {
                case YamlMappingNode map:
                {
                    DataNode result = DataNode.NewMap(at);
                    foreach (var entry in map.Children)
                    {
                        if (!(entry.Key is YamlScalarNode key))
                            throw new DataException(Span(entry.Key, file), "keys must be plain text");
                        if (key.Value == "<<")
                            throw new DataException(Span(key, file), "YAML merge keys (<<) are not supported: write the keys out");
                        if (!result.Put(key.Value ?? "", Convert(entry.Value, file, depth + 1), Span(key, file)))
                            throw new DataException(Span(key, file), "the key \"" + key.Value + "\" appears twice in the same map");
                    }
                    return result;
                }
                case YamlSequenceNode sequence:
                {
                    DataNode result = DataNode.NewList(at);
                    foreach (YamlNode item in sequence.Children)
                        result.Add(Convert(item, file, depth + 1));
                    return result;
                }
                case YamlScalarNode scalar:
                    return Scalar(scalar, at);
                default:
                    throw new DataException(at, "unsupported YAML node");
            }
        }

        private static DataNode Scalar(YamlScalarNode scalar, SourceSpan at)
        {
            string value = scalar.Value ?? "";
            string tag = scalar.Tag.IsEmpty ? "" : scalar.Tag.Value;
            if (tag == "tag:yaml.org,2002:str" || scalar.Style != ScalarStyle.Plain)
                return DataNode.String(value, at);
            if (value.Length == 0 || value == "~" || value == "null" || value == "Null" || value == "NULL")
                return DataNode.Null(at);
            if (value == "true" || value == "True" || value == "TRUE")
                return DataNode.Bool(true, at);
            if (value == "false" || value == "False" || value == "FALSE")
                return DataNode.Bool(false, at);
            if (IntRx.IsMatch(value) || FloatRx.IsMatch(value))
            {
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && !double.IsInfinity(number))
                    return DataNode.Number(number, at);
            }
            if (HexRx.IsMatch(value) && long.TryParse(value.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long hex))
                return DataNode.Number(hex, at);
            return DataNode.String(value, at);
        }
    }

    /// <summary>Reads a data file by its extension (.json / .jsonc → JSON, .yaml / .yml → YAML).</summary>
    public static class DataFile
    {
        public static bool IsDataFile(string path)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext == ".json" || ext == ".jsonc" || ext == ".yaml" || ext == ".yml";
        }

        public static DataNode Load(string path)
        {
            string text = File.ReadAllText(path);
            return Parse(text, path, FormatOf(path));
        }

        public static string FormatOf(string path)
        {
            string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            return ext == ".yaml" || ext == ".yml" ? "yaml" : "json";
        }

        /// <summary>format: "json" or "yaml" (anything else: guessed from the first character).</summary>
        public static DataNode Parse(string text, string file, string format)
        {
            if (format == "yaml")
                return Yaml.Parse(text, file);
            if (format == "json")
                return Json.Parse(text, file);
            string trimmed = (text ?? "").TrimStart('﻿', ' ', '\t', '\r', '\n');
            return trimmed.StartsWith("{", StringComparison.Ordinal) || trimmed.StartsWith("[", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal)
                ? Json.Parse(text, file)
                : Yaml.Parse(text, file);
        }
    }
}
