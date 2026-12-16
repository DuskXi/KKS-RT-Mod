// KKS RT Bridge SDK: the JSON Schema of rule files, with the parameter names (set / default / force) and the condition
// vocabulary (when) filled in, so an editor completes "roughness" and "names" and shows their ranges and meaning.
//   KKSRT.Tool schema sdk\schema\kksrt-rules-1.schema.json

using System;
using KKSRT.Sdk.Data;
using KKSRT.Sdk.Materials.Engine;

namespace KKSRT.Sdk.Materials
{
    public static class RuleSchemas
    {
        public static DataNode Build()
        {
            Model.CustomSchemas["params"] = ParamsSchema;
            Model.CustomSchemas["conditions"] = ConditionsSchema;
            return Model.JsonSchema(typeof(RuleFileModel), "https://kksrt.invalid/schema/rules-1.json", "KKS RT Bridge rule pack file (kksrt: rules/1)");
        }

        private static DataNode Str(string s) => DataNode.String(s);

        private static DataNode Map(params object[] kv)
        {
            DataNode m = DataNode.NewMap();
            for (int i = 0; i < kv.Length; i += 2)
                m.Put((string)kv[i], kv[i + 1] as DataNode ?? (kv[i + 1] is string s ? Str(s) : kv[i + 1] is bool b ? DataNode.Bool(b) : DataNode.Number(Convert.ToDouble(kv[i + 1]))));
            return m;
        }

        private static DataNode List(params DataNode[] items)
        {
            DataNode l = DataNode.NewList();
            foreach (DataNode i in items)
                l.Add(i);
            return l;
        }

        private static DataNode ParamsSchema()
        {
            DataNode props = DataNode.NewMap();
            foreach (ParamInfo p in Params.All)
                props.Put(p.Name, ParamSchema(p, p.DocZh + (p.Unit.Length > 0 ? "（" + p.Unit + "）" : "") + (p.Status == ParamStatus.Reserved ? " 预留：暂不影响画面。" : "")));
            Dialect gltf = Params.FindDialect("gltf");
            foreach (string alias in gltf.Names)
            {
                gltf.TryTranslate(alias, out string canonical, out _);
                ParamInfo p = Params.Find(canonical);
                if (p != null && !props.Has(alias))
                    props.Put(alias, ParamSchema(p, "glTF 全名，同 " + canonical));
            }
            return Map("type", "object", "description", "参数名: 值（参数表见 docs/materials/参数表.md）", "properties", props,
                       "additionalProperties", Map("description", "其他插件注册的参数（prefix.name）"));
        }

        private static DataNode ParamSchema(ParamInfo p, string doc)
        {
            DataNode s;
            switch (p.Type)
            {
                case ParamType.Number:
                    s = Map("type", "number");
                    if (!double.IsInfinity(p.Min)) s.Put("minimum", DataNode.Number(p.Min));
                    if (!double.IsInfinity(p.Max)) s.Put("maximum", DataNode.Number(p.Max));
                    break;
                case ParamType.Color3:
                case ParamType.Color4:
                    s = Map("anyOf", List(Map("type", "number", "description", "灰色"),
                        Map("type", "array", "items", Map("type", "number"), "minItems", 3, "maxItems", p.Type == ParamType.Color3 ? 3 : 4)));
                    break;
                case ParamType.Bool: s = Map("type", "boolean"); break;
                case ParamType.Text: s = Map("type", "string"); break;
                case ParamType.Enum:
                    DataNode values = DataNode.NewList();
                    foreach (string v in p.EnumValues)
                        values.Add(Str(v));
                    s = Map("enum", values);
                    break;
                default:
                    s = p.Name == Params.AtlasParts ? Map("type", "array", "items", AtlasPartSchema()) : DataNode.NewMap();
                    break;
            }
            s.Put("description", Str(doc));
            return s;
        }

        private static DataNode AtlasPartSchema()
        {
            DataNode range = Map("type", "array", "items", Map("type", "number"), "minItems", 2, "maxItems", 2);
            return Map("type", "object", "required", List(Str("rect"), Str("roughness")), "properties", Map(
                "label", Map("type", "string"),
                "rect", Map("type", "array", "items", Map("type", "number"), "minItems", 4, "maxItems", 4, "description", "x0, y0, x1, y1：图片文件里的像素，从上往下数"),
                "size", Map("type", "number", "description", "rect 所在的图片尺寸（默认 1024）"),
                "luminance", range, "blueMinusRed", range,
                "roughness", Map("type", "number", "minimum", 0, "maximum", 1, "description", "网格法线朝向那一面的粗糙度"),
                "backRoughness", Map("type", "number", "minimum", 0, "maximum", 1, "description", "背面的粗糙度（不写 = 同正面）"),
                "metallic", Map("type", "number", "minimum", 0, "maximum", 1),
                "transmission", Map("type", "number", "minimum", 0, "maximum", 1)));
        }

