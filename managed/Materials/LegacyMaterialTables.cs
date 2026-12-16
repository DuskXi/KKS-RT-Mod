// The material knowledge of KKS RT Bridge 0.10.29 exactly as it was written in the code (RtBridgePlugin.cs: the map material
// table and the atlas regions, ApplyOptics' name matching, SendCharacterSurface's smoothness; UnifiedShading.cs: the shader
// families and ClassFor), frozen. It is no longer what the bridge uses: the rule packs are (rules\kksrt-default). It is kept
// as the reference the parity check compares the rule packs against ([Materials] Check against the old tables, and the
// offline test tools\materials\KKSRT.Tool), so that "moved unchanged" stays checkable. No Unity types: the offline test
// compiles this file too. When master changes one of these tables, change it here as well and run
// tools\materials\port_legacy.py (it reads this file) so the YAML follows.

using System;
using System.Collections.Generic;

namespace KKSRTBridge.Legacy
{
    internal static class LegacyMaterialTables
    {
        private const string Prefix = "KKSUnified/";

        // 0.9.35: the maps' materials by what they are (name and texture: the maps name them in romanised Japanese), each
        // with its real optics: smoothness (how sharp its reflection), metallic (bare metal only: painted iron and wood
        // are dielectrics), how much light passes a thin sheet of it. The artists' values were set for the old renderer
        // by eye (plaster 0.3, a mud path 0.33, a mailbox and a sign board alike). Unknown materials keep their own values.
        internal sealed class Optic
        {
            public readonly string Name;
            public readonly string[] Keys;
            public readonly float Smoothness, Metallic, Transmission;
            public float Coat, CoatSmoothness; // 0.10.0: a clear coat over it (weight, smoothness)
            public float Sheen, SheenRoughness; // 0.10.0: cloth's sheen (weight, roughness)

            public Optic(string name, float smoothness, float metallic, float transmission, params string[] keys)
            {
                Name = name;
                Smoothness = smoothness;
                Metallic = metallic;
                Transmission = transmission;
                Keys = keys;
            }

            public Optic Coated(float weight, float smoothness)
            {
                Coat = weight;
                CoatSmoothness = smoothness;
                return this;
            }

            public Optic Cloth(float weight, float roughness)
            {
                Sheen = weight;
                SheenRoughness = roughness;
                return this;
            }
        }

