// KKS RT Bridge SDK: the declared shape of rule pack files ("kksrt: rules/1"), JSON or YAML. Model.Bind checks a file
// against these classes; Model.JsonSchema turns them into sdk/schema/kksrt-rules-1.schema.json for editors.
//
// A pack is a folder with pack.yaml (or pack.json) and the files it includes, or one file with a "pack:" section. Later
// packs (higher priority) override earlier ones: a rule with the same id replaces the earlier rule where it stood, new
// rules go before the earlier pack's (or where "before" / "after" put them), "disabled: true" takes a rule out.

using System.Collections.Generic;
using KKSRT.Sdk.Data;

namespace KKSRT.Sdk.Materials
{
    public enum GroupSelect
    {
        [DataName("first")] First, // the first matching rule (in order) applies, the others not
        [DataName("all")] All,     // every matching rule applies, in order (a later one wins on the same parameter)
    }

    public enum GroupApplies
    {
        [DataName("any")] Any,
        [DataName("map")] Map,
        [DataName("character")] Character,
        [DataName("item")] Item,
    }

    [Model(Doc = "A rule pack file (kksrt: rules/1).")]
    public sealed class RuleFileModel : DataModel
    {
        [Field("kksrt", Required = true, Pattern = @"^rules/[0-9]+(\.[0-9]+)?$", Doc = "Format and major version: rules/1.")]
        public string Format;
        [Field("pack", Doc = "The pack's identity (in pack.yaml, or in a single-file pack).")]
        public PackInfoModel Pack;
        [Field("include", OneOrMany = true, Doc = "Files of this pack (relative to this file), read in order.")]
        public List<string> Include;
        [Field("groups", Doc = "Rule groups.")]
        public List<GroupModel> Groups;
        [Field("shaders", Doc = "Which shader a material's shader is switched to (shader families).")]
        public List<ShaderEntryModel> Shaders;
        [Field("profiles", Doc = "Named profiles (subsurface scattering, ...).")]
        public ProfilesModel Profiles;
        [Field("lights", Since = "1.1", Doc = "Lights the rules add to maps (where a map has none of its own).")]
        public List<LightModel> Lights;
        [Field("shaderGlobals", Since = "1.2", Doc = "Shader global properties set by scene, over what the bridge sets (docs/materials/着色器参数手册.md).")]
        public List<ShaderGlobalModel> ShaderGlobals;
    }

    /// <summary>
    /// A shader global property a pack sets (rules/1.2): one of the uniforms the bridge's shaders read (_KKSU_*), set over the
    /// bridge's own value every frame while its conditions hold - a look changed without building the shaders or the plugin
    /// again. A number sets a float; a list of two to four sets a vector; x / y / z / w set single components of a vector
    /// and leave the others as the bridge set them. The same id in a later pack replaces it; disabled takes it out.
    /// </summary>
    [Model(Doc = "A shader global property set by a pack.")]
    public sealed class ShaderGlobalModel : DataModel, IValidatedModel
    {
        [Field("id", Required = true, Pattern = @"^[a-z0-9][a-z0-9._-]*$", Doc = "Unique; a later pack's entry with the same id replaces it.")] public string Id;
        [Field("label", Doc = "What it is for, for people and the log.")] public string Label;
        [Field("doc")] public string Doc;
        [Field("when", Schema = "conditions", Doc = "Where and when: map, mapNo, mapAsset, time, night, indoors, mode. Missing = always.")]
        public DataNode When;
        [Field("name", Required = true, Pattern = @"^_[A-Za-z][A-Za-z0-9_]*$", Doc = "The property, e.g. _KKSU_HairStrands (see the shader parameter manual).")]
        public string Name;
        [Field("value", OneOrMany = true, Doc = "A number (a float property) or [x, y, z, w] (a vector property: two to four numbers).")]
        public List<double> Value;
        [Field("x", Doc = "A vector's x alone (the others as the bridge set them).")] public double? X;
        [Field("y", Doc = "A vector's y alone.")] public double? Y;
        [Field("z", Doc = "A vector's z alone.")] public double? Z;
        [Field("w", Doc = "A vector's w alone.")] public double? W;
        [Field("disabled", Doc = "true: take out an earlier pack's entry with this id.")] public bool Disabled;

