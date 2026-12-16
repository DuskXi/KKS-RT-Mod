// KKS RT Bridge 0.11: the few calls RtBridgePlugin.cs and UnifiedShading.cs make into the material system, each in the
// form the code there used before (an optic, an atlas region list, a class number, a smoothness / metallic pair, a shader
// name), so the rest of the bridge did not change. The values come from the resolved material descriptions (rule packs +
// stages, cached per material); with [Materials] Check against the old tables on, every value is compared with the
// hard-coded tables of 0.10.29 (LegacyMaterialTables) and differences are logged.

using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using KKSRTBridge.Legacy;
using UnityEngine;

namespace KKSRTBridge
{
    internal static partial class MaterialHooks
    {
        private const string Prefix = "KKSUnified/";
        internal static MaterialEngine Engine { get; private set; }
        internal static ManualLogSource Log;
        internal static Func<Texture, bool> LineMaskHasMetalProbe = t => false;
        internal static Action<Material, string> ApplyOptics;
        internal static int ParityChecked, ParityDiffers;
        private static readonly HashSet<string> ParityLogged = new HashSet<string>();

        internal static void Init(BaseUnityPlugin plugin, ManualLogSource log, ConfigFile config, string pluginFolder, string version,
                                  Func<Texture, bool> lineMaskHasMetal, Action<Material, string> applyOptics)
        {
            Log = log;
            try
            {
                InitCore(plugin, log, config, version, lineMaskHasMetal, applyOptics);
            }
            catch (Exception e)
            {
                Engine = null;
                log.LogError("Materials: the material system could not start; the bridge uses the 0.10.29 tables: " + e);
            }
        }

        private static void InitCore(BaseUnityPlugin plugin, ManualLogSource log, ConfigFile config, string version,
                                     Func<Texture, bool> lineMaskHasMetal, Action<Material, string> applyOptics)
        {
            LineMaskHasMetalProbe = lineMaskHasMetal ?? (t => false);
            ApplyOptics = applyOptics;
            MaterialSystem.Log = (level, message) =>
            {
                if (level >= 2) log.LogError(message);
                else if (level == 1) log.LogWarning(message);
                else log.LogInfo(message);
            };
            Engine = new MaterialEngine(log, config, version);
            if (Engine.NativePlugins.Value)
                KKSRTBridge.NativePlugins.LoadAll(log, version); // C / C++ plugins (*.kksrt.dll exporting kksrt_plugin_main)
            BuiltinStages.TextureHasMetal = (facts, property) => facts.UnityObject is Material m && m.HasProperty(property) && LineMaskHasMetal(m.GetTexture(property));
            MaterialSystem.Lookup = o => o is Material m ? Describe(m) : null;
            plugin.gameObject.AddComponent<MaterialSystemBehaviour>();
            plugin.gameObject.AddComponent<MaterialInspector>();
            log.LogInfo("Materials: material system " + Params.Spec + ", rules " + MaterialSystem.RulesFormat + ", SDK " + MaterialSystem.ApiMajor + "." +
                        MaterialSystem.ApiMinor + "; your rule packs go in " + MaterialEngine.UserFolder);
        }

        internal static bool LineMaskHasMetal(Texture texture) => LineMaskHasMetalProbe(texture);

        /// <summary>Did a rule that matched this material carry the tag (glow-is-light: its glow is a real light)?</summary>
        internal static bool Tagged(Material m, string tag)
        {
            try
            {
                ResolvedMaterial r = Describe(m);
                return r != null && r.HasTag(tag);
            }
            catch (Exception e)
            {
                Failed("tags of '" + (m != null ? m.name : "?") + "'", e);
                return false;
            }
        }

        /// <summary>The material's resolved description (as cached), or null if the system has not seen it.</summary>
        internal static ResolvedMaterial Describe(Material m)
        {
            if (Engine == null || m == null)
                return null;
            MaterialEngine.Entry e = Engine.EntryFor(m, false);
            return e != null ? Engine.Resolve(e) : null;
        }

        private static bool SetText(MaterialEngine.Entry e, string key, string value)
        {
            if (e.Text.TryGetValue(key, out string old) ? old == value : value == null)
                return false;
            if (value == null)
                e.Text.Remove(key);
            else
                e.Text[key] = value;
            e.Resolved = null;
            return true;
        }