        // first match wins (the more specific first)
        internal static readonly Optic[] Optics =
        {
            new Optic("leaves (waxy, thin)", 0.35f, 0f, 0.3f, "leaves", "frond", "leaf", "happa"),
            // 0.9.38: the minshuku's and the town's remaining materials, by what their names say
            new Optic("glazed ceramic (plates)", 0.85f, 0f, 0f, "sara", "lace", "dish"),
            new Optic("candle wax", 0.4f, 0f, 0.2f, "rosoku", "komono", "candle"),
            new Optic("iron grill (bare metal)", 0.35f, 1f, 0f, "ami", "gril", "grill"),
            new Optic("charcoal", 0.05f, 0f, 0f, "sumi", "charcoal"),
            new Optic("clay flower pot", 0.3f, 0f, 0f, "ueki", "pot", "hachi"),
            // 0.10.0: painted and varnished surfaces: a clear coat (the paint's or varnish's binder, smooth) over a rough base
            new Optic("painted shop front", 0.3f, 0f, 0f, "omise", "shop", "este", "bisan").Coated(0.4f, 0.75f),
            new Optic("painted metal tools", 0.35f, 0f, 0f, "nekoguruma", "syabe", "shovel").Coated(0.5f, 0.8f),
            new Optic("plastic barrier", 0.5f, 0f, 0f, "tora"),
            // 0.9.72: tatami (woven rush over a straw core): 0.9.35 - 0.9.71 matched "ami" (grill) inside "tatami": Free H's
            // floor was bare metal
            new Optic("tatami (woven rush)", 0.25f, 0f, 0f, "tatami"),
            new Optic("woven mat", 0.1f, 0f, 0f, "mat", "goza"),
            new Optic("rock cliff", 0.1f, 0f, 0f, "crif", "cliff", "gake"),
            new Optic("grass", 0.2f, 0f, 0.25f, "kusa", "grass", "shiba"),
            new Optic("flowers", 0.3f, 0f, 0.3f, "hana", "flower", "hibiscus"),
            new Optic("bark", 0.05f, 0f, 0f, "branch", "bark", "trunk", "miki"),
            // 0.9.44: only doors named as paper or glass; other doors fall through to wood (the minshuku's wooden doors
            // mirrored the yard at 0.3)
            new Optic("paper door / frosted glass", 0.3f, 0f, 0.35f, "shoji", "syouji", "fusuma", "doorg", "door00g", "door01g", "glassdoor"),
            // 0.9.96: the hotel's forecourt (m_kn_m00_tile00_00 on its floor "yuka02") went as pool tile, 0.85: a wet mirror of
            // the palms by evening. Outdoor paving is matt (slip-resistant)
            new Optic("outdoor paving tile", 0.4f, 0f, 0f, "m00_tile00"),
            new Optic("glazed pool tile", 0.85f, 0f, 0f, "tile", "pool"),
            new Optic("surfboard (gloss coat)", 0.4f, 0f, 0f, "surf").Coated(1f, 0.92f),
            new Optic("clay roof tile", 0.35f, 0f, 0f, "yane", "kawara", "roof"),
            new Optic("painted sign board", 0.35f, 0f, 0f, "kanban", "sighn", "sign", "board").Coated(0.7f, 0.85f),
            new Optic("mailbox (painted metal)", 0.35f, 0f, 0f, "post", "yubin", "mail").Coated(0.8f, 0.85f),
            new Optic("painted iron (railings, fences)", 0.35f, 0f, 0f, "tetu", "iron", "rail", "tesuri", "saku").Coated(0.5f, 0.8f),
            // 0.9.45: the glass before the lamp's body (its name holds "gaito" too: the glass went as painted metal and kept
            // the map's metallic 0.75, a mirror)
            new Optic("lamp glass (frosted)", 0.6f, 0f, 0.5f, "gaito00g", "lampg", "glass00_01"),
            // 0.9.96: any other glass is window glass, a dielectric (4 % reflected head-on): the maps gave their windows and
            // doors metallic 0.75 - 0.9 (the hotel's entrance, the harbour's houses): mirrors once their glow was gone
            new Optic("window glass", 0.95f, 0f, 0.8f, "glass", "garasu"),
            new Optic("street lamp (painted metal)", 0.35f, 0f, 0f, "gaito", "lamp").Coated(0.5f, 0.8f),
            new Optic("plastic (buckets, tables, chairs, cool boxes)", 0.55f, 0f, 0f, "baketu", "bucket", "plastic", "icebox", "chair", "isu", "m04_table", "m04_chair"),
            new Optic("rubber / PVC (floats, tyres)", 0.45f, 0f, 0f, "ukiwa", "float", "rubber", "tire", "tyre", "ball"),
            new Optic("canvas / tarp (awnings, parasols, tents)", 0.2f, 0f, 0.15f, "tent", "parasol", "awning", "tarp", "hood", "noren").Cloth(0.3f, 0.6f),
            // 0.10.0: soft furnishings (the hotel room's curtains "karten", its cloth "nuno", pillows "makura"; futons, cushions)
            new Optic("fabric (curtains, cushions, bedding)", 0.1f, 0f, 0f, "karten", "curtain", "nuno", "makura", "pillow", "cushion", "zabuton",
                      "futon", "towel", "sofa", "mofu").Cloth(0.6f, 0.5f),
            new Optic("burlap sacks", 0.05f, 0f, 0f, "asa", "fukuro", "bag", "sack", "dou"),
            new Optic("unglazed clay (shisa)", 0.3f, 0f, 0f, "shisa"),
            new Optic("brick", 0.15f, 0f, 0f, "renga", "brick", "kadan"),
            new Optic("stone / pebble wall", 0.1f, 0f, 0f, "isigaki", "ishigaki", "iwa", "rock", "stone", "ishi"),
            new Optic("mossy dirt path", 0.05f, 0f, 0f, "doro", "tsuchi", "road", "michi", "jari", "soil"),
            new Optic("concrete (gutters, poles, blocks)", 0.12f, 0f, 0f, "con", "mizo", "dentyu", "pole", "block"),
            // 0.9.88: ceilings (painted board, plaster): the camp's room kept Unity's default 0.5 and mirrored the sunlit floor
            // as a white band of speckles along its top
            new Optic("painted ceiling", 0.12f, 0f, 0f, "ceil", "tenjo", "tenjyo", "tenjou", "ten00", "ten01"),
            new Optic("plaster wall", 0.15f, 0f, 0f, "kabe", "wall", "sikkui"),
            new Optic("raw wood (posts, boards, floors, furniture)", 0.25f, 0f, 0f, "hasira", "wood", "koya", "hei", "table", "bench", "yuka", "floor", "shelf", "tana", "partion", "sunoko", "locker", "kakasi", "hako", "door"),
        };