        private static DataNode Text(string doc, string defaultWay)
        {
            DataNode way = Map("type", "object", "properties", Map(
                "words", Map("description", "按词：名字切成词、去掉词尾数字；关键字等于一个词，或（5 个字母以上）是词的一部分；含数字或 _ 的关键字在整个名字里找"),
                "contains", Map("description", "名字里任意位置出现"), "equals", Map("description", "整个名字相等"),
                "startsWith", Map("description", "以它开头"), "glob", Map("description", "通配符 * ?"), "regex", Map("description", "正则表达式"),
                "caseSensitive", Map("type", "boolean")));
            return Map("description", doc + "（默认方式：" + defaultWay + "）", "anyOf",
                List(Map("type", "string"), Map("type", "array", "items", Map("type", "string")), way));
        }

        private static DataNode Compare(string doc) =>
            Map("description", doc + "（\"> 0.5\"、\">= 0.75\"、\"== 0\"、exists、missing，或直接写数字）", "anyOf",
                List(Map("type", "number"), Map("type", "boolean"), Map("type", "string", "pattern", @"^\s*((>=|<=|==|!=|>|<|=)?\s*[-+]?[0-9]*\.?[0-9]+([eE][-+]?[0-9]+)?|exists|missing)\s*$")));

        private static DataNode ConditionsSchema()
        {
            DataNode self = Map("$ref", "#/$defs/conditions");
            DataNode compares = Map("type", "object", "additionalProperties", Compare("比较"));
            return Map("type", "object", "description", "条件：每个键都要成立。不认识的条件会让规则停用（并警告）。", "properties", Map(
                "names", Text("名字：按组的 names 顺序（默认先材质名、再贴图名、再物件名）", "words"),
                "material", Text("材质名", "words"), "texture", Text("主贴图名", "words"), "renderer", Text("网格物体名", "words"), "map", Text("场景名", "words"),
                "shader", Text("现在的着色器", "glob"), "originalShader", Text("换之前的着色器", "glob"), "target", Text("换成的统一着色器（MainItemPlus…）", "glob"),
                "family", Text("着色器族：kk vplus kkuts pbr", "glob"), "part", Text("部位：face body other", "glob"), "kind", Text("map character item", "glob"),
                "shading", Text("physical anime", "glob"), "mode", Text("title main freeh maker studio video", "glob"), "mod", Text("mod 的 GUID", "glob"),
                "queue", Compare("渲染队列"), "mapNo", Compare("地图编号"), "overlay", Map("type", "boolean", "description", "叠加层"),
                "time", Text("游戏时段（Daytime、Evening、Night……，主线游戏）", "glob"), "mapAsset", Text("地图的场景资源名，如 AquariumOutside", "glob"),
                "card", Text("人物材质所属的角色卡的键（卡内规则包的范围，由桥填）", "glob"),
                "night", Map("type", "boolean", "description", "桥接自己判断的夜晚"), "indoors", Map("type", "boolean", "description", "室内地图"),
                "props", Map("type", "object", "description", "材质属性: 比较", "additionalProperties", Compare("属性值")),
                "asset", Map("type", "object", "description", "PBR 卡换着色器前的值：metallic smoothness metallicMap", "properties",
                    Map("metallic", Compare("金属度"), "smoothness", Compare("光滑度"), "metallicMap", Compare("有没有金属贴图")), "additionalProperties", Compare("值")),
                "fact", Map("type", "object", "description", "任意事实: 文本匹配或比较（给以后的新事实）", "additionalProperties", true),
                "keyword", Map("anyOf", List(Map("type", "string"), Map("type", "array", "items", Map("type", "string"))), "description", "启用的着色器关键字（都要有）"),
                "class", Text("已定下的人物类别 cloth skin face hair leather metal gem sheer", "equals"),
                "param", Map("type", "object", "description", "已定下的参数: 文本匹配或比较", "additionalProperties", true),
                "tagged", Map("anyOf", List(Map("type", "string"), Map("type", "array", "items", Map("type", "string"))), "description", "前面命中的规则带这个标签"),
                "any", Map("type", "array", "items", self, "description", "任一成立"),
                "all", Map("type", "array", "items", self, "description", "全部成立"),
                "not", Map("$ref", "#/$defs/conditions", "description", "不成立")),
                "patternProperties", Map("^x-", DataNode.NewMap()),
                "additionalProperties", Map("description", "不认识的条件：规则会停用"));
        }
    }
}