        private static bool SetNumber(MaterialEngine.Entry e, string key, double? value)
        {
            bool had = e.Numbers.TryGetValue(key, out double old);
            if (value.HasValue ? had && old.Equals(value.Value) : !had)
                return false;
            if (value.HasValue)
                e.Numbers[key] = value.Value;
            else
                e.Numbers.Remove(key);
            e.Resolved = null;
            return true;
        }

        // ---- maps: what ApplyOptics used to look up in the Optic table

        private static MapOptic MapOpticsRules(Material material, string rendererName)
        {
            MaterialEngine.Entry e = Engine.EntryFor(material, true);
            SetText(e, MaterialFacts.Kind, "map");
            SetText(e, MaterialFacts.Renderer, rendererName ?? "");
            ResolvedMaterial r = Engine.Resolve(e);
            MapOptic result = ToMapOptic(r, material.name, material.HasProperty("_Glossiness") ? material.GetFloat("_Glossiness") : 0.5f);
            if (Engine.Check.Value)
                CheckMapOptic(material, rendererName, result);
            return result;
        }

        private static void CheckMapOptic(Material material, string rendererName, MapOptic now)
        {
            string tex = material.HasProperty("_MainTex") && material.GetTexture("_MainTex") != null ? material.GetTexture("_MainTex").name : "";
            LegacyMaterialTables.Optic old = LegacyMaterialTables.FindOptic(material.name, tex, rendererName, out string key, out string where);
            bool same = now == null ? old == null : now.Same(old, key, where);
            Parity(same, "map '" + material.name + "' (" + rendererName + ")",
                   (now != null ? now.ToString() : "unknown"),
                   old == null ? "unknown" : old.Name + " s" + old.Smoothness.ToString("R") + " m" + old.Metallic.ToString("R") + " t" + old.Transmission.ToString("R") +
                                             " coat " + old.Coat.ToString("R") + "/" + old.CoatSmoothness.ToString("R") + " sheen " + old.Sheen.ToString("R") + "/" +
                                             old.SheenRoughness.ToString("R") + " by '" + key + "' in " + where);
        }

        // ---- maps: the atlas regions (PartsFor)

        private static AtlasPart[] AtlasPartsRules(Material material)
        {
            if (material == null || Engine == null)
                return null;
            MaterialEngine.Entry e = Engine.EntryFor(material, true);
            if (!e.Text.ContainsKey(MaterialFacts.Kind))
                SetText(e, MaterialFacts.Kind, "map");
            ResolvedMaterial r = Engine.Resolve(e);
            Contribution c = Override(r, Params.AtlasParts);
            AtlasPart[] parts = c != null ? Parts(c.Value, Engine.CacheKey) : null;
            if (Engine.Check.Value)
            {
                string tex = material.HasProperty("_MainTex") && material.GetTexture("_MainTex") != null ? material.GetTexture("_MainTex").name : null;
                LegacyMaterialTables.OpticPart[] old = LegacyMaterialTables.PartsFor(tex);
                bool same = (parts == null) == (old == null);
                if (same && parts != null)
                {
                    same = parts.Length == old.Length;
                    for (int i = 0; same && i < parts.Length; i++)
                    {
                        same = parts[i].Name == old[i].Name;
                        for (int k = 0; same && k < 12; k++)
                            same = parts[i].Values[k] == old[i].Values[k];
                    }
                }
                Parity(same, "atlas of '" + material.name + "' (" + tex + ")", parts == null ? "none" : parts.Length + " regions", old == null ? "none" : old.Length + " regions");
            }
            return parts;
        }

        // ---- characters: shader families

        private static string Strip(string full) => full != null && full.StartsWith(Prefix, StringComparison.Ordinal) ? full.Substring(Prefix.Length) : full;

        private static bool UnifiedTargetRules(string shader, out string target)
        {
            Engine.EnsureBuilt();
            ShaderEntryModel e = Engine.Rules.ShaderFor(ShaderUse.Character, shader);
            target = e != null ? Strip(e.To) : null;
            return e != null;
        }

        private static bool PbrTargetRules(string shader, out string target)
        {
            Engine.EnsureBuilt();
            ShaderEntryModel e = Engine.Rules.ShaderFor(ShaderUse.Pbr, shader);
            target = e != null ? Strip(e.To) : null;
            return e != null;
        }