        // 0.9.45: parts of one texture atlas that are different materials (the minshuku's door atlas: weathered planks, the
        // entrance's frosted glass, the varnished sign board, the red mailbox and its window). A rect in the atlas as its PNG
        // shows it (pixels, top-down, of a size-square image), a colour range (sRGB luminance, blue minus red), the optics:
        // smoothness on the side the mesh's normal faces, metallic (-1 keep), transmission, smoothness on the back (-1 same).
        // Frosted and patterned glass in Japanese houses has its rough face inside (rain would make it see-through
        // outside): smooth outside, frosted inside. First match wins.
        internal sealed class OpticPart
        {
            public readonly string Name;
            public readonly float[] Values = new float[12];

            public OpticPart(string name, float size, float x0, float y0, float x1, float y1, float lumMin, float lumMax, float brMin, float brMax,
                             float smoothFront, float metallic, float transmission, float smoothBack)
            {
                Name = name;
                float[] v = { x0 / size, 1f - y1 / size, x1 / size, 1f - y0 / size, lumMin, lumMax, brMin, brMax, smoothFront, metallic, transmission, smoothBack };
                Array.Copy(v, Values, 12);
            }

            public static OpticPart Rect(string name, float x0, float y0, float x1, float y1, float smoothFront, float smoothBack = -1f) =>
                new OpticPart(name, 1024f, x0, y0, x1, y1, -1f, 2f, -2f, 2f, smoothFront, 0f, 0f, smoothBack);
        }

        internal static readonly Dictionary<string, OpticPart[]> OpticParts = new Dictionary<string, OpticPart[]>
        {
            // the minshuku's building atlas (m_ks_m01_door00_00: o_ks_m01_min00a_01, hanare00)
            ["t_ks_m01_door00_00"] = new[]
            {
                OpticPart.Rect("entrance glass (frosted, smooth face out)", 163, 245, 358, 770, 0.92f, 0.3f),
                OpticPart.Rect("mailbox window (clear plastic)", 874, 651, 992, 716, 0.9f),
                new OpticPart("mailbox (red enamel on steel)", 1024f, 594, 637, 1024, 1024, -1f, 2f, -2f, -0.1f, 0.6f, 0f, 0f, -1f),
                OpticPart.Rect("sign board (varnished cedar)", 445, 383, 595, 924, 0.5f),
                OpticPart.Rect("weathered planks", 0, 0, 1024, 1024, 0.15f),
            },
            // the shoji and glass doors on the minshuku's rooms (m_ks_r07_door03: o_ks_m01_min00c_00off)
            ["t_ks_r07_door00e"] = new[]
            {
                new OpticPart("shoji paper", 1024f, 0, 0, 497, 497, 0.8f, 2f, -2f, 2f, 0.12f, 0f, 0f, -1f),
                OpticPart.Rect("patterned glass (smooth face out)", 0, 499, 405, 702, 0.92f, 0.3f),
                new OpticPart("glass panes", 1024f, 400, 0, 1024, 1024, -1f, 2f, 0.015f, 2f, 0.92f, 0f, 0f, -1f),
                new OpticPart("glass panes", 1024f, 0, 700, 400, 1024, -1f, 2f, 0.015f, 2f, 0.92f, 0f, 0f, -1f),
                OpticPart.Rect("planed lattice and frames", 0, 0, 1024, 1024, 0.3f),
            },
        };


        // 0.9.72: a name's words: split at _ ( ) [ ] . - and spaces, the trailing number taken off ("kabe00" -> "kabe")
        internal static readonly char[] NameSeparators = { '_', ' ', '(', ')', '[', ']', '.', '-' };

        internal static List<string> NameWords(string name)
        {
            var words = new List<string>();
            foreach (string part in name.ToLowerInvariant().Split(NameSeparators, StringSplitOptions.RemoveEmptyEntries))
            {
                string w = part.TrimEnd('0', '1', '2', '3', '4', '5', '6', '7', '8', '9');
                if (w.Length > 0)
                    words.Add(w);
            }
            return words;
        }

