// KKS RT Bridge SDK: declared data models, in the spirit of Python's Pydantic. A model is a plain class whose fields carry
// [Field] attributes (key, required, range, pattern, aliases, the version it appeared in, a description). Model.Bind turns a
// DataNode (from JSON or YAML) into the class: converts and checks every value, fills defaults, and collects every problem
// with its file:line and path instead of stopping at the first. The same declarations give the JSON Schema (for editors'
// completion and for generating Python / Rust / C++ types), so the rules for a file live in one place.
//
// Forward compatibility is built in: keys a model does not know are reported as warnings (with a "did you mean" hint) and
// skipped, never fatal, so a pack written for a newer version still loads; keys starting with "x-" are free for anyone's
// own use and never reported.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace KKSRT.Sdk.Data
{
    public enum ExtraKeys
    {
        Ignore, // unknown keys skipped silently
        Warn,   // reported as warnings and skipped (default)
        Forbid, // reported as errors
    }

    [AttributeUsage(AttributeTargets.Class)]
    public sealed class ModelAttribute : Attribute
    {
        public string Title;
        public string Doc;
        public ExtraKeys Extra = ExtraKeys.Warn;
    }

    [AttributeUsage(AttributeTargets.Field)]
    public sealed class FieldAttribute : Attribute
    {
        public readonly string Key;
        public bool Required;
        public double Min = double.NaN, Max = double.NaN;
        public string Pattern;
        public string[] Aliases;
        public string Doc;
        public string Since = "1.0";
        /// <summary>A single value is accepted where a list is declared ("names: tatami" = "names: [tatami]").</summary>
        public bool OneOrMany;
        /// <summary>For free-form fields (DataNode): the name of a schema in Model.CustomSchemas that describes them.</summary>
        public string Schema;

        public FieldAttribute(string key)
        {
            Key = key;
        }
    }

    /// <summary>The name an enum member has in files (default: its own name in lower case).</summary>
    [AttributeUsage(AttributeTargets.Field)]
    public sealed class DataNameAttribute : Attribute
    {
        public readonly string Name;

        public DataNameAttribute(string name)
        {
            Name = name;
        }
    }

    /// <summary>Base of every model: where it was read from, and the keys it did not know (kept for tools).</summary>
    public abstract class DataModel
    {
        public SourceSpan Source = SourceSpan.None;
        public DataNode Raw;
    }

    /// <summary>Cross-field checks after binding (Pydantic's validators).</summary>
    public interface IValidatedModel
    {
        void Validate(ModelContext context);
    }

    public sealed class ModelContext
    {
        public readonly List<DataError> Errors;
        public string Path;
        public DataNode Node;

        public ModelContext(List<DataError> errors)
        {
            Errors = errors;
        }

        public void Error(string message, DataNode at = null, string subPath = null) =>
            Errors.Add(new DataError((at ?? Node)?.Source, Join(Path, subPath), message));

        public void Warn(string message, DataNode at = null, string subPath = null) =>
            Errors.Add(new DataError((at ?? Node)?.Source, Join(Path, subPath), message, true));

        internal static string Join(string path, string sub) =>
            string.IsNullOrEmpty(sub) ? path ?? "" : string.IsNullOrEmpty(path) ? sub : sub.StartsWith("[", StringComparison.Ordinal) ? path + sub : path + "." + sub;
    }

    public static class Model
    {
        private sealed class FieldSpec
        {
            internal FieldInfo Member;
            internal FieldAttribute Attr;
        }

        private static readonly Dictionary<Type, List<FieldSpec>> Specs = new Dictionary<Type, List<FieldSpec>>();

        private static List<FieldSpec> SpecsOf(Type type)
        {
            lock (Specs)
            {
                if (Specs.TryGetValue(type, out List<FieldSpec> cached))
                    return cached;
                var list = new List<FieldSpec>();
                foreach (FieldInfo f in type.GetFields(BindingFlags.Public | BindingFlags.Instance))
                {
                    var attr = (FieldAttribute)Attribute.GetCustomAttribute(f, typeof(FieldAttribute));
                    if (attr != null)
                        list.Add(new FieldSpec { Member = f, Attr = attr });
                }
                Specs[type] = list;
                return list;
            }
        }

        public static T Bind<T>(DataNode node, List<DataError> errors, string path = "") where T : DataModel, new() =>
            (T)BindModel(typeof(T), node, errors, path);

        public static object BindModel(Type type, DataNode node, List<DataError> errors, string path)
        {
            var model = (DataModel)Activator.CreateInstance(type);
            model.Source = node?.Source ?? SourceSpan.None;
            model.Raw = node;
            if (node == null || node.Kind != DataKind.Map)
            {
                errors.Add(new DataError(node?.Source, path, "a map (key: value pairs) was expected" + (node != null ? ", found " + node.KindName + " " + node.Describe() : "")));
                return model;
            }
            var meta = (ModelAttribute)Attribute.GetCustomAttribute(type, typeof(ModelAttribute));
            ExtraKeys extra = meta?.Extra ?? ExtraKeys.Warn;
            List<FieldSpec> specs = SpecsOf(type);
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (FieldSpec spec in specs)
            {
                known.Add(spec.Attr.Key);
                if (spec.Attr.Aliases != null)
                    foreach (string a in spec.Attr.Aliases)
                        known.Add(a);
            }
            foreach (FieldSpec spec in specs)
            {
                string key = spec.Attr.Key;
                DataNode value = node[key];
                if (value == null && spec.Attr.Aliases != null)
                    foreach (string alias in spec.Attr.Aliases)
                        if ((value = node[alias]) != null)
                        {
                            key = alias;
                            break;
                        }
                string fieldPath = ModelContext.Join(path, spec.Attr.Key);
                if (value == null)
                {
                    if (spec.Attr.Required)
                        errors.Add(new DataError(node.Source, fieldPath, "required, but missing"));
                    continue;
                }
                if (value.IsNull && !spec.Attr.Required)
                    continue;
                object converted = Convert(spec.Member.FieldType, value, spec.Attr, errors, fieldPath);
                if (converted != null)
                    spec.Member.SetValue(model, converted);
            }
            if (extra != ExtraKeys.Ignore)
                foreach (KeyValuePair<string, DataNode> entry in node.Entries)
                {
                    // "x-" is anyone's own; "$" keys are editors' ("$schema": which JSON Schema checks the file)
                    if (known.Contains(entry.Key) || entry.Key.StartsWith("x-", StringComparison.Ordinal) || entry.Key.StartsWith("$", StringComparison.Ordinal))
                        continue;
                    string hint = Closest(entry.Key, known);
                    errors.Add(new DataError(node.KeySource(entry.Key), ModelContext.Join(path, entry.Key),
                        "unknown key" + (hint != null ? " (did you mean '" + hint + "'?)" : "") +
                        (extra == ExtraKeys.Warn ? "; skipped (a newer version may know it; keys starting with x- are never reported)" : ""),
                        extra == ExtraKeys.Warn));
                }
            if (model is IValidatedModel validated)
                validated.Validate(new ModelContext(errors) { Path = path, Node = node });
            return model;
        }

        private static object Convert(Type type, DataNode value, FieldAttribute attr, List<DataError> errors, string path)
        {
            Type nullable = Nullable.GetUnderlyingType(type);
            if (nullable != null)
                type = nullable;
            if (type == typeof(DataNode))
                return value;
            if (type == typeof(string))
            {
                if (value.Kind == DataKind.String || value.Kind == DataKind.Number || value.Kind == DataKind.Bool)
                {
                    string s = value.Kind == DataKind.String ? value.AsString : value.Kind == DataKind.Number ? DataNode.FormatNumber(value.AsNumber) : value.AsBool ? "true" : "false";
                    if (attr != null && attr.Pattern != null && !Regex.IsMatch(s, attr.Pattern))
                    {
                        errors.Add(new DataError(value.Source, path, "\"" + s + "\" does not have the expected form (" + attr.Pattern + ")"));
                        return null;
                    }
                    return s;
                }
                return Wrong(value, "text", errors, path);
            }
            if (type == typeof(bool))
            {
                if (value.Kind == DataKind.Bool)
                    return value.AsBool;
                if (value.Kind == DataKind.String)
                {
                    string s = value.AsString.ToLowerInvariant();
                    if (s == "yes" || s == "no" || s == "on" || s == "off" || s == "true" || s == "false")
                    {
                        errors.Add(new DataError(value.Source, path, "write true or false (without quotes), not \"" + value.AsString + "\""));
                        return null;
                    }
                }
                return Wrong(value, "true or false", errors, path);
            }
            if (type == typeof(double) || type == typeof(float) || type == typeof(int) || type == typeof(long))
            {
                if (value.Kind != DataKind.Number)
                    return Wrong(value, type == typeof(int) || type == typeof(long) ? "a whole number" : "a number", errors, path);
                double n = value.AsNumber;
                if (attr != null && !double.IsNaN(attr.Min) && n < attr.Min)
                {
                    errors.Add(new DataError(value.Source, path, DataNode.FormatNumber(n) + " is below the lowest allowed value " + DataNode.FormatNumber(attr.Min)));
                    return null;
                }
                if (attr != null && !double.IsNaN(attr.Max) && n > attr.Max)
                {
                    errors.Add(new DataError(value.Source, path, DataNode.FormatNumber(n) + " is above the highest allowed value " + DataNode.FormatNumber(attr.Max)));
                    return null;
                }
                if (type == typeof(double))
                    return n;
                if (type == typeof(float))
                    return (float)n;
                if (Math.Floor(n) != n)
                {
                    errors.Add(new DataError(value.Source, path, DataNode.FormatNumber(n) + " is not a whole number"));
                    return null;
                }
                return type == typeof(int) ? (object)(int)n : (long)n;
            }
            if (type.IsEnum)
            {
                if (value.Kind != DataKind.String)
                    return Wrong(value, "one of " + string.Join(", ", EnumNames(type)), errors, path);
                foreach (FieldInfo f in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                    if (string.Equals(EnumName(f), value.AsString, StringComparison.OrdinalIgnoreCase))
                        return f.GetValue(null);
                string hint = Closest(value.AsString, EnumNames(type));
                errors.Add(new DataError(value.Source, path, "\"" + value.AsString + "\" is not one of " + string.Join(", ", EnumNames(type)) + (hint != null ? " (did you mean '" + hint + "'?)" : "")));
                return null;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                Type item = type.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(type);
                if (value.Kind != DataKind.List)
                {
                    if (attr != null && attr.OneOrMany)
                    {
                        object one = Convert(item, value, null, errors, path);
                        if (one != null)
                            list.Add(one);
                        return list;
                    }
                    return Wrong(value, "a list", errors, path);
                }
                for (int i = 0; i < value.Count; i++)
                {
                    object converted = Convert(item, value.Items[i], null, errors, path + "[" + i + "]");
                    if (converted != null)
                        list.Add(converted);
                }
                return list;
            }
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>) && type.GetGenericArguments()[0] == typeof(string))
            {
                if (value.Kind != DataKind.Map)
                    return Wrong(value, "a map", errors, path);
                Type item = type.GetGenericArguments()[1];
                var dict = (IDictionary)Activator.CreateInstance(type);
                foreach (KeyValuePair<string, DataNode> e in value.Entries)
                {
                    object converted = Convert(item, e.Value, null, errors, ModelContext.Join(path, e.Key));
                    if (converted != null)
                        dict[e.Key] = converted;
                }
                return dict;
            }
            if (typeof(DataModel).IsAssignableFrom(type))
                return BindModel(type, value, errors, path);
            errors.Add(new DataError(value.Source, path, "internal: unsupported field type " + type.Name));
            return null;
        }

        private static object Wrong(DataNode value, string expected, List<DataError> errors, string path)
        {
            errors.Add(new DataError(value.Source, path, expected + " was expected, found " + value.KindName + " " + value.Describe()));
            return null;
        }

        public static string EnumName(FieldInfo member)
        {
            var named = (DataNameAttribute)Attribute.GetCustomAttribute(member, typeof(DataNameAttribute));
            return named != null ? named.Name : member.Name.ToLowerInvariant();
        }

        public static List<string> EnumNames(Type type)
        {
            var names = new List<string>();
            foreach (FieldInfo f in type.GetFields(BindingFlags.Public | BindingFlags.Static))
                names.Add(EnumName(f));
            return names;
        }

        /// <summary>The known name nearest to a misspelt one (edit distance ≤ 2 or a third of its length), or null.</summary>
        public static string Closest(string word, IEnumerable<string> known)
        {
            string best = null;
            int bestDistance = int.MaxValue;
            foreach (string k in known)
            {
                int d = Distance(word.ToLowerInvariant(), k.ToLowerInvariant());
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = k;
                }
            }
            return best != null && bestDistance <= Math.Max(2, word.Length / 3) && bestDistance > 0 ? best : null;
        }

        private static int Distance(string a, string b)
        {
            var d = new int[a.Length + 1, b.Length + 1];
            for (int i = 0; i <= a.Length; i++)
                d[i, 0] = i;
            for (int j = 0; j <= b.Length; j++)
                d[0, j] = j;
            for (int i = 1; i <= a.Length; i++)
                for (int j = 1; j <= b.Length; j++)
                    d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            return d[a.Length, b.Length];
        }

        // ---- JSON Schema (draft 2020-12) from the declarations

        /// <summary>Schemas for free-form fields ([Field(Schema = "name")]), supplied by whoever knows their shape
        /// (the parameter table, the condition vocabulary).</summary>
        public static readonly Dictionary<string, Func<DataNode>> CustomSchemas = new Dictionary<string, Func<DataNode>>(StringComparer.Ordinal);

        public static DataNode JsonSchema(Type root, string id, string title)
        {
            DataNode schema = DataNode.NewMap();
            schema.Put("$schema", DataNode.String("https://json-schema.org/draft/2020-12/schema"));
            schema.Put("$id", DataNode.String(id));
            schema.Put("title", DataNode.String(title));
            var defs = new Dictionary<Type, DataNode> { [root] = null };
            var custom = new Dictionary<string, DataNode>(StringComparer.Ordinal);
            _custom = custom;
            DataNode body = ObjectSchema(root, defs);
            foreach (KeyValuePair<string, DataNode> e in body.Entries)
                schema.Put(e.Key, e.Value);
            DataNode defsNode = DataNode.NewMap();
            foreach (KeyValuePair<Type, DataNode> d in defs)
                if (d.Key != root && d.Value != null)
                    defsNode.Put(d.Key.Name, d.Value);
            foreach (KeyValuePair<string, DataNode> c in custom)
                defsNode.Put(c.Key, c.Value);
            if (defsNode.Count > 0)
                schema.Put("$defs", defsNode);
            _custom = null;
            return schema;
        }

        [ThreadStatic] private static Dictionary<string, DataNode> _custom;

        private static DataNode SchemaOf(Type type, Dictionary<Type, DataNode> defs, FieldAttribute attr)
        {
            Type nullable = Nullable.GetUnderlyingType(type);
            if (nullable != null)
                type = nullable;
            DataNode s = DataNode.NewMap();
            if (attr?.Doc != null)
                s.Put("description", DataNode.String(attr.Doc));
            if (type == typeof(string))
            {
                s.Put("type", DataNode.String("string"));
                if (attr?.Pattern != null)
                    s.Put("pattern", DataNode.String(attr.Pattern));
            }
            else if (type == typeof(bool))
                s.Put("type", DataNode.String("boolean"));
            else if (type == typeof(int) || type == typeof(long))
                s.Put("type", DataNode.String("integer"));
            else if (type == typeof(double) || type == typeof(float))
                s.Put("type", DataNode.String("number"));
            else if (type.IsEnum)
            {
                DataNode values = DataNode.NewList();
                foreach (string n in EnumNames(type))
                    values.Add(DataNode.String(n));
                s.Put("enum", values);
            }
            else if (type == typeof(DataNode))
            {
                // free-form (conditions, parameter maps): a schema supplied for it, if any
                if (attr?.Schema != null && CustomSchemas.TryGetValue(attr.Schema, out Func<DataNode> make) && _custom != null)
                {
                    if (!_custom.ContainsKey(attr.Schema))
                    {
                        _custom[attr.Schema] = null;
                        _custom[attr.Schema] = make();
                    }
                    s.Put("$ref", DataNode.String("#/$defs/" + attr.Schema));
                }
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            {
                DataNode list = DataNode.NewMap();
                list.Put("type", DataNode.String("array"));
                list.Put("items", SchemaOf(type.GetGenericArguments()[0], defs, null));
                if (attr != null && attr.OneOrMany)
                {
                    DataNode any = DataNode.NewList();
                    any.Add(list);
                    any.Add(SchemaOf(type.GetGenericArguments()[0], defs, null));
                    s.Put("anyOf", any);
                }
                else
                    foreach (KeyValuePair<string, DataNode> e in list.Entries)
                        s.Put(e.Key, e.Value);
            }
            else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                s.Put("type", DataNode.String("object"));
                s.Put("additionalProperties", SchemaOf(type.GetGenericArguments()[1], defs, null));
            }
            else if (typeof(DataModel).IsAssignableFrom(type))
            {
                if (!defs.ContainsKey(type))
                {
                    defs[type] = null; // recursion guard
                    defs[type] = ObjectSchema(type, defs);
                }
                s.Put("$ref", DataNode.String("#/$defs/" + type.Name));
            }
            if (attr != null)
            {
                if (!double.IsNaN(attr.Min))
                    s.Put("minimum", DataNode.Number(attr.Min));
                if (!double.IsNaN(attr.Max))
                    s.Put("maximum", DataNode.Number(attr.Max));
            }
            return s;
        }

        private static DataNode ObjectSchema(Type type, Dictionary<Type, DataNode> defs)
        {
            var meta = (ModelAttribute)Attribute.GetCustomAttribute(type, typeof(ModelAttribute));
            DataNode s = DataNode.NewMap();
            s.Put("type", DataNode.String("object"));
            if (meta?.Doc != null)
                s.Put("description", DataNode.String(meta.Doc));
            DataNode props = DataNode.NewMap();
            DataNode required = DataNode.NewList();
            foreach (FieldSpec spec in SpecsOf(type))
            {
                props.Put(spec.Attr.Key, SchemaOf(spec.Member.FieldType, defs, spec.Attr));
                if (spec.Attr.Required)
                    required.Add(DataNode.String(spec.Attr.Key));
            }
            s.Put("properties", props);
            if (required.Count > 0)
                s.Put("required", required);
            DataNode pattern = DataNode.NewMap();
            pattern.Put("^x-", DataNode.NewMap());
            s.Put("patternProperties", pattern);
            // unknown keys are allowed (forward compatibility) unless the model forbids them
            s.Put("additionalProperties", DataNode.Bool(meta == null || meta.Extra != ExtraKeys.Forbid));
            return s;
        }

        public static string Number(double value) => value.ToString("R", CultureInfo.InvariantCulture);
    }
}