        private static bool EyeTargetRules(string shader, bool sclera, out string target)
        {
            Engine.EnsureBuilt();
            ShaderEntryModel e = sclera ? Engine.Rules.ShaderFor(ShaderUse.Sclera, shader) : null;
            if (e == null)
                e = Engine.Rules.ShaderFor(ShaderUse.Eye, shader);
            target = e?.To;
            if (Engine.Check.Value)
            {
                bool had = LegacyMaterialTables.EyeTarget(shader, sclera, out string old);
                Parity(had == (e != null) && old == target, "eye shader " + shader + (sclera ? " (eye white)" : ""), target ?? "none", old ?? "none");
            }
            return e != null;
        }

        /// <summary>Compares the shader families with 0.10.29's tables (once per rule set).</summary>
        internal static void CheckShaderFamilies()
        {
            int same = 0;
            void Compare(Dictionary<string, string> old, ShaderUse use, bool strip)
            {
                foreach (KeyValuePair<string, string> o in old)
                {
                    ShaderEntryModel e = Engine.Rules.ShaderFor(use, o.Key);
                    string now = e == null ? null : strip ? Strip(e.To) : e.To;
                    if (Parity(now == o.Value, use + " shader " + o.Key, now ?? "none", o.Value))
                        same++;
                }
                foreach (KeyValuePair<string, ShaderEntryModel> e in Engine.Rules.Shaders)
                    if ((e.Value.Use ?? ShaderUse.Character) == use && !old.ContainsKey(e.Value.Shader))
                        Parity(false, use + " shader " + e.Value.Shader, e.Value.To, "none");
            }
            Compare(LegacyMaterialTables.Mapping, ShaderUse.Character, true);
            Compare(LegacyMaterialTables.PbrMapping, ShaderUse.Pbr, true);
            foreach (string s in LegacyMaterialTables.ScleraShaders)
                if (Parity(Engine.Rules.ShaderFor(ShaderUse.Sclera, s)?.To == Prefix + "EyeWPlus", "sclera shader " + s, Engine.Rules.ShaderFor(ShaderUse.Sclera, s)?.To ?? "none", Prefix + "EyeWPlus"))
                    same++;
            foreach (KeyValuePair<string, string> o in LegacyMaterialTables.EyeMapping)
                if (Parity(Engine.Rules.ShaderFor(ShaderUse.Eye, o.Key)?.To == o.Value, "eye shader " + o.Key, Engine.Rules.ShaderFor(ShaderUse.Eye, o.Key)?.To ?? "none", o.Value))
                    same++;
            Log.LogInfo("Materials parity: shader families: " + same + " entries as in 0.10.29 (" + ParityDiffers + " differences so far)");
        }

        // ---- characters: class (UnifiedShading.ClassFor)

        private static int CharacterClassRules(Material material, string target, bool face, bool skin, bool overlay, string originalShader,
                                               bool pbr, bool pbrMetalMap, float pbrMetallic, float pbrSmoothness)
        {
            MaterialEngine.Entry e = Engine.EntryFor(material, true);
            SetText(e, MaterialFacts.Kind, "character");
            SetText(e, MaterialFacts.Target, target);
            SetText(e, MaterialFacts.Card, CardOf(material)); // rules/1.2: a card's own pack
            SetText(e, MaterialFacts.Part, face ? "face" : skin ? "body" : "other");
            SetText(e, MaterialFacts.OriginalShader, originalShader);
            // the family as ClassFor knew it: "pbr" only for a material translated from a PBR shader just now (a copy taken in
            // later, Adopt, was not treated as PBR)
            Engine.EnsureBuilt();
            string family = pbr ? "pbr" : Engine.Rules.ShaderFor(ShaderUse.Character, originalShader ?? "")?.Family;
            SetText(e, MaterialFacts.Family, family);
            SetNumber(e, MaterialFacts.Overlay, overlay ? 1 : 0);
            SetNumber(e, "asset.metallic", pbr ? pbrMetallic : (double?)null);
            SetNumber(e, "asset.smoothness", pbr ? pbrSmoothness : (double?)null);
            SetNumber(e, "asset.metallicMap", pbr ? (pbrMetalMap ? 1 : 0) : (double?)null);
            SetNumber(e, "classSlot", null); // the class is being decided: not the one the material carries
            e.Resolved = null;
            ResolvedMaterial r = Engine.Resolve(e);
            int cls = ClassIndex(r);
            if (Engine.Check.Value)
            {
                double? ramp = UnityFacts.ReadProperty(material, "_AnotherRampFull");
                bool pbrHair = pbr && (originalShader ?? "").IndexOf("Hair", StringComparison.OrdinalIgnoreCase) >= 0;
                int old = LegacyMaterialTables.ClassFor(material.name, target, face, skin, ramp.HasValue && (float)ramp.Value > 0.5f, pbr, pbrHair, pbrMetalMap, pbrMetallic, pbrSmoothness);
                Parity(old == cls, "class of '" + material.name + "' (" + target + ")", Params.Classes[cls], Params.Classes[old]);
            }
            return cls;
        }