        public void Validate(ModelContext c)
        {
            if (Disabled)
                return;
            bool components = X.HasValue || Y.HasValue || Z.HasValue || W.HasValue;
            if ((Value == null) == !components)
                c.Error("give the value once: value (a number or a list) or the components x / y / z / w");
            if (Value != null && (Value.Count < 1 || Value.Count > 4))
                c.Error("value: one number, or a list of two to four");
            if (Name != null && !Name.StartsWith("_KKSU_", System.StringComparison.Ordinal) && !Name.StartsWith("_KKSRT_", System.StringComparison.Ordinal))
                c.Warn(Name + " is not one of the bridge's properties (_KKSU_*): it is set all the same");
        }
    }

    public enum LightKind
    {
        [DataName("point")] Point,             // every way
        [DataName("spot")] Spot,               // a cone
        [DataName("directional")] Directional, // reserved: not added yet (a map's sun / moon stays the map's)
    }

    /// <summary>
    /// A light a rule pack adds to a map: a lamp the map should have had (the aquarium's entrance at night). Names as glTF's
    /// KHR_lights_punctual (type, color, intensity in candela, range, outerConeAngle in radians); flux in lumens, a colour
    /// temperature in kelvin and the cone in degrees are offered too, being what lamps are sold by. It is a physical lamp:
    /// lit by the scene's exposure like every other, casting ray-traced shadows.
    /// </summary>
    [Model(Doc = "A light added to a map.")]
    public sealed class LightModel : DataModel, IValidatedModel
    {
        [Field("id", Required = true, Pattern = @"^[a-z0-9][a-z0-9._-]*$", Doc = "Unique; a later pack's light with the same id replaces it.")] public string Id;
        [Field("label", Doc = "What it is, for people and the log.")] public string Label;
        [Field("doc")] public string Doc;
        [Field("when", Schema = "conditions", Doc = "Where and when: map, mapNo, mapAsset, time, night, indoors, mode. Missing = everywhere (rarely what you want).")]
        public DataNode When;
        [Field("type", Doc = "point (default) or spot. directional is reserved.")] public LightKind? Type;
        [Field("position", Doc = "World position, metres: [x, y, z].")] public List<double> Position;
        [Field("direction", Doc = "Spot: where it shines, world: [x, y, z] (default straight down).")] public List<double> Direction;
        [Field("rotation", Doc = "Spot: Unity Euler angles in degrees [x, y, z] instead of direction (the light shines along its forward).")] public List<double> Rotation;
        [Field("intensity", Min = 0, Doc = "Luminous intensity, candela (glTF). Or flux.")] public double? Intensity;
        [Field("flux", Min = 0, Doc = "Luminous flux, lumens (a 60 W bulb about 800 lm). Or intensity.")] public double? Flux;
        [Field("color", Doc = "Linear RGB [r, g, b] (only the hue counts; brightness is intensity / flux). Or temperature.")] public List<double> Color;
        [Field("temperature", Min = 1000, Max = 40000, Doc = "Colour temperature, kelvin (warm white 2700, daylight 6500).")] public double? Temperature;
        [Field("outerConeAngle", Min = 0, Max = 3.15, Doc = "Spot: half-angle of the cone, radians (glTF; default pi/4).")] public double? OuterConeAngle;
        [Field("outerConeDegrees", Min = 0, Max = 180, Doc = "Spot: half-angle of the cone, degrees.")] public double? OuterConeDegrees;
        [Field("innerConeAngle", Min = 0, Max = 3.15, Doc = "Spot: where the edge's falloff starts, radians (reserved).")] public double? InnerConeAngle;
        [Field("range", Min = 0, Doc = "How far it reaches, metres (default 60).")] public double? Range;
        [Field("shadows", Doc = "Casts ray-traced shadows (default true).")] public bool? Shadows;
        [Field("nearPlane", Min = 0, Doc = "Metres round the lamp its own fixture fills (not a shadow), default 0.1.")] public double? NearPlane;
        [Field("disabled", Doc = "true: take out an earlier pack's light with this id.")] public bool Disabled;