        // 0.9.72: does a key name this source? Keys with a digit or "_" are exact pieces of names (substring); others must
        // be a whole word, or (five letters and more) inside one. 0.9.35 - 0.9.71 looked for every key anywhere in the material,
        // texture and renderer names together: the minshuku's "hanare" (annex) held "hana" (flowers: its walls and roof let
        // 30 % of the light through), Free H's "tatami" held "ami" (a bare-metal grill: the floor was metal), a grill's brick
        // base (material "renga") went by the renderer's "gril"
        internal static bool NamesKey(string source, List<string> words, string key)
        {
            if (key.IndexOf('_') >= 0 || key.IndexOfAny("0123456789".ToCharArray()) >= 0)
                return source.Contains(key);
            foreach (string w in words)
                if (w == key || (key.Length >= 5 && w.Contains(key)))
                    return true;
            return false;
        }


        // ---- ApplyOptics' lookup (0.9.72): the material's own name first, then its texture's, the renderer's last; first
        // optic in table order whose key names the source. Returns null when nothing matched.
        internal static Optic FindOptic(string materialName, string mainTexture, string rendererName, out string key, out string where)
        {
            string mainTex = mainTexture ?? "";
            foreach (string source in new[] { materialName.ToLowerInvariant(), mainTex.ToLowerInvariant(), (rendererName ?? "").ToLowerInvariant() })
            {
                List<string> words = NameWords(source);
                foreach (Optic o in Optics)
                    foreach (string k in o.Keys)
                    {
                        if (!NamesKey(source, words, k))
                            continue;
                        key = k;
                        where = source == materialName.ToLowerInvariant() ? "the material" : source == mainTex.ToLowerInvariant() ? "the texture" : "the renderer";
                        return o;
                    }
            }
            key = where = null;
            return null;
        }

        // PartsFor: by the main texture's name
        internal static OpticPart[] PartsFor(string mainTextureName) =>
            mainTextureName != null && OpticParts.TryGetValue(mainTextureName.ToLowerInvariant(), out OpticPart[] parts) ? parts : null;

        // ---- UnifiedShading's shader families

        // vanilla Koikatsu shaders (Shader Swapper's list, as in Graphics Port) and Vanilla Plus -> KKSUnified; eyes are
        // left alone (nothing to gain, and EyeWPlus drew translucent eye shadow as an opaque band)
        internal static readonly Dictionary<string, string> Mapping = new Dictionary<string, string>
        {
            { "Shader Forge/main_skin", "SkinPlus" },
            { "Koikano/main_skin", "SkinPlus" },
            { "Shader Forge/main_hair", "HairPlus" },
            { "Koikano/hair_main_sun", "HairPlus" },
            { "Shader Forge/main_hair_front", "HairFrontPlus" },
            { "Koikano/hair_main_sun_front", "HairFrontPlus" },
            { "Shader Forge/main_opaque", "MainOpaquePlus" },
            { "Shader Forge/main_opaque2", "MainOpaquePlus" },
            { "Koikano/main_clothes_opaque", "MainOpaquePlus" },
            { "Shader Forge/main_alpha", "MainAlphaPlus" },
            { "Koikano/main_clothes_alpha", "MainAlphaPlus" },
            { "Shader Forge/main_item", "MainItemPlus" },
            { "Koikano/main_clothes_item", "MainItemPlus" },
            { "xukmi/SkinPlus", "SkinPlus" },
            { "xukmi/SkinPlusReflect", "SkinPlusReflect" },
            { "xukmi/SkinPlusTess", "SkinPlusTess" },
            { "xukmi/SkinPlusTessReflect", "SkinPlusTessReflect" },
            { "xukmi/HairPlus", "HairPlus" },
            { "xukmi/HairFrontPlus", "HairFrontPlus" },
            { "xukmi/MainOpaquePlus", "MainOpaquePlus" },
            { "xukmi/MainOpaquePlusTess", "MainOpaquePlusTess" },
            { "xukmi/MainAlphaPlus", "MainAlphaPlus" },
            { "xukmi/MainAlphaPlusTess", "MainAlphaPlusTess" },
            { "xukmi/MainItemPlus", "MainItemPlus" },
            { "xukmi/MainItemAlphaPlus", "MainItemAlphaPlus" },
            // 0.5.3: the reflective Vanilla Plus hair (cards with ME: 820 materials in the dumps) and the studio item shaders
            // (飞霄's hair pieces), all Koikatsu's own property layout
            { "xukmi/HairPlusReflect", "HairPlus" },
            { "xukmi/HairFrontPlusReflect", "HairFrontPlus" },
            { "Shader Forge/main_item_studio", "MainItemPlus" },
            { "Shader Forge/main_item_studio_alpha", "MainItemAlphaPlus" },
            // 0.5.3: KKUTS, Koikatsu's shaders with Unity-Chan Toon Shader lighting. Same textures and colours as Koikatsu's
            // (_MainTex, _ColorMask, _DetailMask, _LineMask, _NormalMap, hair colours), so the matching Koikatsu family takes
            // them: 黍's hair (36 KKUTShair materials), tongues, clothes. Skin and layers over other parts: SwitchToUnified.
            { "KKUTShair", "HairPlus" },
            { "KKUTS", "MainItemPlus" },
            { "KKUTSalpha", "MainItemAlphaPlus" },
        };

