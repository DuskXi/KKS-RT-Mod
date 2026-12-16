// KKS RT Bridge SDK: the material parameters (specification "kksrt.material/1").
//
// Names follow glTF 2.0 and its KHR_materials_* extensions with the "Factor" suffix dropped (glTF's roughnessFactor is our
// roughness; the full glTF names are accepted too). Everything glTF has no word for lives under the vendor prefix
// "kksrt." (kksrt.class, kksrt.subsurfaceProfile...). Third parties add their own parameters under their own prefix
// ("mymod.wetness") with MaterialSystem.RegisterParam.
//
// Rules for the future (never broken): a name, once published, keeps its meaning and unit forever; parameters are only
// added; a renamed one stays as an alias; a value outside the range is clamped with a warning, never refused. Other naming
// systems (Unity's smoothness, OpenPBR's specular_roughness) come later as "dialects" that translate into these names.

using System;
using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials
{
    public enum ParamType
    {
        Number,  // one number
        Color3,  // linear RGB
        Color4,  // linear RGBA
        Bool,
        Text,
        Enum,    // one of EnumValues
        Data,    // structured (a list or map, checked by the parameter's own reader)
    }

    public enum ParamStatus
    {
        Active,    // something in the renderer uses it now
        Reserved,  // named, checked and stored, shown in the inspector; no effect yet
    }

    public sealed class ParamInfo
    {
        public string Name;
        public ParamType Type;
        public double Min = double.NegativeInfinity, Max = double.PositiveInfinity;
        public double[] Default = new double[0];
        public string DefaultText;
        public string Unit = "";
        public string Since = "1.0";
        public ParamStatus Status = ParamStatus.Reserved;
        /// <summary>Where it comes from: "glTF core", "KHR_materials_clearcoat", "kksrt", or a third party's prefix.</summary>
        public string Origin = "";
        /// <summary>The full glTF path, for reference ("pbrMetallicRoughness.roughnessFactor").</summary>
        public string GltfName = "";
        public string[] EnumValues;
        public string Doc = "";
        public string DocZh = "";

        public int Components => Type == ParamType.Color3 ? 3 : Type == ParamType.Color4 ? 4 : Type == ParamType.Number || Type == ParamType.Bool ? 1 : 0;
    }

    /// <summary>A parameter's value: up to four numbers, or text, or structured data.</summary>
    public sealed class ParamValue
    {
        public readonly ParamType Type;
        public readonly double[] Numbers;
        public readonly string Text;
        public readonly DataNode Data;

        private ParamValue(ParamType type, double[] numbers, string text, DataNode data)
        {
            Type = type;
            Numbers = numbers ?? new double[0];
            Text = text;
            Data = data;
        }

        public static ParamValue Number(double v) => new ParamValue(ParamType.Number, new[] { v }, null, null);
        public static ParamValue Bool(bool v) => new ParamValue(ParamType.Bool, new[] { v ? 1.0 : 0.0 }, null, null);
        public static ParamValue Color(double r, double g, double b) => new ParamValue(ParamType.Color3, new[] { r, g, b }, null, null);
        public static ParamValue Color(double r, double g, double b, double a) => new ParamValue(ParamType.Color4, new[] { r, g, b, a }, null, null);
        public static ParamValue OfText(string v, ParamType type = ParamType.Text) => new ParamValue(type, null, v ?? "", null);
        public static ParamValue OfData(DataNode v) => new ParamValue(ParamType.Data, null, null, v);

        public double X => Numbers.Length > 0 ? Numbers[0] : 0.0;
        public bool AsBool => X != 0.0;

        public bool SameAs(ParamValue other)
        {
            if (other == null || other.Type != Type || other.Text != Text || other.Numbers.Length != Numbers.Length)
                return false;
            for (int i = 0; i < Numbers.Length; i++)
                if (!Numbers[i].Equals(other.Numbers[i]))
                    return false;
            return Data == null ? other.Data == null : other.Data != null && DataNode.SameData(Data, other.Data);
        }

        public override string ToString()
        {
            switch (Type)
            {
                case ParamType.Text:
                case ParamType.Enum: return Text;
                case ParamType.Bool: return AsBool ? "true" : "false";
                case ParamType.Data: return Data != null ? Data.ToJson(false) : "null";
                case ParamType.Number: return Model.Number(Math.Round(X, 6));
                default:
                    var parts = new string[Numbers.Length];
                    for (int i = 0; i < Numbers.Length; i++)
                        parts[i] = Model.Number(Math.Round(Numbers[i], 6));
                    return "[" + string.Join(", ", parts) + "]";
            }
        }

        public DataNode ToData()
        {
            switch (Type)
            {
                case ParamType.Text:
                case ParamType.Enum: return DataNode.String(Text);
                case ParamType.Bool: return DataNode.Bool(AsBool);
                case ParamType.Number: return DataNode.Number(X);
                case ParamType.Data: return Data ?? DataNode.Null();
                default:
                    DataNode list = DataNode.NewList();
                    foreach (double n in Numbers)
                        list.Add(DataNode.Number(n));
                    return list;
            }
        }
    }

    /// <summary>Old or foreign names that mean one of ours (glTF's "roughnessFactor" = "roughness").</summary>
    public sealed class Dialect
    {
        public readonly string Id;
        private readonly Dictionary<string, KeyValuePair<string, Func<double, double>>> _aliases =
            new Dictionary<string, KeyValuePair<string, Func<double, double>>>(StringComparer.Ordinal);

        public Dialect(string id)
        {
            Id = id;
        }

        public Dialect Alias(string name, string canonical, Func<double, double> convert = null)
        {
            _aliases[name] = new KeyValuePair<string, Func<double, double>>(canonical, convert);
            return this;
        }

        public bool TryTranslate(string name, out string canonical, out Func<double, double> convert)
        {
            if (_aliases.TryGetValue(name, out KeyValuePair<string, Func<double, double>> a))
            {
                canonical = a.Key;
                convert = a.Value;
                return true;
            }
            canonical = null;
            convert = null;
            return false;
        }

        public IEnumerable<string> Names => _aliases.Keys;
    }

    public static class Params
    {
        public const string Spec = "kksrt.material/1";

        // the names the bridge itself reads today
        public const string Roughness = "roughness";
        public const string Metallic = "metallic";
        public const string Transmission = "transmission";
        public const string DiffuseTransmission = "diffuseTransmission";
        public const string Clearcoat = "clearcoat";
        public const string ClearcoatRoughness = "clearcoatRoughness";
        public const string SheenColor = "sheenColor";
        public const string SheenRoughness = "sheenRoughness";
        public const string Class = "kksrt.class";
        public const string AtlasParts = "kksrt.atlasParts";
        public const string SubsurfaceProfile = "kksrt.subsurfaceProfile";
        public const string SubsurfaceThickness = "kksrt.subsurfaceThickness";
        public const string BodyRegion = "kksrt.bodyRegion";
        public const string Ior = "ior";
        public const string SurfaceForShading = "kksrt.surfaceForShading";
        public const string ReflectanceScale = "kksrt.reflectanceScale"; // stage 2 (the skin line, 2026-11-12): the drawn colour to a real reflectance
        public const string Wetting = "kksrt.wetting"; // the liquid line: profiles.wetting by name
        public const string BaseColor = "baseColor";               // 2026-11-12 (creator tools)
        public const string EmissiveStrength = "emissiveStrength"; // 2026-11-12 (creator tools)
        // 2026-11-11, the realistic style (docs/release/写实风格.md): what the material is made of as measured
        public const string AlbedoMin = "kksrt.albedoMin";
        public const string AlbedoMax = "kksrt.albedoMax";
        public const string Relief = "kksrt.relief";

        /// <summary>The character shading classes (KKSUnified.cginc KKSU_CLASS_*), in slot order.</summary>
        public static readonly string[] Classes = { "cloth", "skin", "face", "hair", "leather", "metal", "gem", "sheer" };

        private static readonly Dictionary<string, ParamInfo> Registry = new Dictionary<string, ParamInfo>(StringComparer.Ordinal);
        private static readonly List<ParamInfo> Ordered = new List<ParamInfo>();
        private static readonly Dictionary<string, Dialect> Dialects = new Dictionary<string, Dialect>(StringComparer.OrdinalIgnoreCase);

        public static IList<ParamInfo> All
        {
            get
            {
                lock (Registry)
                    return Ordered.ToArray();
            }
        }

        public static ParamInfo Find(string name)
        {
            lock (Registry)
                return name != null && Registry.TryGetValue(name, out ParamInfo p) ? p : null;
        }

        public static Dialect FindDialect(string id)
        {
            lock (Registry)
                return Dialects.TryGetValue(id ?? "gltf", out Dialect d) ? d : null;
        }

        /// <summary>Adds a parameter. Built-in names have no '.'; everyone else's must be "prefix.name" with their own prefix.
        /// Registering a name again with the same type is allowed (several plugins may share a prefix); another type is an error.</summary>
        public static bool Register(ParamInfo info, out string problem)
        {
            problem = null;
            if (info == null || string.IsNullOrEmpty(info.Name))
            {
                problem = "a parameter needs a name";
                return false;
            }
            lock (Registry)
            {
                if (Registry.TryGetValue(info.Name, out ParamInfo existing))
                {
                    if (existing.Type == info.Type)
                        return true;
                    problem = "'" + info.Name + "' is already a " + existing.Type + " parameter";
                    return false;
                }
                Registry[info.Name] = info;
                Ordered.Add(info);
                return true;
            }
        }

        public static void RegisterDialect(Dialect dialect)
        {
            lock (Registry)
                Dialects[dialect.Id] = dialect;
        }

        private static void Add(string name, ParamType type, double min, double max, double[] def, string origin, string gltf, ParamStatus status,
                                string unit, string doc, string docZh, string[] enums = null)
        {
            Register(new ParamInfo
            {
                Name = name, Type = type, Min = min, Max = max, Default = def, Origin = origin, GltfName = gltf, Status = status,
                Unit = unit, Doc = doc, DocZh = docZh, EnumValues = enums,
            }, out _);
        }

        static Params()
        {
            const ParamStatus A = ParamStatus.Active, R = ParamStatus.Reserved;
            double inf = double.PositiveInfinity;
            // glTF core
            // 2026-11-12 (creator tools): baseColor and emissiveStrength are applied by the bridge (managed/Creator/ExtraParams.cs)
            Add(BaseColor, ParamType.Color4, 0, 1, new[] { 1.0, 1, 1, 1 }, "glTF core", "pbrMetallicRoughness.baseColorFactor", A, "linear",
                "Base colour, multiplies what the material draws: the bridge hands it to every unified shader as one colour multiplier " +
                "(_KKSU_BaseTint, characters and rooms, in the rays too), only where a rule sets it.",
                "基础色，乘在材质画出来的颜色上：桥把它作为统一着色器共用的颜色乘数（_KKSU_BaseTint，人物和房间都有，光追里也乘），只在有规则写了它时。");
            Add(Metallic, ParamType.Number, 0, 1, new[] { 1.0 }, "glTF core", "pbrMetallicRoughness.metallicFactor", A, "",
                "0 dielectric (paint, wood, skin, glass), 1 bare metal.", "0 = 非金属（漆、木、皮肤、玻璃），1 = 裸金属。");
            Add(Roughness, ParamType.Number, 0, 1, new[] { 1.0 }, "glTF core", "pbrMetallicRoughness.roughnessFactor", A, "perceptual",
                "Perceptual roughness: 0 mirror, 1 fully matte. Unity's smoothness = 1 - roughness.",
                "感知粗糙度：0 = 镜面，1 = 完全哑光。Unity 的光滑度 smoothness = 1 − roughness。");
            Add("normalScale", ParamType.Number, 0, inf, new[] { 1.0 }, "glTF core", "normalTexture.scale", R, "",
                "Strength of the normal map.", "法线贴图强度。");
            Add("occlusionStrength", ParamType.Number, 0, 1, new[] { 1.0 }, "glTF core", "occlusionTexture.strength", R, "",
                "How much of the baked occlusion map is applied.", "烘焙遮蔽贴图的使用比例。");
            Add("emissive", ParamType.Color3, 0, inf, new[] { 0.0, 0, 0 }, "glTF core", "emissiveFactor", R, "linear",
                "Emitted colour.", "自发光颜色。");
            Add("alphaCutoff", ParamType.Number, 0, 1, new[] { 0.5 }, "glTF core", "alphaCutoff", R, "",
                "Texture alpha below this is a hole.", "贴图透明度低于它的地方是镂空。");
            // KHR_materials_*
            Add(EmissiveStrength, ParamType.Number, 0, inf, new[] { 1.0 }, "KHR_materials_emissive_strength", "emissiveStrength", A, "",
                "Multiplier on emissive.", "自发光倍率。");
            Add(Ior, ParamType.Number, 1, inf, new[] { 1.5 }, "KHR_materials_ior", "ior", A, "",
                "Index of refraction (water 1.33, glass 1.5, skin about 1.4, tooth enamel 1.62). Characters: the reflectance at normal " +
                "incidence ((n - 1) / (n + 1))^2 when kksrt.surfaceForShading is on.",
                "折射率（水 1.33、玻璃 1.5、皮肤约 1.4、牙釉质 1.62）。人物材质在 kksrt.surfaceForShading 开着时，用它算正对时的反射率 ((n − 1) / (n + 1))²。");
            Add("specular", ParamType.Number, 0, 1, new[] { 1.0 }, "KHR_materials_specular", "specularFactor", R, "",
                "Strength of the dielectric specular reflection.", "非金属镜面反射强度。");
            Add("specularColor", ParamType.Color3, 0, inf, new[] { 1.0, 1, 1 }, "KHR_materials_specular", "specularColorFactor", R, "linear",
                "Colour of the dielectric specular reflection at normal incidence.", "非金属正对时的镜面反射颜色。");
            Add(Transmission, ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_transmission", "transmissionFactor", A, "",
                "Share of light passing straight through (clear or frosted glass; frosting comes from roughness).",
                "直接透过的光的比例（透明或磨砂玻璃；磨砂程度由 roughness 决定）。");
            Add(DiffuseTransmission, ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_diffuse_transmission", "diffuseTransmissionFactor", A, "",
                "Share of light passing through scattered (leaves, paper, thin cloth, wax).",
                "散射着透过的光的比例（叶子、纸、薄布、蜡）。");
            Add("diffuseTransmissionColor", ParamType.Color3, 0, 1, new[] { 1.0, 1, 1 }, "KHR_materials_diffuse_transmission", "diffuseTransmissionColorFactor", R, "linear",
                "Colour of the light passing through scattered.", "散射透光的颜色。");
            Add("thickness", ParamType.Number, 0, inf, new[] { 0.0 }, "KHR_materials_volume", "thicknessFactor", R, "m",
                "Thickness of the volume under the surface (0 thin-walled).", "表面下体积的厚度（0 = 薄壁）。");
            Add("attenuationDistance", ParamType.Number, 0, inf, new[] { inf }, "KHR_materials_volume", "attenuationDistance", R, "m",
                "Distance at which light inside reaches attenuationColor.", "光在体内衰减到 attenuationColor 的距离。");
            Add("attenuationColor", ParamType.Color3, 0, 1, new[] { 1.0, 1, 1 }, "KHR_materials_volume", "attenuationColor", R, "linear",
                "Colour light turns inside the volume.", "光在体内变成的颜色。");
            Add(Clearcoat, ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_clearcoat", "clearcoatFactor", A, "",
                "A clear coat over the surface (paint, varnish, lacquer): its weight.", "表面上的一层清漆（漆、清油、亮光漆）的强度。");
            Add(ClearcoatRoughness, ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_clearcoat", "clearcoatRoughnessFactor", A, "perceptual",
                "Roughness of the clear coat.", "清漆层的粗糙度。");
            Add(SheenColor, ParamType.Color3, 0, 1, new[] { 0.0, 0, 0 }, "KHR_materials_sheen", "sheenColorFactor", A, "linear",
                "Cloth sheen (velvet, cotton, canvas): its colour; black = none. The renderer uses its strongest channel as the weight.",
                "布料绒光（天鹅绒、棉、帆布）的颜色，黑 = 没有。渲染器取最亮的通道当强度。");
            Add(SheenRoughness, ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_sheen", "sheenRoughnessFactor", A, "perceptual",
                "Roughness of the sheen.", "绒光的粗糙度。");
            Add("anisotropyStrength", ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_anisotropy", "anisotropyStrength", R, "",
                "Brushed metal, satin, hair: how stretched the highlight is.", "拉丝金属、缎面、头发：高光被拉长的程度。");
            Add("anisotropyRotation", ParamType.Number, -inf, inf, new[] { 0.0 }, "KHR_materials_anisotropy", "anisotropyRotation", R, "rad",
                "Direction of the stretch in tangent space.", "拉长方向（切线空间，弧度）。");
            Add("iridescence", ParamType.Number, 0, 1, new[] { 0.0 }, "KHR_materials_iridescence", "iridescenceFactor", R, "",
                "Thin-film interference (soap bubbles, oil, laser fabric).", "薄膜干涉（肥皂泡、油膜、镭射布）。");
            Add("iridescenceIor", ParamType.Number, 1, inf, new[] { 1.3 }, "KHR_materials_iridescence", "iridescenceIor", R, "",
                "Index of refraction of the thin film.", "薄膜的折射率。");
            Add("iridescenceThicknessMinimum", ParamType.Number, 0, inf, new[] { 100.0 }, "KHR_materials_iridescence", "iridescenceThicknessMinimum", R, "nm",
                "Thinnest film.", "薄膜最薄处。");
            Add("iridescenceThicknessMaximum", ParamType.Number, 0, inf, new[] { 400.0 }, "KHR_materials_iridescence", "iridescenceThicknessMaximum", R, "nm",
                "Thickest film.", "薄膜最厚处。");
            Add("dispersion", ParamType.Number, 0, inf, new[] { 0.0 }, "KHR_materials_dispersion", "dispersion", R, "",
                "Rainbow splitting in transmission (gems, prisms).", "透射色散（宝石、棱镜）。");
            // kksrt vendor extension
            Add(Class, ParamType.Enum, 0, 0, new double[0], "kksrt", "", A, "",
                "The character material's shading class (cloth, skin, face, hair, leather, metal, gem, sheer): picks its row in the look presets.",
                "人物材质的着色类别（布、皮肤、脸、头发、皮革、金属、宝石、薄纱）：决定用预设里的哪一行。", Classes);
            Add(AtlasParts, ParamType.Data, 0, 0, new double[0], "kksrt", "", A, "",
                "Regions of a texture atlas that are different materials (a door atlas holding planks, glass, a sign).",
                "一张贴图图集里属于不同材质的区域（一张门的图集里有木板、玻璃、招牌）。");
            Add("kksrt.emissiveLuminance", ParamType.Number, 0, inf, new[] { 0.0 }, "kksrt", "", R, "cd/m²",
                "Physical luminance of the emission (a lit paper lantern about 2000 cd/m²).", "自发光的物理亮度（点亮的纸灯笼约 2000 cd/m²）。");
            Add(SubsurfaceProfile, ParamType.Text, 0, 0, new double[0], "kksrt", "", R, "",
                "Name of a subsurface scattering profile (profiles.subsurface in a rule pack).", "次表面散射配置的名字（规则包 profiles.subsurface 里定义）。");
            Add(SubsurfaceThickness, ParamType.Number, 0, inf, new[] { 0.0 }, "kksrt", "", R, "mm",
                "Typical thickness of the scattering layer (ear 2 mm, cheek 8 mm).", "散射层的典型厚度（耳朵 2 mm、脸颊 8 mm）。");
            Add(BodyRegion, ParamType.Text, 0, 0, new double[0], "kksrt", "", R, "",
                "Body region of a skin material or of a region mask (face, lips, ears, hands, body...).", "皮肤材质或部位遮罩的部位（脸、嘴唇、耳朵、手、身体……）。");
            Add("kksrt.regionMask", ParamType.Text, 0, 0, new double[0], "kksrt", "", R, "",
                "Texture whose channels mark body regions.", "用各通道标记身体部位的贴图名。");
            Add(SurfaceForShading, ParamType.Bool, 0, 1, new[] { 0.0 }, "kksrt", "", A, "",
                "A character material shaded with its own surface (roughness, ior) instead of its class's: the raster shader takes " +
                "what the rays take (the mouth's tongue and teeth). Off: the class's smoothness and reflectance.",
                "人物材质用自己的表面（roughness、ior）着色，而不是所属类别的：光栅着色和光追用同一组值（口腔里的舌头、牙齿）。" +
                "关：用类别的光滑度和反射率。");
            Add(ReflectanceScale, ParamType.Number, 0, 1, new[] { 1.0 }, "kksrt", "", A, "",
                "With kksrt.surfaceForShading: the material's drawn colour times this, to the measured reflectance of what it is (a card " +
                "paints teeth near white, about 0.9; natural teeth measure L* 70 - 80, a reflectance of about 0.4 - 0.57). 1: as drawn.",
                "和 kksrt.surfaceForShading 一起用：材质画出来的颜色乘这个数，回到它实际材料的实测反射率（卡面把牙齿画成接近纯白，约 0.9；" +
                "天然牙实测 L* 70–80，反射率约 0.4–0.57）。1：按画的。");
            Add("kksrt.glowIsLight", ParamType.Bool, 0, 1, new[] { 0.0 }, "kksrt", "", R, "",
                "The material's glow is a real light (a lamp, a sign), not a map's brightening.", "材质的自发光是真的灯（灯、招牌），不是地图为了提亮加的。");
            // 2026-11-11 the realistic style: measured data of what the material is made of. The anime style keeps the textures
            // as drawn; the realistic one brings the texture's mean into the measured albedo range (the drawn variation kept) and
            // gives a surface without a normal map its relief
            Add(AlbedoMin, ParamType.Number, 0, 1, new[] { 0.03 }, "kksrt", "", A, "linear",
                "The realistic style: the lowest diffuse albedo (linear luminance) the material has, as measured (weathered wood 0.12, " +
                "aged asphalt 0.1, leaves 0.08). A texture whose mean is darker is brought up to it.",
                "写实风格：这种材质实测的最低漫反射反照率（线性亮度；风化木 0.12、旧沥青 0.1、树叶 0.08）。贴图平均更暗时提到这个值。");
            Add(AlbedoMax, ParamType.Number, 0, 1, new[] { 0.9 }, "kksrt", "", A, "linear",
                "The realistic style: the highest diffuse albedo (linear luminance) the material has, as measured (fresh wood 0.42, " +
                "plaster 0.45, white gypsum 0.85, leaves 0.18). A texture whose mean is brighter is brought down to it.",
                "写实风格：这种材质实测的最高漫反射反照率（线性亮度；新木 0.42、石膏 0.45、白石膏板 0.85、树叶 0.18）。贴图平均更亮时降到这个值。");
            Add(Relief, ParamType.Number, 0, 20, new[] { 0.0 }, "kksrt", "", A, "mm",
                "The realistic style: how deep the surface's relief is where it has no normal map (stone 4 mm, brick 2, wood grain " +
                "0.5; paint, paper, plastic, metal 0): the texture's dark parts that much lower than its light ones.",
                "写实风格：没有法线贴图的表面起伏有多深（石头 4 mm、砖 2、木纹 0.5；漆、纸、塑料、金属 0）：贴图暗处比亮处低这么多。");
            // the liquid line: how the surface takes liquid (its contact angles, what it soaks up, how it looks wet)
            Add(Wetting, ParamType.Text, 0, 0, new double[0], "kksrt", "", R, "",
                "Name of a wetting profile (profiles.wetting in a rule pack): how the surface takes liquid in the bridge's liquid " +
                "simulation (contact angles, absorption, drying, wet look). The default rule pack names one per class.",
                "浸润配置的名字（规则包 profiles.wetting 里定义）：桥的液体模拟里这个表面怎么接住液体（接触角、吸水、干燥、湿时外观）。" +
                "默认规则包按类别给了缺省。");

            var gltf = new Dialect("gltf");
            foreach (ParamInfo p in Ordered)
            {
                string last = p.GltfName.Contains(".") ? p.GltfName.Substring(p.GltfName.LastIndexOf('.') + 1) : p.GltfName;
                if (last.Length > 0 && last != p.Name)
                    gltf.Alias(last, p.Name);
            }
            RegisterDialect(gltf);
        }
    }
}