        public void Validate(ModelContext c)
        {
            if (Disabled)
                return;
            if (Position == null || Position.Count != 3)
                c.Error("position: [x, y, z] in metres is needed");
            if (Intensity.HasValue == Flux.HasValue)
                c.Error("give the brightness once: intensity (candela) or flux (lumens)");
            if (Color != null && Color.Count != 3)
                c.Error("color: [r, g, b]");
            if (Color != null && Temperature.HasValue)
                c.Error("give the colour once: color or temperature");
            if (Direction != null && (Direction.Count != 3 || (Direction[0] == 0 && Direction[1] == 0 && Direction[2] == 0)))
                c.Error("direction: [x, y, z], not all zero");
            if (Rotation != null && Rotation.Count != 3)
                c.Error("rotation: [x, y, z] in degrees");
            if (Direction != null && Rotation != null)
                c.Error("give the direction once: direction or rotation");
            if (OuterConeAngle.HasValue && OuterConeDegrees.HasValue)
                c.Error("give the cone once: outerConeAngle (radians) or outerConeDegrees");
            if (Type == LightKind.Directional)
                c.Warn("directional lights cannot be added yet (rules/1.1): this light is skipped");
        }
    }

    [Model(Doc = "Who made the pack and how it is ordered among the others.")]
    public sealed class PackInfoModel : DataModel
    {
        [Field("id", Required = true, Pattern = @"^[a-z0-9][a-z0-9._-]*$", Doc = "Unique id, lower case, e.g. com.example.mymap.")]
        public string Id;
        [Field("name", Doc = "Name shown to people.")] public string Name;
        [Field("version", Pattern = @"^[0-9]+(\.[0-9]+){0,2}([-+].*)?$", Doc = "The pack's own version, e.g. 1.2.0.")] public string Version;
        [Field("description")] public string Description;
        [Field("authors", OneOrMany = true)] public List<string> Authors;
        [Field("homepage")] public string Homepage;
        [Field("priority", Doc = "Load order: lower first, later ones override. Built-in 0, mods' packs 100, your own config folder 200.")]
        public int? Priority;
        [Field("naming", Doc = "Parameter naming: gltf (the only one in rules/1; others later).")] public string Naming;
        [Field("requires", Doc = "Versions needed: { bridge: \">=0.11.0\" }.")] public Dictionary<string, string> Requires;
        [Field("scope", Schema = "conditions", Since = "1.2", Doc = "Conditions every rule of the pack takes as well (a card's own pack: { card: <its key> }). " +
                                                                    "A scoped pack's shaders, lights, shader globals and profiles are not used: they are not one material's.")]
        public DataNode Scope;
    }

    [Model(Doc = "Rules that decide one thing (a map material's optics, a character material's class...).")]
    public sealed class GroupModel : DataModel
    {
        [Field("id", Required = true, Pattern = @"^[a-z0-9][a-z0-9._-]*$")] public string Id;
        [Field("label")] public string Label;
        [Field("doc")] public string Doc;
        [Field("applies", Doc = "Which materials the group looks at.")] public GroupApplies? Applies;
        [Field("select", Doc = "first: the first matching rule only (default); all: every matching rule.")] public GroupSelect? Select;
        [Field("names", OneOrMany = true, Doc = "Where 'names' conditions look, in order; the first of these that has a match decides (default material, texture, renderer).")]
        public List<string> Names;
        [Field("order", Doc = "When the group runs (default 100). A group can test what an earlier one decided.")] public int? Order;
        [Field("rules")] public List<RuleModel> Rules;
    }

    [Model(Doc = "One rule: when the conditions hold, the parameters are offered at their layer.")]
    public sealed class RuleModel : DataModel
    {
        [Field("id", Required = true, Pattern = @"^[a-z0-9][a-z0-9._-]*$", Doc = "Unique within the group; a later pack's rule with the same id replaces it.")]
        public string Id;
        [Field("label", Doc = "What the material is, for people and the log.")] public string Label;
        [Field("doc")] public string Doc;
        [Field("when", Schema = "conditions", Doc = "Conditions (all must hold). Missing = always.")] public DataNode When;
        [Field("set", Schema = "params", Doc = "Parameters that correct the asset (beat its own standard values).")] public DataNode Set;
        [Field("default", Schema = "params", Doc = "Parameters used where the asset says nothing.")] public DataNode Default;
        [Field("force", Schema = "params", Doc = "Parameters that beat even the material's own _KKSRT_* values (personal overrides).")] public DataNode Force;
        [Field("tags", OneOrMany = true, Doc = "Free labels other rules, code and the inspector can look for.")] public List<string> Tags;
        [Field("before", Doc = "Place this new rule before the rule with this id.")] public string Before;
        [Field("after", Doc = "Place this new rule after the rule with this id.")] public string After;
        [Field("disabled", Doc = "true: take the rule with this id out.")] public bool Disabled;
    }