        // ---- characters: the surface for the rays (SendCharacterSurface)

        private static void CharacterSurfaceRules(Material material, int cls, bool physical, out float smoothness, out float metallic)
        {
            MaterialEngine.Entry e = Engine.EntryFor(material, true);
            if (!e.Text.ContainsKey(MaterialFacts.Kind))
            {
                // not switched by us this session (taken in after a reload): what can be told from the material
                SetText(e, MaterialFacts.Kind, "character");
                SetText(e, MaterialFacts.Target, Strip(material.shader != null ? material.shader.name : ""));
                SetText(e, MaterialFacts.Part, material.HasProperty("_KKSU_IsFace") && material.GetFloat("_KKSU_IsFace") > 0.5f ? "face" : "other");
            }
            SetText(e, MaterialFacts.Shading, physical ? "physical" : "anime");
            SetNumber(e, "classSlot", cls);
            SetText(e, MaterialFacts.Card, CardOf(material));
            ResolvedMaterial r = Engine.Resolve(e);
            SurfaceOf(r, out smoothness, out metallic);
            if (Engine.Check.Value)
            {
                LegacyMaterialTables.SurfaceInputs m = LegacySurfaceInputs(material);
                LegacyMaterialTables.CharacterSurface(cls, physical, m, out float oldSmooth, out float oldMetal);
                Parity(oldSmooth == smoothness && oldMetal == metallic, "surface of '" + material.name + "' class " + cls + (physical ? " physical" : " anime"),
                       "smoothness " + smoothness.ToString("R") + " metallic " + metallic.ToString("R"), "smoothness " + oldSmooth.ToString("R") + " metallic " + oldMetal.ToString("R"));
            }
        }

        // ---- characters: a material's own surface for the raster shader (stage 2, the skin line)

        private static readonly int OwnSurfaceId = Shader.PropertyToID("_KKSU_Surface");
        private static readonly int OwnColourId = Shader.PropertyToID("_KKSU_SurfaceColour"); // 2026-11-12: x the drawn colour's scale
        private static readonly int ClothSheenId = Shader.PropertyToID("_KKSU_Sheen"); // 0.10.59
        private static readonly int MeasuredId = Shader.PropertyToID("_KKSU_Measured"); // 2026-11-11, the realistic style