        // 0.5.4: Az/Standard* (Acezen's PBR shaders for Koikatsu, set by cards through Material Editor: 黍's outfit, 庄方宜's
        // hair). They keep Koikatsu's texture names (_MainTex, _NormalMap, _ColorMask, _AlphaMask) and add Unity Standard's:
        // _Color as a plain tint, _Metallic, _Glossiness, _MetallicGlossMap, _EmissionMap. The item shaders take them; the
        // translation (TranslatePbr) carries the tint and the emission map over and picks the class from metallic /
        // smoothness. Hair goes to the item shader too, in the hair class: Koikatsu's hair shader would recolour a texture
        // that is already painted.
        internal static readonly Dictionary<string, string> PbrMapping = new Dictionary<string, string>
        {
            { "Az/Standard", "MainItemPlus" },
            { "Az/StandardCutoff", "MainItemPlus" },
            { "Az/StandardItem", "MainItemPlus" },
            { "Az/StandardItemCutout", "MainItemPlus" },
            { "Az/StandardCloth", "MainItemPlus" },
            { "Az/StandardClothCutout", "MainItemPlus" },
            { "Az/StandardHair", "MainItemPlus" },
            { "Az/StandardAlpha", "MainItemAlphaPlus" },
            { "Az/StandardItemAlpha", "MainItemAlphaPlus" },
            { "Az/StandardClothAlpha", "MainItemAlphaPlus" },
        };

        // Eyes, in the face's parts (everything else there stays as the card draws it). Same properties everywhere
        // (_MainTex, _overtex1 / 2, _overcolor1 / 2, _isHighLight, _expression, ...).
        // 0.5.4: PBR eyes (Az/StandardEye*, 黍) need reflections the rooms don't have; they went to the game's own (unlit)
        // eye shader. 0.6.2: an A/B showed the real trouble: unlit eyes do not answer the light ("病娇", pasted on)
        // while the face does, and the PBR eye glows. Irises (the game's, Vanilla Plus's, Az's) now go to our EyePlus, whose
        // anime branch lights them as the face is lit and keeps the card's highlights bright. Eye whites, lines, brows:
        // PBR ones to the game's own shader, the rest untouched (EyeWPlus drew a translucent eye shadow as an opaque band).
        internal static readonly Dictionary<string, string> EyeMapping = new Dictionary<string, string>
        {
            { "Az/StandardEye", Prefix + "EyePlus" },
            { "Koikano/main_eye", Prefix + "EyePlus" },
            { "xukmi/EyePlus", Prefix + "EyePlus" },
            // 0.9.6: Koikatsu's own (KK cards): unlit, they shone like lamps at night under unified lighting
            { "Shader Forge/toon_eye_lod0", Prefix + "EyePlus" },
            { "Az/StandardEyeW", "Koikano/main_eyew" },
        };

        internal static readonly HashSet<string> ScleraShaders = new HashSet<string> { "Koikano/main_eyew", "Az/StandardEyeW", "xukmi/EyeWPlus", "Shader Forge/toon_eyew_lod0" };

        // SwitchEye's choice: on an eye-white renderer the eye-white shaders go to EyeWPlus, otherwise EyeMapping
        internal static bool EyeTarget(string shader, bool sclera, out string target)
        {
            if (sclera && ScleraShaders.Contains(shader))
            {
                target = Prefix + "EyeWPlus";
                return true;
            }
            return EyeMapping.TryGetValue(shader, out target);
        }