    public enum ShaderUse
    {
        [DataName("character")] Character, // a character's shader (vanilla, Vanilla Plus, KKUTS) -> unified
        [DataName("pbr")] Pbr,             // a PBR card shader (Az/Standard*): translated (tint, metallic, smoothness)
        [DataName("eye")] Eye,             // irises and PBR eye whites
        [DataName("sclera")] Sclera,       // eye whites, on the eye-white renderers only
        [DataName("face-overlay")] FaceOverlay, // 0.11.1: the face's overlays (eyelines, eyebrows: the face's child renderers, not the eyes)
    }

    [Model(Doc = "A shader family entry: materials with this shader are switched to another.")]
    public sealed class ShaderEntryModel : DataModel
    {
        [Field("shader", Required = true, Doc = "The shader's full name, exactly (e.g. Shader Forge/main_skin).")] public string Shader;
        [Field("to", Required = true, Doc = "The shader it is switched to, full name (KKSUnified/SkinPlus, or a game shader).")] public string To;
        [Field("use", Doc = "character (default), pbr, eye, sclera, face-overlay.")] public ShaderUse? Use;
        [Field("family", Doc = "kk, vplus, kkuts, pbr, eye... (rules can test it).")] public string Family;
        [Field("doc")] public string Doc;
        [Field("disabled", Doc = "true: leave materials with this shader alone (removes an earlier pack's entry).")] public bool Disabled;
        // 0.10.59: a shader whose properties are named its own way (a mod's stocking shader: _StockingColor, _MinAlpha)
        [Field("copy", Doc = "Values carried over at the switch: { the new shader's property: the original shader's property }, e.g. " +
                             "{ _Color: _StockingColor, _Alpha: _MinAlpha }. A colour, vector, number or texture, as the original has it.")]
        public Dictionary<string, string> Copy;
        // 0.10.59: a layer its own shader lifted off the surface beneath (a stocking shader pushes its mesh out along the
        // normals); ours draws it where the mesh is, so it must come after the layer beneath to be seen
        [Field("queue", Doc = "The render queue after the switch (absent or 0: the material's own); put back when the switch is undone.")]
        public int Queue;
        [Field("values", Doc = "Numbers set on the new shader's properties at the switch, e.g. { _KKSU_Lift: 0.0005 } (after copy).")]
        public Dictionary<string, double> Values;
    }

    [Model(Doc = "Named profiles.")]
    public sealed class ProfilesModel : DataModel
    {
        [Field("subsurface", Doc = "Subsurface scattering profiles by name (skin.default drives the characters' skin).")]
        public Dictionary<string, SubsurfaceProfileModel> Subsurface;
        [Field("skinRegions", Doc = "Regions of the characters' skin by the bones their vertices follow (Koikatsu's own finest parts), each with " +
                                    "what differs there: hair follicles (pores), vellus hair, sebum, glabrous skin, thickness.")]
        public Dictionary<string, SkinRegionModel> SkinRegions;
        [Field("skinVeins", Doc = "Superficial veins under the characters' skin (an anatomical model): each a path along bones, on a side of the limb, " +
                                  "with its diameter and depth. Shown when [Skin] Visible veins is on.")]
        public Dictionary<string, SkinVeinModel> SkinVeins;
        [Field("skinVeinPatterns", Doc = "The patterns a vein network can take (the back of the hand: arcuate, network, isolated) and how often each occurs.")]
        public Dictionary<string, SkinVeinPatternModel> SkinVeinPatterns;
        [Field("skinMucosa", Doc = "Where the characters' skin turns into mucosa (the mouth, the vulva, the anus), found by the mesh's own shape: within " +
                                   "reach of a bone, the surface recessed enough (the inside of an opening) is mucosa. Body meshes differ in which " +
                                   "bones their vertices follow, so the regions' bones alone missed it on most of them.")]
        public Dictionary<string, SkinMucosaModel> SkinMucosa;
        [Field("liquids", Since = "1.2", Doc = "Liquid types for the liquid simulation by name (water, ...): density, viscosity, surface tension, optics.")]
        public Dictionary<string, LiquidModel> Liquids;
        [Field("wetting", Since = "1.2", Doc = "How surfaces take liquid, by name (skin, cloth.cotton, ...): contact angles, absorption, drying, wet look. " +
                                "Materials pick one with the parameter kksrt.wetting.")]
        public Dictionary<string, WettingModel> Wetting;
    }