        /// <summary>When the rules turn kksrt.surfaceForShading on for this material, the unified shader takes its own surface
        /// (x 1, y smoothness = 1 - roughness, z F0 from ior) instead of its class's; otherwise x 0. Physical shading only (the
        /// anime style has no use for it). Applied where the class is set (UnifiedShading's switch and adopt, Reapply).</summary>
        internal static void ApplyOwnSurface(Material material, int cls)
        {
            if (material == null || !material.HasProperty("_KKSU_Class"))
                return;
            Vector4 own = Vector4.zero, sheen = Vector4.zero, colour = new Vector4(1f, 0f, 0f, 0f), measured = Vector4.zero;
            if (Engine != null)
                try
                {
                    MaterialEngine.Entry e = Engine.EntryFor(material, true);
                    if (!e.Text.ContainsKey(MaterialFacts.Kind))
                    {
                        SetText(e, MaterialFacts.Kind, "character");
                        SetText(e, MaterialFacts.Target, Strip(material.shader != null ? material.shader.name : ""));
                        SetText(e, MaterialFacts.Part, material.HasProperty("_KKSU_IsFace") && material.GetFloat("_KKSU_IsFace") > 0.5f ? "face" : "other");
                    }
                    SetText(e, MaterialFacts.Shading, "physical");
                    SetNumber(e, "classSlot", cls);
                    SetText(e, MaterialFacts.Card, CardOf(material));
                    ResolvedMaterial r = Engine.Resolve(e);
                    if (r.TryGetNumber(Params.SurfaceForShading, out double on) && on > 0.5)
                    {
                        double rough = r.TryGetNumber(Params.Roughness, out double v) ? v : 0.5;
                        double ior = r.TryGetNumber(Params.Ior, out double n) ? Math.Max(1.0, n) : 1.5;
                        double f0 = (ior - 1.0) / (ior + 1.0);
                        // stage 2 (the skin line, 2026-11-03): w how much of it a film of saliva covers (clearcoat), its own
                        // near-mirror lobe beside the surface's (KKSUnified.cginc; the tongue: docs/skin/黏膜.md)
                        double coat = r.TryGetNumber(Params.Clearcoat, out double cc) ? Math.Max(0.0, Math.Min(1.0, cc)) : 0.0;
                        own = new Vector4(1f, (float)(1.0 - Math.Max(0.0, Math.Min(1.0, rough))), (float)(f0 * f0), (float)coat);
                        // 2026-11-12 (黍's teeth glowed white in her half-open mouth by day): the card paints the teeth near
                        // white and nothing took it to enamel's measured reflectance, as the skin's is (Skin reflectance scale)
                        if (r.TryGetNumber(Params.ReflectanceScale, out double scale))
                            colour.x = (float)Math.Max(0.0, Math.Min(1.0, scale));
                    }
                    // 0.10.59 (stage 2, clothes): the cloth's fibre sheen, as the map's fabrics take it (sheenColor's brightest
                    // channel as its weight, sheenRoughness as the Charlie lobe's alpha; KKSUCloth.cginc)
                    ParamValue sc = r.Get(Params.SheenColor);
                    double weight = 0.0;
                    if (sc != null)
                        foreach (double x in sc.Numbers)
                            weight = Math.Max(weight, x);
                    if (weight > 0.0)
                        sheen = new Vector4((float)Math.Min(1.0, weight),
                                            (float)(r.TryGetNumber(Params.SheenRoughness, out double sr) ? Math.Max(0.05, Math.Min(1.0, sr)) : 0.5), 0f, 0f);
                    // 2026-11-11 the realistic style: the measured albedo range of what it is made of (character-surface.yaml:
                    // cloth 0.03 - 0.8, ...); the realistic program (KKSU_REALISTIC_CHARA) brings the card's colour into it
                    if (r.TryGetNumber(Params.AlbedoMin, out double albedoMin) | r.TryGetNumber(Params.AlbedoMax, out double albedoMax))
                        measured = new Vector4(albedoMin > 0.0 ? (float)albedoMin : 0.03f, albedoMax > 0.0 ? (float)albedoMax : 0.9f, 0f, 1f);
                }
                catch (Exception ex)
                {
                    Failed("own surface of '" + material.name + "'", ex);
                }
            material.SetVector(OwnSurfaceId, own);
            material.SetVector(OwnColourId, colour);
            material.SetVector(ClothSheenId, sheen);
            material.SetVector(MeasuredId, measured);
        }

        // ---- parity log

        /// <summary>Counts a comparison; logs a difference once per subject. Returns same.</summary>
        internal static bool Parity(bool same, string subject, string now, string old)
        {
            ParityChecked++;
            if (same)
                return true;
            ParityDiffers++;
            if (ParityLogged.Add(subject + "|" + now + "|" + old))
                Log.LogWarning("Materials parity: DIFFERENT " + subject + ": rules give " + now + ", 0.10.29 gave " + old);
            return false;
        }

        // ---- after the rules changed (a reload, a plugin's pack): every material seen so far gets them again

        internal static void Reapply()
        {
            Engine.DropDead();
            int maps = 0, characters = 0;
            foreach (MaterialEngine.Entry e in new List<MaterialEngine.Entry>(Engine.Entries.Values))
            {
                Material m = e.Material;
                if (m == null)
                    continue;
                e.Resolved = null;
                if (e.Kind == "map" && e.Text.ContainsKey(MaterialFacts.Renderer) && m.HasProperty("_KKSU_Optics") && ApplyOptics != null)
                {
                    ApplyOptics(m, e.Text[MaterialFacts.Renderer]);
                    maps++;
                }
                else if (e.Kind == "character" && e.Text.ContainsKey(MaterialFacts.Target) && m.HasProperty("_KKSU_Class") &&
                         m.shader != null && m.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                {
                    e.Numbers.Remove("classSlot");
                    ResolvedMaterial r = Engine.Resolve(e);
                    m.SetFloat("_KKSU_Class", ClassIndex(r));
                    ApplyOwnSurface(m, ClassIndex(r));
                    characters++;
                }
            }
            Log.LogInfo("Materials: the new rules applied to " + maps + " map and " + characters + " character materials");
        }
    }

    /// <summary>Per-frame duties: hot keys, rebuilding when packs or plugins changed, the game's mode for RenderContext.</summary>
    internal sealed class MaterialSystemBehaviour : MonoBehaviour
    {
        private float _nextModeCheck;
        private bool _checkedFamilies;
        private int _lastBuilds;

