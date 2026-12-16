// KKS RT Bridge SDK: what is known about a material when it is resolved (its "facts"), the layers of the resolution
// chain, and the result (every parameter with every value that was offered for it and where each came from).

using System;
using System.Collections.Generic;
using System.Text;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials
{
    /// <summary>
    /// The resolution chain, lowest first. A higher layer's value wins; within one layer the later one wins.
    /// </summary>
    public static class Layer
    {
        public const int Fallback = 0;        // the engine's last resort
        public const int Learned = 10;        // (later) a neural network's estimate
        public const int Estimate = 20;       // automatic estimators (heuristics)
        public const int Default = 40;        // rule packs: "default:" (used when the asset says nothing)
        public const int Asset = 60;          // the asset's own standard values (Unity Standard _Metallic / _Glossiness, a PBR card's)
        public const int Set = 80;            // rule packs: "set:" (corrects what the asset says)
        public const int AssetExplicit = 90;  // asset values that are unmistakable (bare metal: metallic >= 0.7 on a map)
        public const int Material = 100;      // the material's own _KKSRT_* properties (card / map author, MaterialEditor)
        public const int Force = 110;         // rule packs: "force:" (the player's own overrides, beat even the author's)

        public static string Name(int layer)
        {
            switch (layer)
            {
                case Fallback: return "fallback";
                case Learned: return "learned";
                case Estimate: return "estimate";
                case Default: return "default";
                case Asset: return "asset";
                case Set: return "set";
                case AssetExplicit: return "asset-explicit";
                case Material: return "material";
                case Force: return "force";
                default: return "layer " + layer;
            }
        }

        public static string NameZh(int layer)
        {
            switch (layer)
            {
                case Fallback: return "引擎兜底";
                case Learned: return "神经网络估算";
                case Estimate: return "自动估算";
                case Default: return "规则兜底 (default)";
                case Asset: return "素材标准值";
                case Set: return "规则覆盖 (set)";
                case AssetExplicit: return "素材明确值";
                case Material: return "素材自带 _KKSRT_*";
                case Force: return "强制 (force)";
                default: return "层 " + layer;
            }
        }
    }

    /// <summary>
    /// What is known about one material. Keys are open-ended ("别写太死"): the host adds the facts it has, rules and
    /// plugins read them by name. Frozen (read-only) while the chain runs.
    /// </summary>
    public sealed class MaterialFacts
    {
        // well-known keys (the condition names in rule files)
        public const string Kind = "kind";                 // "map" | "character" | "item" (studio items, later)
        public const string Shader = "shader";             // the shader the material has now
        public const string OriginalShader = "originalShader"; // the shader it had before the bridge switched it
        public const string Family = "family";             // kk | vplus | kkuts | pbr | map-standard | map-item | speedtree ...
        public const string Target = "target";             // characters: the unified shader it is switched to ("MainItemPlus")
        public const string Material = "material";         // the material's name
        public const string Texture = "texture";           // its main texture's name
        public const string Renderer = "renderer";         // the renderer's (mesh object's) name
        public const string Part = "part";                 // characters: face | body | other (hair, clothes, accessory: later)
        public const string Overlay = "overlay";           // a layer drawn again over the last submesh
        public const string Map = "map";                   // the map's name
        public const string MapNo = "mapNo";               // the map's number (1000 and up: mod maps)
        public const string Mod = "mod";                   // the mod (zipmod GUID) the asset comes from, when known
        public const string Queue = "queue";               // render queue
        public const string Shading = "shading";           // physical | anime (the bridge's "characters shaded as the room")
        public const string Mode = "mode";                 // title | main | freeh | maker | studio | video
        // scenes (lights: conditions), rules/1.1
        public const string Time = "time";                 // the game's time of day: Daytime, Evening, Night ... (main game), as the bridge logs it
        public const string Night = "night";               // the bridge's own night decision (its lamps' rules)
        public const string Indoors = "indoors";           // the map is indoors (its MapInfo)
        public const string MapAsset = "mapAsset";         // the map's asset (scene) name, e.g. AquariumOutside
        // rules/1.2: characters: the card the material belongs to (its key, as the bridge forms it: the scope of a card's own pack)
        public const string Card = "card";

        private readonly Dictionary<string, string> _text = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, double> _numbers = new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly HashSet<string> _keywords = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Reads a material property by name (null: the material has none). Set by the host.</summary>
        public Func<string, double?> PropertyReader;
        /// <summary>Reads the name of the texture in a material property (null: none). Set by the host.</summary>
        public Func<string, string> TextureReader;
        /// <summary>The engine object (UnityEngine.Material in the game), for C# plugins that need more than the facts.</summary>
        public object UnityObject;
        /// <summary>The engine's id for the material (Unity instance id), 0 when not from the game.</summary>
        public int Id;

        public bool Frozen { get; private set; }

        public MaterialFacts Freeze()
        {
            Frozen = true;
            return this;
        }

        private void Check()
        {
            if (Frozen)
                throw new InvalidOperationException("the facts are read-only while the chain runs");
        }

        public MaterialFacts Set(string key, string value)
        {
            Check();
            if (value == null)
                _text.Remove(key);
            else
                _text[key] = value;
            return this;
        }

        public MaterialFacts Set(string key, double value)
        {
            Check();
            _numbers[key] = value;
            return this;
        }

        public MaterialFacts Set(string key, bool value) => Set(key, value ? 1.0 : 0.0);

        public MaterialFacts Keyword(string keyword)
        {
            Check();
            _keywords.Add(keyword);
            return this;
        }

        public string Text(string key) => _text.TryGetValue(key, out string v) ? v : null;
        public double? Number(string key) => _numbers.TryGetValue(key, out double v) ? v : (double?)null;
        public bool Flag(string key) => _numbers.TryGetValue(key, out double v) && v != 0.0;
        public bool HasKeyword(string keyword) => _keywords.Contains(keyword);
        public bool Has(string key) => _text.ContainsKey(key) || _numbers.ContainsKey(key);

        public IEnumerable<KeyValuePair<string, string>> TextFacts => _text;
        public IEnumerable<KeyValuePair<string, double>> NumberFacts => _numbers;
        public IEnumerable<string> Keywords => _keywords;

        /// <summary>Everything that identifies these facts (the cache key besides the properties read).</summary>
        public string Signature()
        {
            var sb = new StringBuilder();
            var keys = new List<string>(_text.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string k in keys)
                sb.Append(k).Append('=').Append(_text[k]).Append('\u001f');
            keys = new List<string>(_numbers.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string k in keys)
                sb.Append(k).Append('#').Append(_numbers[k].ToString("R")).Append('\u001f');
            var words = new List<string>(_keywords);
            words.Sort(StringComparer.Ordinal);
            foreach (string w in words)
                sb.Append('+').Append(w);
            return sb.ToString();
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            foreach (KeyValuePair<string, string> e in _text)
                sb.Append(e.Key).Append(": ").Append(e.Value).Append('\n');
            foreach (KeyValuePair<string, double> e in _numbers)
                sb.Append(e.Key).Append(": ").Append(Model.Number(e.Value)).Append('\n');
            if (_keywords.Count > 0)
                sb.Append("keywords: ").Append(string.Join(" ", new List<string>(_keywords).ToArray())).Append('\n');
            return sb.ToString();
        }
    }

    /// <summary>One value offered for a parameter, and who offered it.</summary>
    public sealed class Contribution
    {
        public int Layer;
        public ParamValue Value;
        public string PackId;      // rule pack, or null
        public string RuleId;      // rule, or null
        public string StageId;     // code stage, or null
        public SourceSpan Source = SourceSpan.None;
        public string Note;
        public int Sequence;       // order of writing (later wins within a layer)

        public string Origin()
        {
            var sb = new StringBuilder();
            sb.Append(KKSRT.Sdk.Materials.Layer.Name(Layer));
            if (RuleId != null)
                sb.Append(" · rule ").Append(RuleId);
            if (StageId != null)
                sb.Append(" · stage ").Append(StageId);
            if (PackId != null)
                sb.Append(" · pack ").Append(PackId);
            if (Source != null && Source.Line > 0)
                sb.Append(" · ").Append(Source);
            if (!string.IsNullOrEmpty(Note))
                sb.Append(" · ").Append(Note);
            return sb.ToString();
        }
    }

    /// <summary>A rule that matched.</summary>
    public sealed class RuleHit
    {
        public string GroupId, RuleId, Label, PackId, Detail;
        /// <summary>For a names condition: the key that matched and the fact it was found in (material, texture, renderer).</summary>
        public string MatchedKey, MatchedSource;
        public SourceSpan Source = SourceSpan.None;
        public List<string> Tags = new List<string>();
    }

    public sealed class ResolvedMaterial
    {
        public readonly MaterialFacts Facts;
        public readonly Dictionary<string, List<Contribution>> Contributions = new Dictionary<string, List<Contribution>>(StringComparer.Ordinal);
        public readonly List<RuleHit> Hits = new List<RuleHit>();
        public readonly List<string> Notes = new List<string>();
        /// <summary>Material properties read while resolving, with the values seen (the cache is valid while they hold).</summary>
        public readonly List<KeyValuePair<string, double?>> PropertiesRead = new List<KeyValuePair<string, double?>>();
        public readonly List<KeyValuePair<string, string>> TexturesRead = new List<KeyValuePair<string, string>>();
        public string RuleSetVersion;
        public float ResolveMilliseconds;

        public ResolvedMaterial(MaterialFacts facts)
        {
            Facts = facts;
        }

        public Contribution Winner(string param)
        {
            if (!Contributions.TryGetValue(param, out List<Contribution> list) || list.Count == 0)
                return null;
            Contribution best = list[0];
            foreach (Contribution c in list)
                if (c.Layer > best.Layer || (c.Layer == best.Layer && c.Sequence > best.Sequence))
                    best = c;
            return best;
        }

        public ParamValue Get(string param) => Winner(param)?.Value;

        public bool TryGetNumber(string param, out double value)
        {
            ParamValue v = Get(param);
            value = v != null ? v.X : 0.0;
            return v != null && v.Numbers.Length > 0;
        }

        public string GetText(string param) => Get(param)?.Text;

        /// <summary>The value last written at exactly this layer (or null).</summary>
        public Contribution At(string param, int layer)
        {
            if (!Contributions.TryGetValue(param, out List<Contribution> list))
                return null;
            Contribution best = null;
            foreach (Contribution c in list)
                if (c.Layer == layer && (best == null || c.Sequence > best.Sequence))
                    best = c;
            return best;
        }

        public RuleHit HitIn(string groupId)
        {
            foreach (RuleHit h in Hits)
                if (h.GroupId == groupId)
                    return h;
            return null;
        }

        public bool HasTag(string tag)
        {
            foreach (RuleHit h in Hits)
                if (h.Tags.Contains(tag))
                    return true;
            return false;
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            var names = new List<string>(Contributions.Keys);
            names.Sort(StringComparer.Ordinal);
            foreach (string n in names)
            {
                Contribution w = Winner(n);
                sb.Append(n).Append(" = ").Append(w.Value).Append("   (").Append(w.Origin()).Append(")\n");
            }
            foreach (RuleHit h in Hits)
                sb.Append("hit ").Append(h.GroupId).Append(": ").Append(h.RuleId).Append(h.Detail != null ? " " + h.Detail : "").Append('\n');
            foreach (string n in Notes)
                sb.Append("note: ").Append(n).Append('\n');
            return sb.ToString();
        }
    }
}