    [Model(Doc = "A place where the skin turns into mucosa: near a bone, the vertices whose surroundings are closed enough (the inside of an " +
                 "opening, measured on the mesh in its bind pose) are mucosa, the open ones skin, a blend between.")]
    public sealed class SkinMucosaModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("mesh", Doc = "body or face: which character mesh.")] public string Mesh;
        [Field("centre", Required = true, Doc = "Bones, the first the mesh has: the place's centre is its position in the bind pose (cf_j_kokan, cf_s_ana, cf_J_MouthCavity).")]
        public List<string> Centre;
        [Field("radius", Min = 0, Doc = "How far from the centre, millimetres (the last fifth fades out).")] public double? Radius;
        [Field("band", Min = 0, Doc = "How far either side of the middle (the body's or the face's left-right axis through the centre), millimetres; 0 or none: no limit.")]
        public double? Band;
        [Field("beyond", Doc = "Only past a bone along an axis of the body: [bone, axis, millimetres], axis front, back, up, down (the vulva in front of the anus: [cf_s_ana, front, 8]).")]
        public List<string> Beyond;
        [Field("openness", Doc = "[mucosa below, skin above]: the share of the sky a vertex sees (rays over the hemisphere above it, cosine-weighted, that leave " +
                                 "the mesh within reach); between the two a blend.")]
        public List<double> Openness;
        [Field("reach", Min = 0, Doc = "How far the rays look, millimetres (default 30).")] public double? Reach;
        [Field("doc", Doc = "What it is, and why these numbers.")] public string Doc;

        public string Name; // the key it was defined under
    }

    [Model(Doc = "A superficial vein: a path of points along the body mesh's bones, each on a side of the limb, carried onto the skin in the bind pose.")]
    public sealed class SkinVeinModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("path", Required = true, Doc = "Points along the vein, in order (at least two).")] public List<SkinVeinPointModel> Path;
        [Field("diameter", Min = 0, Doc = "Diameter, millimetres (hand back about 2, cephalic and great saphenous 3 - 4).")] public double? Diameter;
        [Field("depth", Min = 0, Doc = "Depth of its centre under the surface, millimetres (hand back about 1, thigh 2.5 and more).")] public double? Depth;
        [Field("strength", Min = 0, Max = 2, Doc = "How prominent it is relative to the others (1 typical).")] public double? Strength;
        [Field("tortuosity", Min = 0, Doc = "How far it winds to either side of its course, millimetres (default its diameter).")] public double? Tortuosity;
        [Field("branches", Min = 0, Doc = "Side branches joining it, per 10 cm of its length (default 1): short tributaries that thin and sink.")] public double? Branches;
        [Field("dive", Min = 0, Max = 1, Doc = "The last share of its course over which it goes down to the deep veins and out of sight (default 0): no knot of thick veins where several meet at an exit.")] public double? Dive;
        [Field("mesh", Doc = "Which mesh it is on: body (default) or face (the face mesh's bones and texture coordinates).")] public string Mesh;
        [Field("network", Doc = "Veins of the same network (e.g. hand) get a few oblique connections between neighbours, different per hand.")] public string Network;
        [Field("patterns", Doc = "Only in these patterns of its network (skinVeinPatterns, e.g. arcuate, network, isolated); all when not given.")]
        public List<string> Patterns;
        [Field("doc", Doc = "What it is, and where it runs.")] public string Doc;

        public string Name; // the key it was defined under
    }

    [Model(Doc = "One pattern a vein network can take (e.g. the back of the hand: arcuate, network, isolated), drawn per hand by its weight.")]
    public sealed class SkinVeinPatternModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("network", Required = true, Doc = "The network it is a pattern of (the veins' network field).")] public string Network;
        [Field("pattern", Required = true, Doc = "Its name, as the veins' patterns list it.")] public string Pattern;
        [Field("weight", Min = 0, Doc = "How often it occurs, relative to the network's other patterns.")] public double? Weight;
        [Field("connections", Doc = "Oblique connections between two neighbouring veins of the network: [fewest, most].")] public List<double> Connections;
        [Field("connectionReach", Min = 0, Doc = "How far apart (millimetres on the skin) two veins of the network may be and still be joined. Default 30.")]
        public double? ConnectionReach;
        [Field("doc", Doc = "What it looks like, and where its frequency comes from.")] public string Doc;

        public string Name; // the key it was defined under
    }

    [Model(Doc = "A point of a vein's path: on the bone (or between it and another), towards a side of the limb.")]
    public sealed class SkinVeinPointModel : DataModel
    {
        [Field("bone", Required = true, Doc = "Body bone name without _L / _R (both sides are drawn): cf_s_wrist, cf_j_index01...")] public string Bone;
        [Field("toward", Doc = "Another bone: the point lies between the two (t).")] public string Toward;
        [Field("t", Min = 0, Max = 1, Doc = "Where between bone (0) and toward (1).")] public double? T;
        [Field("side", Doc = "Which side of the limb, in the body's frame: [front, up, out] (out = away from the body's middle). The vein lies on the skin there.")]
        public List<double> Side;
        [Field("aim", Doc = "Another bone: the side's front points from bone at it, up and out turned with it (the breast's own axis: aim at cf_s_bnip01).")]
        public string Aim;
    }

    [Model(Doc = "A region of the skin: the bones whose vertices make it, and its skin's properties (dermatology's measured values where there are any).")]
    public sealed class SkinRegionModel : DataModel
    {
        [Field("label", Doc = "Name shown in the inspector.")] public string Label;
        [Field("mesh", Doc = "body or face: which character mesh the bones belong to.")] public string Mesh;
        [Field("bones", Required = true, Doc = "Bone names (prefixes; _L / _R both) whose vertices make the region: cf_s_spine03, cf_J_NoseBase...")]
        public List<string> Bones;
        [Field("follicles", Min = 0, Doc = "Hair follicles per square centimetre, all of them: forehead about 285, calf about 16 (measured). Most openings are too small to see.")]
        public double? Follicles;
        [Field("pores", Min = 0, Doc = "Visible (enlarged) pores per square centimetre, the ones drawn: on East Asian women's cheeks some 10 - 20 (measured). Default: the follicles.")]
        public double? Pores;
        [Field("poreSize", Min = 0, Doc = "Diameter of a drawn pore (orifice and its funnel), millimetres: visible facial pores 0.25 - 0.5 (measured).")]
        public double? PoreSize;
        [Field("vellus", Min = 0, Max = 2, Doc = "Vellus hair (peach fuzz) relative to the setting: 1 as set, 0 none.")] public double? Vellus;
        [Field("sebum", Min = -1, Max = 1, Doc = "Oiliness: +1 the T-zone (a sharper highlight), -1 dry (palms, soles).")] public double? Sebum;
        [Field("blood", Min = 0.25, Max = 4, Doc = "The dermis's blood here against the body's skin (skin.default's blood): the cheeks', the nose's, the ears' flush, " +
            "1 as the skin. Its colour by the same diffusion as the mucosa's hyperemia.")] public double? Blood;
        [Field("bloodRealistic", Min = 0.25, Max = 4, Doc = "blood as the realistic styles keep it while their look is frozen ([Skin] Realistic styles take the newer skin colour off); absent: blood.")]
        public double? BloodRealistic;
        [Field("glabrous", Doc = "No hair follicles at all (palms, soles, lips, the mouth's mucosa): no pores, no fuzz.")] public bool? Glabrous;
        [Field("mucosa", Doc = "Mucosa (the mouth's lining, the genital mucosa): no horny layer, a film of mucus over it - a smooth, wet highlight with water's reflectance instead of skin's oil. Implies glabrous.")]
        public bool? Mucosa;
        [Field("thickness", Min = 0, Doc = "Skin thickness, epidermis and dermis, millimetres (reference: eyelid about 0.5, back about 2.4).")]
        public double? Thickness;
        [Field("veins", Min = 0, Max = 2, Doc = "How visible the superficial veins are here, typical adult (hand back 1, chest about 0.3).")] public double? Veins;
        [Field("veinGroup", Doc = "Which of the panel's vein strength sliders scales this region: hand, arm, torso, leg or face. Default: face on the face mesh, torso on the body.")]
        public string VeinGroup;
        [Field("stretchThinning", Min = 0, Max = 2, Doc = "How much the skin over the veins thins where a character's part is bigger than the mesh's own (its skin stretched over more): the veins' depth and spread x stretch^-k. Breasts 0.5, default 0.")]
        public double? StretchThinning;
        [Field("doc", Doc = "What it is, and where its numbers come from.")] public string Doc;

        public string Name; // the key it was defined under
    }
}