        private void Update()
        {
            MaterialEngine engine = MaterialHooks.Engine;
            if (engine == null)
                return;
            if (engine.ReloadKey.Value.IsDown())
            {
                MaterialHooks.Log.LogInfo("Materials: reloading the rule packs (" + engine.ReloadKey.Value + ")");
                engine.MarkDirty();
            }
            engine.EnsureBuilt();
            // rebuilt (here, or inside a hook while a map or a character loaded): the materials seen under the old rules get the new
            if (engine.Builds != _lastBuilds)
            {
                if (_lastBuilds > 0)
                    MaterialHooks.Reapply();
                _lastBuilds = engine.Builds;
                _checkedFamilies = false;
            }
            if (!_checkedFamilies && engine.Rules != null && engine.Check.Value)
            {
                _checkedFamilies = true;
                MaterialHooks.CheckShaderFamilies();
            }
            if (Time.unscaledTime >= _nextModeCheck)
            {
                _nextModeCheck = Time.unscaledTime + 1f;
                RenderContext now = DetectMode();
                RenderContext was = MaterialSystem.Render;
                if (now.Mode != was.Mode || now.Scene != was.Scene || now.Quality != was.Quality || now.CaptureFps != was.CaptureFps)
                {
                    // what the material system has cost so far (it works when materials appear, never per frame)
                    if (engine.Resolves > 0)
                        MaterialHooks.Log.LogInfo("Materials: " + engine.Entries.Count + " materials known, " + engine.Resolves + " resolutions in " +
                                                  engine.ResolveMilliseconds.ToString("0") + " ms (mean " + (engine.ResolveMilliseconds / engine.Resolves).ToString("0.000") +
                                                  " ms, median " + engine.MedianMilliseconds().ToString("0.000") + " ms, slowest " + engine.SlowestMilliseconds.ToString("0.0") +
                                                  " ms), " + engine.Hits + " answered from the cache, " + engine.Revalidations + " resolved again after a change" +
                                                  (engine.Check.Value ? "; parity: " + MaterialHooks.ParityChecked + " checks, " + MaterialHooks.ParityDiffers + " different" : "") +
                                                  (MaterialHooks.Failures > 0 ? "; " + MaterialHooks.Failures + " FAILURES (answered as 0.10.29)" : ""));
                    MaterialSystem.SetRenderContext(now);
                    if (now.Mode != was.Mode && was.Mode != GameMode.Unknown)
                        MaterialHooks.Log.LogInfo("Materials: render context " + now);
                }
            }
        }

        private static RenderContext DetectMode()
        {
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? "";
            var c = new RenderContext { Scene = scene };
            // a recorder taking frames (MaterialSystem.RequestCapture): video, with its quality and frame rate
            if (MaterialSystem.TryGetCapture(out RenderQuality quality, out float fps, out string _))
            {
                c.Mode = GameMode.Video;
                c.Quality = quality;
                c.CaptureFps = fps;
            }
            else if (Application.productName.IndexOf("Studio", StringComparison.OrdinalIgnoreCase) >= 0)
                c.Mode = GameMode.Studio;
            else if (scene == "Title" || scene == "Logo")
                c.Mode = GameMode.Title;
            else if (scene == "CustomScene")
                c.Mode = GameMode.Maker;
            else if (scene == "Action")
                c.Mode = GameMode.MainGame;
            else if (scene == "FreeH" || scene == "H")
                c.Mode = GameMode.FreeH;
            else
            {
                // 0.10.71 (generality): a scene this list does not know (a mod's own, a replacement of the main game): what is
                // running in it (the game's H scene, its main game, its maker), else the mode it had
                GameMode found = ModeFromContent();
                c.Mode = found != GameMode.Unknown ? found : MaterialSystem.Render.Mode;
            }
            return c;
        }

        private static GameMode ModeFromContent()
        {
            try
            {
                if (UnityEngine.Object.FindObjectOfType<HSceneProc>() != null)
                    return GameMode.FreeH;
                if (UnityEngine.Object.FindObjectOfType<ActionScene>() != null)
                    return GameMode.MainGame;
                if (UnityEngine.Object.FindObjectOfType<ChaCustom.CustomBase>() != null)
                    return GameMode.Maker;
            }
            catch (Exception)
            {
                // a type missing in this game version: the name list and the last mode only
            }
            return GameMode.Unknown;
        }
    }
}