        // ---- UnifiedShading.ClassFor (0.10.29), with the material's name and _AnotherRampFull passed in
        internal const int ClassCloth = 0, ClassSkin = 1, ClassFace = 2, ClassHair = 3, ClassLeather = 4, ClassMetal = 5, ClassGem = 6, ClassSheer = 7;

        internal static int ClassFor(string materialName, string target, bool face, bool skin, bool anotherRampFull,
                                     bool pbr, bool pbrHair, bool pbrMetalMap, float pbrMetallic, float pbrSmoothness)
        {
            if (face)
                return ClassFace;
            if (skin || target.StartsWith("Skin", StringComparison.Ordinal))
                return ClassSkin;
            if (target.StartsWith("Hair", StringComparison.Ordinal) || (pbr && pbrHair))
                return ClassHair;
            string name = materialName.ToLowerInvariant();
            if (name.Contains("gem") || name.Contains("jewel") || name.Contains("crystal") || name.Contains("glass") || name.Contains("宝石"))
                return ClassGem;
            if (name.Contains("metal") || name.Contains("金属"))
                return ClassMetal;
            if (anotherRampFull || name.Contains("leather") || name.Contains("皮革") ||
                (pbr && !pbrMetalMap && pbrMetallic < 0.5f && pbrSmoothness >= 0.75f))
                return ClassLeather;
            if (target.Contains("Alpha"))
                return ClassSheer;
            return ClassCloth;
        }

        // ---- RtBridgePlugin.SendCharacterSurface's smoothness / metallic for the rays (0.9.45 - 0.10.29)
        internal sealed class SurfaceInputs
        {
            internal bool HasPbr;          // material.HasProperty(_KKSU_Pbr) && GetFloat(_KKSU_Pbr) > 0.5 && HasProperty(_KKSU_PbrMetal)
            internal float PbrMetal;
            internal bool HasPbrSmooth;
            internal float PbrSmooth;
            internal Func<bool> MetalMapHasMetal; // LineMaskHasMetal(_KKSU_MetalMap)
            internal bool HasUseKKMetal;
            internal float UseKKMetal;
            internal bool HasReflectiveBlend;
            internal float ReflectiveBlend;
            internal bool HasAnotherRampFull;
            internal float AnotherRampFull;
            internal bool HasLineMask;
            internal Func<bool> LineMaskHasMetal; // LineMaskHasMetal(_LineMask)
            internal bool HasReflective;
            internal float Reflective;
        }

        private static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value; // Mathf.Clamp
        private static float Max(float a, float b) => a > b ? a : b;                                                     // Mathf.Max
        private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;                          // Mathf.Clamp01

        internal static void CharacterSurface(int cls, bool physical, SurfaceInputs m, out float smoothness, out float metallic)
        {
            smoothness = cls == 4 ? 0.6f : cls == 5 ? 0.75f : cls == 6 ? 0.9f : 0f;
            if (physical)
                smoothness = cls == 0 ? 0.3f : cls == 1 || cls == 2 ? 0.45f : cls == 3 ? 0.5f : cls == 7 ? 0.35f : smoothness;
            metallic = cls == 5 ? 1f : 0f;
            if (m.HasPbr)
            {
                float pbrMetal = m.PbrMetal;
                if (pbrMetal < 0f)
                {
                    bool any = m.MetalMapHasMetal();
                    smoothness = 0.6f;
                    metallic = any ? 1f : 0f;
                }
                else
                {
                    smoothness = m.HasPbrSmooth ? m.PbrSmooth : smoothness;
                    metallic = pbrMetal;
                }
            }
            else if (m.HasUseKKMetal)
            {
                bool kkMetal = m.UseKKMetal > 0.5f;
                float blend = m.HasReflectiveBlend ? m.ReflectiveBlend : 0f;
                bool whole = m.HasAnotherRampFull && m.AnotherRampFull > 0.5f;
                bool mapped = whole || (m.HasLineMask && m.LineMaskHasMetal());
                if (mapped && !kkMetal && blend > 0.01f)
                {
                    smoothness = Max(smoothness, Clamp(m.HasReflective ? m.Reflective : 0.75f, 0.4f, 0.95f));
                    metallic = Clamp01(blend);
                }
                else if (mapped && kkMetal && smoothness < 0.7f)
                {
                    smoothness = 0.7f;
                    metallic = 0f;
                }
            }
        }
    }
}
