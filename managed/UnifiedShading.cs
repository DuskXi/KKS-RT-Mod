// KKS Unified shading. Loads kks_unified.unity3d (unity\KKSUnified: our fork of xukmi's KKShadersPlus, MIT, renamed
// KKSUnified/*, built with the game's Unity 2019.4.9) and switches every character material drawn with a vanilla
// Koikatsu, a Vanilla Plus or (on the body and face) a KKUTS shader to the matching KKSUnified shader.
//
// U1 (0.4.0) proved the switching with the fork unchanged. U2a (0.4.2): the shaders read one set of global controls
// (KKSUnified.cginc), set here every frame from the config so they can be tuned live: how faces take light and cast
// shadows (KKS never sets Koikatsu's own _FaceNormalG / _FaceShadowG, so V+'s anime face handling did nothing: realistic
// nose shading, the bangs' shadow as a band over the eyes), how much cast shadow skin / hair / clothes show, normal map,
// specular and rim strength. Faces get the per-material flag _KKSU_IsFace and, where the card replaced it, Koikatsu's
// default face mask.
//
// Switching back is exact and never fights other plugins: the KKSUnified shaders exist only here, so a material that
// still has one is still ours; one that has something else now (MaterialEditor, an outfit change, Graphics Port) is left
// alone and forgotten. Material Editor knows our shaders (registered in its list), and copies it makes of our materials
// are taken in too (0.4.1).
//
// The bundle is read into memory (not kept open), so build_shaders.ps1 -Install can replace it while the game runs and
// Ctrl+Shift+Home loads the new one.

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge
{
    internal sealed partial class UnifiedShading // 2026-11-13: partial - the zipmod shader census in managed/ShaderCensus.cs
    {
        private const string BundleFile = "kks_unified.unity3d";
        private const string Prefix = "KKSUnified/";
        private const string DefaultFaceMask = "cf_face_00_md2";

        // 0.11: the shader families (vanilla, Vanilla Plus, KKUTS, Az PBR, eyes) moved to the rule packs
        // (rules\kksrt-default\shader-families.yaml); the 0.10.29 tables are in managed\Materials\LegacyMaterialTables.cs

        private sealed class Pbr
        {
            internal Color Tint = Color.white;
            internal float Metallic, Smoothness;
            internal bool Hair;
            internal Texture MetalMap;          // 0.9.46: Standard's _MetallicGlossMap (r metallic, a smoothness)
            internal float GlossMapScale = 1f;
        }

        // a property our shader has and the material's shader before it did not, with our shader's default
        private struct Introduced
        {
            internal string Name;
            internal bool IsFloat;
            internal Vector4 Default;
        }

        // the live controls (KKSUnified.cginc), filled from the config by the plugin
        internal sealed class Settings
        {
            internal float FaceNormal = 0.6f, FaceShadow = 0.75f;
            internal float ShadowSkin = 1f, ShadowHair = 1f, ShadowClothes = 1f;
            internal float NormalStrength = 0.7f, Specular = 1f, Rim = 1f;
            internal bool HideHairGloss = true; // 0.5.3: cards' gloss layers on hair not drawn (IsGlossLayer)
            internal bool UtsFaceLayers;        // 2026-11-13: KKUTS layers over the face lit as the face (Decide)
            internal bool FaceMeshLayers;       // 2026-11-14: other materials on the face renderer as face layers (SwitchFaceMeshLayer), off by default
            internal string SkipShaders = "";   // 2026-11-13: [Debug] Takeover skips shaders (name parts, ';'): left on their own
            internal bool RTAO;                 // 0.6.0: the bridge is tracing ambient occlusion (set by the plugin)
            internal float EyeGlint = 0.8f;     // 0.6.3: the eye catchlight that follows the key light
            internal bool RTIndirect;           // 0.7.0: the bridge is tracing indirect light (set by the plugin)
            internal float GIStrength = 1f;
            internal float GIReference = 0.35f; // the indirect light that leaves Koikatsu's ambient as it is (0.7.2: the room's average)
            // U2b: the active preset (style number, ambient, one parameter row per material class)
            internal UnifiedPreset Preset = UnifiedPreset.ModernAnime();
        }

        private static readonly int ClassId = Shader.PropertyToID("_KKSU_Class");
        // 2026-11-12 (generality review T1 / T4 / T7): a character's parts by the game's own lists - ChaInfo's renderers, its hair
        // and accessory components, its reference objects - not by renderer or shader names (the eye whites were "cf_Ohitomi_L/R",
        // the mouth "o_tang / cf_O_tooth / cf_O_canine", hair a hair-named shader: a mod head, a renamed copy, hair on any other
        // shader fell through). Filled per character by CollectParts
        private readonly HashSet<Renderer> _partIris = new HashSet<Renderer>(), _partSclera = new HashSet<Renderer>(),
                                           _partFaceLayer = new HashSet<Renderer>(), _partHair = new HashSet<Renderer>(),
                                           _partItem = new HashSet<Renderer>();
        // the layers the game draws over the face besides eyelines, brows and the nose line: tears and the comic eyes
        private static readonly ChaReference.RefObjKey[] FaceLayerKeys =
        {
            ChaReference.RefObjKey.S_TEARS_01, ChaReference.RefObjKey.S_TEARS_02, ChaReference.RefObjKey.S_TEARS_03,
            ChaReference.RefObjKey.N_Gag00, ChaReference.RefObjKey.N_Gag01, ChaReference.RefObjKey.N_Gag02,
        };
        private static readonly int StyleId = Shader.PropertyToID("_KKSU_Style");
        private static readonly int ClassAId = Shader.PropertyToID("_KKSU_ClassA");
        private static readonly int ClassBId = Shader.PropertyToID("_KKSU_ClassB");
        private static readonly int ClassCId = Shader.PropertyToID("_KKSU_ClassC");
        private static readonly int ClassDId = Shader.PropertyToID("_KKSU_ClassD");
        private static readonly int ToneId = Shader.PropertyToID("_KKSU_Tone");
        private static readonly int AmbientSkyId = Shader.PropertyToID("_KKSU_AmbientSky");
        private static readonly int AmbientGroundId = Shader.PropertyToID("_KKSU_AmbientGround");
        private static readonly int RTAOOnId = Shader.PropertyToID("_KKSU_RTAOOn");
        private static readonly int AOId = Shader.PropertyToID("_KKSU_AO");
        private static readonly int EyeGlintId = Shader.PropertyToID("_KKSU_EyeGlint");
        private static readonly int GIId = Shader.PropertyToID("_KKSU_GI");
        private static readonly int RTIndirectOnId = Shader.PropertyToID("_KKSU_RTIndirectOn");
        private static readonly int AnotherRampFullId = Shader.PropertyToID("_AnotherRampFull");
        private static readonly int UseKKMetalId = Shader.PropertyToID("_UseKKMetal");

        // class slots (KKSUnified.cginc KKSU_CLASS_*)
        internal const int ClassCloth = 0, ClassSkin = 1, ClassFace = 2, ClassHair = 3, ClassLeather = 4, ClassMetal = 5, ClassGem = 6, ClassSheer = 7;

        // 0.11: which class a switched material is: rules\kksrt-default\character-classes.yaml (ClassFor of 0.10.29 is in
        // managed\Materials\LegacyMaterialTables.cs)

        private sealed class Swap
        {
            internal Shader Original;
            internal Shader Unified;
            internal int Queue;
            internal bool Face;
            internal bool FaceMaskReplaced;
            internal Texture FaceMask;
            internal float? Cutoff;
            internal Introduced[] Added; // 0.5.4: properties our shader brought in (see CleanUpAfterOthers)
            internal string Route; // 2026-11-12 (creator tools): the way it was taken over, as the census logs it
            internal OwnValues Own; // 2026-12-12: our own values on it once taken over (ChangeShader, ForgetChanged)
        }

        // 2026-11-12 (creator tools, managed/Creator): how a material came onto one of our shaders (null: it did not)
        internal string RouteOf(Material material) =>
            material != null && _swaps.TryGetValue(material, out Swap swap) && material.shader == swap.Unified ? swap.Route ?? "?" : null;

        private static readonly int IsFaceId = Shader.PropertyToID("_KKSU_IsFace");
        private static readonly int NormalMaskId = Shader.PropertyToID("_NormalMask");
        private static readonly int CutoffId = Shader.PropertyToID("_Cutoff");
        private static readonly int ActiveId = Shader.PropertyToID("_KKSU_Active");
        private static readonly int FaceNormalId = Shader.PropertyToID("_KKSU_FaceNormal");
        private static readonly int FaceShadowId = Shader.PropertyToID("_KKSU_FaceShadow");
        private static readonly int ShadowSkinId = Shader.PropertyToID("_KKSU_ShadowSkin");
        private static readonly int ShadowHairId = Shader.PropertyToID("_KKSU_ShadowHair");
        private static readonly int ShadowClothesId = Shader.PropertyToID("_KKSU_ShadowClothes");
        private static readonly int NormalStrengthId = Shader.PropertyToID("_KKSU_NormalStrength");
        private static readonly int SpecularId = Shader.PropertyToID("_KKSU_Specular");
        private static readonly int RimId = Shader.PropertyToID("_KKSU_Rim");

        private readonly ManualLogSource _log;
        private readonly string _bundlePath;
        private readonly Dictionary<string, Shader> _shaders = new Dictionary<string, Shader>();
        private readonly Dictionary<Material, Swap> _swaps = new Dictionary<Material, Swap>();
        private readonly List<Material> _materials = new List<Material>();

        // 2026-11-13 (VRAM line): letting go of what no character uses any more (PlanPrune / PruneSome below). _swaps, _hidden and
        // _tessByUs keep the materials they hold by strong reference, and only a destroyed one ever left them; a character who goes
        // leaves hers behind, never destroyed, and a reference here is enough to keep them - and every texture their properties
        // point to - from Unity's unload. Measured 2026-11-13 at the title after a four-map walk: _swaps 4584 entries, all on no
        // renderer, reaching 9.8 GB of render textures; the same walk with unified shading off left about 3.6 GB less.
        private const float PruneAfter = 60f; // s on no character renderer: past an outfit change or a character reload
        private const int PrunePerFrame = 64; // materials put back a frame: leaving a map lets go of thousands at once
        private const double PruneFrameMs = 1.0; // and no longer than this a frame: setting .shader is not free
        private readonly HashSet<int> _seenThisPass = new HashSet<int>(); // materials on the characters' renderers in this pass
        private readonly HashSet<int> _scannedThisPass = new HashSet<int>(); // the characters this pass scanned (instance ids)
        private readonly List<Material> _seenScratch = new List<Material>();
        // instance id -> since when on no character; two, swapped each pass, so a pass makes no garbage
        private Dictionary<int, float> _unseenSince = new Dictionary<int, float>(), _unseenNext = new Dictionary<int, float>();
        private readonly List<Material> _pruneQueue = new List<Material>();
        private readonly HashSet<int> _pruneCounted = new HashSet<int>(); // render textures already in this round's estimate
        private int _prunedThisRound;
        private long _prunedBytes;
        private double _pruneConfirmMs, _pruneWorstFrameMs;
        internal int Pruned; // in all, this session
        internal bool LetGo = true; // [Unified shading] Let go of materials no character uses
        private readonly HashSet<string> _overlaysLogged = new HashSet<string>(); // 0.10.35
        private readonly HashSet<string> _routesLogged = new HashSet<string>(); // 2026-11-12: the census's "shader -> target by route"

        // 0.10.35: a material's shader properties and their values, for the log (what a shader of our own would have to read)
        private static string ShaderProperties(Material m, int max = 40)
        {
            var sb = new System.Text.StringBuilder();
            Shader s = m.shader;
            int n = s.GetPropertyCount();
            for (int i = 0; i < n && i < max; i++)
            {
                string name = s.GetPropertyName(i);
                sb.Append(name).Append('=');
                switch (s.GetPropertyType(i))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color:
                        Color c = m.GetColor(name);
                        sb.Append('(').Append(c.r.ToString("0.##")).Append(',').Append(c.g.ToString("0.##")).Append(',').Append(c.b.ToString("0.##")).Append(',').Append(c.a.ToString("0.##")).Append(')');
                        break;
                    case UnityEngine.Rendering.ShaderPropertyType.Float:
                    case UnityEngine.Rendering.ShaderPropertyType.Range:
                        sb.Append(m.GetFloat(name).ToString("0.###"));
                        break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture:
                        Texture t = m.GetTexture(name);
                        sb.Append(t != null ? t.name : "-");
                        break;
                    default:
                        sb.Append(s.GetPropertyType(i));
                        break;
                }
                sb.Append(' ');
            }
            return sb.ToString();
        }
        private readonly List<Material> _forget = new List<Material>();
        private readonly Dictionary<string, Shader> _originalByName = new Dictionary<string, Shader>();
        private readonly Dictionary<string, Shader> _vanillaPlus = new Dictionary<string, Shader>();
        private readonly HashSet<string> _faceLogged = new HashSet<string>();
        private AssetBundle _bundle;
        private bool _loadTried, _everOn, _globalsOn;
        private float _nextScan;
        private Texture _defaultFaceMask;

        // 2026-11-18 (read-only, BotStats unifiedPasses / unifiedScanning): the scan passes finished so far and whether one is
        // under way. A wait for "a pass begun after now has finished" (the passes done grown by 2, or by 1 with none under way
        // now) sees every material a change just before it brought in taken over - the per-picture settle of the render bot uses
        // it (a shots command that dressed the characters again took its picture before the next pass, 11-18 pershot_check indoor)
        internal static int PassesDone;
        internal bool Scanning => _scanQueue != null;

        internal readonly Settings Values = new Settings();
        internal bool On { get; private set; }
        internal int Swapped => _swaps.Count;

        // 2026-11-11: the instance, for a unified shader by its full name (Perf: the measurement switches)
        internal static UnifiedShading Current;

        internal Shader ByName(string fullName)
        {
            if (fullName == null || !fullName.StartsWith(Prefix, StringComparison.Ordinal))
                return null;
            return _shaders.TryGetValue(fullName.Substring(Prefix.Length), out Shader shader) ? shader : null;
        }

        internal UnifiedShading(ManualLogSource log, string pluginFolder)
        {
            Current = this;
            _log = log;
            _bundlePath = Path.Combine(pluginFolder, BundleFile);
        }

        // 2026-11-11 (Perf/SaveGuard): while the studio saves a scene or a card, the materials on their own shaders; switched again
        // the frame after
        private bool _suspended;

        internal void SuspendForSave(ManualLogSource log)
        {
            if (!On || _suspended)
                return;
            _suspended = true;
            RestoreAll();
            log?.LogInfo("Unified shading: the game's shaders back while saving");
        }

        internal void ResumeAfterSave()
        {
            if (!_suspended)
                return;
            _suspended = false;
            _nextScan = 0f;
        }

        internal void SetOn(bool on)
        {
            if (on == On)
                return;
            On = on;
            if (on)
                _nextScan = 0f;
            else
                RestoreAll();
        }

        // 2026-11-17: everything back to its own shader and switched again on the next scan, by the rules as they are now (a
        // debug switch that changes how parts are taken over, for a same-session A/B)
        internal void Retake()
        {
            if (!On)
                return;
            RestoreAll();
            _nextScan = 0f;
        }

        // Ctrl+Shift+Home: everything back, the new bundle from disk, everything switched again on the next scan
        internal void Reload()
        {
            RestoreAll();
            if (_bundle != null)
                _bundle.Unload(false); // materials Material Editor copied keep the old shaders until the next scan updates them
            _bundle = null;
            _shaders.Clear();
            _loadTried = false;
            _nextScan = 0f;
            _log.LogInfo("Unified shading: reloading " + BundleFile);
        }

        // every frame: the controls the shaders read
        internal void ApplyGlobals()
        {
            if (!On)
            {
                if (_globalsOn)
                    Shader.SetGlobalFloat(ActiveId, 0f);
                _globalsOn = false;
                return;
            }
            _globalsOn = true;
            Shader.SetGlobalFloat(ActiveId, 1f);
            Shader.SetGlobalFloat(FaceNormalId, Values.FaceNormal);
            Shader.SetGlobalFloat(FaceShadowId, Values.FaceShadow);
            Shader.SetGlobalFloat(ShadowSkinId, Values.ShadowSkin);
            Shader.SetGlobalFloat(ShadowHairId, Values.ShadowHair);
            Shader.SetGlobalFloat(ShadowClothesId, Values.ShadowClothes);
            Shader.SetGlobalFloat(NormalStrengthId, Values.NormalStrength);
            Shader.SetGlobalFloat(SpecularId, Values.Specular);
            Shader.SetGlobalFloat(RimId, Values.Rim);
            UnifiedPreset preset = Values.Preset;
            Shader.SetGlobalFloat(StyleId, preset.Style);
            Shader.SetGlobalVectorArray(ClassAId, preset.A);
            Shader.SetGlobalVectorArray(ClassBId, preset.B);
            Shader.SetGlobalVectorArray(ClassCId, preset.C);
            Shader.SetGlobalVectorArray(ClassDId, preset.D);
            Shader.SetGlobalVector(ToneId, preset.Tone);
            Shader.SetGlobalVector(AmbientSkyId, preset.AmbientSky);
            Shader.SetGlobalVector(AmbientGroundId, preset.AmbientGround);
            // RT input slots: ray-traced occlusion (0.6.0) while the bridge traces it; no indirect light yet
            Shader.SetGlobalFloat(RTAOOnId, Values.RTAO ? 1f : 0f);
            Shader.SetGlobalVector(AOId, preset.AO);
            Shader.SetGlobalFloat(RTIndirectOnId, Values.RTIndirect ? 1f : 0f);
            Shader.SetGlobalVector(GIId, new Vector4(Values.GIStrength, Values.GIReference, 0f, 0f));
            Shader.SetGlobalFloat(EyeGlintId, Values.EyeGlint);
        }

        private static void AddParts(HashSet<Renderer> set, Renderer[] renderers)
        {
            if (renderers == null)
                return;
            foreach (Renderer r in renderers)
                if (r != null)
                    set.Add(r);
        }

        private readonly HashSet<string> _partsLogged = new HashSet<string>();

        // the game's lists of this character's parts (see _partIris)
        private void CollectParts(ChaControl character)
        {
            _partIris.Clear();
            _partSclera.Clear();
            _partFaceLayer.Clear();
            _partHair.Clear();
            _partItem.Clear();
            try
            {
                AddParts(_partIris, character.rendEye);
                AddParts(_partSclera, character.rendEyeW);
                foreach (Renderer r in new[] { character.rendEyelineUp, character.rendEyelineDown, character.rendEyebrow, character.rendNose })
                    if (r != null)
                        _partFaceLayer.Add(r);
                foreach (ChaReference.RefObjKey reference in FaceLayerKeys)
                {
                    GameObject layer = character.GetReferenceInfo(reference);
                    if (layer != null)
                        AddParts(_partFaceLayer, layer.GetComponentsInChildren<Renderer>(true));
                }
                // hair: each hair slot's renderers but its ornaments (a ribbon, a pin: items), and the accessories' hair. The slot's
                // whole object, not only its component's list: a mod hair whose author left a renderer out of rendHair is hair still
                ChaCustomHairComponent[] hairs = character.cusHairCmp;
                GameObject[] slots = character.objHair;
                for (int i = 0; hairs != null && i < hairs.Length; i++)
                    if (hairs[i] != null)
                    {
                        AddParts(_partHair, hairs[i].rendHair);
                        AddParts(_partItem, hairs[i].rendAccessory);
                    }
                for (int i = 0; slots != null && i < slots.Length; i++)
                    if (slots[i] != null)
                        foreach (Renderer r in slots[i].GetComponentsInChildren<Renderer>(true))
                            if (r != null && !_partItem.Contains(r))
                                _partHair.Add(r);
                ChaAccessoryComponent[] accessories = character.cusAcsCmp;
                for (int i = 0; accessories != null && i < accessories.Length; i++)
                    if (accessories[i] != null)
                    {
                        AddParts(_partHair, accessories[i].rendHair);
                        AddParts(_partItem, accessories[i].rendNormal);
                        AddParts(_partItem, accessories[i].rendAlpha);
                    }
            }
            catch (Exception e)
            {
                if (_partsLogged.Add("error"))
                    _log.LogWarning("Unified shading: the character's part lists could not be read (" + e.GetType().Name + ": " + e.Message + ")");
            }
            // once per kind of head: which renderers the lists gave (the eye whites and irises checked against what they draw)
            string key = string.Join(",", _partIris.Select(r => r.name).OrderBy(n => n).ToArray()) + "|" +
                         string.Join(",", _partSclera.Select(r => r.name).OrderBy(n => n).ToArray());
            if (_partsLogged.Add(key))
                _log.LogInfo("Unified shading: parts by the game's lists: irises [" + key.Replace("|", "], eye whites [") + "], face layers [" +
                             string.Join(", ", _partFaceLayer.Select(r => r.name).Distinct().ToArray()) + "], hair " + _partHair.Count +
                             " renderers, items " + _partItem.Count);
        }

        // a renderer drawn as a solid part (its own first material covers what is behind it: the tongue, the teeth), not as a
        // layer over the face (an eye shadow, comic eyes)
        private bool SolidPart(Renderer renderer)
        {
            renderer.GetSharedMaterials(_materials);
            foreach (Material m in _materials)
                if (m != null && m.shader != null)
                    return Leftovers.SolidSurface(m);
            return false;
        }

        // Once a second while on: new characters, outfits and accessories get switched, copies Material Editor made with our
        // shaders are taken in, changed ones forgotten. Every two seconds while off (once it has been on): any material
        // still on one of our shaders (a copy made while on) goes back.
        // 2026-11-12 (a studio scene of 33 characters: this pass took 150 - 180 ms on one frame each second): the pass over the
        // characters spread over frames - about 3 ms a frame, at least one character - and the characters the plugin already
        // looks up each second (CharacterSource), not a FindObjectsOfType of its own
        internal Func<ChaControl[]> CharacterSource;
        private ChaControl[] _scanQueue;
        private int _scanIndex;
        private int _passSwapped, _passAdopted, _passStrays, _passHidden, _passEyes;
        private readonly System.Diagnostics.Stopwatch _passWatch = new System.Diagnostics.Stopwatch();
        private const double ScanSliceMs = 3.0;

        internal void Update()
        {
            PruneSome(); // 2026-11-13 (VRAM line): a few of what a finished pass found unused, each frame
            if (_scanQueue == null)
            {
                if (Time.unscaledTime < _nextScan || (!On && !_everOn))
                    return;
                _nextScan = Time.unscaledTime + (!On ? 2f : Time.unscaledTime < _burstUntil ? 0.25f : 1f);
                if (!EnsureLoaded())
                    return;
                if (On)
                    _everOn = true;
                ChaControl[] source = CharacterSource != null ? CharacterSource() : null;
                _scanQueue = source != null && source.Length > 0 ? (ChaControl[])source.Clone() : UnityEngine.Object.FindObjectsOfType<ChaControl>();
                _scanIndex = 0;
                _passSwapped = _passAdopted = _passStrays = _passHidden = _passEyes = 0;
                _passWatch.Reset();
                _seenThisPass.Clear(); // 2026-11-13 (VRAM line)
                _scannedThisPass.Clear();
            }
            _passWatch.Start();
            var scanWatch = _passWatch; // 0.10.52: what a scan that switched something cost the main thread (its frames together)
            int swappedNow = _passSwapped, adopted = _passAdopted, strays = _passStrays, hiddenNow = _passHidden, eyes = _passEyes;
            var slice = System.Diagnostics.Stopwatch.StartNew();
            int started = _scanIndex;
            while (_scanIndex < _scanQueue.Length && (_scanIndex == started || slice.Elapsed.TotalMilliseconds < ScanSliceMs))
            {
                ChaControl character = _scanQueue[_scanIndex++];
                if (character == null)
                    continue;
                _scannedThisPass.Add(character.GetInstanceID()); // 2026-11-13 (VRAM line): whom HeldElsewhere need not walk
                string cardKey = MaterialHooks.CardKeyOf(character); // 2026-11-10: the card a material belongs to (rules/1.2 "card")
                CollectParts(character); // 2026-11-12
                Transform head = character.rendFace != null ? character.rendFace.transform.parent : null;
                foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null)
                        continue;
                    // 2026-11-13 (VRAM line): every material on a character's renderer this pass is in use, whatever happens to
                    // it below (particles too: a material that moved there must not be let go)
                    renderer.GetSharedMaterials(_seenScratch);
                    foreach (Material seen in _seenScratch)
                        if (seen != null)
                        {
                            _seenThisPass.Add(seen.GetInstanceID());
                            NoteOwner(seen, renderer); // 2026-11-18: let go at once when its renderers are gone (PlanPrune)
                        }
                    if (renderer is ParticleSystemRenderer)
                        continue;
                    bool face = renderer == character.rendFace;
                    bool skin = face || renderer == character.rendBody || renderer == character.rendSimpleBody;
                    // the face's overlays (eye shadow, eyelines, eyebrows, eyes, tears) stay as the card draws them, even when it
                    // uses a clothes shader there (飞霄's eye shadow is main_alpha: drawn opaque it was the "Zorro" band).
                    // Stage 2 (the skin line): not the mouth (tongue, teeth): solid parts, switched as any character material and
                    // lit by the scene (on the game's shader they kept the game's light: the inside of the mouth glowed at night)
                    // 2026-11-12 (generality review): the eyes and the face's layers by the game's lists (CollectParts); what else
                    // hangs under the head and is on none of them - not hair, not an accessory - is a layer over the face when it
                    // does not cover what is behind it (comic eyes, a mod's eye shadow), else a solid part (the mouth): before, the
                    // mouth by its vanilla names and everything else under the head (glasses too) as a face layer
                    bool iris = _partIris.Contains(renderer), sclera = _partSclera.Contains(renderer), faceLayer = _partFaceLayer.Contains(renderer);
                    bool facePart = iris || sclera || faceLayer;
                    if (!facePart && !face && head != null && renderer.transform.IsChildOf(head) && !_partHair.Contains(renderer) &&
                        !_partItem.Contains(renderer))
                        facePart = !SolidPart(renderer);
                    if (facePart)
                    {
                        // except the eyes (EyeMapping); irises on our EyePlus get the head's direction too (UpdateHeads)
                        if (On)
                        {
                            renderer.GetSharedMaterials(_materials);
                            bool ourEye = false;
                            foreach (Material material in _materials)
                            {
                                if (material == null || material.shader == null)
                                    continue;
                                // 0.10.35: eyelines and eyebrows into the face's light (FaceOverlayPlus), before the eye rules: those
                                // send a PBR eye white (Az/StandardEyeW) to the game's unlit main_eyew, and an eyeline there stayed lit
                                // by the game's light
                                // 2026-11-12: an iris or an eye white by its list goes to the eye shaders only; a listed layer to the
                                // face's layer shader only; one on no list tries both as before
                                if (!iris && !sclera && SwitchOverlay(material))
                                    eyes++;
                                else if (!faceLayer && SwitchEye(material, sclera))
                                    eyes++;
                                ourEye |= material.shader.name == Prefix + "EyePlus" || material.shader.name == Prefix + "EyeWPlus" ||
                                          material.shader.name == Prefix + "FaceOverlayPlus";
                                // 0.10.35: the overlays left on the card's own shader, once each (eyelines and eyebrows glowed white at
                                // night: drawn in the game's light, then the night's exposure on top)
                                // 2026-11-11: left on its own shader: its tint on the scene's scale (Materials/Leftovers)
                                if (!material.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                                    Leftovers.Add(material, -1, renderer);
                                if (!material.shader.name.StartsWith(Prefix, StringComparison.Ordinal) &&
                                    _overlaysLogged.Add(renderer.name + "|" + material.shader.name))
                                    _log.LogInfo("Face overlay on the card's shader: '" + renderer.name + "' material '" + material.name + "' shader '" +
                                                 material.shader.name + "' queue " + material.renderQueue + " | " + ShaderProperties(material));
                            }
                            if (ourEye)
                                TrackEye(character, renderer);
                            // 0.10.64: the eyes' renderers and the shaders they end on, once each
                            if (renderer.name.IndexOf("hitomi", StringComparison.OrdinalIgnoreCase) >= 0)
                                foreach (Material material in _materials)
                                    if (material != null && material.shader != null &&
                                        _eyesLogged.Add("r|" + renderer.name + "|" + BaseName(material.name) + "|" + material.shader.name))
                                        _log.LogInfo("Unified shading: eye renderer '" + renderer.name + "' material '" + material.name + "' on " +
                                                     material.shader.name + (sclera ? " (taken as the eye white)" : "") + " | " + ShaderProperties(material));
                        }
                        continue;
                    }
                    renderer.GetSharedMaterials(_materials);
                    int submeshes = SubmeshCount(renderer);
                    // 2026-11-12 (generality review T1): hair is the character's hair (its slots, the accessories' hair), whatever
                    // shader draws it; by the shader's name only when the game's lists could not be read
                    bool hair = _partHair.Count > 0 || _partItem.Count > 0 ? _partHair.Contains(renderer) : IsHairRenderer(_materials, submeshes);
                    for (int index = 0; index < _materials.Count; index++)
                    {
                        Material material = _materials[index];
                        if (material == null || material.shader == null)
                            continue;
                        // past the mesh's submeshes: a layer drawn again over the last one (Material Editor's copies, used by
                        // cards for decals: 黍's face has a KKUTSalpha one with only blush, nose and mouth on it)
                        bool overlay = index >= submeshes;
                        MaterialHooks.NoteCard(material, cardKey);
                        bool ours = material.shader.name.StartsWith(Prefix, StringComparison.Ordinal);
                        if (!On)
                        {
                            if (ours && RestoreStray(material))
                                strays++;
                            continue;
                        }
                        if (ours)
                        {
                            UseCurrentShader(material);
                            RetargetBodyTessellation(material, face, skin, overlay);
                            if (!_swaps.ContainsKey(material) && Adopt(material, face))
                                adopted++;
                        }
                        else if (overlay && hair && Values.HideHairGloss && IsGlossLayer(material))
                        {
                            if (Hide(material))
                                hiddenNow++;
                        }
                        else if (SwitchToUnified(material, face, skin, overlay, hair))
                        {
                            swappedNow++;
                            if (face)
                                LogFace(character, material);
                        }
                        // 2026-11-13 (Angelina's eyeliner and brows white): what the takeover left of another
                        // material on the face renderer - not the face's skin: a submesh of its own (her modded head's eyeliner, 2026-11-14:
                        // the first submesh, the face's skin a Material Editor copy after it) or a layer over the last one - takes the face
                        // layer's way (SwitchFaceMeshLayer: a face skin shader matches neither a face-overlay rule nor the face layer's
                        // protocol, and the coverage check stands behind that)
                        else if (face && Values.FaceMeshLayers && (overlay || material != character.customMatFace) && SwitchFaceMeshLayer(material))
                            swappedNow++;
                        // 0.10.36: a character's material left on a shader no rule knows, once per shader, with its properties
                        // (a choker on a mod's IBL_Shader_alpha glowed white at night: what a rule would have to read)
                        // 2026-11-11: and its tint on the scene's scale (Materials/Leftovers)
                        else if (!material.shader.name.StartsWith(Prefix, StringComparison.Ordinal) && Leftovers.AddAndFirst(material, renderer) &&
                                 _overlaysLogged.Add("character|" + material.shader.name))
                            _log.LogInfo("Character material left on its own shader: '" + renderer.name + "' material '" + material.name + "' shader '" +
                                         material.shader.name + "' queue " + material.renderQueue + " | " + ShaderProperties(material));
                        // 2026-11-14 (option (A)): an eye white's shader (the rule packs' sclera) left on the face renderer
                        // draws a layer there, not an eye white: its shadow side darkens instead of going lavender (Leftovers.CapShadowColour)
                        if (face && material != character.customMatFace && Leftovers.Contains(material) &&
                            MaterialHooks.EyeTarget(material.shader.name, true, out _))
                            Leftovers.CapShadowColour(material, "an eye white's shader drawing a layer on the face renderer");
                    }
                    if (face)
                        TrackHead(character, renderer);
                }
            }
            _passWatch.Stop();
            _passSwapped = swappedNow;
            _passAdopted = adopted;
            _passStrays = strays;
            _passHidden = hiddenNow;
            _passEyes = eyes;
            if (_scanIndex < _scanQueue.Length)
                return; // the rest of the characters next frame
            _scanQueue = null;
            PassesDone++; // 2026-11-18: counted only (BotStats)
            if (!On)
            {
                if (strays > 0)
                    _log.LogInfo("Unified shading off: restored " + strays + " more materials (copies made while it was on)");
                return;
            }
            if (!Values.HideHairGloss && _hidden.Count > 0)
                ShowHidden();
            ApplyUtsFaceLayersChange(); // 2026-11-13
            ForgetChanged();
            PlanPrune(); // 2026-11-13 (VRAM line)
            if (swappedNow > 0 || eyes > 0)
                Shader.SetGlobalFloat("_KKSU_LastTakeover", Time.unscaledTime); // 2026-11-12: the render bot waits for it to rest
            if (swappedNow > 0 || adopted > 0 || hiddenNow > 0 || eyes > 0)
                _log.LogInfo("Unified shading: switched " + swappedNow + " materials" + (adopted > 0 ? ", took in " + adopted + " copies" : "") +
                    (hiddenNow > 0 ? ", hid " + hiddenNow + " gloss layers on hair" : "") + (eyes > 0 ? ", " + eyes + " PBR eyes to the game's eye shaders" : "") +
                    " (" + _swaps.Count + " in all) in " + scanWatch.Elapsed.TotalMilliseconds.ToString("0.0") + " ms");
        }

        // ---- 0.5.4: switch at once, clean up after the others
        //
        // 庄方宜's hair came out white on the first load of a session: the scan switched her hair (still the mod's own
        // shader) to ours before Material Editor applied the card; ME then set Az/StandardHair and the material kept the
        // value our shader had brought in for a property the mod's shader lacked (_EmissionIntensity 1, 0 without us).
        // 0.5.3 waited two seconds before switching anyone; the late switch showed. Now materials switch as soon as
        // a character is there (a scan right after the game's reload events, several more for the next seconds), and
        // when someone else gives one of them another shader, the properties our shader brought in that still hold our
        // default go back to the new shader's default in the same frame (LateUpdate), before anything is drawn.
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int ColorMaskId = Shader.PropertyToID("_ColorMask");
        private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
        private static readonly int GlossinessId = Shader.PropertyToID("_Glossiness");
        private static readonly int PbrId = Shader.PropertyToID("_KKSU_Pbr");
        private static readonly int TintId = Shader.PropertyToID("_KKSU_Tint");
        private readonly Dictionary<long, Introduced[]> _addedCache = new Dictionary<long, Introduced[]>();
        private readonly Dictionary<string, Shader> _gameShaders = new Dictionary<string, Shader>();
        private readonly List<Material> _changed = new List<Material>();
        private float _burstUntil, _nextGameShaderSearch;

        // the game (re)loaded a character or an outfit: scan now and every quarter second for the next three
        internal void ScanSoon()
        {
            _nextScan = 0f;
            _burstUntil = Time.unscaledTime + 3f;
        }

        private Introduced[] AddedBy(Shader original, Shader replacement)
        {
            long key = ((long)original.GetInstanceID() << 32) ^ (uint)replacement.GetInstanceID();
            if (_addedCache.TryGetValue(key, out Introduced[] cached))
                return cached;
            var added = new List<Introduced>();
            for (int i = 0, count = replacement.GetPropertyCount(); i < count; i++)
            {
                ShaderPropertyType type = replacement.GetPropertyType(i);
                if (type == ShaderPropertyType.Texture)
                    continue; // an unset texture draws the shader's own default anyway
                string name = replacement.GetPropertyName(i);
                if (original.FindPropertyIndex(name) >= 0)
                    continue;
                bool isFloat = type == ShaderPropertyType.Float || type == ShaderPropertyType.Range;
                added.Add(new Introduced
                {
                    Name = name,
                    IsFloat = isFloat,
                    Default = isFloat ? new Vector4(replacement.GetPropertyDefaultFloatValue(i), 0f, 0f, 0f) : replacement.GetPropertyDefaultVectorValue(i),
                });
            }
            return _addedCache[key] = added.ToArray();
        }

        // every frame, after the coroutines (Material Editor applies cards in one): switched materials that have another
        // shader now are cleaned up and forgotten
        internal void WatchOthers()
        {
            if (_swaps.Count == 0)
                return;
            _changed.Clear();
            foreach (KeyValuePair<Material, Swap> entry in _swaps)
                if (entry.Key != null && entry.Key.shader != null && entry.Key.shader != entry.Value.Unified)
                    _changed.Add(entry.Key);
            foreach (Material material in _changed)
            {
                Swap swap = _swaps[material];
                _swaps.Remove(material);
                ForgetBaked(material); // 2026-12-15
                if (material.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                    continue; // one of ours again (a reload): the next scan takes it in
                int reset = CleanUpAfterOthers(material, swap);
                if (reset > 0)
                    _log.LogInfo("Unified shading: '" + material.name + "' got " + material.shader.name + " from someone else; " + reset +
                        " values our shader had brought in set to its defaults");
            }
        }

        private static int CleanUpAfterOthers(Material material, Swap swap)
        {
            if (swap.Added == null)
                return 0;
            Shader now = material.shader;
            int reset = 0;
            foreach (Introduced added in swap.Added)
            {
                int index = now.FindPropertyIndex(added.Name);
                if (index < 0)
                    continue;
                ShaderPropertyType type = now.GetPropertyType(index);
                if (added.IsFloat)
                {
                    if (type != ShaderPropertyType.Float && type != ShaderPropertyType.Range)
                        continue;
                    float value = material.GetFloat(added.Name), theirs = now.GetPropertyDefaultFloatValue(index);
                    if (Mathf.Abs(value - added.Default.x) < 1e-4f && Mathf.Abs(value - theirs) >= 1e-4f)
                    {
                        material.SetFloat(added.Name, theirs);
                        reset++;
                    }
                }
                else
                {
                    if (type != ShaderPropertyType.Color && type != ShaderPropertyType.Vector)
                        continue;
                    Vector4 value = material.GetVector(added.Name), theirs = now.GetPropertyDefaultVectorValue(index);
                    if ((value - added.Default).sqrMagnitude < 1e-8f && (value - theirs).sqrMagnitude >= 1e-8f)
                    {
                        material.SetVector(added.Name, theirs);
                        reset++;
                    }
                }
            }
            return reset;
        }

        // KKAPI's reload events (a character or an outfit loaded): a scan right away. Found by reflection, so the plugin
        // does not need KKAPI to load.
        private bool _eventsHooked;

        private void HookReloadEvents()
        {
            if (_eventsHooked)
                return;
            _eventsHooked = true;
            try
            {
                Type api = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                    if ((api = assembly.GetType("KKAPI.Chara.CharacterApi", false)) != null)
                        break;
                if (api == null)
                {
                    _log.LogInfo("Unified shading: KKAPI not found, new characters are picked up by the once-a-second scan");
                    return;
                }
                MethodInfo handler = typeof(UnifiedShading).GetMethod(nameof(OnGameReload), BindingFlags.NonPublic | BindingFlags.Instance);
                int hooked = 0;
                foreach (string name in new[] { "CharacterReloaded", "CoordinateLoaded" })
                {
                    EventInfo ev = api.GetEvent(name, BindingFlags.Public | BindingFlags.Static);
                    if (ev == null)
                        continue;
                    ev.AddEventHandler(null, Delegate.CreateDelegate(ev.EventHandlerType, this, handler));
                    hooked++;
                }
                _log.LogInfo("Unified shading: scanning right after KKAPI's reload events (" + hooked + " hooked)");
            }
            catch (Exception e)
            {
                _log.LogWarning("Unified shading: hooking KKAPI's reload events failed: " + e.Message);
            }
        }

        private void OnGameReload(object sender, EventArgs args)
        {
            if (On)
                ScanSoon();
        }

        // ---- 0.5.4: PBR (Az/Standard*) translation and eyes

        private static Pbr ReadPbr(Material material, string shaderName)
        {
            var pbr = new Pbr { Hair = shaderName.IndexOf("Hair", StringComparison.OrdinalIgnoreCase) >= 0 };
            // with a real Koikatsu colour mask the colours go through it, as in Koikatsu; without one (none, or the game's
            // dummy) _Color tints the whole material, as Unity Standard does
            Texture mask = material.HasProperty(ColorMaskId) ? material.GetTexture(ColorMaskId) : null;
            // 2026-11-12 (generality review T21): a placeholder by what it holds - no regions (one colour throughout, or too
            // small to draw any) - not by "dummy" in its name
            if (material.HasProperty(ColorId) && (mask == null || Leftovers.HoldsNoRegions(mask)))
                pbr.Tint = material.GetColor(ColorId);
            // 2026-11-13: a PBR shader's own base colour multiplies its albedo besides Koikatsu's colours (Az/Standard*: albedo =
            // _MainTex x the colour mask's colours x _BaseColor, read from its compiled shader); it was dropped
            if (material.HasProperty(BaseColorId))
                pbr.Tint *= material.GetColor(BaseColorId);
            if (material.HasProperty(MetallicId))
                pbr.Metallic = material.GetFloat(MetallicId);
            if (material.HasProperty(GlossinessId))
                pbr.Smoothness = material.GetFloat(GlossinessId);
            // 0.9.46: Standard's metallic map (red metallic, alpha smoothness x _GlossMapScale): with one, the sliders do not
            // count (Unity ignores _Metallic then); the map is metal per texel
            if (material.HasProperty(MetallicGlossMapId))
                pbr.MetalMap = material.GetTexture(MetallicGlossMapId);
            if (material.HasProperty(GlossMapScaleId))
                pbr.GlossMapScale = material.GetFloat(GlossMapScaleId);
            // 2026-11-12: Unity Standard's specular setup, into the metal one: a dielectric reflects about 0.04 at normal incidence,
            // a metal its colour, so the metalness is how far the specular colour's strongest channel stands above 0.04. Its map
            // carries the specular colour in rgb and the smoothness in alpha as the metallic map does (red read as metalness: a
            // grey specular map's level; a coloured one's red is an approximation)
            if (!material.HasProperty(MetallicId) && !material.HasProperty(MetallicGlossMapId) && SpecularSetup(material))
            {
                Color spec = material.GetColor(SpecColorId);
                pbr.Metallic = Mathf.Clamp01((Mathf.Max(spec.r, Mathf.Max(spec.g, spec.b)) - 0.04f) / 0.96f);
                pbr.MetalMap = material.GetTexture(SpecGlossMapId);
            }
            return pbr;
        }

        // 2026-11-12 (the protocol census): the Unity-Chan Toon Shader (UTS2) by what it declares - its first shade colour, with
        // its base colour or its version - whatever a fork calls it (UnityChanToonShader/*: 3 of 1730 cards' clothes stayed in
        // Unity's light). Clothes and items only: the skin and the hair have their own ways (the character's lists)
        private static bool UtsSignature(Material material, out string target)
        {
            target = null;
            if (!material.HasProperty("_MainTex") || !material.HasProperty(FirstShadeColorId) ||
                !(material.HasProperty(BaseColorId) || material.HasProperty("_utsVersion")) || material.renderQueue >= 4000)
                return false;
            target = Leftovers.SolidSurface(material) ? "MainItemPlus" : "MainItemAlphaPlus";
            return true;
        }

        // its base map tinted by its base colour, uniformly (it has no colour mask: Koikatsu's _Color goes through one), not
        // metal; the smoothness from the highlight it declares: UTS raises the specular term to exp2(lerp(11, 1,
        // _HighColor_Power)), a Blinn-Phong exponent n, whose roughness is alpha = sqrt(2 / (n + 2)) (Walter et al. 2007), and
        // Unity's smoothness 1 - sqrt(alpha). Without the property: matte (0), as a cloth
        private static Pbr ReadUts(Material material)
        {
            var pbr = new Pbr();
            if (material.HasProperty(BaseColorId))
                pbr.Tint = material.GetColor(BaseColorId);
            else if (material.HasProperty(ColorId))
                pbr.Tint = material.GetColor(ColorId);
            if (material.HasProperty(HighColorPowerId))
            {
                float n = Mathf.Pow(2f, Mathf.Lerp(11f, 1f, Mathf.Clamp01(material.GetFloat(HighColorPowerId))));
                pbr.Smoothness = Mathf.Clamp01(1f - Mathf.Sqrt(Mathf.Sqrt(2f / (n + 2f))));
            }
            return pbr;
        }

        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int FirstShadeColorId = Shader.PropertyToID("_1st_ShadeColor");
        private static readonly int HighColorPowerId = Shader.PropertyToID("_HighColor_Power");

        private static readonly int SpecColorId = Shader.PropertyToID("_SpecColor");
        private static readonly int SpecGlossMapId = Shader.PropertyToID("_SpecGlossMap");

        private static bool SpecularSetup(Material material) => material.HasProperty(SpecColorId) && material.HasProperty(SpecGlossMapId);

        private static readonly int MetallicGlossMapId = Shader.PropertyToID("_MetallicGlossMap");
        private static readonly int GlossMapScaleId = Shader.PropertyToID("_GlossMapScale");
        private static readonly int PbrMetalId = Shader.PropertyToID("_KKSU_PbrMetal");
        private static readonly int PbrSmoothId = Shader.PropertyToID("_KKSU_PbrSmooth");
        private static readonly int MetalMapId = Shader.PropertyToID("_KKSU_MetalMap");
        private static readonly int GlossScaleId = Shader.PropertyToID("_KKSU_GlossScale");

        // Emission stays off: Vanilla Plus lays its emission over the colour (_EmissionMask alpha), Standard adds it; a
        // copied emission map would paint over the item where it is dark
        private static void ApplyPbr(Material material, Pbr pbr, Swap swap)
        {
            material.SetFloat(PbrId, 1f);
            material.SetVector(TintId, pbr.Tint);
            // 0.9.46: the card's own metal and smoothness for the unified shading and the rays (lost with the shader switch
            // until now: a PBR metal part was drawn as the metal class, smoothness 0.75, a sharp chrome mirror)
            material.SetFloat(PbrMetalId, pbr.MetalMap != null ? -1f : pbr.Metallic);
            material.SetFloat(PbrSmoothId, pbr.Smoothness);
            material.SetFloat(GlossScaleId, pbr.GlossMapScale);
            if (pbr.MetalMap != null)
                material.SetTexture(MetalMapId, pbr.MetalMap);
        }

        // 0.6.5: eye whites (whatever shader the card gave them) to our EyeWPlus
        // (which shaders count as eye whites: shader-families.yaml, use: sclera)

        // 0.10.35: a face overlay (eyeline, eyebrow) to the shader the rules give it (face-overlay: FaceOverlayPlus), its queue kept
        private bool SwitchOverlay(Material material)
        {
            if (KeepBaked(material)) // 2026-12-15
                return false;
            if (_swaps.TryGetValue(material, out Swap existing) && material.shader == existing.Unified)
                return false;
            string targetName = OverlayDecision(material, out string route, out _, null);
            if (targetName == null)
                return SwitchBakedLayer(material, ""); // 2026-12-15: a multiplying layer with a colour of its own
            Leftovers.Remove(material);
            return ApplyOverlay(material, targetName, route);
        }

        // 2026-12-15 (the skin line; the main line's scope): a layer left on the card's shader because it multiplies what is behind
        // it (Leftovers.Multiplies: Koikatsu's nose lines) can also draw a colour of its own - Platinum's nose dot (a texture with
        // a white dot at alpha 0.4) 0.028 over black, KK_150212's nose line a pale stroke 0.084 beside the dark one, the same
        // under any light (materialprobe, lights 0 / 1 / 8). On its own shader that colour is a fixed number in the picture, and
        // the eye's exposure multiplies it: at dusk (exposure 4.5 - 30) a hard white dot on the nose, by day and indoors nothing.
        // A fixed blend of an unlit source is affine in what is behind it: out = A + T x behind. Both are measured on the probe's
        // quad (the layer drawn over black: A; over a half grey: A + T / 2, at the texture's size) and baked into one texture for
        // the face layer's shader (FaceOverlayPlus: its texture's alpha over the face, its colour lit as the face): alpha =
        // 1 - T, colour = A / alpha - the darkening as it was, the colour now a paint on the skin that takes the light there.
        // Only layers measured multiplying, and only with a colour over black (peak 0.004 and more): every other left layer is
        // as before. Not when the darkening is tinted (one alpha cannot hold it: left, logged). Keyed by shader, texture and
        // values, never by a name; the game's later texture or colour for the material is baked again
        internal static bool LitOwnColourLayers = true; // [Debug] Layers with a colour of their own lit as the face (the plugin sets it)
        private sealed class BakedLayer
        {
            internal Shader Shader;
            internal Texture Texture;
            internal bool HadTexture, HadColour;
            internal Color Colour;
            internal Vector2 Scale, Offset;
            internal Texture2D Baked;
        }
        private readonly Dictionary<Material, BakedLayer> _bakedLayers = new Dictionary<Material, BakedLayer>();
        private readonly Dictionary<string, Texture2D> _bakedTextures = new Dictionary<string, Texture2D>(); // null: no colour of its own (left)
        private const string BakedRoute = "a multiplying layer with a colour of its own: measured and baked, lit as the face";

        private static string BakedKey(BakedLayer layer) =>
            layer.Shader.GetInstanceID() + "|" + (layer.Texture != null ? layer.Texture.GetInstanceID() : 0) + "|" + layer.Colour + "|" + layer.Scale + "|" + layer.Offset;

        private Texture2D BakeLayer(Material material, BakedLayer layer)
        {
            string key = BakedKey(layer);
            // a remembered answer (null: no colour of its own); a baked texture that was destroyed since is measured again
            if (_bakedTextures.TryGetValue(key, out Texture2D known) && (ReferenceEquals(known, null) || known != null))
                return known;
            Material probe = null;
            Texture2D baked = null;
            string what = "'" + material.name + "' on '" + layer.Shader.name + "' (texture '" + (layer.Texture != null ? layer.Texture.name : "") + "')";
            try
            {
                probe = new Material(material) { hideFlags = HideFlags.HideAndDontSave };
                probe.shader = layer.Shader;
                if (layer.HadTexture)
                {
                    probe.SetTexture(MainTexId, layer.Texture);
                    probe.SetTextureScale(MainTexId, layer.Scale);
                    probe.SetTextureOffset(MainTexId, layer.Offset);
                }
                if (layer.HadColour)
                    probe.SetColor(ColorId, layer.Colour);
                int size = layer.Texture != null ? Mathf.Clamp(Mathf.Max(layer.Texture.width, layer.Texture.height), 64, 1024) : 256;
                Color[] black = Leftovers.ProbeColours(probe, Color.black, 1f, size);
                Color[] grey = Leftovers.ProbeColours(probe, new Color(0.5f, 0.5f, 0.5f, 1f), 1f, size);
                float peak = 0f, tint = 0f;
                bool finite = black != null && grey != null && black.Length == size * size && grey.Length == black.Length;
                var pixels = finite ? new Color[black.Length] : null;
                for (int i = 0; finite && i < black.Length; i++)
                {
                    Color a = black[i], g = grey[i];
                    if (float.IsNaN(a.r + a.g + a.b + g.r + g.g + g.b) || float.IsInfinity(a.r + a.g + a.b + g.r + g.g + g.b))
                    {
                        finite = false;
                        break;
                    }
                    a = new Color(Mathf.Max(a.r, 0f), Mathf.Max(a.g, 0f), Mathf.Max(a.b, 0f));
                    float tr = Mathf.Clamp01((g.r - a.r) * 2f), tg = Mathf.Clamp01((g.g - a.g) * 2f), tb = Mathf.Clamp01((g.b - a.b) * 2f);
                    float own = Mathf.Max(a.r, Mathf.Max(a.g, a.b));
                    peak = Mathf.Max(peak, own);
                    tint = Mathf.Max(tint, Mathf.Max(tr, Mathf.Max(tg, tb)) - Mathf.Min(tr, Mathf.Min(tg, tb)));
                    float alpha = Mathf.Clamp01(Mathf.Max(1f - (tr + tg + tb) / 3f, own));
                    Color paint = alpha > 1e-4f ? new Color(Mathf.Clamp01(a.r / alpha), Mathf.Clamp01(a.g / alpha), Mathf.Clamp01(a.b / alpha)) : Color.black;
                    paint = QualitySettings.activeColorSpace == ColorSpace.Linear ? paint.gamma : paint;
                    paint.a = alpha;
                    pixels[i] = paint;
                }
                if (!finite)
                    _log.LogInfo("Unified shading: a multiplying layer " + what + ": not measured (left on its own shader)");
                else if (peak < 0.004f)
                    _log.LogInfo("Unified shading: a multiplying layer " + what + ": no colour of its own over black (peak " + peak.ToString("0.####") +
                                 "): left on its own shader as before");
                else if (tint > 0.1f)
                    _log.LogInfo("Unified shading: a multiplying layer " + what + ": a colour of its own over black (peak " + peak.ToString("0.###") +
                                 ") but its darkening is tinted (channels " + tint.ToString("0.##") + " apart): left on its own shader");
                else
                {
                    baked = new Texture2D(size, size, TextureFormat.RGBA32, true, false)
                    {
                        name = "KKS RT baked layer", hideFlags = HideFlags.HideAndDontSave, wrapMode = TextureWrapMode.Clamp
                    };
                    baked.SetPixels(pixels);
                    baked.Apply(true, true);
                    _log.LogInfo("Unified shading: a multiplying layer " + what + " draws a colour of its own over black (peak " + peak.ToString("0.###") +
                                 ", the same in any light: the eye's exposure made it glow): measured at " + size + " x " + size +
                                 " and baked for the face layer's shader, lit as the face");
                }
            }
            catch (Exception e)
            {
                _log.LogInfo("Unified shading: a multiplying layer " + what + ": measuring failed (" + e.GetType().Name + "), left on its own shader");
                baked = null;
            }
            finally
            {
                if (probe != null)
                    UnityEngine.Object.Destroy(probe);
            }
            _bakedTextures[key] = baked;
            return baked;
        }

        // the layer's own values as the game gave them (its tint as Leftovers keeps it while it scales it)
        private static void ReadLayer(Material material, BakedLayer layer)
        {
            layer.HadTexture = material.HasProperty(MainTexId);
            layer.Texture = layer.HadTexture ? material.GetTexture(MainTexId) : null;
            layer.Scale = layer.HadTexture ? material.GetTextureScale(MainTexId) : Vector2.one;
            layer.Offset = layer.HadTexture ? material.GetTextureOffset(MainTexId) : Vector2.zero;
            layer.HadColour = material.HasProperty(ColorId);
            layer.Colour = !layer.HadColour ? Color.white : Leftovers.OwnColour(material, ColorId, out Color own) ? own : material.GetColor(ColorId);
        }

        private static void WearBaked(Material material, BakedLayer layer)
        {
            material.SetTexture(MainTexId, layer.Baked);
            material.SetTextureScale(MainTexId, Vector2.one);
            material.SetTextureOffset(MainTexId, Vector2.zero);
            material.SetColor(ColorId, Color.white);
        }

        // its own texture and colour back (before its shader goes back, or when something else took the material)
        private void ForgetBaked(Material material)
        {
            if (_bakedLayers.Count == 0 || material == null || !_bakedLayers.TryGetValue(material, out BakedLayer layer))
                return;
            _bakedLayers.Remove(material);
            if (material.HasProperty(MainTexId) && material.GetTexture(MainTexId) == layer.Baked)
            {
                material.SetTexture(MainTexId, layer.Texture);
                material.SetTextureScale(MainTexId, layer.Scale);
                material.SetTextureOffset(MainTexId, layer.Offset);
            }
            if (layer.HadColour && material.HasProperty(ColorId) && material.GetColor(ColorId) == Color.white)
                material.SetColor(ColorId, layer.Colour);
        }

        // true: the material is a baked layer and has been seen to (kept, baked again for the game's new values, or put back)
        private bool KeepBaked(Material material)
        {
            if (_bakedLayers.Count == 0 || !_bakedLayers.TryGetValue(material, out BakedLayer layer))
                return false;
            if (!_swaps.TryGetValue(material, out Swap swap) || material.shader != swap.Unified)
            {
                ForgetBaked(material);
                return false;
            }
            bool changed = false;
            if (LitOwnColourLayers)
            {
                Texture now = material.GetTexture(MainTexId);
                Color colour = material.GetColor(ColorId);
                if (now == layer.Baked && colour == Color.white)
                    return true;
                if (now != layer.Baked)
                {
                    layer.Texture = now;
                    layer.Scale = material.GetTextureScale(MainTexId);
                    layer.Offset = material.GetTextureOffset(MainTexId);
                    layer.HadTexture = true;
                }
                if (colour != Color.white)
                {
                    layer.Colour = colour;
                    layer.HadColour = true;
                }
                layer.Baked = BakeLayer(material, layer);
                changed = true;
                if (layer.Baked != null)
                {
                    WearBaked(material, layer);
                    return true;
                }
            }
            // switched off, or its new values draw no colour of their own: its own shader and values back
            if (changed)
            {
                if (layer.HadTexture)
                {
                    material.SetTexture(MainTexId, layer.Texture);
                    material.SetTextureScale(MainTexId, layer.Scale);
                    material.SetTextureOffset(MainTexId, layer.Offset);
                }
                if (layer.HadColour)
                    material.SetColor(ColorId, layer.Colour);
                _bakedLayers.Remove(material);
            }
            Restore(material, swap);
            _swaps.Remove(material);
            return true;
        }

        private bool SwitchBakedLayer(Material material, string routePrefix)
        {
            if (!LitOwnColourLayers || material.shader == null || material.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                return false;
            if (!_shaders.TryGetValue("FaceOverlayPlus", out Shader target) || target == null || !Leftovers.Multiplies(material))
                return false;
            var layer = new BakedLayer { Shader = material.shader };
            ReadLayer(material, layer);
            layer.Baked = BakeLayer(material, layer);
            if (layer.Baked == null)
                return false;
            Leftovers.Remove(material); // its own tint back before the switch
            if (!ApplyOverlay(material, Prefix + "FaceOverlayPlus", routePrefix + BakedRoute))
                return false;
            WearBaked(material, layer);
            _bakedLayers[material] = layer;
            return true;
        }

        // the face layer's switch once decided (SwitchOverlay, SwitchFaceMeshLayer)
        private bool ApplyOverlay(Material material, string targetName, string route)
        {
            if (!_shaders.TryGetValue(targetName.Substring(Prefix.Length), out Shader target) || target == null)
                return false;
            var swap = new Swap { Original = material.shader, Unified = target, Queue = material.renderQueue, Added = AddedBy(material.shader, target), Route = route };
            material.shader = target;
            material.renderQueue = swap.Queue;
            _swaps[material] = swap;
            return true;
        }

        // 2026-11-13 (Angelina's eyeliner and brows white under unified shading - her modded head draws them as a
        // second material on cf_O_face, past the mesh's submeshes, on Shader Forge/toon_eyew_lod0; the takeover leaves a layer
        // over another to the card (Decide), so it stayed in the game's light with the exposure on top, while the same shader on
        // the face's own layer renderers goes to FaceOverlayPlus by the rule packs' face-overlay): a layer the face renderer draws
        // again over its last submesh, left by the takeover, takes the face layer's way as those renderers do - the rule packs'
        // face-overlay target by the shader's family, else the face layer's protocol (OverlayDecision) - and only when it covers
        // no more of what is behind it than on its own shader (Leftovers.KeepsCoverage, as Decide asks of a blending target: a
        // Material Editor copy of a face shader used as a decal would be a mask over the face, 黍 in 0.5.2). KKUTS / KKUSS layers
        // keep Decide's own way ([Unified shading] its option for them). Logged once per material when taken, and when refused
        // for its coverage. The zipmod census asks the same (CensusKinds: faceMeshLayer)
        private readonly HashSet<long> _faceMeshLayerDeclined = new HashSet<long>();
        private readonly Dictionary<int, bool> _faceMeshLayerCoverage = new Dictionary<int, bool>(); // material id -> KeepsCoverage
        private readonly HashSet<int> _faceMeshLayerLogged = new HashSet<int>();

        private bool SwitchFaceMeshLayer(Material material)
        {
            if (KeepBaked(material)) // 2026-12-15
                return false;
            if (_swaps.TryGetValue(material, out Swap existing) && material.shader == existing.Unified)
                return false;
            Shader shader = material.shader;
            long key = ((long)material.GetInstanceID() << 32) ^ shader.GetInstanceID();
            if (_faceMeshLayerDeclined.Contains(key))
                return false;
            // 2026-12-12 (option (c)): an eye white's shader's layer is drawn with its drawn shade (FaceOverlayPlus
            // _KKSU_ToonAlbedo) - set before the decision so the coverage it measures is the one it will draw (cut at _Cutoff)
            bool toon = MaterialHooks.EyeTarget(shader.name, true, out _);
            if (toon)
                material.SetFloat(ToonAlbedoId, 1f);
            string targetName = FaceMeshLayerDecision(material, out string route, out _, null);
            if (targetName == null)
            {
                if (SwitchBakedLayer(material, FaceMeshRoute)) // 2026-12-15
                    return true;
                _faceMeshLayerDeclined.Add(key);
                return false;
            }
            Leftovers.Remove(material); // its own tint back before the switch
            if (!ApplyOverlay(material, targetName, FaceMeshRoute + route))
                return false;
            // and again on its new shader (c3: set only while the game's shader was on, which has no such property, the value was
            // not kept through the switch - the first switch drew the white texture, a later one its drawn shade)
            if (toon)
                material.SetFloat(ToonAlbedoId, 1f);
            if (_faceMeshLayerLogged.Add(material.GetInstanceID()))
                _log.LogInfo("Unified shading: a layer on the face mesh, material '" + material.name + "' on '" + shader.name + "' (queue " +
                             material.renderQueue + ") -> " + targetName + " by the " + route + " (the takeover leaves it to the card; the face's " +
                             "own layer renderers go this way)");
            return true;
        }

        // the route its swap records (ApplyUtsFaceLayersChange puts these back when [Unified shading] Layers on the face mesh taken over goes off)
        private const string FaceMeshRoute = "a layer on the face mesh: ";
        private static readonly int ToonAlbedoId = Shader.PropertyToID("_KKSU_ToonAlbedo"); // FaceOverlayPlus: the drawn shade (2026-12-12)

        // the decision apart from the switch (SwitchFaceMeshLayer acts on it, the census asks it); note: the census's record
        private string FaceMeshLayerDecision(Material material, out string route, out string why, CensusNote note)
        {
            string name = material.shader.name;
            if (name.IndexOf("KKUTS", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("KKUSS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                route = null;
                why = "a KKUTS / KKUSS layer (the takeover's own way for these)";
                return null;
            }
            // 2026-11-14: a material that draws nothing - another plugin's shadow-only stand-in (the Graphics port's shadow proxy
            // hangs on every face renderer) - stays as it is
            if (Leftovers.DrawsNothing(material))
            {
                route = null;
                why = "it draws nothing (a shadow-only stand-in)";
                return null;
            }
            // 2026-11-14 (option (a), after the original / off / on triple: as FaceOverlayPlus Angelina's liner and brows came
            // out a see-through grey - their shader is Koikatsu's eye white, alpha-tested, and a blend by its texture's alpha left
            // the lines half there): by the shader's role in the original game first - a shader the rule packs give the eye whites
            // (use: sclera) is drawn as the eye white is (EyeWPlus: the same alpha test, cut at a half as _Cutoff is, solid, never
            // a blend) - and only then the face layer's way (a face-overlay rule, the face layer's protocol)
            string targetName;
            if (SkippedByDebug(name))
            {
                route = null;
                why = "[Debug] Takeover skips shaders names it";
                return null;
            }
            // 2026-12-12 (option (c), after the 11-14 triple: as the eye white (EyeWPlus, lit physically) her liner and brows
            // came out grey-cyan and nearly gone in the H room - their colour is the shading's, not the texture's, and the eye
            // white's pass adds the eye's wet sheen): FaceOverlayPlus with the original's drawn shade (_KKSU_ToonAlbedo, set by
            // SwitchFaceMeshLayer) - cut at _Cutoff and solid as the original, its toon colour lit by the face's light and rays
            if (MaterialHooks.EyeTarget(name, true, out string eyeWhite) && eyeWhite.StartsWith(Prefix, StringComparison.Ordinal))
            {
                targetName = Prefix + "FaceOverlayPlus";
                route = "eye white rule (the shader's role in the original): its drawn shade, lit as the face";
                why = null;
            }
            else
                targetName = OverlayDecision(material, out route, out why, note);
            if (targetName == null)
                return null;
            if (!targetName.StartsWith(Prefix, StringComparison.Ordinal) || !_shaders.TryGetValue(targetName.Substring(Prefix.Length), out Shader target) ||
                target == null)
            {
                why = "the unified shader " + targetName + " is not in the bundle";
                return null;
            }
            // what it covers measured both ways (2026-11-14): no more of what is behind it than on its own shader (KeepsCoverage),
            // and no less - three quarters of it at least (a layer drawn half there is as wrong as one drawn over too much)
            bool kept;
            int id = material.GetInstanceID();
            if (note != null)
            {
                kept = KeepsFaceLayerCoverage(material, target, out float ownShare, out float theirShare); // the census's: not remembered
                note.CoverOwn = ownShare;
                note.CoverTheirs = theirShare;
            }
            else if (!_faceMeshLayerCoverage.TryGetValue(id, out kept))
            {
                kept = KeepsFaceLayerCoverage(material, target, out float ownShare, out float theirShare);
                _faceMeshLayerCoverage[id] = kept;
                if (!kept && _faceMeshLayerLogged.Add(id))
                    _log.LogInfo("Unified shading: a layer on the face mesh, material '" + material.name + "' on '" + name + "', not taken to " + targetName +
                                 ": it would cover " + theirShare.ToString("0.##") + " of what is behind it, on its own shader " + ownShare.ToString("0.##") +
                                 " (left on its own shader)");
            }
            if (!kept)
            {
                why = "as " + targetName + " it would cover more or less of what is behind it than on its own shader";
                return null;
            }
            return targetName;
        }

        private static bool KeepsFaceLayerCoverage(Material material, Shader target, out float own, out float theirs)
        {
            bool notMore = Leftovers.KeepsCoverage(material, target, out own, out theirs);
            if (float.IsNaN(own) || float.IsNaN(theirs))
                return notMore;
            return notMore && (own < 0.05f || theirs >= 0.75f * own);
        }

        // 2026-11-13 (the zipmod shader census): the face layer's decision apart from the switch (SwitchOverlay acts on it,
        // ShaderCensus asks it): the shader's full name, null when left (why); note: the census's record, null for a real one
        private string OverlayDecision(Material material, out string route, out string why, CensusNote note)
        {
            route = "face layer rule";
            why = null;
            if (SkippedByDebug(material.shader.name)) // 2026-11-13
            {
                why = "[Debug] Takeover skips shaders names it";
                return null;
            }
            if (MaterialHooks.OverlayTarget(material.shader.name, out string targetName) && targetName.StartsWith(Prefix, StringComparison.Ordinal))
                return targetName;
            route = "face layer protocol";
            // 2026-11-11: no rule: the protocol it was written to (an eyebrow, a nose line, an eye on a mod's shader); an
            // iris by the eye's protocol is left to the eye rules (EyeTarget, below)
            // 2026-11-12 (generality review T4 / T16): only the face layer's protocol (an iris's simpler property set tied it and
            // won as a layer), and only for what the scene lights (an additive or unlit face effect stays as its author drew it)
            if (material.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                why = "one of ours";
            else if (MaterialHooks.EyeTarget(material.shader.name, false, out _))
                why = "an eye rule names it (left to the eye rules)";
            else if (!Leftovers.Lit(material))
                why = "not lit (no pass Unity lights, or the light does not change it)";
            else if (Leftovers.Additive(material))
                why = "an additive glow";
            else if (!ProtocolTarget(material, false, true, false, out string protocol, false, OverlayOnly, note) || protocol != "FaceOverlayPlus")
                why = note != null ? note.WhyNone() : "not the face layer's protocol";
            else
                return Prefix + protocol;
            return null;
        }

        // 2026-11-13: the eye's decision apart from the switch (SwitchEye acts on it, ShaderCensus asks it), as OverlayDecision
        private string EyeDecision(Material material, bool sclera, out string route, out string why, CensusNote note)
        {
            route = "eye rule";
            why = null;
            if (SkippedByDebug(material.shader.name)) // 2026-11-13
            {
                why = "[Debug] Takeover skips shaders names it";
                return null;
            }
            if (MaterialHooks.EyeTarget(material.shader.name, sclera, out string targetName))
                return targetName;
            route = "eye protocol";
            // 2026-11-11: no rule: the eye's protocol (a V+ EyePlusTess, a KKUTS eye white)
            if (material.shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                why = "one of ours";
            else if (!ProtocolTarget(material, false, !sclera, sclera, out string protocol, false, sclera ? ScleraProtocols : IrisOnly, note) ||
                     (protocol != "EyePlus" && protocol != "EyeWPlus"))
                why = note != null ? note.WhyNone() : "not the eye's protocol";
            else
                return Prefix + protocol;
            return null;
        }

        private bool SwitchEye(Material material, bool sclera)
        {
            if (_swaps.TryGetValue(material, out Swap existing) && material.shader == existing.Unified)
                return false;
            string targetName = EyeDecision(material, sclera, out string route, out _, null);
            if (targetName == null)
                return false;
            Leftovers.Remove(material);
            Shader target = null;
            if (targetName.StartsWith(Prefix, StringComparison.Ordinal))
                _shaders.TryGetValue(targetName.Substring(Prefix.Length), out target);
            else
                target = GameShader(targetName);
            if (target == null)
                return false;
            var swap = new Swap { Original = material.shader, Unified = target, Queue = material.renderQueue, Added = AddedBy(material.shader, target), Route = route };
            // 0.10.64: once per material name and switch (which shader an eye white or iris ends on)
            if (_eyesLogged.Add(BaseName(material.name) + "|" + material.shader.name + "|" + target.name))
                _log.LogInfo("Unified shading: eye '" + material.name + "' " + (sclera ? "(white) " : "") + material.shader.name + " -> " + target.name);
            material.shader = target;
            material.renderQueue = swap.Queue;
            // 0.10.64: an eye white on the iris shader (EyePlus) takes no glow under physical shading
            if (material.HasProperty(ScleraId))
                material.SetFloat(ScleraId, sclera ? 1f : 0f);
            _swaps[material] = swap;
            return true;
        }

        private static readonly int ScleraId = Shader.PropertyToID("_KKSU_Sclera");
        private readonly HashSet<string> _eyesLogged = new HashSet<string>();

        // the game's own shaders are in its asset bundles (Shader.Find does not see them): look once, remember
        private Shader GameShader(string name)
        {
            if (_gameShaders.TryGetValue(name, out Shader cached) && cached != null)
                return cached;
            if (_gameShaders.ContainsKey(name) && Time.unscaledTime < _nextGameShaderSearch)
                return null;
            _nextGameShaderSearch = Time.unscaledTime + 10f;
            Shader found = null;
            foreach (Shader shader in Resources.FindObjectsOfTypeAll<Shader>())
                if (shader != null && shader.name == name)
                {
                    found = shader;
                    break;
                }
            if (found == null && !_gameShaders.ContainsKey(name))
                _log.LogWarning("Unified shading: the game's shader " + name + " is not loaded; PBR eyes stay as they are");
            _gameShaders[name] = found;
            return found;
        }

        // ---- 0.5.3: gloss layers on hair
        //
        // Cards lay a second copy of the hair over it with Material Editor, drawn by KKUTS with a MatCap (安洁莉娜: KKUTShair
        // at queue 4000 over our HairPlus). It draws the whole hair again in its own light and metal-like sheen, so the
        // hair stood apart from everything else. While unified shading is on (and the option is on), such layers are not
        // drawn: their passes are switched off on the material, and switched on again when unified shading goes off.
        private readonly HashSet<Material> _hidden = new HashSet<Material>();
        private static readonly string[] HiddenPasses = { "Always", "ForwardBase", "ForwardAdd", "ShadowCaster", "Vertex" };
        private static readonly int MatCapId = Shader.PropertyToID("_MatCap_Sampler");

        // a renderer drawing hair: its own (first) material is a hair shader, ours or one we map to hair
        private bool IsHairRenderer(List<Material> materials, int submeshes)
        {
            for (int i = 0; i < materials.Count && i < submeshes; i++)
            {
                Material material = materials[i];
                if (material == null || material.shader == null)
                    continue;
                string name = material.shader.name;
                if (_swaps.TryGetValue(material, out Swap swap) && material.shader == swap.Unified)
                    name = swap.Original != null ? swap.Original.name : name;
                if (name.StartsWith(Prefix + "Hair", StringComparison.Ordinal) ||
                    (MaterialHooks.UnifiedTarget(name, out string target) && target.StartsWith("Hair", StringComparison.Ordinal)))
                    return true;
            }
            return false;
        }

        // 0.9.62: the shader a material had before we switched it (for the material log), null if not ours
        internal string OriginalShaderOf(Material material)
        {
            return material != null && _swaps.TryGetValue(material, out Swap swap) && swap.Original != null ? swap.Original.name : null;
        }

        private static bool IsGlossLayer(Material material)
        {
            if (material.HasProperty(MatCapId) && material.GetTexture(MatCapId) != null)
                return true;
            return material.shader.name.StartsWith("KKUTShair", StringComparison.OrdinalIgnoreCase);
        }

        private bool Hide(Material material)
        {
            if (!_hidden.Add(material))
                return false;
            foreach (string pass in HiddenPasses)
                material.SetShaderPassEnabled(pass, false);
            return true;
        }

        private void ShowHidden()
        {
            int shown = 0;
            foreach (Material material in _hidden)
            {
                if (material == null)
                    continue;
                foreach (string pass in HiddenPasses)
                    material.SetShaderPassEnabled(pass, true);
                shown++;
            }
            _hidden.Clear();
            if (shown > 0)
                _log.LogInfo("Unified shading: gloss layers on hair shown again (" + shown + ")");
        }

        // 0.7.1: a shader of the bundle by its name without the prefix (the room's), loading the bundle if needed
        internal Shader BundleShader(string name)
        {
            if (!EnsureLoaded())
                return null;
            return _shaders.TryGetValue(name, out Shader shader) ? shader : null;
        }

        private bool EnsureLoaded()
        {
            if (_loadTried)
                return _shaders.Count > 0;
            _loadTried = true;
            if (!File.Exists(_bundlePath))
            {
                _log.LogWarning("Unified shading: " + _bundlePath + " is missing");
                return false;
            }
            // from memory, so the file can be replaced while the game runs (build_shaders.ps1 -Install, then Ctrl+Shift+Home)
            _bundle = AssetBundle.LoadFromMemory(File.ReadAllBytes(_bundlePath));
            if (_bundle == null)
            {
                _log.LogError("Unified shading: could not load " + _bundlePath + " (if it was just replaced: a bundle of the same name is still loaded)");
                return false;
            }
            foreach (Shader shader in _bundle.LoadAllAssets<Shader>())
            {
                if (shader == null)
                    continue;
                if (!shader.isSupported)
                    _log.LogWarning("Unified shading: " + shader.name + " is not supported on this GPU / API");
                else if (shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                    _shaders[shader.name.Substring(Prefix.Length)] = shader;
            }
            _log.LogInfo("Unified shading: " + _shaders.Count + " shaders loaded from " + BundleFile + " (" + File.GetLastWriteTime(_bundlePath).ToString("yyyy-MM-dd HH:mm:ss") + ")");
            if (_shaders.Count > 0)
            {
                RegisterWithMaterialEditor();
                HookReloadEvents();
            }
            return _shaders.Count > 0;
        }

        // 2026-11-11 (docs/materials/着色器协议.md: a shader's standard is its protocol): a shader no rule names is taken over by the
        // protocol it was written to - the unified shader whose properties cover most of its own (textures and colours: what it
        // reads; our shaders keep the property layout of the shaders they stand for). The variant by the material's queue (opaque,
        // cut out, blended); overlays drawn from 4000 (lens glows, silhouettes, matcap glasses) are not surfaces and stay
        // (Materials/Leftovers). Once per shader, the protocol, its coverage and what it does not understand
        private readonly Dictionary<Shader, Dictionary<string, string>> _protocolProperties = new Dictionary<Shader, Dictionary<string, string>>();
        // the same property under another name (lower case keys): Unity Standard's normal map is Koikatsu's, URP's base map and
        // colour are the main texture and colour
        private static readonly Dictionary<string, string> ProtocolAliases = new Dictionary<string, string>
        {
            { "_bumpmap", "_normalmap" }, { "_basemap", "_maintex" }, { "_albedo", "_maintex" }, { "_albedomap", "_maintex" },
            { "_basecolor", "_color" }, { "_maincolor", "_color" },
            { "_1st_shadecolor", "_shadowcolor" }, // Unity-chan Toon Shader's (KKUTS) first shade colour
        };

        private static string ProtocolName(string property)
        {
            string lower = property.ToLowerInvariant();
            return ProtocolAliases.TryGetValue(lower, out string alias) ? alias : lower;
        }
        private readonly Dictionary<Shader, string> _protocolOf = new Dictionary<Shader, string>();
        private readonly HashSet<string> _protocolLogged = new HashSet<string>();
        private readonly Dictionary<int, bool> _coverageKept = new Dictionary<int, bool>();   // 2026-11-12: material id -> KeepsCoverage
        private readonly HashSet<string> _coverageLogged = new HashSet<string>();
        private static readonly string[] OpaqueProtocols = { "MainItemPlus", "MainOpaquePlus" };
        private static readonly string[] CutoutProtocols = { "MainAlphaPlus", "MainItemPlus" };
        private static readonly string[] HairProtocols = { "HairPlus", "HairFrontPlus" };
        // a protocol's own marks: a skin shader has a line or detail mask or a normal map besides its texture (a three-property
        // eye white on a skin renderer covered SkinPlus by two of them)
        private static readonly Dictionary<string, string[]> ProtocolNeeds = new Dictionary<string, string[]>
        {
            { "SkinPlus", new[] { "_linemask", "_detailmask", "_normalmap" } },
        };
        // understood though not used: what our physical shading does by other means (tessellation, V+'s cube and matcap
        // reflections: the rays; its shade tint, its clock, a line colour: the anime drawing)
        private static readonly HashSet<string> ProtocolUnderstood = new HashSet<string>
        {
            "_tesstex", "_displacetex", "_reflectmap", "_reflectcol", "_reflectmask", "_reflectionmapcap", "_shadowhsv", "_clock", "_linecolor",
        };
        private static readonly string[] BlendedProtocols = { "MainItemAlphaPlus", "MainAlphaPlus" };
        private static readonly string[] SkinProtocols = { "SkinPlus" };
        private static readonly string[] FaceProtocols = { "FaceOverlayPlus", "EyePlus" };
        private static readonly string[] ScleraProtocols = { "EyeWPlus" };

        // 2026-11-12 (a studio prop with a character's face - no ChaControl, its eyes on Koikatsu's eye shaders: the eye white
        // went to an item shader by the room's protocols and the iris, which shows only where the eye white marked the stencil,
        // was gone: black eyes): is this material written to an eye's protocol (the iris's or the eye white's)? Then a prop's
        // eye stays on its own shader, its pair together
        // Only with the eye's own marks (the eye white's shade colour, the iris's overlay layers or expression texture): any
        // see-through prop with a texture and a colour fills the eye shaders' few properties too
        // 2026-11-13: census: a census question (nothing logged or remembered)
        internal bool EyeProtocol(Material material, bool census = false)
        {
            if (material == null || material.shader == null)
                return false;
            Dictionary<string, string> own = ProtocolProperties(material.shader);
            bool scleraMarked = own.ContainsKey("_shadowcolor");
            bool irisMarked = own.ContainsKey("_overtex1") || own.ContainsKey("_expression");
            return (scleraMarked && ProtocolTarget(material, false, false, true, out _, false, ScleraProtocols, census ? new CensusNote() : null)) ||
                   (irisMarked && ProtocolTarget(material, false, true, false, out _, false, IrisOnly, census ? new CensusNote() : null));
        }
        private static readonly string[] IrisOnly = { "EyePlus" }, OverlayOnly = { "FaceOverlayPlus" }; // 2026-11-12
        private const float ProtocolCoverage = 0.6f;

        // canonical name -> the shader's own name
        private Dictionary<string, string> ProtocolProperties(Shader shader)
        {
            if (_protocolProperties.TryGetValue(shader, out Dictionary<string, string> set))
                return set;
            set = new Dictionary<string, string>();
            int count = shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                ShaderPropertyType type = shader.GetPropertyType(i);
                // textures, colours and vectors: what a shader reads and means (a texture animation's tile vector is its
                // protocol as much as its texture); floats are tuning
                if (type != ShaderPropertyType.Texture && type != ShaderPropertyType.Color && type != ShaderPropertyType.Vector)
                    continue;
                string name = shader.GetPropertyName(i);
                if (name.StartsWith("_texcoord", StringComparison.Ordinal) || name.StartsWith("__", StringComparison.Ordinal) ||
                    name.StartsWith("_KKSU", StringComparison.Ordinal))
                    continue;
                // 2026-11-12 (generality review T10): what the shader itself declares a property to be - Unity's [MainTexture],
                // [MainColor] and [Normal] - names its role whatever it is called (the alias table only knew the families met)
                UnityEngine.Rendering.ShaderPropertyFlags flags = shader.GetPropertyFlags(i);
                string canonical = (flags & UnityEngine.Rendering.ShaderPropertyFlags.MainTexture) != 0 ? "_maintex"
                                 : (flags & UnityEngine.Rendering.ShaderPropertyFlags.MainColor) != 0 ? "_color"
                                 : type == ShaderPropertyType.Texture && (flags & UnityEngine.Rendering.ShaderPropertyFlags.Normal) != 0 ? "_normalmap"
                                 : ProtocolName(name);
                if (!set.ContainsKey(canonical) || canonical == ProtocolName(name))
                    set[canonical] = name;
            }
            _protocolProperties[shader] = set;
            return set;
        }

        // the properties to carry over at a switch by protocol: the target's own name <- the source's, where they differ
        private Dictionary<string, string> ProtocolCopies(Shader source, Shader target)
        {
            Dictionary<string, string> own = ProtocolProperties(source), theirs = ProtocolProperties(target);
            Dictionary<string, string> copies = null;
            foreach (KeyValuePair<string, string> e in own)
                if (theirs.TryGetValue(e.Key, out string targetName) && targetName != e.Value)
                    (copies = copies ?? new Dictionary<string, string>())[targetName] = e.Value;
            return copies;
        }

        // 2026-11-11: Unity Standard's protocol (a main texture and colour, smoothness, metalness by value or map): the PBR
        // translation (ReadPbr reads these by name), whatever the shader is called
        // 2026-11-12 (the protocol census): and Unity Standard's specular setup (_SpecColor, _SpecGlossMap: Toony Colors Pro 2's
        // specular variants on 4 cards stayed in Unity's light while its metallic one was taken over)
        private static bool PbrSignature(Material material, out string target)
        {
            target = null;
            if (!material.HasProperty("_MainTex") || !material.HasProperty("_Glossiness") ||
                !(material.HasProperty("_Metallic") || material.HasProperty("_MetallicGlossMap") || SpecularSetup(material)))
                return false;
            int queue = material.renderQueue;
            if (queue >= 4000)
                return false;
            target = queue >= 3000 ? "MainItemAlphaPlus" : "MainItemPlus";
            return true;
        }

        // hair is the character's hair (its role: IsHairRenderer), never decided by the properties (with vectors counted the
        // hair shader's long list covered emblems and glow items: they were drawn as hair)
        private string[] ProtocolCandidates(Material material, bool skin, bool faceOverlay, bool sclera, bool hair)
        {
            if (sclera)
                return ScleraProtocols;
            if (faceOverlay)
                return FaceProtocols;
            if (skin)
                return SkinProtocols;
            // 2026-11-11: a surface or an overlay by what the shader is (a pass Unity lights), the variant by what it declares
            // (RenderType), the queue only without one: the studio's lit see-through props sit at queue 4907 and "from 4000 an
            // overlay" left them all on Unity's lighting
            if (!Leftovers.Lit(material))
                return null;
            if (hair)
                return HairProtocols;
            string type = material.GetTag("RenderType", false, "");
            // an additive glow (measured: Leftovers.Additive) is an emitter, not a see-through surface: left as it is
            if (type == "Transparent")
                return Leftovers.Additive(material) ? null : BlendedProtocols;
            if (type == "TransparentCutout" || material.IsKeywordEnabled("_ALPHATEST_ON"))
                return CutoutProtocols;
            // 2026-11-12: an "Opaque" past the opaque queues is measured (Koikatsu's glasses and tears shader says Opaque at 4010
            // and blends: its lenses were taken as solid items)
            if (type == "Opaque")
                return material.renderQueue > 2500 && Leftovers.LetsThrough(material) ? BlendedProtocols : OpaqueProtocols;
            int queue = material.renderQueue;
            return queue >= 3000 ? BlendedProtocols : queue >= 2450 ? CutoutProtocols : OpaqueProtocols;
        }

        // 2026-11-13 (the zipmod shader census, ShaderCensus.cs): what one census question found, kept apart from the takeover's
        // own memories (_protocolLogged, _protocolOf, _coverageKept: a census asks about shaders no real material uses)
        internal sealed class CensusNote
        {
            internal string Protocol;        // the best protocol candidate (null: none tried, or none matched)
            internal float Coverage;
            internal string[] NotUnderstood; // the shader's own names that candidate has no place for
            internal bool Overlay;           // no candidates: an overlay (no pass Unity lights, or an additive glow)
            internal bool Multiplies;        // it multiplies what is behind it (no candidate asked)
            internal bool NoMainTex;         // no main texture: no protocol asked
            internal float CoverOwn = float.NaN, CoverTheirs = float.NaN; // Leftovers.KeepsCoverage, when it ran

            // why no protocol took it, in a few words
            internal string WhyNone()
            {
                if (Multiplies)
                    return "it multiplies what is behind it (a darkening layer: no unified shader fits)";
                if (Overlay)
                    return "an overlay (no pass Unity lights, or an additive glow)";
                if (NoMainTex)
                    return "no main texture (every protocol starts from one)";
                if (Protocol == null)
                    return "no protocol matched";
                if (Coverage >= ProtocolCoverage && !float.IsNaN(CoverTheirs))
                    return "the " + Protocol + " protocol would cover more of what is behind it than its own shader does";
                return "no protocol matched (nearest " + Protocol + ", coverage " + Coverage.ToString("0.00") + " of " + ProtocolCoverage.ToString("0.0") + " needed)";
            }
        }

        // the source's protocol properties (their own names) the target has no place for and that are not understood otherwise
        private string[] NotUnderstoodBy(Dictionary<string, string> own, string target)
        {
            var missing = new List<string>();
            if (target == null || !_shaders.TryGetValue(target, out Shader unified) || unified == null)
                return missing.ToArray();
            Dictionary<string, string> theirs = ProtocolProperties(unified);
            foreach (KeyValuePair<string, string> property in own)
                if (!theirs.ContainsKey(property.Key) && !ProtocolUnderstood.Contains(property.Key))
                    missing.Add(property.Value);
            return missing.ToArray();
        }

        internal bool ProtocolTarget(Material material, bool skin, bool faceOverlay, bool sclera, out string target, bool hair = false, string[] only = null,
                                     CensusNote note = null)
        {
            target = null;
            Shader shader = material.shader;
            if (shader == null || shader.name.StartsWith(Prefix, StringComparison.Ordinal))
                return false;
            // 2026-11-12: a layer that multiplies what is behind it (Koikatsu's nose lines) fits none of the unified shaders, which
            // cover by their texture's alpha: taken over, the nose came out a solid block of its colour (Leftovers.Multiplies).
            // Here, before any candidates: the face's layers come with their own (only)
            if (Leftovers.Multiplies(material))
            {
                if (note != null)
                    note.Multiplies = true;
                return false;
            }
            string key = (sclera ? "w|" : faceOverlay ? "f|" : skin ? "s|" : hair ? "h|" : "c|") + material.renderQueue / 500 + (only != null ? "|" + string.Join(",", only) : "");
            // 2026-11-12: the part's own candidates when the game's lists say what it is (an iris: the eye's protocol only)
            string[] candidates = only ?? ProtocolCandidates(material, skin, faceOverlay, sclera, hair);
            Dictionary<string, string> own = ProtocolProperties(shader);
            string best = null;
            float bestCoverage = 0f;
            int bestExtra = int.MaxValue;
            if (candidates != null && own.ContainsKey("_maintex"))
                foreach (string name in candidates)
                {
                    if (!_shaders.TryGetValue(name, out Shader unified) || unified == null)
                        continue;
                    Dictionary<string, string> theirs = ProtocolProperties(unified);
                    if (ProtocolNeeds.TryGetValue(name, out string[] needs))
                    {
                        bool marked = false;
                        foreach (string need in needs)
                            marked |= own.ContainsKey(need);
                        if (!marked)
                            continue;
                    }
                    int shared = 0, filled = 0;
                    foreach (string property in own.Keys)
                    {
                        if (theirs.ContainsKey(property) || ProtocolUnderstood.Contains(property))
                            shared++;
                        if (theirs.ContainsKey(property))
                            filled++;
                    }
                    // 2026-11-12 (generality review T2): also how much of our shader's own interface the source fills - a mod that
                    // copied a protocol and added its own features (main_item_studio_alpha's pattern masks: 0.53 of its own) was
                    // drawn worse than a plain copy. Only for targets with an interface of their own (6 and more: the face
                    // layer's three would be filled by any texture and colour)
                    float coverage = shared / (float)own.Count;
                    if (theirs.Count >= 6)
                        coverage = Mathf.Max(coverage, filled / (float)theirs.Count);
                    int extra = theirs.Count - shared;
                    if (coverage > bestCoverage + 1e-4f || (Mathf.Abs(coverage - bestCoverage) <= 1e-4f && extra < bestExtra))
                    {
                        best = name;
                        bestCoverage = coverage;
                        bestExtra = extra;
                    }
                }
            bool ok = best != null && bestCoverage >= ProtocolCoverage;
            // 2026-11-12 (the nose lines as solid blocks): a blending target (one that covers by its texture's alpha) only if it
            // covers no more of what is behind than the material does on its own shader (Leftovers.KeepsCoverage), once per
            // material
            if (ok && (best.IndexOf("Alpha", StringComparison.Ordinal) >= 0 || best.IndexOf("Overlay", StringComparison.Ordinal) >= 0) &&
                _shaders.TryGetValue(best, out Shader blending) && blending != null)
            {
                int id = material.GetInstanceID();
                bool kept;
                if (note != null)
                    kept = Leftovers.KeepsCoverage(material, blending, out note.CoverOwn, out note.CoverTheirs); // 2026-11-13: not remembered
                else if (!_coverageKept.TryGetValue(id, out kept))
                {
                    kept = Leftovers.KeepsCoverage(material, blending, out float ownShare, out float theirShare);
                    _coverageKept[id] = kept;
                    if (!kept && _coverageLogged.Add(shader.name + "|" + best))
                        _log.LogInfo("Unified shading: shader '" + shader.name + "' not taken to " + best + ": it would cover " + theirShare.ToString("0.##") +
                                     " of what is behind it, on its own shader " + ownShare.ToString("0.##") + " (its see-through lies outside its texture's alpha)");
                }
                ok = kept;
            }
            // 2026-11-13: a census question: its note, nothing logged or remembered
            if (note != null)
            {
                note.Protocol = best;
                note.Coverage = bestCoverage;
                note.NotUnderstood = NotUnderstoodBy(own, best);
                note.Overlay = candidates == null;
                note.NoMainTex = candidates != null && !own.ContainsKey("_maintex");
            }
            // once per shader, way of asking and answer (2026-11-12: one slot per shader logged again every second when a part
            // asked twice, for the face's layer and then the eye)
            else if (_protocolLogged.Add(shader.name + "|" + key + "|" + (ok ? best : "")))
            {
                _protocolOf[shader] = key + (ok ? best : "");
                string[] missing = NotUnderstoodBy(own, best);
                _log.LogInfo("Unified shading: shader '" + shader.name + "' (queue " + material.renderQueue + ") by its properties: " +
                             (ok ? "the " + best + " protocol" : candidates == null ? "an overlay (no pass Unity lights, or an additive glow), left" : "no protocol, left") +
                             (best != null ? " (coverage " + bestCoverage.ToString("0.00") + " of " + best + (missing.Length > 0 ? "; not understood: " +
                             string.Join(" ", missing) : "") + ")" : ""));
            }
            if (ok)
                target = best;
            return ok;
        }

        // 2026-11-12 (a studio scene with 33 characters at one frame a second, the main thread in onPreCull): a material the
        // takeover declined is not tried again while its shader and kind stay the same. Each check undid its leftover scale,
        // declined, and scaled it again - with the scale logged both ways, 17 706 log lines in one scene
        private readonly HashSet<long> _declined = new HashSet<long>();

        private bool SwitchToUnified(Material material, bool face, bool skin, bool overlay, bool hair = false)
        {
            Shader shader = material.shader;
            long key = ((long)material.GetInstanceID() << 32) ^ ((long)(shader != null ? shader.GetInstanceID() : 0) << 4) ^
                       (face ? 1L : 0L) ^ (skin ? 2L : 0L) ^ (overlay ? 4L : 0L) ^ (hair ? 8L : 0L);
            if (_declined.Contains(key))
                return false;
            bool switched = SwitchToUnifiedOnce(material, face, skin, overlay, hair);
            if (!switched && material.shader == shader)
                _declined.Add(key);
            return switched;
        }

        // 2026-11-13 (the zipmod shader census, ShaderCensus.cs): the takeover's decision for one material and part, apart from
        // carrying it out - SwitchToUnifiedOnce acts on it, the census asks it of shaders no real material uses. One place for
        // both, so the census says what the takeover does
        internal sealed class Decision
        {
            internal string Target;   // the unified shader (without the prefix); null: left on its own shader
            internal string Route;    // how it is taken over, as the census line logs it
            internal string Why;      // why it is left (null when taken over)
            internal bool PbrBySignature, UtsBySignature, ByProtocol;
            internal bool UtsFaceLayer; // 2026-11-13: a KKUTS layer over the face as the face layer
            internal bool ByRole;     // the hair or the skin by the character's lists, no protocol matched

            internal Decision Left(string why)
            {
                Target = null;
                Why = why;
                return this;
            }
        }

        // note: the census's record (null for a real material: the takeover's memories and log lines as before)
        private Decision Decide(Material material, bool skin, bool overlay, bool hair, CensusNote note, bool face = false)
        {
            Shader current = material.shader;
            var d = new Decision();
            string target;
            if (SkippedByDebug(current.name))
                return d.Left("[Debug] Takeover skips shaders names it");
            bool kkuts = current.name.IndexOf("KKUTS", StringComparison.OrdinalIgnoreCase) >= 0 ||
                         current.name.IndexOf("KKUSS", StringComparison.OrdinalIgnoreCase) >= 0;
            bool kkutsSkin = false;
            if (kkuts && (overlay || skin))
            {
                // KKUTS / KKUSS skin (黍, 庄方宜): same textures, Koikatsu's own skin layout. Only the skin itself: not a
                // see-through variant and not a layer drawn over it (0.5.2: 黍's KKUTSalpha face decal drawn as opaque skin
                // was a white mask over her whole face, eyes and brows hidden under it). KKUTS layers over anything else
                // stay the card's too (decals; gloss layers on hair are hidden instead, see IsGlossLayer).
                // 2026-11-12: the see-through variant by what it does (it does not cover what is behind it), not by "alpha" in its name
                // 2026-11-13 (the skin line: Vulpisfoglia's face greyer than her body - a Material Editor copy of her face on
                // KKUTSalpha, drawn again over it in UTS's own toon light on Unity's lights): a KKUTS layer over the face as the
                // face layer (FaceOverlayPlus: its texture's alpha over the face, lit as the face), when it covers no more than
                // it did (the blending check below; 黍's decal as opaque skin was a white mask)
                if (overlay && face && Values.UtsFaceLayers && material.HasProperty("_MainTex"))
                {
                    target = "FaceOverlayPlus";
                    d.ByProtocol = true;
                    d.UtsFaceLayer = true;
                }
                else
                {
                    if (!skin || overlay)
                        return d.Left("a KKUTS / KKUSS layer over another (decals stay the card's)");
                    if (!Leftovers.SolidSurface(material))
                        return d.Left("KKUTS / KKUSS skin that does not cover what is behind it");
                    target = "SkinPlus";
                    kkutsSkin = true;
                }
            }
            else if (!MaterialHooks.UnifiedTarget(current.name, out target))
            {
                // PBR (Az/Standard*): not on the skin, not as a layer over something else
                // 2026-11-11: else the protocol it was written to (not a layer over something else: decals stay the card's)
                if (skin || overlay || !MaterialHooks.PbrTarget(current.name, out target))
                {
                    // 2026-11-11: Unity Standard's protocol by its properties (a plain "Standard" on a card, a studio PBR prop),
                    // then the protocol of the unified shaders
                    if (!skin && !overlay && PbrSignature(material, out target))
                        d.PbrBySignature = true;
                    else if (overlay)
                        return d.Left("a layer over another without a name rule (decals stay the card's)");
                    else if (ProtocolTarget(material, skin, false, false, out target, hair, null, note))
                    {
                    }
                    // 2026-11-12 (the protocol census): the Unity-Chan Toon Shader's own protocol, whatever its name (its base
                    // colour and first shade colour: nothing of Koikatsu's layout, so the properties' match fell short - 0.20)
                    else if (!skin && !hair && UtsSignature(material, out target))
                        d.UtsBySignature = true;
                    else
                    {
                        // 2026-11-12 (generality review T3): the character's hair (by the game's lists) is hair whatever else its
                        // shader declares: the hair shader, what matches carried over (a mod's hair shader with many extras fell
                        // short of the coverage and stayed in Unity's light)
                        // the same for the body and the face (T3 / T5): the skin by the character's own parts (rendBody, rendFace),
                        // drawn solid and lit - a renamed UTS fork or a PBR skin stayed in Unity's light (black in the studio,
                        // glowing at night) for want of Koikatsu's line / detail masks
                        if (!hair && !skin)
                            return d.Left(note != null ? note.WhyNone() : "no protocol matched");
                        if (!material.HasProperty("_MainTex"))
                            return d.Left("no protocol matched and no _MainTex");
                        if (!Leftovers.Lit(material))
                            return d.Left("not lit (no pass Unity lights, or the light does not change it)");
                        if (Leftovers.Additive(material))
                            return d.Left("an additive glow");
                        if (skin && !Leftovers.SolidSurface(material))
                            return d.Left("skin that does not cover what is behind it");
                        target = skin ? "SkinPlus" : "HairPlus";
                        d.ByRole = true;
                    }
                    d.ByProtocol = true;
                }
            }
            if (!_shaders.TryGetValue(target, out Shader unified))
                return d.Left("the unified shader " + target + " is not in the bundle");
            // 2026-11-12 (黍: two of her accessories, see-through spheres, came out solid white balls): a blending target by any
            // route - the name rules too, not only the properties' protocol - only if it covers no more of what is behind than the
            // material does on its own shader (Leftovers.KeepsCoverage, once per material)
            if (target.IndexOf("Alpha", StringComparison.Ordinal) >= 0 || target.IndexOf("Overlay", StringComparison.Ordinal) >= 0)
            {
                int id = material.GetInstanceID();
                bool kept;
                float ownShare, theirShare;
                if (note != null)
                {
                    kept = Leftovers.KeepsCoverage(material, unified, out ownShare, out theirShare); // 2026-11-13: not remembered
                    note.CoverOwn = ownShare;
                    note.CoverTheirs = theirShare;
                }
                else if (!_coverageKept.TryGetValue(id, out kept))
                {
                    kept = Leftovers.KeepsCoverage(material, unified, out ownShare, out theirShare);
                    _coverageKept[id] = kept;
                    if (!kept && _coverageLogged.Add(current.name + "|" + target))
                        _log.LogInfo("Unified shading: shader '" + current.name + "' not taken to " + target + ": it would cover " + theirShare.ToString("0.##") +
                                     " of what is behind it, on its own shader " + ownShare.ToString("0.##") + " (first on material '" + material.name + "')");
                }
                if (!kept)
                    return d.Left("on " + target + " it would cover more of what is behind it than on its own shader");
            }
            d.Target = target;
            // 2026-11-12 (the protocol census, tools/rtbot/scripts/protocol_census.py): each shader's way in
            // 2026-11-13: "KKUTS / KKUSS skin" only when it came that way (a KKUTS clothes shader taken by a name rule was called so)
            d.Route = kkutsSkin ? "KKUTS / KKUSS skin" : d.UtsFaceLayer ? "a KKUTS layer over the face" : d.PbrBySignature ? "Unity Standard's protocol" :
                      d.UtsBySignature ? "Unity-Chan Toon Shader's protocol" : d.ByProtocol ? "its properties' protocol" :
                      MaterialHooks.PbrTarget(current.name, out _) ? "PBR rule" : "name rule";
            return d;
        }

        private bool SwitchToUnifiedOnce(Material material, bool face, bool skin, bool overlay, bool hair)
        {
            Shader current = material.shader;
            if (_swaps.TryGetValue(material, out Swap swap) && current == swap.Unified)
                return false;
            Leftovers.Remove(material); // its own tint back before anything reads it
            Decision decision = Decide(material, skin, overlay, hair, null, face); // 2026-11-13
            if (decision.Target == null)
                return false;
            string target = decision.Target, route = decision.Route;
            Shader unified = _shaders[target];
            bool pbrBySignature = decision.PbrBySignature, byProtocol = decision.ByProtocol, utsBySignature = decision.UtsBySignature;
            // 2026-11-12 (the protocol census, tools/rtbot/scripts/protocol_census.py): each shader's way in, once per kind
            if (_routesLogged.Add(current.name + "|" + target + "|" + route + "|" + (skin ? "s" : overlay ? "o" : hair ? "h" : face ? "f" : "c")))
                _log.LogInfo("Unified shading: census: shader '" + current.name + "' (queue " + material.renderQueue + ", " +
                             (skin ? "skin" : overlay ? "a layer over another" : hair ? "hair" : face ? "face" : "clothes / item") + ") -> " + target +
                             " by " + route + " | first on '" + material.name + "': " + ShaderProperties(material, 1000)); // 2026-11-13: what it held (all of it: a UTS shader's clipping comes after its 40th)
            Pbr pbr = utsBySignature ? ReadUts(material) :
                      pbrBySignature || MaterialHooks.PbrTarget(current.name, out _) ? ReadPbr(material, current.name) : null;
            // 0.10.59: what the rule carries over from the original shader's own properties, read while it is still on
            // 2026-11-11: taken by protocol: the same properties under other names (the normal map, a lower-case shade colour)
            Dictionary<string, string> copies = MaterialHooks.ShaderCopies(current.name, out int ruleQueue, out Dictionary<string, double> ruleValues);
            if (byProtocol)
            {
                Dictionary<string, string> protocolCopies = ProtocolCopies(current, unified);
                if (protocolCopies != null)
                {
                    copies = copies != null ? new Dictionary<string, string>(copies) : new Dictionary<string, string>();
                    foreach (KeyValuePair<string, string> c in protocolCopies)
                        if (!copies.ContainsKey(c.Key))
                            copies[c.Key] = c.Value;
                }
            }
            List<KeyValuePair<string, object>> carried = CarryOver(material, current, copies);
            if (ruleValues != null)
            {
                carried = carried ?? new List<KeyValuePair<string, object>>();
                foreach (KeyValuePair<string, double> v in ruleValues)
                    carried.Add(new KeyValuePair<string, object>(v.Key, (float)v.Value));
            }
            // 2026-11-17 (the realistic / photoreal line's studio check, cs0006226: 1167 basic-shape props at queue 4907 came out
            // grey): a part its own shader draws solid though the studio sorted it past the opaque queues
            // (Leftovers.SolidPastOpaqueQueues, asked while its own shader is still on) takes the solid twin of an "Alpha"
            // protocol and is drawn in the opaque pass, so it is in the camera's depth texture; the original queue goes back
            bool solidPast = !skin && !overlay && !hair && !face && ruleQueue <= 0 && Leftovers.SolidPastOpaqueQueues(material);
            if (solidPast && target.IndexOf("Alpha", StringComparison.Ordinal) >= 0 &&
                _shaders.TryGetValue(target.Replace("Alpha", ""), out Shader solidTwin) && solidTwin != null)
            {
                target = target.Replace("Alpha", "");
                unified = solidTwin;
            }
            swap = new Swap { Original = current, Unified = unified, Queue = material.renderQueue, Face = face, Added = AddedBy(current, unified), Route = route };
            material.shader = unified;
            // 0.10.59: the rule's queue (a layer its own shader lifted off the one beneath), the original's put back by Restore
            material.renderQueue = ruleQueue > 0 ? ruleQueue : solidPast ? Leftovers.SolidPartQueue : swap.Queue;
            if (carried != null)
                ApplyCarried(material, carried, false); // before the see-through measure (a copied _Alpha counts)
            // 0.10.59: how see-through it is, for the class rules (an alpha shader carries opaque gloves as well as stockings)
            if (target.IndexOf("Alpha", StringComparison.Ordinal) >= 0)
                MaterialHooks.SetSeeThrough(material, SeeThrough(material));
            // 0.11: the class from the rule packs (character-class: ClassFor's rules of 0.10.29, unchanged)
            material.SetFloat(ClassId, MaterialHooks.CharacterClass(material, target, face, skin, overlay, current.name, pbr != null,
                pbr != null && pbr.MetalMap != null, pbr != null ? pbr.Metallic : 0f, pbr != null ? pbr.Smoothness : 0f));
            // stage 2 (the skin line): a rule's own surface for it (kksrt.surfaceForShading: the mouth's tongue and teeth)
            MaterialHooks.ApplyOwnSurface(material, Mathf.RoundToInt(material.GetFloat(ClassId)));
            if (pbr != null)
                ApplyPbr(material, pbr, swap);
            if (carried != null && pbr != null)
                ApplyCarried(material, carried, true); // again: ApplyPbr set the tint from the original's (absent) _Color
            // a card's raised cutoff (庄方宜's KKUTS: 0.654) would cut the runtime-composited skin texture
            if (skin && material.HasProperty(CutoffId) && material.GetFloat(CutoffId) > 0.5f)
            {
                swap.Cutoff = material.GetFloat(CutoffId);
                material.SetFloat(CutoffId, 0.5f);
            }
            if (face)
                PrepareFace(material, swap);
            _swaps[material] = swap;
            _originalByName[BaseName(material.name)] = current;
            return true;
        }

        // 0.10.59: a shader family's copy map (shader-families.yaml, copy: { new property: original property }): the original's
        // values by their type, read before the switch (a mod's stocking shader names its colour _StockingColor, its least
        // cover _MinAlpha; our shader would see neither)
        private List<KeyValuePair<string, object>> CarryOver(Material material, Shader original, Dictionary<string, string> copies)
        {
            if (copies == null)
                return null;
            var carried = new List<KeyValuePair<string, object>>();
            foreach (KeyValuePair<string, string> c in copies)
            {
                int index = original.FindPropertyIndex(c.Value);
                if (index < 0 || !material.HasProperty(c.Value))
                    continue;
                object value;
                switch (original.GetPropertyType(index))
                {
                    case UnityEngine.Rendering.ShaderPropertyType.Color: value = material.GetColor(c.Value); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Vector: value = material.GetVector(c.Value); break;
                    case UnityEngine.Rendering.ShaderPropertyType.Texture: value = material.GetTexture(c.Value); break;
                    default: value = material.GetFloat(c.Value); break;
                }
                carried.Add(new KeyValuePair<string, object>(c.Key, value));
            }
            if (carried.Count > 0 && _copiesLogged.Add(original.name))
            {
                var text = new StringBuilder();
                foreach (KeyValuePair<string, object> v in carried)
                    text.Append(text.Length > 0 ? ", " : "").Append(v.Key).Append(" = ").Append(v.Value != null ? v.Value.ToString() : "none");
                _log.LogInfo("Unified shading: '" + material.name + "' from " + original.name + ": carried over " + text);
            }
            return carried.Count > 0 ? carried : null;
        }

        private readonly HashSet<string> _copiesLogged = new HashSet<string>();

        // 0.10.59: how see-through a material is (the rules' asset.seeThrough): of its main texture's covered area (texture
        // alpha x _Alpha above 0.04), the share only partly covering. Stockings and voile: near 1; lace and cut-out parts: their
        // anti-aliased edges only; an opaque glove drawn with an alpha shader: 0. 128 x 128 texels of the full-size texture
        // (KKSUnified/Hidden/AlphaStats), read back once per texture and alpha; null when it cannot be measured.
        private float? SeeThrough(Material material)
        {
            if (!_shaders.TryGetValue("Hidden/AlphaStats", out Shader statsShader) || statsShader == null)
                return null;
            try
            {
                Texture main = material.HasProperty(MainTexId) ? material.GetTexture(MainTexId) : null;
                float alpha = material.HasProperty(AlphaValueId) ? material.GetFloat(AlphaValueId) : 1f;
                long key = ((long)(main != null ? main.GetInstanceID() : 0) << 16) ^ Mathf.RoundToInt(Mathf.Clamp01(alpha) * 1000f);
                if (_seeThrough.TryGetValue(key, out float known))
                    return known;
                if (_statsMaterial == null)
                    _statsMaterial = new Material(statsShader) { hideFlags = HideFlags.HideAndDontSave };
                _statsMaterial.SetFloat(AlphaValueId, alpha);
                const int size = 128;
                RenderTexture target = RenderTexture.GetTemporary(size, size, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
                RenderTexture previous = RenderTexture.active;
                Graphics.Blit(main != null ? main : Texture2D.whiteTexture, target, _statsMaterial);
                RenderTexture.active = target;
                if (_statsRead == null)
                    _statsRead = new Texture2D(size, size, TextureFormat.RGBA32, false, true) { hideFlags = HideFlags.HideAndDontSave };
                _statsRead.ReadPixels(new Rect(0, 0, size, size), 0, 0, false);
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(target);
                int partial = 0, solid = 0;
                foreach (Color32 p in _statsRead.GetPixels32())
                    if (p.r > 127)
                        partial++;
                    else if (p.g > 127)
                        solid++;
                float share = partial + solid > 0 ? partial / (float)(partial + solid) : 0f;
                _seeThrough[key] = share;
                _log.LogInfo("Unified shading: '" + material.name + "' see-through share " + share.ToString("0.00") + " (" +
                             (main != null ? main.name + " " + main.width + "x" + main.height : "no texture") + ", alpha " + alpha.ToString("0.00") + ")");
                return share;
            }
            catch (Exception e)
            {
                _log.LogWarning("Unified shading: could not measure how see-through '" + material.name + "' is: " + e.Message);
                return null;
            }
        }

        private readonly Dictionary<long, float> _seeThrough = new Dictionary<long, float>();

        // 0.10.76 - 0.10.81: the hair's one way per material (MeasureStrandAxis) went in 0.10.82: per texture island,
        // RtBridgePlugin.MeasureHairFromMesh and HairFibres.cs
        private Material _statsMaterial;
        private Texture2D _statsRead;
        private static readonly int AlphaValueId = Shader.PropertyToID("_Alpha");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");

        private static void ApplyCarried(Material material, List<KeyValuePair<string, object>> carried, bool pbr)
        {
            foreach (KeyValuePair<string, object> v in carried)
            {
                if (v.Value is Color colour)
                {
                    material.SetColor(v.Key, colour);
                    if (pbr && v.Key == "_Color") // a PBR material's tint (ApplyPbr took it from _Color, which the original lacked)
                        material.SetVector(TintId, colour);
                }
                else if (v.Value is Vector4 vector)
                    material.SetVector(v.Key, vector);
                else if (v.Value is float number)
                    material.SetFloat(v.Key, number);
                else if (v.Value == null || v.Value is Texture)
                    material.SetTexture(v.Key, v.Value as Texture);
            }
        }

        // faces: the flag the face controls look for, and Koikatsu's face mask where the card put something else there
        private void PrepareFace(Material material, Swap swap)
        {
            material.SetFloat(IsFaceId, 1f);
            Texture mask = material.HasProperty(NormalMaskId) ? material.GetTexture(NormalMaskId) : null;
            if (mask != null && mask.name.StartsWith("cf_face", StringComparison.Ordinal))
            {
                _defaultFaceMask = _defaultFaceMask ?? mask;
                return;
            }
            Texture fallback = FindDefaultFaceMask();
            if (fallback == null)
                return;
            swap.FaceMaskReplaced = true;
            swap.FaceMask = mask;
            material.SetTexture(NormalMaskId, fallback);
        }

        private Texture FindDefaultFaceMask()
        {
            if (_defaultFaceMask != null)
                return _defaultFaceMask;
            foreach (Texture2D texture in Resources.FindObjectsOfTypeAll<Texture2D>())
                if (texture != null && texture.name == DefaultFaceMask)
                    return _defaultFaceMask = texture;
            return null;
        }

        private void Restore(Material material, Swap swap)
        {
            ForgetBaked(material); // 2026-12-15: a baked layer's own texture and colour back
            material.shader = swap.Original;
            material.renderQueue = swap.Queue;
            if (swap.Cutoff.HasValue)
                material.SetFloat(CutoffId, swap.Cutoff.Value);
            if (swap.Face)
            {
                material.SetFloat(IsFaceId, 0f);
                if (swap.FaceMaskReplaced)
                    material.SetTexture(NormalMaskId, swap.FaceMask);
            }
        }

        // after a reload: materials still on the previous bundle's shader get the new one of the same name
        // stage 2 (the skin line, 2026-11-11: fingers like a cheap modelled cylinder, the body a shell): round silhouettes.
        // The body's skin on the tessellated variant of its shader (KKPTess.cginc: Phong tessellation, Boubekeur & Alexa 2008 -
        // each new vertex pulled towards the corners' tangent planes, so a low-poly finger's outline is a curve, not a polygon;
        // more subdivisions near the camera, none far off). [Skin] Round silhouettes (SkinScattering.cs) switches it live.
        // Only skins we put on SkinPlus / SkinPlusReflect (a card's own xukmi tessellation keeps its settings); not the face (its
        // eyes, brows and the mouth's layers sit on its surface). The rays keep the mesh as it is: the drawn surface stands up
        // to about a millimetre off it on a finger
        internal static bool TessellateBody;
        internal static float TessellationMax = 4f;
        internal static float TessellationRound = 0.75f; // the Phong shape's share (Boubekeur & Alexa 2008: 3/4)
        private readonly HashSet<Material> _tessByUs = new HashSet<Material>();
        private static readonly int TessSmoothId = Shader.PropertyToID("_TessSmooth"), TessMaxId = Shader.PropertyToID("_TessMax"),
                                    TessMinId = Shader.PropertyToID("_TessMin"), TessBiasId = Shader.PropertyToID("_TessBias"),
                                    DisplaceMultiplierId = Shader.PropertyToID("_DisplaceMultiplier"), DisplaceFullId = Shader.PropertyToID("_DisplaceFull");

        private void RetargetBodyTessellation(Material material, bool face, bool skin, bool overlay)
        {
            if (!skin || face || overlay)
                return;
            string name = material.shader.name.Substring(Prefix.Length);
            string target = null;
            if (TessellateBody && (name == "SkinPlus" || name == "SkinPlusReflect"))
                target = name == "SkinPlus" ? "SkinPlusTess" : "SkinPlusTessReflect";
            else if (!TessellateBody && _tessByUs.Contains(material) && (name == "SkinPlusTess" || name == "SkinPlusTessReflect"))
                target = name == "SkinPlusTess" ? "SkinPlus" : "SkinPlusReflect";
            if (target != null && _shaders.TryGetValue(target, out Shader shader))
            {
                ChangeShader(material, shader);
                if (_swaps.TryGetValue(material, out Swap swap))
                    swap.Unified = shader;
                if (TessellateBody)
                {
                    _tessByUs.Add(material);
                    material.SetFloat(TessMinId, 1f);
                    material.SetFloat(TessBiasId, 75f);
                    material.SetFloat(DisplaceMultiplierId, 0f); // no displacement map: the shape only
                    material.SetFloat(DisplaceFullId, 0f);
                }
                else
                    _tessByUs.Remove(material);
            }
            if (TessellateBody && _tessByUs.Contains(material) && material.GetFloat(TessMaxId) != TessellationMax)
                material.SetFloat(TessMaxId, TessellationMax);
            if (TessellateBody && _tessByUs.Contains(material) && material.GetFloat(TessSmoothId) != TessellationRound * 2f)
                material.SetFloat(TessSmoothId, TessellationRound * 2f); // KKPTess.cginc halves it
        }

        private void UseCurrentShader(Material material)
        {
            if (!_shaders.TryGetValue(material.shader.name.Substring(Prefix.Length), out Shader current) || material.shader == current)
                return;
            ChangeShader(material, current);
            if (_swaps.TryGetValue(material, out Swap swap))
                swap.Unified = current;
        }

        // 2026-12-12 (some skin sliders stop working in a session, only the face still answers): Unity drops a material's
        // values that its new shader does not declare when the shader is changed, and none of ours (_KKSU_*) are declared - the
        // class among them. One switch of [Skin] Round silhouettes, on and off, left the body no skin at all for the rest of the
        // session: no scattering, no highlight, no slider (skin_settings_census.py, renders/kksr/20261212_061025: from that setting
        // on, every later one). So a shader of ours is changed for another of ours by ChangeShader alone, which carries them over
        private static readonly int[] OwnFloatIds = Ids("_KKSU_Class", "_KKSU_IsFace", "_KKSU_GlossScale", "_KKSU_Pbr", "_KKSU_PbrMetal", "_KKSU_PbrSmooth",
                                                        "_KKSU_Sclera", "_KKSU_ToonAlbedo", "_KKSU_NormalStrength", "_KKSU_Specular", "_KKSU_HeadReachOn", "_KKSU_BumpOwnST");
        private static readonly int[] OwnVectorIds = Ids("_KKSU_BaseTint", "_KKSU_Tint", "_KKSU_Measured", "_KKSU_Sheen", "_KKSU_Surface", "_KKSU_SurfaceColour",
                                                         "_KKSU_WetLook", "_KKSU_HeadCenter", "_KKSU_HeadForward", "_KKSU_HeadReach", "_KKSU_Coat");
        private static readonly int[] OwnTextureIds = Ids("_KKSU_MetalMap");

        private static int[] Ids(params string[] names)
        {
            return Array.ConvertAll(names, Shader.PropertyToID);
        }

        // our own values on a material, as they are now
        internal sealed class OwnValues
        {
            private readonly List<KeyValuePair<int, float>> _floats = new List<KeyValuePair<int, float>>();
            private readonly List<KeyValuePair<int, Vector4>> _vectors = new List<KeyValuePair<int, Vector4>>();
            private readonly List<KeyValuePair<int, Texture>> _textures = new List<KeyValuePair<int, Texture>>();

            internal OwnValues(Material material)
            {
                foreach (int id in OwnFloatIds)
                    if (material.HasProperty(id))
                        _floats.Add(new KeyValuePair<int, float>(id, material.GetFloat(id)));
                foreach (int id in OwnVectorIds)
                    if (material.HasProperty(id))
                        _vectors.Add(new KeyValuePair<int, Vector4>(id, material.GetVector(id)));
                foreach (int id in OwnTextureIds)
                    if (material.HasProperty(id))
                        _textures.Add(new KeyValuePair<int, Texture>(id, material.GetTexture(id)));
            }

            internal int Count => _floats.Count + _vectors.Count + _textures.Count;

            internal void Apply(Material material)
            {
                foreach (KeyValuePair<int, float> v in _floats)
                    material.SetFloat(v.Key, v.Value);
                foreach (KeyValuePair<int, Vector4> v in _vectors)
                    material.SetVector(v.Key, v.Value);
                foreach (KeyValuePair<int, Texture> v in _textures)
                    material.SetTexture(v.Key, v.Value);
            }
        }

        // the material on another shader of ours, with its render queue and our own values as they were
        internal static void ChangeShader(Material material, Shader shader)
        {
            var own = new OwnValues(material);
            int queue = material.renderQueue;
            material.shader = shader;
            material.renderQueue = queue;
            own.Apply(material);
        }

        private static string BaseName(string name)
        {
            // "x (Instance) (Instance)", "x(Clone)": the material it was made from
            string result = name;
            bool changed = true;
            while (changed)
            {
                changed = false;
                foreach (string suffix in new[] { " (Instance)", "(Clone)", " (Clone)" })
                    if (result.EndsWith(suffix, StringComparison.Ordinal))
                    {
                        result = result.Substring(0, result.Length - suffix.Length);
                        changed = true;
                    }
            }
            return result;
        }

        // the shader a material on one of ours would have without us
        private Shader OriginalFor(Material material)
        {
            if (_originalByName.TryGetValue(BaseName(material.name), out Shader original) && original != null)
                return original;
            // Vanilla Plus has the same properties: its shader of the same name, if the game has it
            string vanillaPlus = "xukmi/" + material.shader.name.Substring(Prefix.Length);
            if (_vanillaPlus.TryGetValue(vanillaPlus, out Shader cached) && cached != null)
                return cached;
            foreach (Shader shader in Resources.FindObjectsOfTypeAll<Shader>())
                if (shader != null && shader.name == vanillaPlus)
                {
                    _vanillaPlus[vanillaPlus] = shader;
                    return shader;
                }
            return null;
        }

        private bool Adopt(Material material, bool face)
        {
            Shader original = OriginalFor(material);
            if (original == null)
                return false;
            var swap = new Swap { Original = original, Unified = material.shader, Queue = material.renderQueue, Face = face, Route = "copy taken in" };
            if (material.shader.name.IndexOf("Alpha", StringComparison.Ordinal) >= 0)
                MaterialHooks.SetSeeThrough(material, SeeThrough(material)); // 0.10.59
            material.SetFloat(ClassId, MaterialHooks.CharacterClass(material, material.shader.name.Substring(Prefix.Length), face, face, false,
                original.name, false, false, 0f, 0f));
            MaterialHooks.ApplyOwnSurface(material, Mathf.RoundToInt(material.GetFloat(ClassId)));
            if (face)
                PrepareFace(material, swap);
            _swaps[material] = swap;
            return true;
        }

        // 2026-11-13: [Unified shading] UTS layers over the face lit as the face changed while playing (or by the render bot's
        // sweep): on, the layers declined before are asked again; off, the ones taken go back to the card's shader
        private bool _utsFaceLayersWas;
        private bool _faceMeshLayersWas; // 2026-11-14
        private string _skipShadersWas = "";

        // 2026-11-13 (the colour lost on 庄方宜's and 安洁莉娜's hair: which of their hair's layers): a shader whose name holds one of
        // the debug list's parts is not taken over; changed while playing, the ones taken go back
        private bool SkippedByDebug(string shaderName)
        {
            if (string.IsNullOrEmpty(Values.SkipShaders) || shaderName == null)
                return false;
            foreach (string part in Values.SkipShaders.Split(';'))
            {
                string p = part.Trim();
                if (p.Length > 0 && shaderName.IndexOf(p, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        private void ApplyUtsFaceLayersChange()
        {
            string skip = Values.SkipShaders ?? "";
            if (Values.UtsFaceLayers == _utsFaceLayersWas && skip == _skipShadersWas && Values.FaceMeshLayers == _faceMeshLayersWas)
                return;
            bool layersOff = _utsFaceLayersWas && !Values.UtsFaceLayers;
            bool meshLayersOff = _faceMeshLayersWas && !Values.FaceMeshLayers; // 2026-11-14
            _utsFaceLayersWas = Values.UtsFaceLayers;
            _faceMeshLayersWas = Values.FaceMeshLayers;
            _skipShadersWas = skip;
            _declined.Clear();
            _faceMeshLayerDeclined.Clear(); // 2026-11-13: [Debug] skipped shaders change the face layer's decision too
            var back = new List<Material>();
            foreach (KeyValuePair<Material, Swap> e in _swaps)
                if (e.Key != null && e.Key.shader == e.Value.Unified && e.Value.Original != null &&
                    ((layersOff && e.Value.Route == "a KKUTS layer over the face") ||
                     (meshLayersOff && e.Value.Route != null && e.Value.Route.StartsWith(FaceMeshRoute, StringComparison.Ordinal)) ||
                     SkippedByDebug(e.Value.Original.name)))
                    back.Add(e.Key);
            foreach (Material m in back)
            {
                Restore(m, _swaps[m]);
                _swaps.Remove(m);
            }
            if (back.Count > 0)
                _log.LogInfo("Unified shading: " + back.Count + " materials back on the card's shader (KKUTS layers over the face or layers on the face mesh switched off, or " +
                             "[Debug] Takeover skips shaders: '" + skip + "')");
        }

        private bool RestoreStray(Material material)
        {
            Shader original = OriginalFor(material);
            if (original == null)
                return false;
            int queue = material.renderQueue;
            material.shader = original;
            material.renderQueue = queue;
            return true;
        }

        // why a face looks the way it does: Koikatsu's face mask (_NormalMask: G bends the normals towards the camera, B
        // keeps cast shadows off) and the game's own global strengths for both (0 in KKS)
        private void LogFace(ChaControl character, Material material)
        {
            string name = character.fileParam != null ? character.fileParam.fullname : character.name;
            if (!_faceLogged.Add(name + "/" + material.GetInstanceID()))
                return;
            Swap swap = _swaps.TryGetValue(material, out Swap s) ? s : null;
            Texture mask = material.HasProperty(NormalMaskId) ? material.GetTexture(NormalMaskId) : null;
            _log.LogInfo("Unified shading face of " + name + ": was " + (swap != null && swap.Original != null ? swap.Original.name : "?") +
                ", _NormalMask " + (mask != null ? mask.name + " " + mask.width + "x" + mask.height : "none") +
                (swap != null && swap.FaceMaskReplaced ? " (Koikatsu's default face mask put in)" : "") +
                ", game's _FaceNormalG " + Shader.GetGlobalFloat("_FaceNormalG").ToString("0.##") + ", _FaceShadowG " +
                Shader.GetGlobalFloat("_FaceShadowG").ToString("0.##"));
        }

        // ---- 0.5.2: faces take light by the head's direction
        //
        // The face's normals are bent (flattened) towards a direction, the anime habit. 0.5.0 / 0.5.1 bent them towards the
        // camera, so the face's terminator moved whenever the camera moved while the body's stayed put. Now they bend
        // towards where the head faces: the face's shading changes with the light and the head, never with the view.
        // The head's forward comes from the face mesh itself: its bind pose against a bone that moves with the head gives
        // the mesh's axes in that bone's space, and the axis that best lines up with the character's own forward over the
        // first scans is the face's front (the head may be turned while it is measured; it is not turned for long).
        private sealed class Head
        {
            internal Renderer Face;
            internal Mesh Mesh;
            internal Transform Bone;
            internal readonly Vector3[] Axes = new Vector3[6];
            internal readonly float[] Votes = new float[6];
            internal int Scans;
            internal int Chosen = -1;
            // 2026-11-11 (the generality audit, C6): the face's front from the face mesh itself (its normals' mean in the bind pose,
            // in the face bone's own space): the same whatever the pose. The vote below (the bone axis most in line with the body's
            // forward over the first scans) chose a wrong axis for a character loaded bowed, sitting or lying - the face's normals
            // were bent away from its front, and in the studio faces came out black or ghost-grey
            internal Vector3 Front;
            internal bool FrontKnown;
            // 2026-11-11: the head's centre in the face bone's space (the face mesh's bounds, set back by half its width along the
            // front): the faces' normals are flattened towards the head as a ball (KKSU_PhysicalNormal), not towards one direction
            internal Vector3 Centre;
            internal bool CentreKnown;
        }

        private const int HeadVotes = 8;
        private static readonly string[] AxisNames = { "+Z", "-Z", "+X", "-X", "+Y", "-Y" };
        private static readonly Vector3[] MeshAxes = { Vector3.forward, Vector3.back, Vector3.right, Vector3.left, Vector3.up, Vector3.down };
        private static readonly int HeadForwardId = Shader.PropertyToID("_KKSU_HeadForward");
        private static readonly int HeadCentreId = Shader.PropertyToID("_KKSU_HeadCenter");
        private readonly Dictionary<ChaControl, Head> _heads = new Dictionary<ChaControl, Head>();
        private readonly List<ChaControl> _deadHeads = new List<ChaControl>();
        private readonly List<Material> _headMaterials = new List<Material>();

        private static int SubmeshCount(Renderer renderer)
        {
            Mesh mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : null;
            if (mesh == null)
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                mesh = filter != null ? filter.sharedMesh : null;
            }
            return mesh != null ? mesh.subMeshCount : int.MaxValue;
        }

        private void TrackHead(ChaControl character, Renderer renderer)
        {
            var face = renderer as SkinnedMeshRenderer;
            if (face == null || face.sharedMesh == null)
                return;
            if (!_heads.TryGetValue(character, out Head head) || head.Face != renderer || head.Mesh != face.sharedMesh || head.Bone == null)
            {
                head = NewHead(character, face);
                if (head == null)
                {
                    _heads.Remove(character);
                    return;
                }
                _heads[character] = head;
            }
            if (head.FrontKnown && head.Scans == 0)
            {
                head.Scans = HeadVotes;
                _log.LogInfo("Unified shading: head of " + (character.fileParam != null ? character.fileParam.fullname : character.name) + " follows " +
                             head.Bone.name + ", face front from the face mesh's own normals (bind pose)");
            }
            if (head.Scans >= HeadVotes)
                return;
            Vector3 forward = character.transform.forward;
            int best = 0;
            for (int i = 0; i < 6; i++)
            {
                head.Votes[i] += Vector3.Dot(head.Bone.TransformDirection(head.Axes[i]).normalized, forward);
                if (head.Votes[i] > head.Votes[best])
                    best = i;
            }
            head.Chosen = best;
            if (++head.Scans == HeadVotes)
                _log.LogInfo("Unified shading: head of " + (character.fileParam != null ? character.fileParam.fullname : character.name) + " follows " +
                    head.Bone.name + ", face front = mesh " + AxisNames[best] + " (" + (head.Votes[best] / HeadVotes).ToString("0.00") + " in line with the body)");
        }

        private static Head NewHead(ChaControl character, SkinnedMeshRenderer face)
        {
            Transform[] bones = face.bones;
            Matrix4x4[] bindposes = face.sharedMesh.bindposes;
            Transform headBone = character.objHeadBone != null ? character.objHeadBone.transform : null;
            // the face bone nearest the root that still moves with the head (cf_J_FaceRoot and the like: not an expression bone)
            int best = -1;
            for (int pass = 0; pass < 2 && best < 0; pass++)
            {
                int bestDepth = int.MaxValue;
                for (int i = 0; i < bones.Length && i < bindposes.Length; i++)
                {
                    Transform bone = bones[i];
                    if (bone == null || (pass == 0 && (headBone == null || (bone != headBone && !bone.IsChildOf(headBone)))))
                        continue;
                    int depth = 0;
                    for (Transform t = bone; t != null; t = t.parent)
                        depth++;
                    if (depth < bestDepth)
                    {
                        bestDepth = depth;
                        best = i;
                    }
                }
            }
            if (best < 0)
                return null;
            var head = new Head { Face = face, Mesh = face.sharedMesh, Bone = bones[best] };
            for (int i = 0; i < 6; i++)
                head.Axes[i] = bindposes[best].MultiplyVector(MeshAxes[i]).normalized;
            try
            {
                Mesh mesh = face.sharedMesh;
                if (head.Axes[0].sqrMagnitude > 0f)
                {
                    Bounds b = mesh.bounds; // known without reading the mesh
                    head.Centre = b.center; // mesh space for now; set back below once the front is known
                }
                if (mesh.isReadable)
                {
                    Vector3[] normals = mesh.normals;
                    Vector3 sum = Vector3.zero;
                    for (int i = 0; i < normals.Length; i++)
                        sum += normals[i];
                    if (normals.Length > 0 && sum.sqrMagnitude > 1e-6f * normals.Length * normals.Length)
                    {
                        head.Front = bindposes[best].MultiplyVector(sum.normalized).normalized;
                        head.FrontKnown = head.Front.sqrMagnitude > 0.5f;
                        // the head as a ball: its radius half the face mesh's width across the front, its centre that far
                        // behind the face mesh's middle
                        Bounds b = mesh.bounds;
                        Vector3 frontMesh = sum.normalized;
                        Vector3 perp = new Vector3(b.size.x * (1f - Mathf.Abs(frontMesh.x)), b.size.y * (1f - Mathf.Abs(frontMesh.y)),
                                                   b.size.z * (1f - Mathf.Abs(frontMesh.z)));
                        float radius = 0.5f * Mathf.Max(perp.x, Mathf.Max(perp.y, perp.z)); // in the mesh's own units
                        Vector3 centreMesh = b.center - frontMesh * radius * 0.5f;
                        head.Centre = bindposes[best].MultiplyPoint(centreMesh);
                        head.CentreKnown = true;
                    }
                }
            }
            catch (Exception)
            {
                head.FrontKnown = false;
            }
            return head;
        }

        // every frame, after the animation: the head's forward on the face's materials (_KKSU_HeadForward, w = 1 when set)
        // 0.6.2: the eye renderers of a character whose irises are on our EyePlus (they need the head's direction)
        private readonly Dictionary<ChaControl, HashSet<Renderer>> _eyes = new Dictionary<ChaControl, HashSet<Renderer>>();

        private void TrackEye(ChaControl character, Renderer renderer)
        {
            if (!_eyes.TryGetValue(character, out HashSet<Renderer> set))
                _eyes[character] = set = new HashSet<Renderer>();
            set.Add(renderer);
        }

        internal void UpdateHeads()
        {
            if (!On || _heads.Count == 0)
                return;
            _deadHeads.Clear();
            foreach (KeyValuePair<ChaControl, Head> entry in _heads)
            {
                Head head = entry.Value;
                if (entry.Key == null || head.Bone == null || head.Face == null)
                {
                    _deadHeads.Add(entry.Key);
                    continue;
                }
                if (head.Chosen < 0 && !head.FrontKnown)
                    continue;
                Vector3 forward = head.Bone.TransformDirection(head.FrontKnown ? head.Front : head.Axes[head.Chosen]).normalized;
                var value = new Vector4(forward.x, forward.y, forward.z, 1f);
                Vector3 centre = head.CentreKnown ? head.Bone.TransformPoint(head.Centre) : Vector3.zero;
                var centreValue = new Vector4(centre.x, centre.y, centre.z, head.CentreKnown ? 1f : 0f);
                head.Face.GetSharedMaterials(_headMaterials);
                foreach (Material material in _headMaterials)
                    if (material != null && _swaps.ContainsKey(material))
                    {
                        material.SetVector(HeadForwardId, value);
                        material.SetVector(HeadCentreId, centreValue);
                    }
                if (_eyes.TryGetValue(entry.Key, out HashSet<Renderer> eyes))
                    foreach (Renderer eye in eyes)
                    {
                        if (eye == null)
                            continue;
                        eye.GetSharedMaterials(_headMaterials);
                        foreach (Material material in _headMaterials)
                            if (material != null && _swaps.ContainsKey(material))
                                material.SetVector(HeadForwardId, value);
                    }
            }
            foreach (ChaControl dead in _deadHeads)
            {
                _heads.Remove(dead);
                _eyes.Remove(dead);
            }
        }

        // Material Editor sets shaders by name from its own list: put ours there (main game only; we never run in the maker)
        private void RegisterWithMaterialEditor()
        {
            try
            {
                Type pluginBase = null;
                foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
                {
                    pluginBase = assembly.GetType("MaterialEditorAPI.MaterialEditorPluginBase", false);
                    if (pluginBase != null)
                        break;
                }
                if (pluginBase == null)
                {
                    _log.LogInfo("Unified shading: Material Editor not found, nothing to register");
                    return;
                }
                var loaded = pluginBase.GetField("LoadedShaders", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;
                Type shaderData = pluginBase.GetNestedType("ShaderData", BindingFlags.Public);
                if (loaded == null || shaderData == null)
                {
                    _log.LogWarning("Unified shading: Material Editor's shader list not found (another version?): its edits may fail on our shaders");
                    return;
                }
                // also after a reload: the entries then point at the new shaders
                foreach (KeyValuePair<string, Shader> entry in _shaders)
                    loaded[Prefix + entry.Key] = Activator.CreateInstance(shaderData, entry.Value, Prefix + entry.Key, "", "false");
                int listed = RegisterPropertiesWithMaterialEditor(pluginBase);
                _log.LogInfo("Unified shading: " + _shaders.Count + " shaders registered with Material Editor" +
                             (listed >= 0 ? ", " + listed + " properties listed for its editor (the _KKSRT_* parameters among them)" : ""));
            }
            catch (Exception e)
            {
                _log.LogWarning("Unified shading: registering with Material Editor failed: " + e.Message);
            }
        }

        // 2026-11-10 (release prep, docs/materials/着色器自定义.md §5): Material Editor's editor lists only the properties its XML or a
        // zipmod's manifest declares for a shader. Every colour, float and texture each of ours has goes into its list
        // (XMLShaderProperties, keys without the leading "_"), read from the shader itself (Shader.GetPropertyCount, Unity 2019.3+):
        // the card's own colours and textures, and the _KKSRT_* material parameters (a value below -0.5: not set, the rules decide).
        // Vectors have no row there. Returns how many properties were listed, -1 when its list is not where it was (another version)
        private int RegisterPropertiesWithMaterialEditor(Type pluginBase)
        {
            var xml = pluginBase.GetField("XMLShaderProperties", BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as IDictionary;
            Type data = pluginBase.GetNestedType("ShaderPropertyData", BindingFlags.Public | BindingFlags.NonPublic);
            Type kinds = pluginBase.Assembly.GetType("MaterialEditorAPI.MaterialAPI+ShaderPropertyType", false);
            if (xml == null || data == null || kinds == null)
                return -1;
            Type inner = typeof(Dictionary<,>).MakeGenericType(typeof(string), data);
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            int listed = 0;
            foreach (KeyValuePair<string, Shader> entry in _shaders)
            {
                Shader shader = entry.Value;
                var properties = (IDictionary)Activator.CreateInstance(inner);
                for (int i = 0; i < shader.GetPropertyCount(); i++)
                {
                    if ((shader.GetPropertyFlags(i) & UnityEngine.Rendering.ShaderPropertyFlags.HideInInspector) != 0)
                        continue;
                    string kind, def = null, min = null, max = null;
                    switch (shader.GetPropertyType(i))
                    {
                        case UnityEngine.Rendering.ShaderPropertyType.Color:
                            Vector4 c = shader.GetPropertyDefaultVectorValue(i);
                            kind = "Color";
                            def = c.x.ToString(inv) + "," + c.y.ToString(inv) + "," + c.z.ToString(inv) + "," + c.w.ToString(inv);
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Float:
                            kind = "Float";
                            def = shader.GetPropertyDefaultFloatValue(i).ToString(inv);
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Range:
                            kind = "Float";
                            def = shader.GetPropertyDefaultFloatValue(i).ToString(inv);
                            Vector2 limits = shader.GetPropertyRangeLimits(i);
                            min = limits.x.ToString(inv);
                            max = limits.y.ToString(inv);
                            break;
                        case UnityEngine.Rendering.ShaderPropertyType.Texture:
                            kind = "Texture";
                            break;
                        default:
                            continue;
                    }
                    string name = shader.GetPropertyName(i);
                    string key = name.StartsWith("_", StringComparison.Ordinal) ? name.Substring(1) : name;
                    properties[key] = Activator.CreateInstance(data, key, Enum.Parse(kinds, kind), def, null, min, max);
                    listed++;
                }
                xml[Prefix + entry.Key] = properties;
            }
            return listed;
        }

        // materials gone, or given another shader by someone else since: not ours to restore any more
        // 2026-11-11 (one general mechanism for detecting, taking over and excluding): a material of ours that someone else gave a shader of their own
        // (a shader swapper, a material editor's reload) is taken back while TakeBack is on - logged once per shader that took it -
        // or else left to them, and logged
        internal bool TakeBack = true;
        private readonly HashSet<string> _takenFrom = new HashSet<string>();

        // ---- 2026-11-13 (VRAM line): letting go of what no character uses any more
        //
        // Every material these sets hold came from a character's renderer: the scan takes it over there (SwitchToUnified,
        // SwitchOverlay, SwitchEye), takes in a copy found there (Adopt), or hides a gloss layer found there (Hide). So "on no
        // character's renderer" is the test, and the scan already walks every active character's renderers each pass: the set
        // of materials it saw (_seenThisPass) costs no walk of its own. A held material missing from it for PruneAfter seconds
        // is checked once more against what the pass cannot see - every character in the scene this pass did not scan, active
        // or not, and the holders that are not renderers (the skybox, terrains, projectors) - and if still unused, put back
        // exactly as it was (Restore, as unified off does; a hidden layer's passes on again) and forgotten. If it is ever on a
        // character again, the scan takes it over again as new: nothing it would need is lost. At most PrunePerFrame a frame
        // and no longer than PruneFrameMs, one log line for the whole round with its worst frame.
        //
        // Every character this pass did not scan, not just the inactive ones: the pass takes its characters
        // from CharacterSource, RtBridgePlugin's list, and that list is refreshed only while the native bridge runs. While the
        // bridge is down - restarted on each map change, or backing off after a device loss for minutes - the list is stale, and
        // a character shown again meanwhile is active, on screen, and in no pass.
        //
        // Not checked, on purpose: renderers that belong to no character. Nothing here takes over a material found there; if
        // one of ours moved onto such a renderer, putting its own shader back is the state it would have had anyway. The
        // bridge's own materials are never in these sets (they are made, not found on a character).

        // ---- 2026-11-18 (after the standalone line's reload leak scan: per load of the same scene this object's
        // tables kept ~115 more character materials, with the characters' textures - the 60 s rule never came due: the title
        // has no character and the next load came sooner). A held material's owners are the character renderers the pass saw
        // it on; once none of them lives and still uses it (Unity's == null, or its shared materials no longer hold it: an
        // outfit change may keep the renderer), it is due at once, by owner - not by scene change, not by time. The time rule
        // stays for what has no owner noted.
        private readonly Dictionary<int, List<Renderer>> _owners = new Dictionary<int, List<Renderer>>();
        private readonly List<Material> _ownerCheck = new List<Material>();
        private readonly List<int> _ownersGone = new List<int>();
        private readonly HashSet<int> _ownerLogged = new HashSet<int>();
        private static readonly bool VerboseLetGo = Environment.GetEnvironmentVariable("KKSR_VERIFY") == "1";

        private void NoteOwner(Material m, Renderer r)
        {
            if (!_swaps.ContainsKey(m) && !_hidden.Contains(m))
                return; // nothing of ours on it (yet: the next pass notes it once taken over)
            int id = m.GetInstanceID();
            if (!_owners.TryGetValue(id, out List<Renderer> owners))
                _owners[id] = owners = new List<Renderer>(1);
            if (!owners.Contains(r))
                owners.Add(r);
        }

        private bool Ownerless(Material m)
        {
            if (!_owners.TryGetValue(m.GetInstanceID(), out List<Renderer> owners))
                return false; // none noted: the time rule decides
            owners.RemoveAll(r =>
            {
                if (r == null)
                    return true;
                r.GetSharedMaterials(_ownerCheck);
                return !_ownerCheck.Contains(m);
            });
            return owners.Count == 0;
        }

        private void PlanPrune()
        {
            float now = Time.unscaledTime;
            Dictionary<int, float> next = _unseenNext;
            next.Clear();
            List<Material> due = null;
            int byOwner = 0;
            foreach (Material m in PruneCandidates())
            {
                int id = m.GetInstanceID();
                if (_seenThisPass.Contains(id) || next.ContainsKey(id))
                    continue;
                float since = _unseenSince.TryGetValue(id, out float s) ? s : now;
                next[id] = since;
                bool timed = now - since >= PruneAfter;
                if (timed || Ownerless(m))
                {
                    (due ?? (due = new List<Material>())).Add(m);
                    if (!timed && _ownerLogged.Add(id))
                    {
                        byOwner++;
                        // 2026-11-18: each one only in a check run (~256 lines a load in the user's log otherwise)
                        if (VerboseLetGo)
                            _log.LogInfo("Unified shading: let go by owner: '" + m.name + "' (" + (m.shader != null ? m.shader.name : "-") + ") at " +
                                         Time.unscaledTime.ToString("0.00") + " s, frame " + Time.frameCount);
                    }
                }
            }
            if (byOwner > 0)
                _log.LogInfo("Unified shading: " + byOwner + " materials let go by owner this pass (their renderers gone or no longer using them)");
            // owners noted for materials no longer held here (put back, or destroyed): forgotten
            _ownersGone.Clear();
            foreach (KeyValuePair<int, List<Renderer>> kv in _owners)
                if (!next.ContainsKey(kv.Key) && !_seenThisPass.Contains(kv.Key))
                    _ownersGone.Add(kv.Key);
            foreach (int id in _ownersGone)
                _owners.Remove(id);
            _unseenNext = _unseenSince; // swapped, not reallocated: a material seen again, or gone, drops out
            _unseenSince = next;
            if (due == null || _pruneQueue.Count > 0 || !LetGo)
                return; // one round at a time; or switched off (the clocks keep running: switched on, it acts at once)
            var watch = System.Diagnostics.Stopwatch.StartNew();
            HashSet<int> elsewhere = HeldElsewhere();
            _pruneConfirmMs = watch.Elapsed.TotalMilliseconds;
            foreach (Material m in due)
            {
                if (elsewhere.Contains(m.GetInstanceID()))
                    _unseenSince.Remove(m.GetInstanceID()); // held after all: its clock starts again
                else
                    _pruneQueue.Add(m);
            }
        }

        // the materials held by reference here: taken over, taken in, hidden
        private IEnumerable<Material> PruneCandidates()
        {
            foreach (Material m in _swaps.Keys)
                if (m != null)
                    yield return m;
            foreach (Material m in _hidden)
                if (m != null)
                    yield return m;
        }

        // what the pass cannot see: the renderers of every character in the scene it did not scan (switched off, or missing from
        // a stale CharacterSource), and the holders of a material that are not renderers, by Unity's own types
        private HashSet<int> HeldElsewhere()
        {
            var held = new HashSet<int>();
            foreach (ChaControl character in Resources.FindObjectsOfTypeAll<ChaControl>())
            {
                // one the pass scanned is in _seenThisPass already; an asset (no scene) is no character in play
                if (character == null || !character.gameObject.scene.IsValid() || _scannedThisPass.Contains(character.GetInstanceID()))
                    continue;
                foreach (Renderer renderer in character.GetComponentsInChildren<Renderer>(true))
                {
                    if (renderer == null)
                        continue;
                    renderer.GetSharedMaterials(_seenScratch);
                    foreach (Material m in _seenScratch)
                        if (m != null)
                            held.Add(m.GetInstanceID());
                }
            }
            if (RenderSettings.skybox != null)
                held.Add(RenderSettings.skybox.GetInstanceID());
            foreach (Terrain terrain in UnityEngine.Object.FindObjectsOfType<Terrain>())
                if (terrain != null && terrain.materialTemplate != null)
                    held.Add(terrain.materialTemplate.GetInstanceID());
            foreach (Projector projector in UnityEngine.Object.FindObjectsOfType<Projector>())
                if (projector != null && projector.material != null)
                    held.Add(projector.material.GetInstanceID());
            return held;
        }

        private void PruneSome()
        {
            if (_pruneQueue.Count == 0)
                return;
            if (!On || !LetGo)
            {
                // unified shading switched off meanwhile: that restores every one of them itself; or letting go switched off
                _pruneQueue.Clear();
                _pruneCounted.Clear();
                _prunedThisRound = 0;
                _prunedBytes = 0;
                _pruneWorstFrameMs = 0;
                return;
            }
            var frame = System.Diagnostics.Stopwatch.StartNew();
            for (int n = 0; n < PrunePerFrame && _pruneQueue.Count > 0 && (n == 0 || frame.Elapsed.TotalMilliseconds < PruneFrameMs); n++)
            {
                int last = _pruneQueue.Count - 1;
                Material m = _pruneQueue[last];
                _pruneQueue.RemoveAt(last);
                if (m == null)
                    continue;
                int id = m.GetInstanceID();
                if (!_unseenSince.ContainsKey(id))
                    continue; // a pass has seen it on a character since it was queued
                bool swapped = _swaps.TryGetValue(m, out Swap swap), hidden = _hidden.Contains(m);
                if (!swapped && !hidden)
                    continue;
                _prunedBytes += ReachedBytes(m);
                if (swapped)
                {
                    if (swap.Original != null)
                        Restore(m, swap);
                    _swaps.Remove(m);
                    _tessByUs.Remove(m);
                }
                if (hidden)
                {
                    foreach (string pass in HiddenPasses)
                        m.SetShaderPassEnabled(pass, true);
                    _hidden.Remove(m);
                }
                _unseenSince.Remove(id);
                _prunedThisRound++;
            }
            _pruneWorstFrameMs = Math.Max(_pruneWorstFrameMs, frame.Elapsed.TotalMilliseconds);
            if (_pruneQueue.Count > 0 || _prunedThisRound == 0)
                return;
            Pruned += _prunedThisRound;
            _log.LogInfo("Unified shading: " + _prunedThisRound + " materials no character had used for " + PruneAfter.ToString("0") +
                         " s put back as they were and let go (render textures they reached: about " +
                         (_prunedBytes / 1048576.0).ToString("0") + " MB; worst frame of the round " + _pruneWorstFrameMs.ToString("0.00") +
                         " ms; characters the pass did not scan and other holders checked in " + _pruneConfirmMs.ToString("0.0") + " ms; " +
                         _swaps.Count + " taken over now, " + Pruned + " let go this session)");
            _prunedThisRound = 0;
            _prunedBytes = 0;
            _pruneWorstFrameMs = 0;
            _pruneCounted.Clear();
        }

        // the render textures a material's properties point to, each counted once a round: an estimate of what letting it go
        // can free (it frees them only if nothing else holds them too)
        private long ReachedBytes(Material material)
        {
            long bytes = 0;
            material.GetTexturePropertyNameIDs(_texturePropertyIds);
            foreach (int id in _texturePropertyIds)
                if (material.GetTexture(id) is RenderTexture rt && rt != null && _pruneCounted.Add(rt.GetInstanceID()))
                    bytes += MemoryLedger.Bytes(rt);
            return bytes;
        }

        private readonly List<int> _texturePropertyIds = new List<int>();

        private void ForgetChanged()
        {
            _forget.Clear();
            int takenBack = 0;
            foreach (KeyValuePair<Material, Swap> entry in _swaps)
            {
                Material material = entry.Key;
                if (material == null)
                {
                    _forget.Add(material);
                    continue;
                }
                Shader now = material.shader;
                if (now == entry.Value.Unified)
                {
                    // 2026-12-12: our own values once taken over, for when something else changes the shader (it drops them)
                    if (entry.Value.Own == null)
                        entry.Value.Own = new OwnValues(material);
                    continue;
                }
                bool foreign = now != null && !now.name.StartsWith(Prefix, StringComparison.Ordinal);
                if (foreign && TakeBack && entry.Value.Unified != null)
                {
                    material.shader = entry.Value.Unified;
                    entry.Value.Own?.Apply(material); // 2026-12-12 (ChangeShader): without them a body taken back was no skin any more
                    takenBack++;
                    if (_takenFrom.Add("back|" + now.name))
                        _log.LogInfo("Unified shading: '" + material.name + "' had been given " + now.name + " by something else: taken back " +
                                     "([Unified shading] Take back materials; more from this shader not logged)");
                    continue;
                }
                if (foreign && _takenFrom.Add("left|" + now.name))
                    _log.LogInfo("Unified shading: '" + material.name + "' was given " + now.name + " by something else: left to it");
                _forget.Add(material);
            }
            foreach (Material material in _forget)
            {
                _swaps.Remove(material);
                ForgetBaked(material); // 2026-12-15
            }
            if (takenBack > 0)
                TakenBack += takenBack;
        }

        internal int TakenBack { get; private set; }

        private void RestoreAll()
        {
            Leftovers.RestoreAll(); // 2026-11-11: the scaled tints of what was left on its own shader
            int restored = 0;
            foreach (KeyValuePair<Material, Swap> entry in _swaps)
            {
                Material material = entry.Key;
                if (material == null || material.shader != entry.Value.Unified)
                    continue;
                Restore(material, entry.Value);
                restored++;
            }
            _swaps.Clear();
            _declined.Clear(); // 2026-11-12: tried again when unified shading comes back
            _faceMeshLayerDeclined.Clear();
            ShowHidden();
            if (restored > 0)
                _log.LogInfo("Unified shading off: restored " + restored + " materials");
        }
    }
}
