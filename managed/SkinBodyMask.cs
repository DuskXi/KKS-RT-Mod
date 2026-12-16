// KKS RT Bridge, stage 2 (the skin line): the skin's regions in the characters' texture coordinates (docs/skin/设计提案.md).
//
// 皮肤部位图：KKS 的身体网格（o_body_a）和脸部网格（cf_O_face）各一张，1024 x 1024，所有卡共用同一套贴图坐标，所以一张通用。
// 每个顶点按权重最大的骨骼归到规则包 profiles.skinRegions 的部位（KKS 自己最细的分类：每节手指、上臂三段、额头、鼻子、
// 脸颊、耳朵……）；手掌、脚底另由“手 / 脚骨骼 + 绑定姿势里朝下”判定（无毛、干燥）。每个像素四个量（RGBA8）：
//   R 表面的膜（-1..2 → 0..1：皮脂 -1 手掌脚底更哑 .. +1 T 区更锐的高光，2 黏膜上的黏液水膜），G 绒毛（0..2 倍 → 0..1），
//   B 毛孔网格每格有毛孔的概率，A 毛孔半径（格，x2）。
// 毛孔按真实毫米尺寸：每个三角形在绑定姿势下的实际面积 / 贴图面积 = 这里一个贴图单位是多少毫米（胸部贴图拉伸也不放大毛孔），
// 毛孔网格在贴图上固定（脸 400 格 / 单位、身体 2000 格 / 单位，着色器同值），只按部位和尺寸调每格的概率和半径，图案不错位。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using UnityEngine;

namespace KKSRTBridge
{
    internal sealed class SkinBodyMask
    {
        private const int Size = 1024; // 生成时的尺寸；KKSUSkin.cginc KKSU_RegionLoad 按贴图自己的尺寸读（静脉图低档 512）
        internal const float FaceCellsPerUv = 400f, BodyCellsPerUv = 2000f; // KKSUSkin.cginc KKSU_SkinPoreOffset 同值
        private static readonly int BodyMapId = Shader.PropertyToID("_KKSU_SkinRegionBody");
        private static readonly int FaceMapId = Shader.PropertyToID("_KKSU_SkinRegionFace");
        // the mucosa's finer map over its rectangle of the texture (BuildRegions; KKSUSkin.cginc KKSU_SkinArea)
        private static readonly int BodyDetailId = Shader.PropertyToID("_KKSU_SkinRegionBodyDetail");
        private static readonly int BodyDetailRectId = Shader.PropertyToID("_KKSU_SkinRegionBodyDetailRect");
        private static readonly int OilCellsId = Shader.PropertyToID("_KKSU_SkinOilCells"); // 2026-12-15: the applied oil's patches a texture unit (0: the shader's own)
        internal const float OilPatchMm = 25f; // the patches' size (their coarsest noise cell): a palm's stroke leaves streaks a few centimetres wide (estimate)
        private static readonly HashSet<string> _oilLogged = new HashSet<string>();
        private static readonly int LipScaleId = Shader.PropertyToID("_KKSU_LipScale"); // the face's mm a texture unit at the mouth (0: no lip lines)
        private static readonly int MouthRectId = Shader.PropertyToID("_KKSU_MouthRect");
        private static readonly int VulvaScaleId = Shader.PropertyToID("_KKSU_VulvaScale");
        // 2026-11-12 (docs/skin/私处与乳房.md 2.17): the vulva's centre bone in the world (xyz) and millimetres a world unit (w; 0: none),
        // each frame: the pigment of the skin around it by each pixel's own distance (KKSUSkin.cginc KKSU_VulvaPigment)
        private static readonly int VulvaCentreId = Shader.PropertyToID("_KKSU_VulvaCentre");
        private readonly Dictionary<int, KeyValuePair<string, Transform>> _vulvaBoneOf = new Dictionary<int, KeyValuePair<string, Transform>>();
        // 2026-11-12 (2.19): the skin's drawn colour (SkinColour.DrawnOf, linear; w 1 set), what the vulva's measured colours are
        // relative to (KKSUSkin.cginc KKSU_TissueFlush); per renderer, measured again when its main texture changes
        private static readonly int SkinDrawnId = Shader.PropertyToID("_KKSU_SkinDrawn");
        private readonly Dictionary<int, KeyValuePair<int, Vector4>> _skinDrawnOf = new Dictionary<int, KeyValuePair<int, Vector4>>();
        private const int DetailSize = 512;
        private static readonly int MapOnId = Shader.PropertyToID("_KKSU_SkinRegionOn");
        // 2026-11-12: millimetres a unit of the texture coordinates, over the texture (log2, KKSUSkin.cginc KKSU_SkinMmPerUv): what is
        // sized in millimetres on the skin and drawn in its texture coordinates (the sweat's beads) keeps its real size where the
        // texture is stretched and on any mesh (generality review K17)
        private static readonly int BodyScaleId = Shader.PropertyToID("_KKSU_SkinScaleBody");
        private static readonly int FaceScaleId = Shader.PropertyToID("_KKSU_SkinScaleFace");
        internal const int ScaleSize = 128;
        private static readonly Regex HandBone = new Regex(@"^cf_[js]_(hand|thumb|index|middle|ring|little)", RegexOptions.IgnoreCase);
        private static readonly Regex FootBone = new Regex(@"^cf_[js]_(foot|toes)", RegexOptions.IgnoreCase);

        private readonly ManualLogSource _log;
        private string _rulesKey = "";
        // 2026-12-14 (the photoreal style frozen): the regions' blood as the realistic styles had it before
        // 2026-12-13 (the rule packs' bloodRealistic); the maps are built again when it changes (SkinScattering sets it by style)
        internal static volatile bool BloodKept;
        private static double BloodOf(SkinRegionModel r) => r == null ? 1.0 : (BloodKept ? r.BloodRealistic ?? r.Blood : r.Blood) ?? 1.0;
        private static readonly int BodyColoursId = Shader.PropertyToID("_KKSU_SkinRegionColorsBody");
        private static readonly int FaceColoursId = Shader.PropertyToID("_KKSU_SkinRegionColorsFace");
        private static readonly int VeinsId = Shader.PropertyToID("_KKSU_SkinVeinsBody");
        private static readonly int FaceVeinsId = Shader.PropertyToID("_KKSU_SkinVeinsFace");
        private static readonly int VeinParamsId = Shader.PropertyToID("_KKSU_SkinVein");
        // the character's sweat (ChaFileStatus.skinTuyaRate, raised by an H scene) on the body and the face: the game puts it in
        // the body material's gloss only (ChangeSettingSkinGlossPower), the face would stay dry (KKSU_SkinSmoothness)
        private static readonly int SweatId = Shader.PropertyToID("_KKSU_SkinSweat");
        // 2026-11-12: the skin colour's change for a character's other skin (OtherSkin): the body's, per character
        private readonly Dictionary<int, Vector4> _bodyGain = new Dictionary<int, Vector4>();
        private readonly Dictionary<int, KeyValuePair<float, Renderer[]>> _otherSkin = new Dictionary<int, KeyValuePair<float, Renderer[]>>();
        private readonly HashSet<string> _otherSkinLogged = new HashSet<string>();
        private MaterialPropertyBlock _otherBlock;
        // the nipple type's relief depths (NippleContrast): x the areola's for full ink, y the nipple's (metres)
        private static readonly int NippleDepthId = Shader.PropertyToID("_KKSU_NippleDepth");
        private static readonly int NippleHeightId = Shader.PropertyToID("_KKSU_NippleHeight");
        // SkinEffects' liquids (SkinEffectsLiquids): r clear, g milky over this part's main texture; x 1 when there is any, y z its size, w its mip levels
        private static readonly int DropsId = Shader.PropertyToID("_KKSU_SweatDrops");
        private static readonly int DropsOnId = Shader.PropertyToID("_KKSU_SweatDropsOn");
        private readonly SkinLiquidCombiner _liquids = new SkinLiquidCombiner(); // SkinEffects' liquids per renderer
        private readonly HashSet<int> _liquidsLogged = new HashSet<int>(); // renderers whose liquids were logged as on
        private MaterialPropertyBlock _block;

        // 每种网格（身体、脸；按网格名和顶点数区分）各自一套图：部位图、部位颜色图（调试视图 7）、每个角色自己的静脉图
        // （按角色卡：同一张卡每次一样）。图在这种网格的贴图坐标里，所以按渲染器（MaterialPropertyBlock）挂到用这种网格的
        // 角色身上。之前只用第一个女性角色的网格生成、别的网格一律关掉：网格不同的角色（换了身体网格的卡、男性）部位、
        // 毛孔、静脉全没有（2026-11-02：庄方宜的身体网格和忍冬的不同，静脉强度拉满也看不到，调试视图整个人一个颜色）
        private sealed class MeshMaps
        {
            public string Part, Name;
            public Texture2D Regions, Colours; // null: this mesh gives no map (not readable, no bone weights...)
            public Texture2D Scale; // millimetres a texture unit (log2), ScaleSize square (null: none)
            public Texture2D Detail; // the mucosa's finer map (null: none), over DetailRect (uv: x y its corner, z w its size)
            public Vector4 DetailRect;
            public float MouthMmPerUv; // the face's millimetres a texture unit round the mouth (the lip lines' scale; 0: not known)
            public float SkinMmPerUv; // 2026-12-15: the mesh's millimetres a texture unit (median over its triangles; 0: not known)
            public Vector4 MouthRect; // the face's mouth rectangle in its texture (centre u v, half sizes; z 0: not found)
            public float VulvaMmPerUv; // 2026-11-12: the body's millimetres a texture unit over the vulva's mucosa and cleft skin (0: none)
            public string VulvaBone; // 2026-11-12: the bone the vulva's place is centred on (null: none)
            public float UnitsToMm; // the mesh's millimetres a unit
            // (seed, the vein groups' strengths, the character's renderer: its shape) -> the work off the main thread (the lines to log)
            public Func<int, float[], SkinnedMeshRenderer, Func<List<string>, VeinBuild>> BuildVeins;
            public readonly Dictionary<int, Texture2D> Veins = new Dictionary<int, Texture2D>();
            public readonly Dictionary<int, int> VeinsVersion = new Dictionary<int, int>(); // the group strengths a map was built with
            public readonly Dictionary<int, int> VeinsShape = new Dictionary<int, int>(); // the character's shape it was built for
            public readonly HashSet<int> VeinsFailed = new HashSet<int>();
            public readonly Dictionary<int, float> VeinsSeen = new Dictionary<int, float>(); // when each seed's map was last on a character

            public void Destroy()
            {
                foreach (Texture2D texture in Veins.Values.Concat(new[] { Regions, Colours, Detail, Scale }))
                    if (texture != null) UnityEngine.Object.Destroy(texture);
                Veins.Clear();
                VeinsVersion.Clear();
                VeinsShape.Clear();
                VeinsFailed.Clear();
                VeinsSeen.Clear();
                Regions = Colours = Detail = Scale = null;
                DetailRect = Vector4.zero;
                BuildVeins = null;
            }
        }
        private readonly Dictionary<string, MeshMaps> _maps = new Dictionary<string, MeshMaps>(StringComparer.Ordinal);

        // 各部位静脉的强度（面板：手、手臂、躯干和乳房、腿脚、颈和脸；规则包 skinRegions 的 veinGroup）：烘进静脉图，
        // 改了以后停稳半秒再重建（每帧一张，旧图留到新图建好）
        internal static readonly string[] VeinGroups = { "hand", "arm", "torso", "leg", "face" };
        private float[] _groupStrengths = { 1f, 1f, 1f, 1f, 1f };
        private float[] _groupPending;
        private float _groupPendingSince;
        private int _groupVersion;

        // one region's properties (defaults for skin no region names)
        private struct Props
        {
            public float Sebum, Vellus, Follicles, PoreSize, Veins; // Follicles: the drawn (visible) pores a cm^2 (the rule's pores, else its follicles)
            public float StretchThin; // the veins' depth x stretch^-StretchThin (skinRegions' stretchThinning)
            public float Mucus; // 1 mucosa (skinRegions' mucosa): a film of mucus instead of the skin's oil
            public float MucosaShare; // 0..1 mucosa by the mesh's shape (profiles.skinMucosa, MucosaByShape)
            public float CleftShare; // 0..1 the vulva's cleft skin (2026-11-12, docs/skin/私处与乳房.md 2.6; MucosaByShape)
            public float VulvaShare; // 0..1 the vulva's skin around it (2026-11-12, 2.12; MucosaByShape): its pigment
            // 2026-11-12: log2 of the dermis's blood against the body's skin (skinRegions' blood; 0: as skin.default's): the cheeks',
            // the nose's, the ears' flush (the scale map's G, KKSUSkin.cginc KKSU_SkinBloodColour). A log, so 0 is "as skin"
            public float BloodLog;
            public bool Glabrous;
            public static Props Default => new Props { Sebum = 0f, Vellus = 1f, Follicles = 20f, PoreSize = 0.08f, Veins = 0.3f };
            public static Props Bare => new Props { Sebum = -1f, Vellus = 0f, Follicles = 0f, PoreSize = 0f, Veins = 0.3f, Glabrous = true };
        }

        internal SkinBodyMask(ManualLogSource log)
        {
            _log = log;
            All.Add(this);
        }

        // 2026-11-18 (read-only, BotStats): the region and vein maps' worker jobs not taken in yet, of every
        // instance; and how many maps the last frame's pass wanted built (a mesh without its region map, a character's veins stale
        // while near and settled) whether or not a job could start - both 0: nothing more to come
        private static readonly List<SkinBodyMask> All = new List<SkinBodyMask>();
        private static int _wantedNow, _wantedLast, _wantedFrame = -1;

        internal static int JobsInFlight => All.Sum(m => m._regionJobs.Count + m._veinJobs.Count);

        internal static int MapsWanted
        {
            get
            {
                RollWanted();
                return _wantedLast;
            }
        }

        private static void RollWanted()
        {
            int f = Time.frameCount;
            if (f == _wantedFrame)
                return;
            _wantedLast = _wantedFrame == f - 1 ? _wantedNow : 0;
            _wantedNow = 0;
            _wantedFrame = f;
        }

        private static void Wanted()
        {
            RollWanted();
            _wantedNow++;
        }

        // every frame (cheap once built): each character's body and face their own mesh's maps while the skin's look is on;
        // built again when the rules change. veinParams: a character's own vein parameters (its constitution;
        // SkinScattering.VeinParams). groupStrengths: the vein groups' strengths (VeinGroups' order)
        internal void Frame(ChaControl[] characters, bool on, bool veins, Func<ChaControl, Vector4> veinParams = null, float[] groupStrengths = null)
        {
            string key = (MaterialHooks.Engine != null ? MaterialHooks.Engine.CacheKey : "") + (BloodKept ? "|blood kept" : "");
            if (key != _rulesKey)
            {
                _rulesKey = key;
                foreach (MeshMaps maps in _maps.Values)
                    maps.Destroy();
                _maps.Clear();
            }
            if (groupStrengths != null && groupStrengths.Length == VeinGroups.Length)
            {
                if (!groupStrengths.SequenceEqual(_groupPending ?? _groupStrengths))
                {
                    _groupPending = (float[])groupStrengths.Clone();
                    _groupPendingSince = Time.unscaledTime;
                }
                if (_groupPending != null && Time.unscaledTime - _groupPendingSince > 0.5f)
                {
                    if (!_groupPending.SequenceEqual(_groupStrengths))
                    {
                        _groupStrengths = _groupPending;
                        _groupVersion++;
                    }
                    _groupPending = null;
                }
            }
            // skin debug view 7 (the regions' colours) on: the maps built without their colour texture are built again with it
            if (ShowRegions)
                foreach (string stale in _maps.Where(p => p.Value.Regions != null && p.Value.Colours == null).Select(p => p.Key).ToList())
                {
                    _maps[stale].Destroy();
                    _maps.Remove(stale);
                }
            // the vein maps' size (the video memory tier, docs/skin/显存.md L5): changed, every map built again (one a frame,
            // the old kept until then)
            if (VeinSize != _veinSizeBuilt)
            {
                _veinSizeBuilt = VeinSize;
                _groupVersion++;
            }
            long t = SkinSections.Now; // 2026-11-12: the skin's CPU time by section (SkinScattering.cs SkinSections)
            FinishRegionJobs();
            FinishVeinJobs();
            t = SkinSections.Add("mask.jobs", t);
            bool builtOne = false; // one job started a frame (on the main thread: a mesh's arrays read, a character's skin baked)
            _renderersSeen.Clear();
            if (characters != null)
                // a female's first (the rule pack's regions and veins are written for them), then the rest
                foreach (ChaControl character in characters.Where(c => c != null).OrderBy(c => c.sex == 1 ? 0 : 1))
                {
                    Apply(character, character.rendBody as SkinnedMeshRenderer, "body", on, veins, veinParams, ref builtOne);
                    Apply(character, character.rendFace as SkinnedMeshRenderer, "face", on, veins, veinParams, ref builtOne);
                    t = SkinSections.Now;
                    OtherSkin(character, on);
                    t = SkinSections.Add("mask.otherSkin", t);
                }
            t = SkinSections.Now;
            // video memory (docs/skin/显存.md): the liquids of renderers gone (a character removed) given back, and the vein maps
            // of characters not seen for a while (cards browsed in the maker: each its own seed, 2 MB a part)
            _liquids.Sweep(_renderersSeen);
            if (Time.unscaledTime - _veinsSweptAt > 5f)
            {
                _veinsSweptAt = Time.unscaledTime;
                foreach (MeshMaps maps in _maps.Values)
                    foreach (int seed in maps.VeinsSeen.Where(p => Time.unscaledTime - p.Value > VeinsKeptSeconds).Select(p => p.Key).ToList())
                    {
                        if (maps.Veins.TryGetValue(seed, out Texture2D gone) && gone != null)
                            UnityEngine.Object.Destroy(gone);
                        maps.Veins.Remove(seed);
                        maps.VeinsVersion.Remove(seed);
                        maps.VeinsShape.Remove(seed);
                        maps.VeinsSeen.Remove(seed);
                    }
            }
            UpdateLedger();
            // no maps but a character's own (another renderer has other texture coordinates)
            Shader.SetGlobalVector(MapOnId, Vector4.zero);
            SkinSections.Add("mask.sweep", t);
        }

        // a vein map built off the main thread: its texels (the dump's at 1024, the upload's at the tier's size)
        private sealed class VeinBuild
        {
            public Color[] Map, Upload, RegionColours;
            public int OutSize;
            public string Name, DumpName, DumpRegionsName; // DumpName: save the PNGs (debug view 9)
        }

        private sealed class VeinJob
        {
            public MeshMaps Maps;
            public int Seed, Shape, Version;
            public string Part, Who;
            public readonly List<string> Log = new List<string>();
            public VeinBuild Result;
            public Exception Error;
            public long Ms;
            public volatile bool Done;
        }

        private readonly List<VeinJob> _veinJobs = new List<VeinJob>();
        private const int VeinJobsAtOnce = 2; // each holds some 100 MB of arrays while it runs

        private void StartVeinJob(MeshMaps maps, int seed, int shape, SkinnedMeshRenderer renderer, string who, string part)
        {
            var job = new VeinJob { Maps = maps, Seed = seed, Shape = shape, Version = _groupVersion, Part = part, Who = who };
            Func<List<string>, VeinBuild> work;
            try
            {
                work = maps.BuildVeins(seed, (float[])_groupStrengths.Clone(), renderer);
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: " + part + " vein map for " + who + " failed: " + e.Message);
                if (!maps.Veins.ContainsKey(seed))
                    maps.VeinsFailed.Add(seed);
                return;
            }
            _veinJobs.Add(job);
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    job.Result = work(job.Log);
                }
                catch (Exception e)
                {
                    job.Error = e;
                }
                job.Ms = watch.ElapsedMilliseconds;
                job.Done = true;
            });
        }

        // on the main thread: the finished jobs' lines logged, their maps made textures (maps rebuilt meanwhile: dropped)
        private void FinishVeinJobs()
        {
            for (int i = _veinJobs.Count - 1; i >= 0; i--)
            {
                VeinJob job = _veinJobs[i];
                if (!job.Done)
                    continue;
                _veinJobs.RemoveAt(i);
                foreach (string line in job.Log)
                    _log.LogInfo(line);
                bool current = _maps.ContainsValue(job.Maps);
                Texture2D built = null;
                if (job.Error != null)
                    _log.LogWarning("Skin: " + job.Part + " vein map for " + job.Who + " failed: " + job.Error.Message);
                else if (job.Result != null && current)
                    built = VeinTexture(job.Result);
                _log.LogInfo("Skin: " + job.Part + " vein map for " + job.Who + " (seed " + job.Seed + ", mesh " + job.Maps.Name + ") " +
                             (built != null ? "built" : current ? "not built" : "dropped (the maps were rebuilt)") + " in " + job.Ms +
                             " ms off the main thread");
                if (!current)
                    continue;
                if (built != null)
                {
                    if (job.Maps.Veins.TryGetValue(job.Seed, out Texture2D old) && old != null)
                        UnityEngine.Object.Destroy(old);
                    job.Maps.Veins[job.Seed] = built;
                    job.Maps.VeinsVersion[job.Seed] = job.Version;
                    job.Maps.VeinsShape[job.Seed] = job.Shape;
                    job.Maps.VeinsSeen[job.Seed] = Time.unscaledTime;
                }
                else if (!job.Maps.Veins.ContainsKey(job.Seed))
                    job.Maps.VeinsFailed.Add(job.Seed);
            }
        }

        // two channels (strength, depth / 4 mm): RG16, 2 MB at 1024, where the format is there (Direct3D 11: R8G8_UNORM), written
        // as its bytes (r, g a texel)
        private Texture2D VeinTexture(VeinBuild r)
        {
            bool rg = SystemInfo.SupportsTextureFormat(TextureFormat.RG16);
            var texture = new Texture2D(r.OutSize, r.OutSize, rg ? TextureFormat.RG16 : TextureFormat.RGBA32, false, true) { name = r.Name };
            if (rg)
            {
                var bytes = new byte[r.Upload.Length * 2];
                for (int i = 0; i < r.Upload.Length; i++)
                {
                    bytes[2 * i] = (byte)Mathf.RoundToInt(Mathf.Clamp01(r.Upload[i].r) * 255f);
                    bytes[2 * i + 1] = (byte)Mathf.RoundToInt(Mathf.Clamp01(r.Upload[i].g) * 255f);
                }
                texture.LoadRawTextureData(bytes);
            }
            else
                texture.SetPixels(r.Upload);
            if (r.DumpName != null)
                Dump(r.Map, r.RegionColours, r.DumpName, r.DumpRegionsName);
            texture.Apply(false, true);
            return texture;
        }

        // the camera the characters are seen with (SkinScattering sets it each frame)
        internal static Camera ViewCamera;
        // large enough on the screen to show veins: the body's box across at least this share of the screen's height (the
        // body's veins; the face's, smaller, closer)
        private const float VeinsBodyScreen = 0.35f, VeinsFaceScreen = 0.6f;

        private static bool NearEnough(ChaControl character, string part)
        {
            Camera camera = ViewCamera;
            Renderer body = character != null ? character.rendBody : null;
            if (camera == null || body == null)
                return true;
            Bounds bounds = body.bounds;
            float distance = Mathf.Sqrt(bounds.SqrDistance(camera.transform.position));
            if (distance < 1e-3f)
                return true;
            float share = bounds.size.magnitude / (2f * distance * Mathf.Tan(Mathf.Clamp(camera.fieldOfView, 1f, 179f) * 0.5f * Mathf.Deg2Rad));
            return share >= (part == "face" ? VeinsFaceScreen : VeinsBodyScreen);
        }

        // the ledger (the performance probe, module skin): the maps' and the liquids' bytes, as they are now
        private void UpdateLedger()
        {
            long regions = 0, veinBytes = 0;
            foreach (MeshMaps maps in _maps.Values)
            {
                regions += TextureBytes(maps.Regions) + TextureBytes(maps.Colours) + TextureBytes(maps.Detail);
                foreach (Texture2D t in maps.Veins.Values)
                    veinBytes += TextureBytes(t);
            }
            MemoryLedger.Set(SkinScattering.LedgerModule, "region maps", regions);
            MemoryLedger.Set(SkinScattering.LedgerModule, "vein maps", veinBytes);
            MemoryLedger.Set(SkinScattering.LedgerModule, "liquids", _liquids.Bytes());
        }

        // a texture's bytes as the probe counts them (its format's texel, a third more with mips)
        internal static long TextureBytes(Texture2D t)
        {
            if (t == null)
                return 0;
            int texel;
            switch (t.format)
            {
                case TextureFormat.Alpha8: case TextureFormat.R8: texel = 1; break;
                case TextureFormat.RG16: case TextureFormat.R16: case TextureFormat.RHalf: texel = 2; break;
                case TextureFormat.RGBAHalf: case TextureFormat.RGFloat: texel = 8; break;
                case TextureFormat.RGBAFloat: texel = 16; break;
                default: texel = 4; break;
            }
            long bytes = (long)t.width * t.height * texel;
            return t.mipmapCount > 1 ? bytes * 4 / 3 : bytes;
        }

        // one renderer (a character's body or face): its mesh's maps (built when missing, one a frame) and its character's
        // own vein map on it, or the maps off
        // 2026-11-12 (a hard line across the thighs): the character's other renderers on our skin shader - an accessory or
        // mod part drawn in the body's skin (Vulpisfoglia's lower thighs) - take the body's skin colour change too. Only the body and
        // the face had it: their skin was moved to the look's colour, the other part kept the drawn one, and where they met the
        // colours stepped (a* 3.8 - 4.5 in the diffuse colour; none with the look off). The renderers are looked up every 2 s
        // the character's renderers on our skin shader other than its body and face (looked up every 2 s): the generality review's
        // K2 (2026-11-12) - a split body, an uncensor part or a skin accessory is skin as much as rendBody is. The skin's
        // scattering pre-pass draws them too (SkinScattering), and they take the body's skin colour change (OtherSkin)
        // 2026-11-12 (a studio scene, 33 characters: every character looked up in the same frame, up to 18 ms, and a
        // new string for every renderer's shader name): each character at its own moment (2 s plus up to 2 s by its id, the times
        // drifting apart), at most OtherSkinLooksPerFrame look-ups again a frame (a new character's first is never held back),
        // and a material's shader asked once (IsSkinPlus)
        private const int OtherSkinLooksPerFrame = 4;
        private int _otherSkinFrame = -1, _otherSkinLooks;
        private readonly List<Renderer> _otherSkinScan = new List<Renderer>();
        private static readonly Dictionary<int, KeyValuePair<int, bool>> _skinPlusMaterial = new Dictionary<int, KeyValuePair<int, bool>>();

        private static bool IsSkinPlus(Material m)
        {
            Shader shader = m != null ? m.shader : null;
            if (shader == null)
                return false;
            int material = m.GetInstanceID(), id = shader.GetInstanceID();
            if (_skinPlusMaterial.TryGetValue(material, out KeyValuePair<int, bool> was) && was.Key == id)
                return was.Value;
            bool yes = shader.name.StartsWith("KKSUnified/SkinPlus", StringComparison.Ordinal);
            if (_skinPlusMaterial.Count > 8192)
                _skinPlusMaterial.Clear();
            _skinPlusMaterial[material] = new KeyValuePair<int, bool>(id, yes);
            return yes;
        }

        internal Renderer[] OtherSkinRenderers(ChaControl character)
        {
            if (character == null)
                return Array.Empty<Renderer>();
            int id = character.GetInstanceID();
            float now = Time.unscaledTime;
            bool have = _otherSkin.TryGetValue(id, out KeyValuePair<float, Renderer[]> cached);
            if (have && now >= cached.Key)
            {
                if (Time.frameCount != _otherSkinFrame)
                {
                    _otherSkinFrame = Time.frameCount;
                    _otherSkinLooks = 0;
                }
                if (_otherSkinLooks < OtherSkinLooksPerFrame)
                {
                    _otherSkinLooks++;
                    have = false;
                }
            }
            if (!have)
            {
                var found = new List<Renderer>();
                _otherSkinScan.Clear();
                character.GetComponentsInChildren(true, _otherSkinScan);
                foreach (Renderer r in _otherSkinScan)
                {
                    if (r == null || r == character.rendBody || r == character.rendFace)
                        continue;
                    Material m = r.sharedMaterial;
                    if (IsSkinPlus(m))
                    {
                        found.Add(r);
                        if (_otherSkinLogged.Add(r.name + "|" + m.name))
                            _log.LogInfo("Skin: " + Who(character) + "'s other skin '" + r.name + "' (material '" + m.name + "', " + m.shader.name +
                                         "): the body's skin colour change on it too");
                    }
                }
                _otherSkinScan.Clear();
                cached = new KeyValuePair<float, Renderer[]>(now + 2f + (id & 15) * 0.13f, found.ToArray()); // when to look again
                _otherSkin[id] = cached;
            }
            return cached.Value;
        }

        private void OtherSkin(ChaControl character, bool on)
        {
            int id = character.GetInstanceID();
            Renderer[] others = OtherSkinRenderers(character);
            if (others.Length == 0)
                return;
            Vector4 gain = on && _bodyGain.TryGetValue(id, out Vector4 g) ? g : Vector4.zero;
            if (_otherBlock == null)
                _otherBlock = new MaterialPropertyBlock();
            foreach (Renderer r in others)
            {
                if (r == null)
                    continue;
                r.GetPropertyBlock(_otherBlock);
                _otherBlock.SetVector(SkinColour.GainId, gain);
                r.SetPropertyBlock(_otherBlock);
            }
        }

        private void Apply(ChaControl character, SkinnedMeshRenderer renderer, string part, bool on, bool veins, Func<ChaControl, Vector4> veinParams,
                           ref bool builtOne)
        {
            if (renderer == null)
                return;
            long t = SkinSections.Now;
            LogGloss(character, renderer, part);
            Material skinMaterial = SkinMaterialOf(character, renderer, part == "face");
            t = SkinSections.Add("apply.material", t);
            if (DumpVeins && part == "body" && skinMaterial != null && _nippleDumped.Add(SeedOf(character)))
                DumpNipple(character, skinMaterial);
            Mesh mesh = renderer.sharedMesh;
            MeshMaps maps = null;
            Texture2D own = null;
            int seed = SeedOf(character);
            if (on && mesh != null)
            {
                string key = part + "|" + MeshKey(mesh);
                if (!_maps.ContainsKey(key))
                    Wanted(); // 2026-11-18: counted only (BotStats)
                // built off the main thread (RegionJob): until it is there the maps are in the table without textures (this mesh's
                // characters without its regions and veins, as before it was built)
                if (!_maps.TryGetValue(key, out maps) && !builtOne && _regionJobs.Count < RegionJobsAtOnce && JobRoom)
                {
                    builtOne = true;
                    maps = new MeshMaps { Part = part, Name = mesh.name };
                    _maps[key] = maps;
                    if (!StartRegionJob(renderer, part, maps, Who(character)))
                        _log.LogInfo("Skin: " + part + " maps for " + mesh.name + " (" + mesh.vertexCount + " vertices; first with it: " + Who(character) +
                                     ") not built");
                }
                if (maps != null && veins && maps.BuildVeins != null)
                {
                    // only while the character is large enough on the screen to show veins (a map's NPCs far off build none; their
                    // maps given back a while after they stop being near: VeinsSeen)
                    bool near = NearEnough(character, part);
                    if (near)
                        maps.VeinsSeen[seed] = Time.unscaledTime;
                    maps.Veins.TryGetValue(seed, out own);
                    // its shape (the card's body or face sliders: the map follows each part's size), settled for a second (a
                    // character just loaded, or a slider being dragged in the maker)
                    int shape = ShapeOf(character, part);
                    bool settled = Settled(part + "|" + seed, shape);
                    bool stale = own == null || !maps.VeinsVersion.TryGetValue(seed, out int version) || version != _groupVersion ||
                                 !maps.VeinsShape.TryGetValue(seed, out int builtShape) || builtShape != shape;
                    // built off the main thread (VeinJob, at most VeinJobsAtOnce at a time; the old map kept until the new one is
                    // there). Built on the main thread one a frame, a map's 17 characters stalled it about 30 s at under 2 fps
                    // (a body's map 1.2 s, a face's 0.5 s: the probe's log of 20261102_211525)
                    if (stale && settled && near && !maps.VeinsFailed.Contains(seed) && !_veinJobs.Any(j => j.Maps == maps && j.Seed == seed))
                        Wanted(); // 2026-11-18: counted only (BotStats)
                    if (stale && settled && near && !builtOne && !maps.VeinsFailed.Contains(seed) && _veinJobs.Count < VeinJobsAtOnce && JobRoom &&
                        !_veinJobs.Any(j => j.Maps == maps && j.Seed == seed))
                    {
                        builtOne = true;
                        StartVeinJob(maps, seed, shape, renderer, Who(character), part);
                    }
                }
            }
            t = SkinSections.Add("apply.maps", t);
            bool face = part == "face";
            bool regionsOn = maps?.Regions != null, veinsOn = veins && own != null;
            if (_block == null)
                _block = new MaterialPropertyBlock();
            renderer.GetPropertyBlock(_block);
            if (!face)
            {
                // the mucosa's finer map where there is one (a zero rectangle: none; the block is shared between renderers)
                if (regionsOn && maps.Detail != null)
                {
                    _block.SetTexture(BodyDetailId, maps.Detail);
                    _block.SetVector(BodyDetailRectId, maps.DetailRect);
                }
                else
                    _block.SetVector(BodyDetailRectId, Vector4.zero);
            }
            if (regionsOn)
            {
                _block.SetTexture(face ? FaceMapId : BodyMapId, maps.Regions);
                if (maps.Scale != null)
                    _block.SetTexture(face ? FaceScaleId : BodyScaleId, maps.Scale);
                if (maps.Colours != null)
                    _block.SetTexture(face ? FaceColoursId : BodyColoursId, maps.Colours);
            }
            if (veinsOn)
                _block.SetTexture(face ? FaceVeinsId : VeinsId, own);
            float r = regionsOn ? 1f : 0f, v = veinsOn ? 1f : 0f;
            _block.SetVector(MapOnId, face ? new Vector4(0f, r, 0f, v) : new Vector4(r, 0f, v, 0f));
            if (veinParams != null)
                _block.SetVector(VeinParamsId, veinParams(character));
            _block.SetFloat(SweatId, character.fileStatus != null ? Mathf.Clamp01(character.fileStatus.skinTuyaRate) : 0f);
            t = SkinSections.Add("apply.block", t);
            // 2026-11-11: the lips' and the genital mucosa's hyperemia with arousal (TissueFlush.cs); the lip lines' scale (KKSU_LipLines)
            TissueFlush.Apply(_block, character, face, _log);
            t = SkinSections.Add("apply.flush", t);
            // 2026-11-11: the drawn skin colour brought into real skin's gamut (SkinColour.cs)
            SkinColour.Apply(_block, character, skinMaterial, face, _log);
            t = SkinSections.Add("apply.colour", t);
            if (!face)
                _bodyGain[character.GetInstanceID()] = _block.GetVector(SkinColour.GainId);
            _block.SetFloat(LipScaleId, face && maps != null && LipLines ? maps.MouthMmPerUv : 0f);
            // 2026-12-15: the applied oil's patches in millimetres, not in texture units (KKPNormals.cginc KKSU_AppliedOil): a face's
            // texture holds a fifth of the skin a body's does, so the same 60 cells a unit made patches of a few millimetres on the
            // face - a fine glitter on a pale card's cheeks in the sun, hard blotches on a dark card's (20261215_151957)
            float oilCells = maps != null && maps.SkinMmPerUv > 0f ? maps.SkinMmPerUv / OilPatchMm : 0f;
            _block.SetFloat(OilCellsId, oilCells);
            if (_log != null && oilCells > 0f && _oilLogged.Add((face ? "f" : "b") + Mathf.RoundToInt(oilCells)))
                _log.LogInfo("Skin: applied oil's patches on a " + (face ? "face" : "body") + ": " + maps.SkinMmPerUv.ToString("0") + " mm a texture unit, " + oilCells.ToString("0.0") + " cells a unit");
            // 2026-11-12 (generality review K1): the mouth's texture rectangle the shader keeps the lips to (KKPNormals.cginc); zero:
            // not found, the original face's window
            if (face)
                _block.SetVector(MouthRectId, maps != null ? maps.MouthRect : Vector4.zero);
            _block.SetFloat(VulvaScaleId, !face && maps != null ? maps.VulvaMmPerUv : 0f); // 2026-11-12: the cleft skin's rugae
            Transform vulvaBone = !face && maps != null ? VulvaBoneOf(character, renderer, maps.VulvaBone) : null;
            if (vulvaBone != null && maps.UnitsToMm > 0f)
            {
                Vector3 at = vulvaBone.position, scale = vulvaBone.lossyScale;
                float s = Mathf.Clamp((Mathf.Abs(scale.x) + Mathf.Abs(scale.y) + Mathf.Abs(scale.z)) / 3f, 0.25f, 4f);
                _block.SetVector(VulvaCentreId, new Vector4(at.x, at.y, at.z, maps.UnitsToMm / s));
            }
            else
                _block.SetVector(VulvaCentreId, Vector4.zero);
            _block.SetVector(SkinDrawnId, !face && maps != null && maps.VulvaBone != null ? SkinDrawnOf(character, renderer, skinMaterial) : Vector4.zero);
            t = SkinSections.Add("apply.vulva", t);
            // the nipple type's relief, as deep as its overlay paints it (measured once per overlay and colour)
            if (!face)
            {
                string measured = null;
                Vector4 nippleDepth = NippleRelief ? NippleContrast.DepthOf(skinMaterial, out measured) : Vector4.zero;
                if (measured != null)
                    _log.LogInfo("Skin: nipple relief of " + Who(character) + ": " + measured);
                // 2026-11-03: the relief worked out once per overlay, painted light and glints out (NippleReliefBake.cs); z 1 where
                // it is ready, else the per-pixel reading above
                string baked = null;
                Texture2D nippleHeight = NippleBake ? NippleReliefBake.HeightOf(skinMaterial, out baked) : null;
                if (NippleBake && baked != null)
                    _log.LogInfo("Skin: nipple relief baked for " + Who(character) + ": " + baked);
                if (nippleHeight != null)
                {
                    _block.SetTexture(NippleHeightId, nippleHeight);
                    nippleDepth.z = 1f;
                }
                _block.SetVector(NippleDepthId, nippleDepth);
                t = SkinSections.Add("apply.nipple", t);
                // 2026-11-04: the pubic hair as strands (PubicHair.cs): the painted hair then off this body (KKPDiffuse.cginc)
                _block.SetFloat(PubicHair.StrandsPropertyId, PubicHair.Frame(character, renderer, _log) ? 1f : 0f);
                t = SkinSections.Add("apply.pubicHair", t);
            }
            // SkinEffects' liquids on this part (sweat, tears, saliva, love juice: clear; semen: milky), combined into one texture
            // (r clear, g milky) and shaded as liquid (KKPNormals.cginc KKSU_SkinLiquidSurface)
            int rendererId = renderer.GetInstanceID();
            _renderersSeen.Add(rendererId);
            List<KeyValuePair<Texture2D, bool>> overlays = SweatDropsAsWater ? SkinEffectsLiquids.Overlays(character, face) :
                                                           new List<KeyValuePair<Texture2D, bool>>();
            RenderTexture drops = _liquids.For(rendererId, overlays, out bool rebuilt);
            if (rebuilt || (drops == null && _liquidsLogged.Remove(rendererId)))
            {
                if (drops != null)
                    _liquidsLogged.Add(rendererId);
                _log.LogInfo("Skin: SkinEffects liquids on " + Who(character) + " (" + part + "): " + (drops == null ? "none" :
                             string.Join(", ", overlays.Select(o => o.Key.name + " " + o.Key.width + (o.Value ? " milky" : " clear")).ToArray()) +
                             " -> " + drops.width + "x" + drops.height + ", shaded as liquid"));
            }
            _block.SetTexture(DropsId, drops != null ? (Texture)drops : Texture2D.blackTexture);
            _block.SetVector(DropsOnId, drops != null ? new Vector4(1f, drops.width, drops.height, 1f + Mathf.Floor(Mathf.Log(drops.width, 2f))) : Vector4.zero);
            t = SkinSections.Add("apply.liquids", t);
            renderer.SetPropertyBlock(_block);
            SkinSections.Add("apply.set", t);
        }

        // once a character and part: the card's gloss sliders and what the skin material holds (KKSU_SkinSmoothness reads the
        // material: _SpecularPower, _SpecularPowerNail, _nip_specular), to check which slider lands where
        private readonly HashSet<string> _glossLogged = new HashSet<string>();
        private readonly HashSet<int> _nippleDumped = new HashSet<int>();

        // 2026-11-12 (a studio scene, 33 characters: their first frame 184 ms of the skin's step - every part's gloss
        // logged by reflection, 73 ms, and each nipple overlay read back from the GPU twice, 96 ms): such first-time work at most
        // FirstTimePerFrame items a frame (NippleContrast, NippleReliefBake too); the rest waits a frame or two, its part as without
        // it meanwhile (no relief, a line not yet logged)
        private const int FirstTimePerFrame = 2;
        private static int _firstTimeFrame = -1, _firstTimeUsed;

        internal static bool TakeFirstTime()
        {
            if (Time.frameCount != _firstTimeFrame)
            {
                _firstTimeFrame = Time.frameCount;
                _firstTimeUsed = 0;
            }
            if (_firstTimeUsed >= FirstTimePerFrame)
                return false;
            _firstTimeUsed++;
            return true;
        }

        private void LogGloss(ChaControl character, Renderer renderer, string part)
        {
            Material m = SkinMaterialOf(character, renderer, part == "face");
            string key = m != null ? part + "|" + SeedOf(character) : null;
            if (key == null || _glossLogged.Contains(key) || !TakeFirstTime())
                return;
            _glossLogged.Add(key);
            const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                                                         System.Reflection.BindingFlags.NonPublic;
            object Member(object o, string name)
            {
                if (o == null)
                    return null;
                Type t = o.GetType();
                var p = t.GetProperty(name, flags);
                if (p != null && p.GetIndexParameters().Length == 0)
                    return p.GetValue(o, null);
                return t.GetField(name, flags)?.GetValue(o);
            }
            string Num(object v) => v is float f ? f.ToString("0.###") : v is double d ? d.ToString("0.###") : v == null ? "-" : v.ToString();
            string Mat(string p) => m.HasProperty(p) ? m.GetFloat(p).ToString("0.###") : "-";
            object body = character.fileBody, face = character.fileFace, status = character.fileStatus;
            object makeup = Member(face, "baseMakeup");
            _log.LogInfo("Skin: gloss of " + Who(character) + " (" + part + "): material _SpecularPower " + Mat("_SpecularPower") +
                         ", _SpecularPowerNail " + Mat("_SpecularPowerNail") + ", _nip_specular " + Mat("_nip_specular") +
                         "; card skin " + Num(Member(body, "skinGlossPower")) + ", nail " + Num(Member(body, "nailGlossPower")) +
                         ", nip " + Num(Member(body, "nipGlossPower") ?? Member(face, "nipGlossPower")) +
                         ", lip " + Num(Member(face, "lipGlossPower") ?? Member(makeup, "lipGlossPower")) +
                         ", cheek " + Num(Member(face, "cheekGlossPower") ?? Member(makeup, "cheekGlossPower")) +
                         ", sweat (skinTuyaRate) " + Num(Member(status, "skinTuyaRate")));
        }

        // a copy ("(Clone)") of a mesh has its texture coordinates: the same maps
        // a character's shape: its body's or face's slider values (ChaFileBody.shapeValueBody, ChaFileFace.shapeValueFace)
        private static int ShapeOf(ChaControl character, string part)
        {
            unchecked
            {
                int hash = 17;
                try
                {
                    float[] values = part == "face" ? character.fileFace?.shapeValueFace : character.fileBody?.shapeValueBody;
                    if (values != null)
                        foreach (float v in values)
                            hash = hash * 31 + Mathf.RoundToInt(v * 1000f);
                }
                catch (Exception)
                {
                }
                return hash;
            }
        }

        // whether a value has stayed the same for a second (first seen: not yet)
        private readonly Dictionary<string, KeyValuePair<int, float>> _seen = new Dictionary<string, KeyValuePair<int, float>>();
        private bool Settled(string key, int value)
        {
            if (!_seen.TryGetValue(key, out KeyValuePair<int, float> seen) || seen.Key != value)
            {
                _seen[key] = new KeyValuePair<int, float>(value, Time.unscaledTime);
                return false;
            }
            return Time.unscaledTime - seen.Value >= 1f;
        }

        // on the main thread: the character's skin as it is now (the renderer baked: the card's sliders on its bones); null when
        // it does not match the mesh
        // 2026-11-12 (2.17): the bone the mesh's vulva is centred on, on this character: among the renderer's bones, else anywhere under
        // the character (the game's anchors); looked up once per renderer and bone name (null kept too: not looked for again)
        private Transform VulvaBoneOf(ChaControl character, SkinnedMeshRenderer renderer, string name)
        {
            if (string.IsNullOrEmpty(name) || renderer == null)
                return null;
            int key = renderer.GetInstanceID();
            if (_vulvaBoneOf.TryGetValue(key, out KeyValuePair<string, Transform> was) && was.Key == name &&
                (ReferenceEquals(was.Value, null) || was.Value != null))
                return was.Value;
            Transform found = null;
            Transform[] bones = renderer.bones;
            if (bones != null)
                foreach (Transform b in bones)
                    if (b != null && b.name == name)
                    {
                        found = b;
                        break;
                    }
            if (found == null && character != null)
                foreach (Transform b in character.GetComponentsInChildren<Transform>(true))
                    if (b.name == name)
                    {
                        found = b;
                        break;
                    }
            _vulvaBoneOf[key] = new KeyValuePair<string, Transform>(name, found);
            return found;
        }

        // 2026-11-12 (2.19): the body's drawn skin colour for the shader, cached per renderer and main texture
        private Vector4 SkinDrawnOf(ChaControl character, SkinnedMeshRenderer renderer, Material material)
        {
            if (renderer == null || material == null || !material.HasProperty("_MainTex"))
                return Vector4.zero;
            Texture texture = material.GetTexture("_MainTex");
            if (texture == null)
                return Vector4.zero;
            int key = renderer.GetInstanceID(), tex = texture.GetInstanceID();
            if (_skinDrawnOf.TryGetValue(key, out KeyValuePair<int, Vector4> was) && was.Key == tex)
                return was.Value;
            Vector3 d = SkinColour.DrawnOf(character, material, false, _log);
            Vector4 v = d.sqrMagnitude > 1e-8f ? new Vector4(d.x, d.y, d.z, 1f) : Vector4.zero;
            _skinDrawnOf[key] = new KeyValuePair<int, Vector4>(tex, v);
            if (v.w > 0.5f)
                _log.LogInfo("Skin: drawn skin colour of " + Who(character) + " for the vulva's measured colours: " + d.x.ToString("0.000") + " / " +
                             d.y.ToString("0.000") + " / " + d.z.ToString("0.000") + " (linear)");
            return v;
        }

        private static Vector3[] Baked(SkinnedMeshRenderer renderer, int count)
        {
            if (renderer == null)
                return null;
            var baked = new Mesh();
            try
            {
                renderer.BakeMesh(baked);
                Vector3[] now = baked.vertices;
                return now.Length == count ? now : null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                UnityEngine.Object.Destroy(baked);
            }
        }

        // off it (in the vein job): how much each vertex's skin is stretched on this character against the mesh's own: its
        // triangles' areas now (Baked) over their areas in the bind pose, as a length, against the whole body's median (its
        // height left out); 0.5 - 2
        private static float[] Stretch(Vector3[] now, Vector3[] bind, int[][] triangles)
        {
            if (now == null || now.Length != bind.Length)
                return null;
            var sum = new float[bind.Length];
            var weight = new float[bind.Length];
            foreach (int[] tris in triangles)
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    float before = Vector3.Cross(bind[b] - bind[a], bind[c] - bind[a]).magnitude;
                    if (before < 1e-12f)
                        continue;
                    float s = Mathf.Sqrt(Vector3.Cross(now[b] - now[a], now[c] - now[a]).magnitude / before);
                    sum[a] += s * before; weight[a] += before;
                    sum[b] += s * before; weight[b] += before;
                    sum[c] += s * before; weight[c] += before;
                }
            var result = new float[bind.Length];
            var all = new List<float>();
            for (int v = 0; v < bind.Length; v++)
                if (weight[v] > 0f)
                {
                    result[v] = sum[v] / weight[v];
                    all.Add(result[v]);
                }
            if (all.Count == 0)
                return null;
            all.Sort();
            float median = all[all.Count / 2];
            if (median <= 1e-6f)
                return null;
            for (int v = 0; v < bind.Length; v++)
                result[v] = weight[v] > 0f ? Mathf.Clamp(result[v] / median, 0.5f, 2f) : 1f;
            return result;
        }

        // 2026-11-12 (generality review K13): a mesh's identity for the maps its characters share: its name and vertex count and a
        // hash of its content (every 61st vertex's place to 0.1 mm and its texture coordinate), so two different meshes with one
        // name and count (a mod's body variants) do not share a map. Once per mesh object (cached by its instance)
        private static readonly Dictionary<int, string> _meshKeys = new Dictionary<int, string>();

        private static string MeshKey(Mesh mesh)
        {
            if (mesh == null)
                return "";
            int id = mesh.GetInstanceID();
            if (_meshKeys.TryGetValue(id, out string key))
                return key;
            key = mesh.name.Replace("(Clone)", "").Trim() + "|" + mesh.vertexCount;
            try
            {
                if (mesh.isReadable)
                {
                    Vector3[] v = mesh.vertices;
                    Vector2[] uv = mesh.uv;
                    unchecked
                    {
                        int h = 17;
                        for (int i = 0; i < v.Length; i += 61)
                        {
                            h = h * 31 + Mathf.RoundToInt(v[i].x * 1e4f);
                            h = h * 31 + Mathf.RoundToInt(v[i].y * 1e4f);
                            h = h * 31 + Mathf.RoundToInt(v[i].z * 1e4f);
                            if (uv != null && i < uv.Length)
                            {
                                h = h * 31 + Mathf.RoundToInt(uv[i].x * 1e4f);
                                h = h * 31 + Mathf.RoundToInt(uv[i].y * 1e4f);
                            }
                        }
                        key += "|" + h.ToString("x8");
                    }
                }
            }
            catch (Exception)
            {
            }
            if (_meshKeys.Count > 4096)
                _meshKeys.Clear();
            _meshKeys[id] = key;
            return key;
        }

        // a character's seed for its veins: from its card (name, birthday, personality), so it keeps its veins
        // 2026-11-11: a seed the card carries (Ui/CardData.cs, pinned at its first save),
        // taken before the one made from the name and birthday, so renaming a character keeps its veins and constitution
        internal static readonly Dictionary<ChaControl, int> CardSeed = new Dictionary<ChaControl, int>();

        internal static int SeedOf(ChaControl character)
        {
            if (character != null && CardSeed.TryGetValue(character, out int pinned))
                return pinned;
            string key = character.name;
            try
            {
                var p = character.fileParam;
                if (p != null)
                    key = p.fullname + "|" + p.birthMonth + "|" + p.birthDay + "|" + p.personality;
            }
            catch (Exception)
            {
            }
            return Hash(0, key, 0);
        }

        private static string Who(ChaControl character)
        {
            try
            {
                return character.fileParam != null ? character.fileParam.fullname : character.name;
            }
            catch (Exception)
            {
                return character.name;
            }
        }

        // a region's vein group (the panel's sliders): the rule's veinGroup, else the face's on the face mesh, the torso's on the body
        private static int GroupOf(SkinRegionModel region, string part)
        {
            int i = region?.VeinGroup != null ? Array.IndexOf(VeinGroups, region.VeinGroup.Trim().ToLowerInvariant()) : -1;
            return i >= 0 ? i : part == "face" ? 4 : 2;
        }

        // each vertex's vein strength from its groups' (by its bone weights, as the regions blend: no step where two meet)
        private static float[] VertexStrengths(BoneWeight[] weights, int[] boneGroup, float[] strengths)
        {
            var result = new float[weights.Length];
            for (int v = 0; v < weights.Length; v++)
            {
                BoneWeight w = weights[v];
                float sum = w.weight0 + w.weight1 + w.weight2 + w.weight3;
                result[v] = sum > 1e-6f
                    ? (w.weight0 * GroupStrength(w.boneIndex0, boneGroup, strengths) + w.weight1 * GroupStrength(w.boneIndex1, boneGroup, strengths) +
                       w.weight2 * GroupStrength(w.boneIndex2, boneGroup, strengths) + w.weight3 * GroupStrength(w.boneIndex3, boneGroup, strengths)) / sum
                    : 1f;
            }
            return result;
        }

        private static float GroupStrength(int bone, int[] boneGroup, float[] strengths) =>
            bone >= 0 && bone < boneGroup.Length ? Mathf.Max(0f, strengths[boneGroup[bone]]) : 1f;

        private static string Safe(string name) => new string((name ?? "").Select(ch => char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_').ToArray());

        private static List<SkinMucosaModel> MucosaPlaces(string mesh)
        {
            Dictionary<string, SkinMucosaModel> all = MaterialHooks.Engine?.Rules?.SkinMucosa;
            return all == null ? new List<SkinMucosaModel>() :
                   all.Values.Where(m => m?.Centre != null && string.Equals(m.Mesh ?? "body", mesh, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        private static List<SkinRegionModel> Regions(string mesh)
        {
            var list = new List<SkinRegionModel>();
            Dictionary<string, SkinRegionModel> all = MaterialHooks.Engine?.Rules?.SkinRegions;
            if (all != null)
                foreach (SkinRegionModel r in all.Values)
                    if (r?.Bones != null && string.Equals(r.Mesh ?? "body", mesh, StringComparison.OrdinalIgnoreCase))
                        list.Add(r);
            return list;
        }

        // ---- 部位图挪到后台线程（RegionJob）。之前在主线程上每种网格建一次约 0.4 s：17 人的地图进图时连续 4 - 5 帧约 400 ms
        // （第二轮探针：身体 10 张共 3.7 s，脸 4 张共 1.6 s；docs/显存与性能方案.md 1.5）。主线程只读网格的数组和规则包的部位
        // 表（几毫秒），其余在后台算，贴图回到主线程建（FinishRegionJobs）
        private sealed class RegionInput
        {
            public string Part, MeshName, MeshKey; // MeshKey: the content identity (MeshKey), the mucosa share's key
            public int Count;
            public string[] BoneNames; // null where the renderer has no bone
            public Vector3[] Vertices, Normals;
            public Vector2[] Uv;
            public BoneWeight[] Weights;
            public Matrix4x4[] Bind;
            public int[][] Triangles;
            public float Height;
            public float MetresPerUnit; // measured (MetresPerUnit; 0: not, the height's guess then; generality review K3)
            public bool HasMouth; public Vector3 Mouth; // 2026-11-12 (generality review K1): the game's mouth anchor in the mesh's space
            public Dictionary<string, Vector3> Anchors; // the game's body anchors in the mesh's space, "@" + name (generality review K5)
            public int[] Limb; // per bone: 1 the hand, 2 the foot, 0 neither, from the game's anchors (null: by bone name; K10)
            public List<SkinRegionModel> Regions;
            public List<SkinMucosaModel> Mucosa; // where the skin turns into mucosa, by the mesh's shape (MucosaByShape)
            public bool ColourMap, ColourTexture; // the regions' colours: kept (debug view 7 or 9), made a texture (view 7)
            public bool Dump; // debug view 9: the mucosa's places saved as PLY
        }

        private sealed class RegionBuild
        {
            public byte[] Map, Colours; // RGBA32 texels (Colours null: no texture)
            public byte[] Scale; // RG8, ScaleSize square: R (log2 of the millimetres a texture unit - 4) / 12, G the blood (log2 + 1) / 2
            public byte[] Detail; // the mucosa's finer map (DetailSize square; null: none) over DetailRect in the texture
            public Vector4 DetailRect;
            public Color[] ColourMap; // the vein maps' dumps (debug view 9)
            public Props[] Props;
            public int[] BoneGroup;
            public float UnitsToMm;
            public MeshData Data;
            public float[] MucosaShare; // per vertex, 0..1 (MucosaByShape; null: the mesh has no mucosa places)
            public float MouthMmPerUv; // the face: millimetres a texture unit round the mouth (median over its triangles; 0: none)
            public float SkinMmPerUv; // 2026-12-15: the whole mesh (median over its triangles; 0: none)
            public Vector4 MouthRect; // the face: the mouth's texture rectangle (centre u v, half sizes; z 0: not found)
            public float VulvaMmPerUv; // 2026-11-12: the body: over the vulva's mucosa and cleft skin (median; 0: none)
            public string VulvaBone; // 2026-11-12: the body: the bone its vulva's place is centred on (null: none)
        }

        // 2026-11-11 (docs/skin/阴毛.md 4): each mesh's mucosa by its shape, per vertex, once its region map is built: the pubic hair
        // grows only on skin (PubicHair.cs). Keyed by MeshKey; a null value: the mesh has no mucosa places
        private static readonly Dictionary<string, float[]> _mucosaShareOf = new Dictionary<string, float[]>(StringComparer.Ordinal);


        // on the main thread: the mesh's mucosa share per vertex; null while its region map is not built yet, or when it has none
        internal static float[] MucosaShareOf(Mesh mesh) =>
            mesh != null && _mucosaShareOf.TryGetValue(MeshKey(mesh), out float[] share) ? share : null;

        private sealed class RegionJob
        {
            public MeshMaps Maps;
            public RegionInput Input;
            public string Who;
            public long MainMs, Ms;
            public readonly List<string> Log = new List<string>();
            public RegionBuild Result;
            public Exception Error;
            public volatile bool Done;
        }

        private readonly List<RegionJob> _regionJobs = new List<RegionJob>();
        // region maps at a time (each holds some 50 MB of arrays while it runs); with the vein maps', all the jobs at a time
        private const int RegionJobsAtOnce = 2, JobsAtOnce = 3;

        private bool JobRoom => _regionJobs.Count + _veinJobs.Count < JobsAtOnce;

        // 2026-11-12 (generality review K11): the skin's own material on a body or face renderer - the game's customMatBody /
        // customMatFace where the renderer draws it, else its material with the skin overlays (_overtex1), else its first
        internal static Material SkinMaterialOf(ChaControl character, Renderer renderer, bool face)
        {
            if (renderer == null)
                return null;
            Material[] all = renderer.sharedMaterials;
            Material own = null;
            try
            {
                own = character != null ? (face ? character.customMatFace : character.customMatBody) : null;
            }
            catch (Exception)
            {
            }
            if (own != null && Array.IndexOf(all, own) >= 0)
                return own;
            foreach (Material m in all)
                if (m != null && m.HasProperty("_overtex1"))
                    return m;
            return renderer.sharedMaterial;
        }

        // the game's mouth anchor (ChaReference a_n_mouth) in the face mesh's own space (generality review K1)
        private static bool MouthInMeshSpace(SkinnedMeshRenderer skinned, Transform[] bones, Matrix4x4[] bindposes, out Vector3 mesh)
        {
            mesh = Vector3.zero;
            try
            {
                ChaControl character = skinned.GetComponentInParent<ChaControl>();
                Transform anchor = character != null ? character.GetReferenceTransform(ChaReference.RefObjKey.a_n_mouth) : null;
                return InMeshSpace(anchor, bones, bindposes, out mesh, out _);
            }
            catch (Exception)
            {
                return false;
            }
        }

        // a transform of the character's skeleton in a skinned mesh's own (bind) space: through the nearest of the renderer's bones
        // above it and that bone's bind pose (no bone name assumed). hops: the joints between them that are not the renderer's
        // bones (their pose bends the answer; 0 or 1 is exact for an anchor on its bone)
        private static bool InMeshSpace(Transform anchor, Transform[] bones, Matrix4x4[] bindposes, out Vector3 mesh, out int hops)
        {
            mesh = Vector3.zero;
            hops = 0;
            if (anchor == null || bones == null || bindposes == null || bindposes.Length != bones.Length)
                return false;
            for (Transform t = anchor.parent; t != null; t = t.parent, hops++)
            {
                int i = Array.IndexOf(bones, t);
                if (i < 0)
                    continue;
                mesh = bindposes[i].inverse.MultiplyPoint3x4(t.InverseTransformPoint(anchor.position));
                return true;
            }
            return false;
        }

        // 2026-11-12 (generality review K3): metres a unit of a skinned mesh, measured, not guessed from its size: the skinning takes
        // the mesh into the world through each bone's bind pose and the bone's place (the world is in metres); the median over the
        // bones (the body's sliders scale some of them). 0 when it cannot be measured
        internal static float MetresPerUnit(SkinnedMeshRenderer skinned)
        {
            try
            {
                Transform[] bones = skinned != null ? skinned.bones : null;
                Matrix4x4[] bind = skinned != null && skinned.sharedMesh != null ? skinned.sharedMesh.bindposes : null;
                if (bones == null || bind == null || bind.Length != bones.Length)
                    return 0f;
                var scales = new List<float>(bones.Length);
                for (int b = 0; b < bones.Length; b++)
                {
                    if (bones[b] == null)
                        continue;
                    Matrix4x4 m = bones[b].localToWorldMatrix * bind[b];
                    float s = (((Vector3)m.GetColumn(0)).magnitude + ((Vector3)m.GetColumn(1)).magnitude + ((Vector3)m.GetColumn(2)).magnitude) / 3f;
                    if (s > 1e-6f && !float.IsNaN(s) && !float.IsInfinity(s))
                        scales.Add(s);
                }
                if (scales.Count == 0)
                    return 0f;
                scales.Sort();
                return scales[scales.Count / 2];
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        // 2026-11-12 (generality review K5): the game's own body anchors (ChaReference, the accessory points every body has) the
        // body's and the face's frames are taken from (Frame), in the mesh's space, keyed "@" + the anchor's name
        private static readonly ChaReference.RefObjKey[] BodyAnchors =
        {
            ChaReference.RefObjKey.a_n_headtop, ChaReference.RefObjKey.a_n_head, ChaReference.RefObjKey.a_n_heel_L, ChaReference.RefObjKey.a_n_heel_R,
            ChaReference.RefObjKey.a_n_ankle_L, ChaReference.RefObjKey.a_n_ankle_R, ChaReference.RefObjKey.a_n_wrist_L, ChaReference.RefObjKey.a_n_wrist_R,
            ChaReference.RefObjKey.a_n_hand_L, ChaReference.RefObjKey.a_n_hand_R, ChaReference.RefObjKey.a_n_bust_f, ChaReference.RefObjKey.a_n_back,
            // 2026-12-16: the knees' and the elbows', for their flush (JointBlood)
            ChaReference.RefObjKey.a_n_knee_L, ChaReference.RefObjKey.a_n_knee_R, ChaReference.RefObjKey.a_n_elbo_L, ChaReference.RefObjKey.a_n_elbo_R,
        };
        private static readonly ChaReference.RefObjKey[] FaceAnchors =
        {
            ChaReference.RefObjKey.a_n_megane, ChaReference.RefObjKey.a_n_mouth, ChaReference.RefObjKey.a_n_nose,
            ChaReference.RefObjKey.a_n_earrings_L, ChaReference.RefObjKey.a_n_earrings_R,
        };
        private const int AnchorHops = 2; // an anchor further from the renderer's bones than this: its place depends on the pose, not used

        internal static Dictionary<string, Vector3> AnchorsInMeshSpace(ChaControl character, Transform[] bones, Matrix4x4[] bindposes, bool face)
        {
            var found = new Dictionary<string, Vector3>(StringComparer.Ordinal);
            if (character == null)
                return found;
            foreach (ChaReference.RefObjKey key in face ? FaceAnchors : BodyAnchors)
            {
                try
                {
                    if (InMeshSpace(character.GetReferenceTransform(key), bones, bindposes, out Vector3 p, out int hops) && hops <= AnchorHops)
                        found["@" + key] = p;
                }
                catch (Exception)
                {
                }
            }
            return found;
        }

        // 2026-11-12 (generality review K10): each bone's limb from the game's anchors, not the vanilla bone names: the hand is the
        // joint the hand's anchors (the hand's and the fingers') meet at and every bone under it, the foot the joint the heel's
        // anchor hangs on and every bone under it. null when the game gives no anchors for all four (the names are used then)
        private static int[] LimbsOf(ChaControl character, Transform[] bones)
        {
            if (character == null || bones == null)
                return null;
            try
            {
                Transform handL = Meeting(character, ChaReference.RefObjKey.a_n_hand_L, ChaReference.RefObjKey.a_n_ind_L, ChaReference.RefObjKey.a_n_mid_L,
                                          ChaReference.RefObjKey.a_n_ring_L);
                Transform handR = Meeting(character, ChaReference.RefObjKey.a_n_hand_R, ChaReference.RefObjKey.a_n_ind_R, ChaReference.RefObjKey.a_n_mid_R,
                                          ChaReference.RefObjKey.a_n_ring_R);
                Transform footL = character.GetReferenceTransform(ChaReference.RefObjKey.a_n_heel_L)?.parent;
                Transform footR = character.GetReferenceTransform(ChaReference.RefObjKey.a_n_heel_R)?.parent;
                if (handL == null || handR == null || footL == null || footR == null)
                    return null;
                var limb = new int[bones.Length];
                for (int b = 0; b < bones.Length; b++)
                    for (Transform t = bones[b]; t != null && t != character.transform; t = t.parent)
                    {
                        if (t == handL || t == handR) { limb[b] = 1; break; }
                        if (t == footL || footR == t) { limb[b] = 2; break; }
                    }
                return limb;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // the deepest joint above all of these anchors (the hand: where the hand's and the fingers' anchors meet); the first one's
        // parent when it is the only one there
        private static Transform Meeting(ChaControl character, params ChaReference.RefObjKey[] keys)
        {
            List<Transform> path = null;
            foreach (ChaReference.RefObjKey key in keys)
            {
                Transform anchor = character.GetReferenceTransform(key);
                if (anchor == null)
                    continue;
                var above = new List<Transform>();
                for (Transform t = anchor.parent; t != null; t = t.parent)
                    above.Add(t);
                path = path == null ? above : path.Where(above.Contains).ToList();
            }
            return path != null && path.Count > 0 ? path[0] : null;
        }

        // on the main thread: the mesh's arrays read, the rest queued; false when this mesh gives no map
        private bool StartRegionJob(SkinnedMeshRenderer skinned, string part, MeshMaps maps, string who)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Mesh mesh = skinned != null ? skinned.sharedMesh : null;
            if (mesh == null)
                return false;
            RegionInput input;
            try
            {
                if (!mesh.isReadable)
                {
                    _log.LogInfo("Skin: " + part + " mesh " + mesh.name + " is not readable: no region map from it");
                    return false;
                }
                Transform[] bones = skinned.bones;
                input = new RegionInput
                {
                    Part = part, MeshName = mesh.name, MeshKey = MeshKey(mesh), Count = mesh.vertexCount,
                    Vertices = mesh.vertices, Normals = mesh.normals, Uv = mesh.uv, Weights = mesh.boneWeights, Bind = mesh.bindposes,
                    Height = mesh.bounds.size.y,
                    ColourMap = ShowRegions || DumpVeins, ColourTexture = ShowRegions, Dump = DumpVeins,
                };
                if (bones == null || input.Normals.Length != input.Count || input.Uv.Length != input.Count || input.Weights.Length != input.Count)
                {
                    _log.LogInfo("Skin: " + part + " mesh " + mesh.name + " lacks normals, uv or bone weights: no region map");
                    return false;
                }
                // what the vein maps need too, kept: not the mesh or the bones (the character whose they are can be gone when
                // another with the same mesh comes: 庄方宜's face after 忍冬's scene found no bones, 20261102_042904)
                input.BoneNames = bones.Select(bone => bone != null ? bone.name : null).ToArray();
                if (part == "face")
                    input.HasMouth = MouthInMeshSpace(skinned, bones, mesh.bindposes, out input.Mouth);
                ChaControl owner = skinned.GetComponentInParent<ChaControl>();
                input.MetresPerUnit = MetresPerUnit(skinned);
                input.Anchors = AnchorsInMeshSpace(owner, bones, mesh.bindposes, part == "face");
                if (part != "face")
                    input.Limb = LimbsOf(owner, bones);
                input.Triangles = Enumerable.Range(0, mesh.subMeshCount).Select(sub => mesh.GetTriangles(sub)).ToArray();
                input.Regions = Regions(part);
                input.Mucosa = MucosaPlaces(part);
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: " + part + " region map from " + mesh.name + " failed: " + e.Message);
                return false;
            }
            var job = new RegionJob { Maps = maps, Input = input, Who = who, MainMs = watch.ElapsedMilliseconds };
            _regionJobs.Add(job);
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                var work = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    job.Result = BuildRegions(job.Input, job.Log);
                }
                catch (Exception e)
                {
                    job.Error = e;
                }
                job.Ms = work.ElapsedMilliseconds;
                job.Done = true;
            });
            return true;
        }

        // on the main thread: the finished region maps' lines logged, their textures made (maps rebuilt meanwhile: dropped)
        private void FinishRegionJobs()
        {
            for (int i = _regionJobs.Count - 1; i >= 0; i--)
            {
                RegionJob job = _regionJobs[i];
                if (!job.Done)
                    continue;
                _regionJobs.RemoveAt(i);
                foreach (string line in job.Log)
                    _log.LogInfo(line);
                RegionInput input = job.Input;
                bool current = _maps.ContainsValue(job.Maps);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                if (job.Result != null)
                    _mucosaShareOf[input.MeshKey] = job.Result.MucosaShare;
                if (job.Error != null)
                    _log.LogWarning("Skin: " + input.Part + " region map from " + input.MeshName + " failed: " + job.Error.Message);
                else if (job.Result != null && current)
                    try
                    {
                        RegionTextures(job.Maps, input, job.Result);
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning("Skin: " + input.Part + " region map from " + input.MeshName + " failed: " + e.Message);
                    }
                _log.LogInfo("Skin: " + input.Part + " maps for " + input.MeshName + " (" + input.Count + " vertices; first with it: " + job.Who + ") " +
                             (!current ? "dropped (the maps were rebuilt)" : job.Maps.Regions != null ? "built" : "not built") + " in " + job.Ms +
                             " ms off the main thread (on it " + (job.MainMs + watch.ElapsedMilliseconds) + " ms)");
            }
        }

        // RGBA32 texels as the texture holds them
        private static byte[] Rgba32(Color[] map)
        {
            var bytes = new byte[map.Length * 4];
            for (int i = 0; i < map.Length; i++)
            {
                Color c = map[i];
                bytes[4 * i] = (byte)Mathf.RoundToInt(Mathf.Clamp01(c.r) * 255f);
                bytes[4 * i + 1] = (byte)Mathf.RoundToInt(Mathf.Clamp01(c.g) * 255f);
                bytes[4 * i + 2] = (byte)Mathf.RoundToInt(Mathf.Clamp01(c.b) * 255f);
                bytes[4 * i + 3] = (byte)Mathf.RoundToInt(Mathf.Clamp01(c.a) * 255f);
            }
            return bytes;
        }

        private static Dictionary<string, T> Copy<T>(Dictionary<string, T> rules) =>
            rules != null ? new Dictionary<string, T>(rules, StringComparer.Ordinal) : null;

        // on the main thread: a finished region map's textures, and its vein maps' work
        private void RegionTextures(MeshMaps maps, RegionInput input, RegionBuild r)
        {
            string part = input.Part;
            bool face = part == "face";
            // read at its full size only (KKSUSkin.cginc KKSU_RegionLoad: Load, mip 0): no mip chain
            var regions = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true)
            {
                name = "KKSU skin regions (" + part + ", " + input.MeshName + ")",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Repeat,
            };
            regions.LoadRawTextureData(r.Map);
            regions.Apply(false, true);
            maps.Regions = regions;
            if (r.Detail != null)
            {
                var detail = new Texture2D(DetailSize, DetailSize, TextureFormat.RGBA32, false, true)
                {
                    name = "KKSU skin mucosa detail (" + part + ", " + input.MeshName + ")",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Clamp,
                };
                detail.LoadRawTextureData(r.Detail);
                detail.Apply(false, true);
                maps.Detail = detail;
                maps.DetailRect = r.DetailRect;
            }
            maps.MouthMmPerUv = r.MouthMmPerUv;
            maps.SkinMmPerUv = r.SkinMmPerUv;
            maps.MouthRect = r.MouthRect;
            if (r.Scale != null)
            {
                var scale = new Texture2D(ScaleSize, ScaleSize, TextureFormat.RG16, false, true)
                {
                    name = "KKSU skin scale (" + part + ", " + input.MeshName + ")",
                    filterMode = FilterMode.Bilinear,
                    wrapMode = TextureWrapMode.Repeat,
                };
                scale.LoadRawTextureData(r.Scale);
                scale.Apply(false, true);
                maps.Scale = scale;
            }
            maps.VulvaMmPerUv = r.VulvaMmPerUv;
            maps.VulvaBone = r.VulvaBone;
            maps.UnitsToMm = r.UnitsToMm;
            if (r.Colours != null)
            {
                var colours = new Texture2D(Size, Size, TextureFormat.RGBA32, false, false) { name = "KKSU skin region colours (" + part + ", " + input.MeshName + ")" };
                colours.LoadRawTextureData(r.Colours);
                colours.Apply(false, true);
                maps.Colours = colours;
            }
            maps.BuildVeins = (seed, strengths, renderer) =>
            {
                // on the main thread: the groups' strengths, the character's skin as it is (its stretch: the face's left out, its
                // expressions and blinking stretch its triangles as much as its sliders do, some faces 2x round the eyes,
                // 20261102_053441), the rule pack's tables copied (the job reads them while the main thread goes on)
                float[] vertexStrength = VertexStrengths(input.Weights, r.BoneGroup, strengths);
                Vector3[] now = face ? null : Baked(renderer, input.Count);
                Dictionary<string, SkinVeinModel> veinRules = Copy(MaterialHooks.Engine?.Rules?.SkinVeins);
                Dictionary<string, SkinVeinPatternModel> patternRules = Copy(MaterialHooks.Engine?.Rules?.SkinVeinPatterns);
                int veinSize = VeinSize;
                bool dump = DumpVeins;
                // off it: the rest
                return log => BuildVeins(r.Data, input.Vertices, input.Normals, input.Uv, r.Props, vertexStrength, Stretch(now, input.Vertices, r.Data.Triangles),
                                         r.UnitsToMm, r.ColourMap, seed, part, veinRules, patternRules, veinSize, dump, log);
            };
        }

        // off the main thread (RegionJob): the region map's texels from the mesh's arrays; the lines to log collected
        private static RegionBuild BuildRegions(RegionInput input, List<string> log)
        {
            string part = input.Part;
            bool face = part == "face";
            int count = input.Count, boneCount = input.BoneNames.Length;
            Vector3[] vertices = input.Vertices, normals = input.Normals;
            Vector2[] uv = input.Uv;
            BoneWeight[] weights = input.Weights;
            List<SkinRegionModel> regions = input.Regions;

            // each bone's region (the first whose prefix matches) and whether it is a hand's or a foot's
            var boneProps = new Props[boneCount];
            var boneRegion = new string[boneCount];
            var limb = new int[boneCount];
            var boneGroup = new int[boneCount]; // its vein group (VeinGroups)
            var limbDiffers = new List<string>();
            for (int b = 0; b < boneCount; b++)
            {
                string name = input.BoneNames[b] ?? "";
                boneProps[b] = Props.Default;
                boneGroup[b] = GroupOf(null, part);
                foreach (SkinRegionModel r in regions)
                    if (r.Bones.Any(prefix => !string.IsNullOrEmpty(prefix) && name.StartsWith(prefix, StringComparison.Ordinal)))
                    {
                        boneRegion[b] = r.Name;
                        boneGroup[b] = GroupOf(r, part);
                        boneProps[b] = new Props
                        {
                            Sebum = (float)(r.Sebum ?? 0.0), Vellus = (float)(r.Vellus ?? 1.0), Follicles = (float)(r.Pores ?? r.Follicles ?? 20.0),
                            PoreSize = (float)(r.PoreSize ?? 0.08), Veins = (float)(r.Veins ?? 0.3),
                            Glabrous = (r.Glabrous ?? false) || (r.Mucosa ?? false), Mucus = r.Mucosa == true ? 1f : 0f,
                            StretchThin = (float)(r.StretchThinning ?? 0.0),
                            BloodLog = Mathf.Log(Mathf.Clamp((float)BloodOf(r), 0.25f, 4f), 2f),
                        };
                        break;
                    }
                if (!face)
                {
                    int byName = HandBone.IsMatch(name) ? 1 : FootBone.IsMatch(name) ? 2 : 0;
                    limb[b] = input.Limb != null && b < input.Limb.Length ? input.Limb[b] : byName;
                    if (input.Limb != null && limb[b] != byName)
                        limbDiffers.Add(name + " " + byName + "->" + limb[b]);
                }
            }
            if (!face)
                log.Add("Skin: " + part + " hands and feet of " + input.MeshName + " " + (input.Limb == null ? "by the bones' names (no anchors)" :
                        "by the game's anchors: " + limb.Count(x => x == 1) + " hand, " + limb.Count(x => x == 2) + " foot bones" +
                        (limbDiffers.Count == 0 ? ", as by the names" : "; not as by the names: " + string.Join(", ", limbDiffers.Take(16).ToArray()))) +
                        "; anchors " + (input.Anchors == null ? "none" : string.Join(" ", input.Anchors.Keys.ToArray())));
            else
                log.Add("Skin: face anchors of " + input.MeshName + ": " + (input.Anchors == null ? "none" : string.Join(" ", input.Anchors.Keys.ToArray())));

            // each vertex by its strongest bone; the body's up (hands' centroid minus feet's) for the palms and soles
            var props = new Props[count];
            var of = new int[count];
            var strongestBone = new int[count];
            Vector3 handSum = Vector3.zero, footSum = Vector3.zero;
            int hands = 0, feet = 0;
            for (int v = 0; v < count; v++)
            {
                BoneWeight w = weights[v];
                int strongest = w.boneIndex0;
                float top = w.weight0;
                if (w.weight1 > top) { top = w.weight1; strongest = w.boneIndex1; }
                if (w.weight2 > top) { top = w.weight2; strongest = w.boneIndex2; }
                if (w.weight3 > top) { strongest = w.boneIndex3; }
                bool known = strongest >= 0 && strongest < boneCount;
                strongestBone[v] = known ? strongest : -1;
                // 部位性质按骨骼权重混合（游戏蒙皮本来就这样）：交界是平滑过渡，不沿网格三角形成锯齿
                // （第一版只取权重最大的骨骼，脸上 T 区的边缘一块一块的，20261101_230412）
                props[v] = Blend(w, boneProps, boneCount);
                of[v] = known ? limb[strongest] : 0;
                if (of[v] == 1) { handSum += vertices[v]; hands++; }
                else if (of[v] == 2) { footSum += vertices[v]; feet++; }
            }
            int palms = 0, soles = 0;
            if (!face && hands >= 20 && feet >= 20)
            {
                // the body's up (the game's anchors, generality review K5), else the hands' centroid minus the feet's
                Vector3 up = BodyUp(input.Anchors ?? new Dictionary<string, Vector3>(), out Vector3 anchorUp) ? anchorUp : (handSum / hands - footSum / feet).normalized;
                for (int v = 0; v < count; v++)
                {
                    if (of[v] == 0)
                        continue;
                    float bare = Mathf.Clamp01((-Vector3.Dot(normals[v].normalized, up) - 0.35f) / 0.3f);
                    if (bare <= 0f)
                        continue;
                    Props p = props[v], g = Props.Bare;
                    props[v] = new Props
                    {
                        Sebum = Mathf.Lerp(p.Sebum, g.Sebum, bare), Vellus = Mathf.Lerp(p.Vellus, g.Vellus, bare),
                        Follicles = Mathf.Lerp(p.Follicles, 0f, bare), PoreSize = p.PoreSize, Veins = Mathf.Lerp(p.Veins, 0.1f, bare), // the palm's thick skin hides its veins
                        StretchThin = p.StretchThin, Mucus = p.Mucus, BloodLog = p.BloodLog,
                        Glabrous = bare > 0.5f,
                    };
                    if (bare > 0.5f) { if (of[v] == 1) palms++; else soles++; }
                }
            }

            // the mesh's units: measured from the skinning (MetresPerUnit, generality review K3), else guessed: a body about 1.6 high
            // in metres (decimetres if ten times that)
            float unitsToMm = 1000f;
            float height = input.Height;
            if (input.MetresPerUnit > 0f)
                unitsToMm = 1000f * input.MetresPerUnit;
            else if (!face && height > 8f)
                unitsToMm = 100f;

            // 2026-11-12: the face's blood by the game's anchors (FaceBlood), not by its bones
            if (face)
                FaceBlood(input, props, unitsToMm, log);
            else
                JointBlood(input, props, unitsToMm, log); // 2026-12-16: the knees' and the elbows' flush by the game's anchors

            // mucosa by the mesh's shape (profiles.skinMucosa): no hair, pores, oil or visible veins where it is
            float[] mucosaShare = MucosaByShape(input, unitsToMm, log, out float[] cleftShare, out float[] vulvaShare, out string vulvaBone);
            // 2026-11-12: the body's mucosa and cleft skin without their islands (docs/skin/私处与乳房.md 2.7)
            if (!face && mucosaShare != null)
                DropIslands(input, mucosaShare, unitsToMm, "mucosa", log);
            if (!face && cleftShare != null)
                DropIslands(input, cleftShare, unitsToMm, "cleft skin", log);
            if (mucosaShare != null)
                for (int v = 0; v < count; v++)
                {
                    float m = mucosaShare[v];
                    if (m <= 0f)
                        continue;
                    Props p = props[v];
                    p.MucosaShare = Mathf.Max(p.MucosaShare, m);
                    p.Vellus *= 1f - m;
                    p.Follicles *= 1f - m;
                    p.Veins *= 1f - m;
                    p.Sebum *= 1f - m;
                    p.Glabrous |= m > 0.5f;
                    props[v] = p;
                }
            // 2026-11-12 (docs/skin/私处与乳房.md 2.6): the vulva's cleft skin - the labia minora's outer faces, the labia majora's
            // inner faces: hairless (no follicles), thin, rich in vessels and in free sebaceous glands. No hair, pores or vellus; the
            // sebum of the T-zone (+1); the shader gives it the transitional tissue's colour and scattering
            // 2.12: the vulva's skin around it (the labia majora, the perineum): no pores drawn (the rules' groin: no follicles,
            // no hair effects), so the map's alpha carries its share with the cleft skin's (Encode)
            if (vulvaShare != null)
                for (int v = 0; v < count; v++)
                {
                    float w = vulvaShare[v];
                    if (w <= 0f)
                        continue;
                    Props p = props[v];
                    p.VulvaShare = Mathf.Max(p.VulvaShare, w);
                    p.Glabrous |= w > 0.3f;
                    props[v] = p;
                }
            if (cleftShare != null)
                for (int v = 0; v < count; v++)
                {
                    float c = cleftShare[v];
                    if (c <= 0f)
                        continue;
                    Props p = props[v];
                    p.CleftShare = Mathf.Max(p.CleftShare, c);
                    p.Vellus *= 1f - c;
                    p.Follicles *= 1f - c;
                    p.Sebum = Mathf.Lerp(p.Sebum, 1f, c * (1f - Mathf.Clamp01(p.MucosaShare)));
                    p.Glabrous |= c > 0.3f;
                    props[v] = p;
                }

            // drawn into texture space: per triangle its millimetres per texture unit; per texel the pores' chance in a
            // grid cell (follicles a mm^2 x a cell's area) and their radius in cells
            float cellsPerUv = face ? FaceCellsPerUv : BodyCellsPerUv;
            var map = new Color[Size * Size];
            var weightSum = new float[Size * Size];
            var low = new Color[Size * Size];
            var high = new Color[Size * Size];
            var mucosaMmPerTexel = new List<float>(); // the region map's millimetres a texel where mucosa is (the log, below)
            // 2026-11-11: the face's scale round the mouth (the lip lines, KKSUSkin.cginc KKSU_LipLines): the triangles inside the
            // mouth window the shader keeps the lips to (KKPNormals.cginc KKSU_SkinRegions: u within 0.1 of 0.5, v 0.22 - 0.34)
            var mouthMmPerUv = new List<float>();
            var skinMmPerUv = new List<float>();
            // 2026-11-12 (generality review K1): the mouth's texture rectangle from the mesh itself - the vertices within 25 mm of the
            // game's mouth anchor (a_n_mouth), their texture coordinates' bounds - not the original face's fixed window, which a mod
            // face laid out otherwise missed. The window above stays the fallback where no anchor is found
            Vector4 mouthRect = Vector4.zero;
            if (face && input.HasMouth)
            {
                float lo_u = 1f, hi_u = 0f, lo_v = 1f, hi_v = 0f;
                int near = 0;
                for (int v = 0; v < vertices.Length; v++)
                {
                    if ((vertices[v] - input.Mouth).magnitude * unitsToMm > 25f)
                        continue;
                    Vector2 w = Wrap(uv[v]);
                    lo_u = Mathf.Min(lo_u, w.x); hi_u = Mathf.Max(hi_u, w.x); lo_v = Mathf.Min(lo_v, w.y); hi_v = Mathf.Max(hi_v, w.y);
                    near++;
                }
                if (near >= 8 && hi_u > lo_u && hi_v > lo_v && hi_u - lo_u < 0.6f && hi_v - lo_v < 0.6f)
                    mouthRect = new Vector4((lo_u + hi_u) * 0.5f, (lo_v + hi_v) * 0.5f, (hi_u - lo_u) * 0.5f, (hi_v - lo_v) * 0.5f);
            }
            var scaleMap = new Color[ScaleSize * ScaleSize];
            var scaleWeight = new float[ScaleSize * ScaleSize];
            var vulvaMmPerUv = new List<float>(); // 2026-11-12: the cleft skin's rugae (KKPNormals.cginc KKSU_CleftRugae)
            foreach (int[] tris in input.Triangles)
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    float world = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]).magnitude * 0.5f * unitsToMm * unitsToMm;
                    WrapTriangle(uv[a], uv[b], uv[c], out Vector2 ua, out Vector2 ub, out Vector2 uc);
                    float texture = Mathf.Abs((ub.x - ua.x) * (uc.y - ua.y) - (uc.x - ua.x) * (ub.y - ua.y)) * 0.5f;
                    if (texture < 1e-12f || world <= 0f)
                        continue;
                    float mmPerUv = Mathf.Sqrt(world / texture);
                    skinMmPerUv.Add(mmPerUv);
                    float cellMm = mmPerUv / cellsPerUv;
                    if (mucosaShare != null && Mathf.Max(mucosaShare[a], Mathf.Max(mucosaShare[b], mucosaShare[c])) > 0.5f)
                        mucosaMmPerTexel.Add(mmPerUv / Size);
                    if (!face && (mucosaShare != null && Mathf.Max(mucosaShare[a], Mathf.Max(mucosaShare[b], mucosaShare[c])) > 0.3f ||
                                  cleftShare != null && Mathf.Max(cleftShare[a], Mathf.Max(cleftShare[b], cleftShare[c])) > 0.3f))
                        vulvaMmPerUv.Add(mmPerUv);
                    if (face)
                    {
                        Vector2 centre = (ua + ub + uc) / 3f;
                        if (mouthRect.z > 0f ? Mathf.Abs(centre.x - mouthRect.x) < mouthRect.z && Mathf.Abs(centre.y - mouthRect.y) < mouthRect.w
                                             : Mathf.Abs(centre.x - 0.5f) < 0.1f && centre.y > 0.22f && centre.y < 0.34f)
                            mouthMmPerUv.Add(mmPerUv);
                    }
                    Fill(map, weightSum, ua, ub, uc, Encode(props[a], cellMm), Encode(props[b], cellMm), Encode(props[c], cellMm), Size, default(Vector4), low, high);
                    // R the triangle's scale (one for its three corners), G each corner's blood (2026-11-12): interpolated
                    float octave = Mathf.Log(mmPerUv, 2f);
                    Fill(scaleMap, scaleWeight, ua, ub, uc, new Color(octave, props[a].BloodLog, 0f, 0f), new Color(octave, props[b].BloodLog, 0f, 0f),
                         new Color(octave, props[c].BloodLog, 0f, 0f), ScaleSize);
                }
            byte[] scaleBytes = ScaleTexels(scaleMap, scaleWeight);
            Color neutral = Encode(Props.Default, 0f);
            neutral.b = 0f;
            var filled = new bool[map.Length];
            for (int i = 0; i < map.Length; i++)
            {
                filled[i] = weightSum[i] > 0f;
                map[i] = filled[i] ? map[i] / weightSum[i] : neutral;
            }
            int overlapSettled = face ? 0 : OverlapSkinWins(map, weightSum, low, high); // the face as before (the mouth was right)
            if (overlapSettled > 0)
                log.Add("Skin: " + part + " region map (" + input.MeshName + "): " + overlapSettled + " texels where overlapping triangles disagreed on mucosa: the skin's kept");
            Dilate(map, filled, 6);
            // mucosa kept out of the 3 x 3 softening: the mucosa a mesh shows is often a strip a texel or two wide (a body's map has
            // about 1.5 mm a texel; the vulva's inner walls), and averaged with the skin beside it the strip's mucus fell to a third
            // and read as dry skin (the second test, 2026-11-03). Its edge stays soft from the vertices' shares
            var filmBefore = new float[map.Length];
            for (int i = 0; i < map.Length; i++)
                filmBefore[i] = map[i].r;
            Soften(map);
            const float mucusFrom = 2f / 3f; // film 1 (mucus 0) as the map holds it, (film + 1) / 3
            int mucosaTexels = 0;
            for (int i = 0; i < map.Length; i++)
                if (filmBefore[i] > mucusFrom)
                {
                    if (filmBefore[i] > map[i].r)
                        map[i].r = filmBefore[i];
                    if (map[i].r > (2.5f / 3f))
                        mucosaTexels++; // mucus over a half
                }
            if (mucosaShare != null)
            {
                mucosaMmPerTexel.Sort();
                log.Add("Skin: mucosa in the " + part + " region map (" + input.MeshName + "): " + mucosaTexels + " texels of mucus over a half" +
                        (mucosaMmPerTexel.Count > 0 ? ", " + mucosaMmPerTexel[mucosaMmPerTexel.Count / 2].ToString("0.00") + " mm a texel there (median over " +
                                                       mucosaMmPerTexel.Count + " triangles)" : ", no triangle of it in the map"));
            }
            // 2026-11-03: the mucosa at a finer scale, its own map over just the part of the texture it lies in. At 1.84 mm a texel
            // (the body's map round the vulva, a SAC uncensor) the labia's and the vestibule's mucosa - strips a few millimetres wide
            // - kept 234 texels of mucus over a half from 688 mucosa vertices, and read as the skin beside it (seen: the private
            // parts show no contrast with the skin). Its own map, DetailSize square over the mucosa's rectangle (a few of the main
            // map's texels round it), drawn as the main one from the same vertices but not softened; the shader reads it inside the
            // rectangle (KKSUSkin.cginc KKSU_SkinArea). Only where it is at least twice as fine
            byte[] detail = null;
            Vector4 detailRect = Vector4.zero;
            if (!face && mucosaShare != null)
            {
                float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
                foreach (int[] tris in input.Triangles)
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                        if (Mathf.Max(mucosaShare[a], Mathf.Max(mucosaShare[b], mucosaShare[c])) <= 0.05f)
                            continue;
                        foreach (int k in new[] { a, b, c })
                        {
                            Vector2 w = Wrap(uv[k]);
                            minX = Mathf.Min(minX, w.x); maxX = Mathf.Max(maxX, w.x);
                            minY = Mathf.Min(minY, w.y); maxY = Mathf.Max(maxY, w.y);
                        }
                    }
                float side = minX <= maxX ? Mathf.Max(maxX - minX, maxY - minY) + 12f / Size : 0f;
                if (side > 0f && side * Size * 2f <= DetailSize)
                {
                    detailRect = new Vector4(0.5f * (minX + maxX) - 0.5f * side, 0.5f * (minY + maxY) - 0.5f * side, side, side);
                    var dmap = new Color[DetailSize * DetailSize];
                    var dsum = new float[DetailSize * DetailSize];
                    var dlow = new Color[DetailSize * DetailSize];
                    var dhigh = new Color[DetailSize * DetailSize];
                    foreach (int[] tris in input.Triangles)
                        for (int t = 0; t + 2 < tris.Length; t += 3)
                        {
                            int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                            WrapTriangle(uv[a], uv[b], uv[c], out Vector2 ua, out Vector2 ub, out Vector2 uc);
                            if (Mathf.Max(ua.x, Mathf.Max(ub.x, uc.x)) < detailRect.x || Mathf.Min(ua.x, Mathf.Min(ub.x, uc.x)) > detailRect.x + side ||
                                Mathf.Max(ua.y, Mathf.Max(ub.y, uc.y)) < detailRect.y || Mathf.Min(ua.y, Mathf.Min(ub.y, uc.y)) > detailRect.y + side)
                                continue;
                            float world = Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]).magnitude * 0.5f * unitsToMm * unitsToMm;
                            float texture = Mathf.Abs((ub.x - ua.x) * (uc.y - ua.y) - (uc.x - ua.x) * (ub.y - ua.y)) * 0.5f;
                            if (texture < 1e-12f || world <= 0f)
                                continue;
                            float cellMm = Mathf.Sqrt(world / texture) / cellsPerUv;
                            Fill(dmap, dsum, ua, ub, uc, Encode(props[a], cellMm), Encode(props[b], cellMm), Encode(props[c], cellMm), DetailSize, detailRect, dlow, dhigh);
                        }
                    var dfilled = new bool[dmap.Length];
                    int detailMucus = 0;
                    for (int i = 0; i < dmap.Length; i++)
                    {
                        dfilled[i] = dsum[i] > 0f;
                        dmap[i] = dfilled[i] ? dmap[i] / dsum[i] : neutral;
                    }
                    int detailSettled = OverlapSkinWins(dmap, dsum, dlow, dhigh);
                    for (int i = 0; i < dmap.Length; i++)
                        if (dfilled[i] && dmap[i].r > 2.5f / 3f)
                            detailMucus++;
                    if (detailSettled > 0)
                        log.Add("Skin: mucosa detail map (" + input.MeshName + "): " + detailSettled + " texels where overlapping triangles disagreed on mucosa: the skin's kept");
                    Dilate(dmap, dfilled, 6, DetailSize);
                    detail = Rgba32(dmap);
                    float mmHere = mucosaMmPerTexel.Count > 0 ? mucosaMmPerTexel[mucosaMmPerTexel.Count / 2] * Size * side / DetailSize : 0f;
                    log.Add("Skin: mucosa detail map (" + input.MeshName + "): " + DetailSize + " x " + DetailSize + " over " +
                            (side * 100f).ToString("0.0") + " % of the texture's width at (" + detailRect.x.ToString("0.000") + ", " + detailRect.y.ToString("0.000") +
                            "): " + mmHere.ToString("0.00") + " mm a texel, " + detailMucus + " texels of mucus over a half");
                }
                else if (side > 0f)
                    log.Add("Skin: mucosa detail map (" + input.MeshName + "): none, its rectangle is " + (side * 100f).ToString("0.0") +
                            " % of the texture (no finer than the main map)");
            }

            // 调试图（皮肤调试视图 7）：每个顶点按权重最大骨骼的部位着色（不混合），手掌脚底白色，没归到部位的黑色
            var regionIndex = new Dictionary<string, int>();
            for (int i = 0; i < regions.Count; i++)
                regionIndex[regions[i].Name] = i;
            var vertexColour = new Color[count];
            for (int v = 0; v < count; v++)
            {
                int sb = strongestBone[v];
                string r = sb >= 0 ? boneRegion[sb] : null;
                Color c = Color.black;
                if (r != null && regionIndex.TryGetValue(r, out int index))
                    c = Color.HSVToRGB((index * 0.618034f) % 1f, 0.75f, 0.95f);
                if (props[v].Glabrous && !face && of[v] != 0)
                    c = Color.white;
                if (mucosaShare != null)
                    c = Color.Lerp(c, new Color(0.9f, 0f, 0.9f), mucosaShare[v]); // mucosa by shape: magenta, as debug view 3
                vertexColour[v] = c;
            }
            // only while debug view 7 shows it or view 9 saves it (4 MB of video memory a mesh, 16 MB of memory kept for the
            // vein maps' PNG): otherwise none
            Color[] colourMap = null;
            if (input.ColourMap)
            {
                colourMap = new Color[Size * Size];
                var colourWeight = new float[Size * Size];
                foreach (int[] tris in input.Triangles)
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                        Fill(colourMap, colourWeight, uv[a], uv[b], uv[c], vertexColour[a], vertexColour[b], vertexColour[c]);
                    }
                for (int i = 0; i < colourMap.Length; i++)
                    colourMap[i] = colourWeight[i] > 0f ? colourMap[i] / colourWeight[i] : Color.black;
            }

            // what was found: the regions and their vertices
            var perRegion = new Dictionary<string, int>();
            for (int v = 0; v < count; v++)
            {
                int sb = strongestBone[v];
                string r = sb >= 0 ? boneRegion[sb] ?? "(none)" : "(none)";
                perRegion[r] = perRegion.TryGetValue(r, out int n) ? n + 1 : 1;
            }
            // the bones that lead vertices no region names (to give them one in the rule pack)
            var unnamed = new Dictionary<string, int>();
            for (int v = 0; v < count; v++)
            {
                int sb = strongestBone[v];
                string bone = sb >= 0 ? input.BoneNames[sb] : null;
                if (bone != null && boneRegion[sb] == null)
                    unnamed[bone] = unnamed.TryGetValue(bone, out int n) ? n + 1 : 1;
            }
            if (unnamed.Count > 0)
                log.Add("Skin: " + part + " bones leading vertices of no region: " +
                        string.Join(", ", unnamed.OrderByDescending(p => p.Value).Take(24).Select(p => p.Key + " " + p.Value).ToArray()));
            log.Add("Skin: " + part + " region map from " + input.MeshName + " (" + count + " vertices, height " + height.ToString("0.00") +
                    " units, x" + unitsToMm + " mm): " + string.Join(", ", perRegion.Select(p => p.Key + " " + p.Value).ToArray()) +
                    (face ? "" : "; palms " + palms + ", soles " + soles + " vertices"));
            return new RegionBuild
            {
                Map = Rgba32(map), Colours = input.ColourTexture && colourMap != null ? Rgba32(colourMap) : null, ColourMap = colourMap,
                Detail = detail, DetailRect = detailRect,
                Props = props, BoneGroup = boneGroup, UnitsToMm = unitsToMm,
                Data = new MeshData { Name = input.MeshName, VertexCount = count, Bind = input.Bind, BoneNames = input.BoneNames, Triangles = input.Triangles,
                                      Anchors = input.Anchors },
                MucosaShare = mucosaShare,
                MouthMmPerUv = mouthMmPerUv.Count > 0 ? mouthMmPerUv.OrderBy(x => x).ElementAt(mouthMmPerUv.Count / 2) : 0f,
                SkinMmPerUv = skinMmPerUv.Count > 0 ? skinMmPerUv.OrderBy(x => x).ElementAt(skinMmPerUv.Count / 2) : 0f,
                MouthRect = mouthRect,
                Scale = scaleBytes,
                VulvaMmPerUv = vulvaMmPerUv.Count > 0 ? vulvaMmPerUv.OrderBy(x => x).ElementAt(vulvaMmPerUv.Count / 2) : 0f,
                VulvaBone = vulvaBone,
            };
        }

        // the scale map's texels: the triangles' octaves averaged, grown over the empty texture, smoothed (the shader blends the
        // beads' cells between octaves by it: no step), R (log2 - 4) / 12: 16 mm to 64 m a unit; 2026-11-12 G the dermis's blood
        // against skin.default's, (log2 + 1) / 2: half to twice (KKSU_SkinBloodColour). RG8, two bytes a texel
        private static byte[] ScaleTexels(Color[] scaleMap, float[] scaleWeight)
        {
            int n = scaleMap.Length;
            var filled = new bool[n];
            bool any = false;
            for (int i = 0; i < n; i++)
            {
                filled[i] = scaleWeight[i] > 0f;
                any |= filled[i];
                scaleMap[i] = filled[i] ? scaleMap[i] / scaleWeight[i] : Color.clear;
            }
            if (!any)
                return null;
            Dilate(scaleMap, filled, ScaleSize, ScaleSize);
            for (int pass = 0; pass < 3; pass++)
            {
                var next = new Color[n];
                for (int y = 0; y < ScaleSize; y++)
                    for (int x = 0; x < ScaleSize; x++)
                    {
                        Color sum = Color.clear;
                        for (int dy = -1; dy <= 1; dy++)
                            for (int dx = -1; dx <= 1; dx++)
                                sum += scaleMap[((y + dy + ScaleSize) % ScaleSize) * ScaleSize + (x + dx + ScaleSize) % ScaleSize];
                        next[y * ScaleSize + x] = sum / 9f;
                    }
                scaleMap = next;
            }
            var bytes = new byte[2 * n];
            for (int i = 0; i < n; i++)
            {
                bytes[2 * i] = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01((scaleMap[i].r - 4f) / 12f));
                bytes[2 * i + 1] = (byte)Mathf.RoundToInt(255f * Mathf.Clamp01((scaleMap[i].g + 1f) * 0.5f));
            }
            return bytes;
        }

        // ---- 黏膜按网格的形状定位（规则包 profiles.skinMucosa，docs/skin/黏膜.md）。之前只按骨骼：私处黏膜在 9 种身体网格上分到
        // 2 - 908 个顶点（RT2 日志，2026-11-03），多数改版网格的私处顶点跟着腰、胯的骨骼走，整片按皮肤着色；908 那种又把肛门骨骼
        // 带着的肛周皮肤也算成了黏膜。黏膜长在开口的内侧：在一块地方（某根骨骼附近）里，绑定姿势下四周被网格自己围住的表面
        // 是黏膜，敞开的是皮肤，两者之间按程度过渡。每个顶点朝法线一侧的半球按余弦分布打一组固定方向的射线，在 reach 之内没
        // 碰到网格的比例就是它的“开阔度”
        private static readonly Vector3[] SkyRays = SkyDirections(48);

        // fixed directions over the hemisphere around +z, cosine-weighted (a Fibonacci spiral: even, no noise)
        private static Vector3[] SkyDirections(int n)
        {
            var dirs = new Vector3[n];
            for (int i = 0; i < n; i++)
            {
                float u = (i + 0.5f) / n, r = Mathf.Sqrt(u), phi = i * 2.39996323f;
                dirs[i] = new Vector3(r * Mathf.Cos(phi), r * Mathf.Sin(phi), Mathf.Sqrt(1f - u));
            }
            return dirs;
        }

        private static float Smooth(float e0, float e1, float x)
        {
            float t = Mathf.Clamp01((x - e0) / Mathf.Max(e1 - e0, 1e-6f));
            return t * t * (3f - 2f * t);
        }

        // the mesh's triangles near a place in a grid of cubes; a ray walks the cubes it crosses (Amanatides, Woo 1987) and asks
        // only whether it meets any triangle (both sides) within its reach
        private sealed class TriangleGrid
        {
            private readonly Vector3[] _v;
            private readonly List<int> _tris = new List<int>(); // a, b, c
            private readonly Vector3 _min;
            private readonly float _cell;
            private readonly int _n;
            private readonly List<int>[] _cells;
            private int[] _stamp;
            private int _mark;

            public TriangleGrid(Vector3[] vertices, int[][] triangles, Vector3 centre, float range, float cell)
            {
                _v = vertices;
                _cell = cell;
                _n = Mathf.Clamp(Mathf.CeilToInt(2f * range / cell), 1, 96);
                _cell = 2f * range / _n;
                _min = centre - Vector3.one * range;
                _cells = new List<int>[_n * _n * _n];
                float r2 = range * range;
                foreach (int[] list in triangles)
                    for (int t = 0; t + 2 < list.Length; t += 3)
                    {
                        int a = list[t], b = list[t + 1], c = list[t + 2];
                        if ((vertices[a] - centre).sqrMagnitude > r2 && (vertices[b] - centre).sqrMagnitude > r2 && (vertices[c] - centre).sqrMagnitude > r2)
                            continue;
                        int index = _tris.Count / 3;
                        _tris.Add(a);
                        _tris.Add(b);
                        _tris.Add(c);
                        Vector3 lo = Vector3.Min(vertices[a], Vector3.Min(vertices[b], vertices[c])) - _min;
                        Vector3 hi = Vector3.Max(vertices[a], Vector3.Max(vertices[b], vertices[c])) - _min;
                        int x0 = Cell(lo.x), y0 = Cell(lo.y), z0 = Cell(lo.z), x1 = Cell(hi.x), y1 = Cell(hi.y), z1 = Cell(hi.z);
                        for (int z = z0; z <= z1; z++)
                            for (int y = y0; y <= y1; y++)
                                for (int x = x0; x <= x1; x++)
                                {
                                    int k = (z * _n + y) * _n + x;
                                    (_cells[k] ?? (_cells[k] = new List<int>())).Add(index);
                                }
                    }
                _stamp = new int[_tris.Count / 3];
            }

            public int Triangles => _tris.Count / 3;

            private int Cell(float x) => Mathf.Clamp(Mathf.FloorToInt(x / _cell), 0, _n - 1);

            public bool Blocked(Vector3 o, Vector3 d, float near, float far)
            {
                if (++_mark == int.MaxValue)
                {
                    Array.Clear(_stamp, 0, _stamp.Length);
                    _mark = 1;
                }
                Vector3 p = o - _min;
                int x = Mathf.FloorToInt(p.x / _cell), y = Mathf.FloorToInt(p.y / _cell), z = Mathf.FloorToInt(p.z / _cell);
                if (x < 0 || y < 0 || z < 0 || x >= _n || y >= _n || z >= _n)
                    return false;
                int sx = d.x > 0f ? 1 : -1, sy = d.y > 0f ? 1 : -1, sz = d.z > 0f ? 1 : -1;
                float tx = Mathf.Abs(d.x) > 1e-9f ? ((x + (sx > 0 ? 1 : 0)) * _cell - p.x) / d.x : float.MaxValue;
                float ty = Mathf.Abs(d.y) > 1e-9f ? ((y + (sy > 0 ? 1 : 0)) * _cell - p.y) / d.y : float.MaxValue;
                float tz = Mathf.Abs(d.z) > 1e-9f ? ((z + (sz > 0 ? 1 : 0)) * _cell - p.z) / d.z : float.MaxValue;
                float dx = Mathf.Abs(d.x) > 1e-9f ? _cell / Mathf.Abs(d.x) : float.MaxValue;
                float dy = Mathf.Abs(d.y) > 1e-9f ? _cell / Mathf.Abs(d.y) : float.MaxValue;
                float dz = Mathf.Abs(d.z) > 1e-9f ? _cell / Mathf.Abs(d.z) : float.MaxValue;
                while (true)
                {
                    List<int> list = _cells[(z * _n + y) * _n + x];
                    if (list != null)
                        foreach (int t in list)
                        {
                            if (_stamp[t] == _mark)
                                continue;
                            _stamp[t] = _mark;
                            if (Meets(o, d, _v[_tris[3 * t]], _v[_tris[3 * t + 1]], _v[_tris[3 * t + 2]], near, far))
                                return true;
                        }
                    if (tx < ty && tx < tz)
                    {
                        if (tx > far)
                            return false;
                        x += sx;
                        tx += dx;
                        if (x < 0 || x >= _n)
                            return false;
                    }
                    else if (ty < tz)
                    {
                        if (ty > far)
                            return false;
                        y += sy;
                        ty += dy;
                        if (y < 0 || y >= _n)
                            return false;
                    }
                    else
                    {
                        if (tz > far)
                            return false;
                        z += sz;
                        tz += dz;
                        if (z < 0 || z >= _n)
                            return false;
                    }
                }
            }

            // Moller, Trumbore 1997: whether the ray meets the triangle (either side) between near and far
            private static bool Meets(Vector3 o, Vector3 d, Vector3 a, Vector3 b, Vector3 c, float near, float far)
            {
                Vector3 e1 = b - a, e2 = c - a;
                Vector3 q = Vector3.Cross(d, e2);
                float det = Vector3.Dot(e1, q);
                if (Mathf.Abs(det) < 1e-12f)
                    return false;
                float inv = 1f / det;
                Vector3 s = o - a;
                float u = Vector3.Dot(s, q) * inv;
                if (u < 0f || u > 1f)
                    return false;
                Vector3 r = Vector3.Cross(s, e1);
                float v = Vector3.Dot(d, r) * inv;
                if (v < 0f || u + v > 1f)
                    return false;
                float t = Vector3.Dot(e2, r) * inv;
                return t > near && t < far;
            }
        }

        // each vertex's share of mucosa by the places the rule packs name for this part (0 elsewhere); the lines to log collected,
        // and with debug view 9 each place's vertices saved as a PLY (red the mucosa's share, green how open, grey outside it)
        // 2026-11-12 (docs/skin/私处与乳房.md 2.7): the shape test leaves a few small patches of mucosa or cleft skin apart from the
        // rest - single vertices in a fold of the clitoral hood, a few millimetres across - which the tissue's colour and flush
        // turned into red specks (RT2 batch 2). The skin turns into mucosa along one continuous line (on the labia minora), never in
        // islands: the patches are the test's errors and are dropped. Connected over the mesh's triangles where the share is above
        // 0.02, vertices at one place welded (the UV seams split a mesh's vertices); a patch whose area (each vertex a third of its
        // triangles', times its share) is under 6 mm^2 goes (estimate: the vestibule and the labia minora's inner faces are some
        // hundreds)
        private static void DropIslands(RegionInput input, float[] share, float unitsToMm, string what, List<string> log)
        {
            const float floor = 0.02f, minMm2 = 6f;
            Vector3[] vertices = input.Vertices;
            int n = Math.Min(share.Length, vertices.Length);
            var parent = new int[n];
            for (int v = 0; v < n; v++)
                parent[v] = v;
            int Find(int v)
            {
                while (parent[v] != v)
                {
                    parent[v] = parent[parent[v]];
                    v = parent[v];
                }
                return v;
            }
            void Union(int a, int b)
            {
                a = Find(a);
                b = Find(b);
                if (a != b)
                    parent[a] = b;
            }
            var at = new Dictionary<Vector3Int, int>();
            for (int v = 0; v < n; v++)
            {
                if (share[v] <= floor)
                    continue;
                Vector3 q = vertices[v] * unitsToMm * 100f; // 0.01 mm
                var key = new Vector3Int(Mathf.RoundToInt(q.x), Mathf.RoundToInt(q.y), Mathf.RoundToInt(q.z));
                if (at.TryGetValue(key, out int other))
                    Union(v, other);
                else
                    at[key] = v;
            }
            var area = new float[n];
            if (input.Triangles != null)
                foreach (int[] tris in input.Triangles)
                {
                    if (tris == null)
                        continue;
                    for (int t = 0; t + 2 < tris.Length; t += 3)
                    {
                        int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                        if (a >= n || b >= n || c >= n)
                            continue;
                        bool ia = share[a] > floor, ib = share[b] > floor, ic = share[c] > floor;
                        if (!ia && !ib && !ic)
                            continue;
                        float mm2 = 0.5f * Vector3.Cross(vertices[b] - vertices[a], vertices[c] - vertices[a]).magnitude * unitsToMm * unitsToMm / 3f;
                        area[a] += mm2;
                        area[b] += mm2;
                        area[c] += mm2;
                        if (ia && ib) Union(a, b);
                        if (ib && ic) Union(b, c);
                        if (ia && ic) Union(a, c);
                    }
                }
            var total = new Dictionary<int, float>();
            for (int v = 0; v < n; v++)
                if (share[v] > floor)
                {
                    int r = Find(v);
                    total.TryGetValue(r, out float sum);
                    total[r] = sum + area[v] * share[v];
                }
            int dropped = 0, kept = 0;
            float droppedMm2 = 0f;
            foreach (KeyValuePair<int, float> island in total)
                if (island.Value < minMm2) { dropped++; droppedMm2 += island.Value; }
                else kept++;
            if (dropped == 0)
                return;
            for (int v = 0; v < n; v++)
                if (share[v] > 0f && (share[v] <= floor || total[Find(v)] < minMm2))
                    share[v] = share[v] <= floor ? share[v] : 0f;
            log.Add("Skin: " + what + " (" + input.MeshName + "): " + dropped + " islands under " + minMm2 + " mm^2 dropped (" +
                    droppedMm2.ToString("0.0") + " mm^2 in all), " + kept + " kept");
        }

        // cleft (2026-11-12, the body's places only): the skin still enclosed past the mucosa's upper threshold - in the vulva the labia
        // minora's outer faces and the labia majora's inner faces (openness from the place's upper threshold to 0.45 above it, an
        // estimate: next to a cleft's rim the outer surface is 1.0, its walls' top 0.35 - 0.46; 0.35 at first, batch 4 0.45 to take
        // in more of the labia majora's inner slopes, where the pigment fades out), 0..1 per vertex
        // vulva (2026-11-12, 2.12, the body's places only): the skin around the place's centre whatever its shape - all of it
        // within 22 mm, fading out by 45 mm (an estimate: the labia majora some 2 - 3 cm wide each, the perineum behind)
        private static float[] MucosaByShape(RegionInput input, float unitsToMm, List<string> log, out float[] cleft, out float[] vulva,
                                             out string vulvaBone)
        {
            cleft = null;
            vulva = null;
            vulvaBone = null;
            if (input.Mucosa == null || input.Mucosa.Count == 0)
                return null;
            float mm = 1f / unitsToMm;
            Vector3[] vertices = input.Vertices, normals = input.Normals;
            Dictionary<string, Vector3> bonePos = BonePositions(new MeshData { Bind = input.Bind, BoneNames = input.BoneNames, Anchors = input.Anchors });
            Frame(bonePos, vertices, input.Part, mm, out Vector3 up, out Vector3 left, out Vector3 front, out bool frontChecked);
            var share = new float[input.Count];
            if (input.Part != "face")
            {
                cleft = new float[input.Count];
                vulva = new float[input.Count];
            }
            bool any = false;
            foreach (SkinMucosaModel zone in input.Mucosa)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                string centreBone = zone.Centre?.FirstOrDefault(b => b != null && bonePos.ContainsKey(b));
                if (centreBone == null)
                {
                    log.Add("Skin: mucosa " + zone.Name + " (" + input.Part + ", " + input.MeshName + "): none of its centre bones (" +
                            string.Join(", ", (zone.Centre ?? new List<string>()).ToArray()) + "), left as skin");
                    continue;
                }
                Vector3 centre = bonePos[centreBone];
                float radius = (float)(zone.Radius ?? 40.0) * mm, band = (float)(zone.Band ?? 0.0) * mm, reach = (float)(zone.Reach ?? 30.0) * mm;
                float open0 = zone.Openness != null && zone.Openness.Count >= 2 ? (float)zone.Openness[0] : 0.15f;
                float open1 = zone.Openness != null && zone.Openness.Count >= 2 ? (float)zone.Openness[1] : 0.35f;
                // past a bone along an axis (the vulva in front of the anus); the bone missing: the place left as skin
                bool limited = zone.Beyond != null && zone.Beyond.Count >= 2;
                Vector3 limitAt = Vector3.zero, limitAxis = Vector3.zero;
                float limitMargin = 0f;
                if (limited)
                {
                    string axis = zone.Beyond[1]?.Trim().ToLowerInvariant();
                    limitAxis = axis == "front" ? front : axis == "back" ? -front : axis == "up" ? up : axis == "down" ? -up : Vector3.zero;
                    if (!bonePos.TryGetValue(zone.Beyond[0] ?? "", out limitAt) || limitAxis == Vector3.zero)
                    {
                        log.Add("Skin: mucosa " + zone.Name + " (" + input.Part + ", " + input.MeshName + "): no " + zone.Beyond[0] + " or axis " + axis +
                                ", left as skin");
                        continue;
                    }
                    if (zone.Beyond.Count >= 3)
                        float.TryParse(zone.Beyond[2], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out limitMargin);
                    limitMargin *= mm;
                }
                if (vulva != null && vulvaBone == null)
                    vulvaBone = centreBone; // the shader's pigment around it (2.17)
                if (vulva != null)
                    for (int v = 0; v < vertices.Length && v < vulva.Length; v++)
                    {
                        float w = 1f - Smooth(22f * mm, 45f * mm, (vertices[v] - centre).magnitude);
                        if (w > vulva[v])
                            vulva[v] = w;
                    }
                // the vertices of the place, each with how far inside it is (its edges fade over their last fifth)
                var inside = new List<int>();
                var weight = new List<float>();
                for (int v = 0; v < vertices.Length; v++)
                {
                    Vector3 d = vertices[v] - centre;
                    float dist = d.magnitude;
                    if (dist >= radius)
                        continue;
                    float w = 1f - Smooth(0.8f * radius, radius, dist);
                    if (band > 0f)
                    {
                        float across = Mathf.Abs(Vector3.Dot(d, left));
                        if (across >= band)
                            continue;
                        w *= 1f - Smooth(0.8f * band, band, across);
                    }
                    if (limited)
                    {
                        float past = Vector3.Dot(vertices[v] - limitAt, limitAxis) - limitMargin;
                        if (past <= 0f)
                            continue;
                        w *= Smooth(0f, 2f * mm, past);
                    }
                    if (w > 1e-3f && normals[v].sqrMagnitude > 1e-12f)
                    {
                        inside.Add(v);
                        weight.Add(w);
                    }
                }
                if (inside.Count == 0)
                {
                    log.Add("Skin: mucosa " + zone.Name + " (" + input.Part + ", " + input.MeshName + "): no vertices there (centre " + centreBone + ")");
                    continue;
                }
                var grid = new TriangleGrid(vertices, input.Triangles, centre, radius + reach, Mathf.Max(reach / 8f, 2f * mm));
                var openness = new float[inside.Count];
                int mucosa = 0;
                for (int i = 0; i < inside.Count; i++)
                {
                    int v = inside[i];
                    Vector3 n = normals[v].normalized;
                    Vector3 t = Vector3.Cross(Mathf.Abs(n.y) < 0.99f ? Vector3.up : Vector3.right, n).normalized;
                    Vector3 b = Vector3.Cross(n, t);
                    Vector3 o = vertices[v] + n * (0.3f * mm);
                    int open = 0;
                    foreach (Vector3 r in SkyRays)
                        if (!grid.Blocked(o, t * r.x + b * r.y + n * r.z, 0.2f * mm, reach))
                            open++;
                    openness[i] = open / (float)SkyRays.Length;
                }
                // 2026-11-12 (docs/skin/私处与乳房.md 2.7): the openness smoothed over 1.5 mm of the surface before it is split. It is a
                // measure of the shape and should not change over less than a millimetre or two, but per vertex it does - 48 rays
                // over an uneven mesh: single vertices deep in the grooves beside the clitoral hood fell below the threshold, and
                // the mucosa came out in ragged specks along them, dyed red by its colour and flush (RT2 batch 3, debug view 3:
                // streaks of magenta in the grooves' cleft skin). Weighted by distance ((1 - (d / R)^2)^2), only the vertices facing
                // the same way (normals within 60 degrees: not the wall across a narrow cleft). A strip of mucosa a few
                // vertices wide keeps its openness; a vertex's lone dip goes
                {
                    const float radiusMm = 1.5f;
                    float r2 = radiusMm * mm * radiusMm * mm;
                    var smooth = new float[inside.Count];
                    for (int i = 0; i < inside.Count; i++)
                    {
                        Vector3 pi = vertices[inside[i]], ni = normals[inside[i]].normalized;
                        float sum = 0f, total = 0f;
                        for (int j = 0; j < inside.Count; j++)
                        {
                            float d2 = (vertices[inside[j]] - pi).sqrMagnitude;
                            if (d2 >= r2 || Vector3.Dot(ni, normals[inside[j]].normalized) < 0.5f)
                                continue;
                            float k = 1f - d2 / r2;
                            k *= k;
                            sum += k * openness[j];
                            total += k;
                        }
                        smooth[i] = total > 0f ? sum / total : openness[i];
                    }
                    openness = smooth;
                }
                for (int i = 0; i < inside.Count; i++)
                {
                    int v = inside[i];
                    float m = (1f - Smooth(open0, open1, openness[i])) * weight[i];
                    if (cleft != null)
                    {
                        float c = Smooth(open0, open1, openness[i]) * (1f - Smooth(open1, open1 + 0.45f, openness[i])) * weight[i];
                        if (c > cleft[v])
                            cleft[v] = c;
                    }
                    if (m > share[v])
                        share[v] = m;
                    if (m > 0.5f)
                        mucosa++;
                }
                any |= mucosa > 0;
                float[] sorted = openness.OrderBy(x => x).ToArray();
                // where the place's bones are (the rig's bind pose, mm along front, up, left from the centre): to check the rule's
                // numbers against the mesh
                string where = string.Join(", ", new[] { "cf_s_ana", "cf_j_ana", "cf_j_kokan", "cf_J_Vagina_root", "cf_J_MouthCavity", "cf_J_NoseBase" }
                    .Where(name => name != centreBone && bonePos.ContainsKey(name))
                    .Select(name => name + " (" + (Vector3.Dot(bonePos[name] - centre, front) * unitsToMm).ToString("0") + ", " +
                                    (Vector3.Dot(bonePos[name] - centre, up) * unitsToMm).ToString("0") + ", " +
                                    (Vector3.Dot(bonePos[name] - centre, left) * unitsToMm).ToString("0") + ")").ToArray());
                log.Add("Skin: mucosa " + zone.Name + " (" + input.Part + ", " + input.MeshName + ", centre " + centreBone + "): " + inside.Count +
                        " vertices looked at, " + mucosa + " mucosa; openness 10% " + sorted[sorted.Length / 10].ToString("0.00") + ", median " +
                        sorted[sorted.Length / 2].ToString("0.00") + ", 90% " + sorted[sorted.Length * 9 / 10].ToString("0.00") + "; " + grid.Triangles +
                        " triangles, " + watch.ElapsedMilliseconds + " ms" + (frontChecked ? "" : "; front not checked") +
                        (where.Length > 0 ? "; bones (front, up, left mm): " + where : ""));
                // saved once per place and mesh in every run (a few hundred kB; debug view 9 every time): the split checked on the
                // mesh itself, offline, until it was seen in the game
                bool first;
                lock (MucosaDumped)
                    first = MucosaDumped.Add(zone.Name + "|" + input.MeshName + "|" + input.Count);
                if (input.Dump || first)
                    DumpMucosa(input, zone.Name, centre, radius * 1.5f, inside, openness, share);
            }
            return any ? share : null;
        }

        private static readonly HashSet<string> MucosaDumped = new HashSet<string>();

        // debug view 9: a place's vertices within reach of its centre as a PLY (KKS_RTBridge_dump), red the mucosa's share, green
        // how open (grey: outside the place), with the triangles among them: to look at the split on the mesh itself
        private static void DumpMucosa(RegionInput input, string name, Vector3 centre, float range, List<int> inside, float[] openness, float[] share)
        {
            try
            {
                var index = new Dictionary<int, int>();
                var lines = new List<string>();
                var opennessOf = new Dictionary<int, float>();
                for (int i = 0; i < inside.Count; i++)
                    opennessOf[inside[i]] = openness[i];
                for (int v = 0; v < input.Vertices.Length; v++)
                {
                    if ((input.Vertices[v] - centre).magnitude > range)
                        continue;
                    index[v] = index.Count;
                    bool looked = opennessOf.TryGetValue(v, out float open);
                    int r = looked ? Mathf.RoundToInt(255f * share[v]) : 128, g = looked ? Mathf.RoundToInt(255f * open) : 128, b = looked ? 0 : 128;
                    Vector3 p = input.Vertices[v];
                    lines.Add(p.x.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + " " +
                              p.y.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + " " +
                              p.z.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + " " + r + " " + g + " " + b);
                }
                var faces = new List<string>();
                foreach (int[] list in input.Triangles)
                    for (int t = 0; t + 2 < list.Length; t += 3)
                        if (index.TryGetValue(list[t], out int a) && index.TryGetValue(list[t + 1], out int b) && index.TryGetValue(list[t + 2], out int c))
                            faces.Add("3 " + a + " " + b + " " + c);
                string folder = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "KKS_RTBridge_dump");
                System.IO.Directory.CreateDirectory(folder);
                var text = new System.Text.StringBuilder();
                text.Append("ply\nformat ascii 1.0\nelement vertex " + index.Count + "\nproperty float x\nproperty float y\nproperty float z\n" +
                            "property uchar red\nproperty uchar green\nproperty uchar blue\nelement face " + faces.Count +
                            "\nproperty list uchar int vertex_indices\nend_header\n");
                foreach (string line in lines)
                    text.Append(line).Append('\n');
                foreach (string face in faces)
                    text.Append(face).Append('\n');
                System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "skin_mucosa_" + Safe(name) + "_" + Safe(input.MeshName) + "_" + input.Count + ".ply"),
                                            text.ToString());
            }
            catch (Exception)
            {
            }
        }

        // ---- 皮下浅静脉（规则包 profiles.skinVeins，skin-veins.yaml）：身体贴图坐标里的静脉图。
        // RGBA8：R 静脉强度（到静脉线的距离按高斯衰减，宽度 = 半径 + 深度）x 部位可见度，G 深度（毫米 / 4）。
        // 每条静脉的点在骨骼上（或两根骨骼之间），朝肢体某一侧；绑定姿势下从那里沿该侧找到皮肤表面（附近最外层的顶点），
        // 每 5 mm 插一个点贴着曲面走；左右各画一条。像素的三维位置由网格光栅化进贴图得到，按 1 cm 的格子只算静脉附近的像素
        private struct VeinSeg
        {
            public Vector3 A, B, Side;
            public float Width, Depth, Strength;
            public int Vein; // which one (the diagnostics)
        }

        // 调试视图 9 打开时生成：把静脉图和部位颜色图存成 PNG（BepInEx\KKS_RTBridge_dump），在贴图坐标里核对
        internal static bool DumpVeins;
        // 调试视图 7（部位颜色）打开时：部位颜色图（平时不建，省显存）
        internal static bool ShowRegions;
        // 静脉图的尺寸（显存档位：低档 512，其余 1024；SkinScattering 每帧设）
        internal static int VeinSize = Size;
        private int _veinSizeBuilt = Size;
        // a character's vein maps given back when it has not been seen this long (seconds); built again when it comes back
        private const float VeinsKeptSeconds = 60f;
        private float _veinsSweptAt;
        private readonly HashSet<int> _renderersSeen = new HashSet<int>(); // this frame's (the liquids of the others given back)
        // [Skin] SkinEffects liquids as liquid: its painted liquids handed to the skin's shader (SkinEffectsLiquids)
        internal static bool SweatDropsAsWater = true;
        internal static bool NippleRelief = true; // [Skin] Areola enhancement and Nipple relief (SkinScattering.cs): off, no measuring
        internal static bool NippleBake = true; // [Skin] Nipple relief baked (SkinScattering.cs)
        internal static bool LipLines = true; // [Skin] Lip lines (SkinScattering.cs)

        private static bool Resolve(string bone, string suffix, Dictionary<string, Vector3> bonePos, out Vector3 position)
        {
            if (bonePos.TryGetValue(bone + suffix, out position))
                return true;
            return bonePos.TryGetValue(bone, out position);
        }

        // the mesh's vertices in 16 mm cells: a ray looks only at the cells along it (every vertex for every ray took a body's
        // vein map 6 s, a freeze when a character came or a vein slider moved). One a vein job, with its scratch lists: they were
        // static, shared by the two jobs running at once, and a body's map failed now and then with "Collection was modified"
        // (3 in the second probe, 2026-11-03; the face's veins take no rays)
        private sealed class VertexGrid
        {
            public readonly Vector3[] Vertices;
            public readonly float Cell;
            // the skin along a ray from inside the limb: where it first leaves the skin. The vertices near the ray, nearest
            // first; the first cluster is this limb's surface (a gap over 15 mm is another part: the other thigh, the shoulder)
            public readonly List<KeyValuePair<float, int>> Hits = new List<KeyValuePair<float, int>>();
            public readonly List<int> NearVertices = new List<int>();
            private readonly Dictionary<long, List<int>> _cells = new Dictionary<long, List<int>>();
            private readonly int[] _stamp;
            private int _mark;
            // 2026-11-12 (generality review K14): the triangles, for exact crossings (SurfaceAlong): flat index list, per vertex
            // its triangles (CSR), a stamp per triangle; Reach: cells round the ray's to look in, so that a triangle the ray
            // crosses has a vertex there however coarse the mesh (a vertex lies within its longest edge of the crossing)
            public int[] Tris;
            public int[] TriStart, TriOf;
            private int[] _triStamp;
            public int Reach = 1;
            public readonly List<int> NearTriangles = new List<int>();

            public void SetTriangles(int[][] submeshes)
            {
                if (submeshes == null)
                    return;
                int total = 0;
                foreach (int[] sub in submeshes)
                    total += sub != null ? sub.Length - sub.Length % 3 : 0;
                Tris = new int[total];
                int at = 0;
                foreach (int[] sub in submeshes)
                    if (sub != null)
                    {
                        Array.Copy(sub, 0, Tris, at, sub.Length - sub.Length % 3);
                        at += sub.Length - sub.Length % 3;
                    }
                int count = Vertices.Length;
                TriStart = new int[count + 1];
                float longest = 0f;
                for (int t = 0; t + 2 < Tris.Length; t += 3)
                {
                    int a = Tris[t], b = Tris[t + 1], c = Tris[t + 2];
                    if (a >= count || b >= count || c >= count)
                        continue;
                    TriStart[a + 1]++;
                    TriStart[b + 1]++;
                    TriStart[c + 1]++;
                    longest = Mathf.Max(longest, Mathf.Max((Vertices[a] - Vertices[b]).sqrMagnitude,
                                                           Mathf.Max((Vertices[b] - Vertices[c]).sqrMagnitude, (Vertices[c] - Vertices[a]).sqrMagnitude)));
                }
                for (int v = 0; v < count; v++)
                    TriStart[v + 1] += TriStart[v];
                TriOf = new int[TriStart[count]];
                var fill = (int[])TriStart.Clone();
                for (int t = 0; t + 2 < Tris.Length; t += 3)
                {
                    int a = Tris[t], b = Tris[t + 1], c = Tris[t + 2];
                    if (a >= count || b >= count || c >= count)
                        continue;
                    TriOf[fill[a]++] = t;
                    TriOf[fill[b]++] = t;
                    TriOf[fill[c]++] = t;
                }
                _triStamp = new int[Tris.Length / 3 + 1];
                Reach = Mathf.Clamp(Mathf.CeilToInt(Mathf.Sqrt(longest) / Cell), 1, 4);
            }

            // the triangles round the vertices Near found (each once)
            public void TrianglesOf(List<int> vertices, List<int> found)
            {
                found.Clear();
                if (TriOf == null)
                    return;
                if (++_triMark == int.MaxValue)
                {
                    Array.Clear(_triStamp, 0, _triStamp.Length);
                    _triMark = 1;
                }
                foreach (int v in vertices)
                    for (int k = TriStart[v]; k < TriStart[v + 1]; k++)
                    {
                        int t = TriOf[k];
                        if (_triStamp[t / 3] == _triMark)
                            continue;
                        _triStamp[t / 3] = _triMark;
                        found.Add(t);
                    }
            }

            private int _triMark;

            public VertexGrid(Vector3[] vertices, float cell)
            {
                Vertices = vertices;
                Cell = cell;
                _stamp = new int[vertices.Length];
                for (int v = 0; v < vertices.Length; v++)
                {
                    long key = Key(vertices[v]);
                    if (!_cells.TryGetValue(key, out List<int> list))
                        _cells[key] = list = new List<int>();
                    list.Add(v);
                }
            }

            private long Key(Vector3 p) => Key(Mathf.FloorToInt(p.x / Cell), Mathf.FloorToInt(p.y / Cell), Mathf.FloorToInt(p.z / Cell));
            private static long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);

            // every vertex in the cells within Reach cells of the ray's points (each once), up to far along it
            public void Near(Vector3 q, Vector3 s, float far, List<int> found)
            {
                found.Clear();
                if (++_mark == int.MaxValue)
                {
                    Array.Clear(_stamp, 0, _stamp.Length);
                    _mark = 1;
                }
                float step = 0.5f * Cell;
                long last = long.MinValue;
                for (float at = 0f; at <= far + step; at += step)
                {
                    Vector3 p = q + s * at;
                    int cx = Mathf.FloorToInt(p.x / Cell), cy = Mathf.FloorToInt(p.y / Cell), cz = Mathf.FloorToInt(p.z / Cell);
                    long centre = Key(cx, cy, cz);
                    if (centre == last)
                        continue;
                    last = centre;
                    for (int dx = -Reach; dx <= Reach; dx++)
                        for (int dy = -Reach; dy <= Reach; dy++)
                            for (int dz = -Reach; dz <= Reach; dz++)
                            {
                                if (!_cells.TryGetValue(Key(cx + dx, cy + dy, cz + dz), out List<int> list))
                                    continue;
                                foreach (int v in list)
                                    if (_stamp[v] != _mark)
                                    {
                                        _stamp[v] = _mark;
                                        found.Add(v);
                                    }
                            }
                }
            }
        }

        // normal: the skin's there (its vertices' near the exit, outwards along the ray), across which a texel's distance from
        // the vein is measured (the ray's own direction leaves the skin at a slant where it comes from deep inside: 20261102_042904)
        private static bool SurfaceAlong(Vector3 q, Vector3 s, VertexGrid grid, Vector3[] normals, float mm, out Vector3 point, out Vector3 normal)
        {
            point = q;
            normal = s;
            List<KeyValuePair<float, int>> hits = grid.Hits;
            List<int> near = grid.NearVertices;
            Vector3[] vertices = grid.Vertices;
            grid.Near(q, s, 150f * mm, near);
            // 2026-11-12 (generality review K14): where the ray leaves the skin exactly, against the mesh's triangles (the first
            // crossing outwards: the ray starts inside this limb); the vertices near the ray below only where the mesh has no
            // triangles there (they assumed the vanilla body's vertex spacing)
            if (grid.Tris != null)
            {
                List<int> tris = grid.NearTriangles;
                grid.TrianglesOf(near, tris);
                float best = float.MaxValue;
                int bestT = -1;
                float bestU = 0f, bestV = 0f;
                foreach (int t in tris)
                {
                    Vector3 a = vertices[grid.Tris[t]], e1 = vertices[grid.Tris[t + 1]] - a, e2 = vertices[grid.Tris[t + 2]] - a;
                    Vector3 pv = Vector3.Cross(s, e2);
                    float det = Vector3.Dot(e1, pv);
                    if (Mathf.Abs(det) < 1e-12f)
                        continue;
                    float inv = 1f / det;
                    Vector3 tv = q - a;
                    float u = Vector3.Dot(tv, pv) * inv;
                    if (u < 0f || u > 1f)
                        continue;
                    Vector3 qv = Vector3.Cross(tv, e1);
                    float w = Vector3.Dot(s, qv) * inv;
                    if (w < 0f || u + w > 1f)
                        continue;
                    float along = Vector3.Dot(e2, qv) * inv;
                    if (along <= 0f || along > 150f * mm || along >= best)
                        continue;
                    Vector3 across = normals[grid.Tris[t]] * (1f - u - w) + normals[grid.Tris[t + 1]] * u + normals[grid.Tris[t + 2]] * w;
                    if (Vector3.Dot(across, s) <= 0f)
                        continue; // entering, not leaving (by the skin's own normals there, not the winding)
                    best = along;
                    bestT = t;
                    bestU = u;
                    bestV = w;
                }
                if (bestT >= 0)
                {
                    Vector3 sum = normals[grid.Tris[bestT]] * (1f - bestU - bestV) + normals[grid.Tris[bestT + 1]] * bestU + normals[grid.Tris[bestT + 2]] * bestV;
                    if (sum.sqrMagnitude > 1e-12f)
                        normal = sum.normalized;
                    point = q + s * best;
                    return true;
                }
            }
            foreach (float reach in new[] { 8f, 15f })
            {
                hits.Clear();
                float r2 = reach * mm * reach * mm, far = 150f * mm;
                foreach (int v in near)
                {
                    Vector3 d = vertices[v] - q;
                    float along = Vector3.Dot(d, s);
                    if (along <= 0f || along > far)
                        continue;
                    if ((d - s * along).sqrMagnitude < r2)
                        hits.Add(new KeyValuePair<float, int>(along, v));
                }
                if (hits.Count == 0)
                    continue;
                hits.Sort((x, y) => x.Key.CompareTo(y.Key));
                float exit = hits[0].Key;
                int end = 0;
                for (int i = 1; i < hits.Count && hits[i].Key - exit < 15f * mm; i++)
                {
                    exit = hits[i].Key;
                    end = i;
                }
                Vector3 sum = Vector3.zero;
                for (int i = end; i >= 0 && hits[i].Key > exit - 6f * mm; i--)
                    sum += normals[hits[i].Value];
                if (sum.sqrMagnitude > 1e-12f)
                    normal = Vector3.Dot(sum, s) >= 0f ? sum.normalized : -sum.normalized;
                point = q + s * exit;
                return true;
            }
            return false;
        }

        // a smooth random wobble: two sines of random phase, the second shorter (a vein's winding, its calibre, its depth)
        private struct Wave
        {
            public float Amplitude, K1, K2, P1, P2;

            internal static Wave Random(System.Random rng, float wavelength, float amplitude)
            {
                float l1 = wavelength * Range(rng, 0.8f, 1.3f), l2 = l1 * Range(rng, 0.35f, 0.5f);
                return new Wave
                {
                    Amplitude = amplitude, K1 = 2f * Mathf.PI / l1, K2 = 2f * Mathf.PI / l2,
                    P1 = Range(rng, 0f, 2f * Mathf.PI), P2 = Range(rng, 0f, 2f * Mathf.PI),
                };
            }

            internal float At(float x) => Amplitude * (0.65f * Mathf.Sin(K1 * x + P1) + 0.35f * Mathf.Sin(K2 * x + P2));
        }

        // one vein (or a branch, or a connection) on the skin: per point the ray's origin inside the limb (Q), its side (S), the
        // skin point (P) and how far along it is (millimetres)
        private sealed class MeshData
        {
            public string Name;
            public int VertexCount;
            public Matrix4x4[] Bind;
            public string[] BoneNames;
            public int[][] Triangles;
            public Dictionary<string, Vector3> Anchors; // RegionInput.Anchors
        }

        private sealed class VeinCourse
        {
            public int Vein, Copy, Tried;
            public string Network;
            public float Diameter, Depth, Strength, Total;
            public bool Taper, Fade;
            public float Dive; // the last share of its course over which it goes down to the deep veins (the rule's dive)
            public Wave Caliber, Sink;
            public readonly List<Vector3> Q = new List<Vector3>(), S = new List<Vector3>(), P = new List<Vector3>(), N = new List<Vector3>();
            public readonly List<float> Along = new List<float>();

            public void Add(Vector3 q, Vector3 s, Vector3 p, Vector3 n, float along)
            {
                Q.Add(q);
                S.Add(s);
                P.Add(p);
                N.Add(n);
                Along.Add(along);
            }

            private float U(float at) => Total > 1e-3f ? Mathf.Clamp01(at / Total) : 0f;

            // thinner where it starts (veins gather towards the heart), calibre and depth varying along it; a branch thins,
            // sinks and fades towards its far end
            public float DiameterAt(float at) => Diameter * (Taper ? 0.65f + 0.35f * U(at) : 1f) * (1f + Caliber.At(at)) * (Fade ? 1f - 0.5f * U(at) : 1f);
            // 2026-12-15: where it dives (superficial veins pierce the fascia to the deep ones before they meet) three times as
            // deep and gone by its end: three mains thickening into one exit were a blue-grey knot at the breast's side, a bruise
            private float Down(float at) => Dive > 1e-3f ? Mathf.SmoothStep(0f, 1f, (U(at) - (1f - Dive)) / Dive) : 0f;
            public float DepthAt(float at) => Depth * (1f + Sink.At(at)) * (Fade ? 1f + 0.6f * U(at) : 1f) * (1f + 2f * Down(at));
            public float StrengthAt(float at) => Strength * (Fade ? 1f - 0.6f * U(at) : 1f) * (1f - Down(at));
        }

        private static float Range(System.Random rng, float from, float to) => from + (float)rng.NextDouble() * (to - from);

        // a stable seed from a character's seed, a name and the side (FNV-1a)
        private static int Hash(int seed, string text, int copy)
        {
            unchecked
            {
                uint h = 2166136261u ^ (uint)seed;
                h *= 16777619u;
                foreach (char ch in text ?? "")
                {
                    h ^= ch;
                    h *= 16777619u;
                }
                h ^= (uint)copy;
                h *= 16777619u;
                return (int)(h & 0x7fffffff);
            }
        }

        private static float Nearest(VeinCourse a, VeinCourse b)
        {
            float best = float.MaxValue;
            for (int i = 0; i < a.P.Count; i += 2)
                for (int j = 0; j < b.P.Count; j += 2)
                    best = Mathf.Min(best, (a.P[i] - b.P[j]).sqrMagnitude);
            return Mathf.Sqrt(best);
        }

        private static string BoneAt(string name, Vector3 d, Vector3 front, Vector3 up, Vector3 left) =>
            name + " (" + Vector3.Dot(d, front).ToString("0") + ", " + Vector3.Dot(d, up).ToString("0") + ", " + Vector3.Dot(d, left).ToString("0") + ")";

        private static string Fmt(Vector3 v) => "(" + v.x.ToString("0.00") + ", " + v.y.ToString("0.00") + ", " + v.z.ToString("0.00") + ")";

        // a texel's distance from a vein's line across the skin (the part along the side, in and out of the skin, left out:
        // the line's points are found within a millimetre or two of the skin, and a vein 2 mm wide would flicker with that
        // every 5 mm, 20261102_010400), and how far in or out it is
        private static float DistanceAcross(Vector3 p, Vector3 a, Vector3 b, Vector3 side, out float radial)
        {
            Vector3 ab = b - a;
            float len2 = ab.sqrMagnitude;
            float t = len2 > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / len2) : 0f;
            Vector3 offset = p - (a + ab * t);
            radial = Vector3.Dot(offset, side);
            return (offset - side * radial).magnitude;
        }

        // the bones in the bind pose, in the mesh's space
        private static Dictionary<string, Vector3> BonePositions(MeshData mesh)
        {
            Matrix4x4[] bind = mesh.Bind;
            string[] bones = mesh.BoneNames;
            var bonePos = new Dictionary<string, Vector3>(StringComparer.Ordinal);
            for (int b = 0; b < bones.Length && b < bind.Length; b++)
                if (bones[b] != null)
                    bonePos[bones[b]] = bind[b].inverse.MultiplyPoint3x4(Vector3.zero);
            if (mesh.Anchors != null)
                foreach (KeyValuePair<string, Vector3> anchor in mesh.Anchors)
                    bonePos[anchor.Key] = anchor.Value;
            return bonePos;
        }

        // the first of these names the anchors or bones have
        private static bool Any(Dictionary<string, Vector3> at, out Vector3 p, params string[] names)
        {
            foreach (string name in names)
                if (at.TryGetValue(name, out p))
                    return true;
            p = Vector3.zero;
            return false;
        }

        // the body's up from the game's anchors or else the vanilla bones: the feet to the head (false: neither found)
        internal static bool BodyUp(Dictionary<string, Vector3> bonePos, out Vector3 up)
        {
            up = Vector3.up;
            bool haveUp = Any(bonePos, out Vector3 head, "@a_n_headtop", "@a_n_head", "cf_s_head", "cf_j_head") &
                          Any(bonePos, out Vector3 footL, "@a_n_heel_L", "@a_n_ankle_L", "cf_j_foot_L") &
                          Any(bonePos, out Vector3 footR, "@a_n_heel_R", "@a_n_ankle_R", "cf_j_foot_R");
            if (!haveUp || (head - (footL + footR) * 0.5f).sqrMagnitude <= 1e-8f)
                return false;
            up = (head - (footL + footR) * 0.5f).normalized;
            return true;
        }

        // the body's frame from the game's anchors (generality review K5; the vanilla bones' names where the game gives none), not
        // assumed axes: up = feet to head, left = right wrist to left wrist, front = the chest's anchor's side of the back's (else
        // the side the chest reaches further, the breasts); the face's: up = mouth to the glasses' anchor (else chin to forehead),
        // left = right ear to left ear, front = where the nose is. mm: mesh units in a millimetre
        private static void Frame(Dictionary<string, Vector3> bonePos, Vector3[] vertices, string part, float mm, out Vector3 up, out Vector3 left,
                                  out Vector3 front, out bool frontChecked)
        {
            left = Vector3.right;
            BodyUp(bonePos, out up);
            if (Any(bonePos, out Vector3 wristL, "@a_n_wrist_L", "@a_n_hand_L", "cf_s_wrist_L") &
                Any(bonePos, out Vector3 wristR, "@a_n_wrist_R", "@a_n_hand_R", "cf_s_wrist_R"))
            {
                Vector3 across = wristL - wristR;
                across -= up * Vector3.Dot(across, up);
                if (across.sqrMagnitude > 1e-8f)
                    left = across.normalized;
            }
            if (part == "face")
            {
                up = Vector3.up;
                left = Vector3.right;
                if (bonePos.TryGetValue("cf_J_FaceUp_ty", out Vector3 brow) &&
                         (bonePos.TryGetValue("cf_J_ChinLow", out Vector3 chin) || bonePos.TryGetValue("cf_J_Chin_s", out chin)) && (brow - chin).sqrMagnitude > 1e-8f)
                    up = (brow - chin).normalized;
                Vector3 earL, earR;
                if ((bonePos.TryGetValue("@a_n_earrings_L", out earL) && bonePos.TryGetValue("@a_n_earrings_R", out earR)) ||
                    (Resolve("cf_J_EarBase_ry", "_L", bonePos, out earL) && Resolve("cf_J_EarBase_ry", "_R", bonePos, out earR)))
                {
                    Vector3 across = earL - earR;
                    across -= up * Vector3.Dot(across, up);
                    if (across.sqrMagnitude > 1e-8f)
                        left = across.normalized;
                }
            }
            front = Vector3.Cross(left, up).normalized;
            frontChecked = false;
            if (part == "face")
            {
                // the game's anchors: left = right ear to left ear, forward = the nose against the ears' middle (both about the
                // same height), up across the two, the way the glasses' anchor lies from the mouth's (that pair alone tilted the
                // face 30 degrees: the mouth's anchor sits in the mouth, behind the glasses')
                if (bonePos.TryGetValue("@a_n_nose", out Vector3 tip) && bonePos.TryGetValue("@a_n_earrings_L", out Vector3 earL) &&
                    bonePos.TryGetValue("@a_n_earrings_R", out Vector3 earR) && (earL - earR).sqrMagnitude > 1e-8f)
                {
                    Vector3 across = (earL - earR).normalized;
                    Vector3 forward = tip - (earL + earR) * 0.5f;
                    forward -= across * Vector3.Dot(forward, across);
                    if (forward.sqrMagnitude > 1e-8f)
                    {
                        left = across;
                        front = forward.normalized;
                        up = Vector3.Cross(front, left).normalized;
                        if (bonePos.TryGetValue("@a_n_megane", out Vector3 eyes) && bonePos.TryGetValue("@a_n_mouth", out Vector3 mouth) &&
                            Vector3.Dot(eyes - mouth, up) < 0f)
                            up = -up;
                        frontChecked = true;
                    }
                }
                if (!frontChecked && bonePos.TryGetValue("cf_J_NoseBase", out Vector3 nose) && bonePos.TryGetValue("cf_J_FaceRoot", out Vector3 root))
                {
                    if (Vector3.Dot(nose - root, front) < 0f)
                        front = -front;
                    frontChecked = true;
                }
            }
            else if (bonePos.TryGetValue("@a_n_bust_f", out Vector3 bust) && bonePos.TryGetValue("@a_n_back", out Vector3 back) &&
                     Mathf.Abs(Vector3.Dot(bust - back, front)) > 20f * mm)
            {
                if (Vector3.Dot(bust - back, front) < 0f)
                    front = -front;
                frontChecked = true;
            }
            else if (bonePos.TryGetValue("cf_s_spine03", out Vector3 chest))
            {
                float forward = 0f, backward = 0f;
                foreach (Vector3 v in vertices)
                {
                    Vector3 d = v - chest;
                    if (Mathf.Abs(Vector3.Dot(d, up)) > 100f * mm || Mathf.Abs(Vector3.Dot(d, left)) > 150f * mm)
                        continue;
                    forward = Mathf.Max(forward, Vector3.Dot(d, front));
                    backward = Mathf.Max(backward, -Vector3.Dot(d, front));
                }
                if (backward > forward)
                    front = -front;
                frontChecked = true;
            }
        }

        // off the main thread (VeinJob): pure arithmetic on the mesh's arrays; the rule pack's tables handed in, the lines to log
        // collected, the texels returned (the texture made on the main thread, VeinTexture)
        private static VeinBuild BuildVeins(MeshData mesh, Vector3[] vertices, Vector3[] normals, Vector2[] uv, Props[] props, float[] vertexStrength,
                                            float[] vertexStretch, float unitsToMm, Color[] regionColours, int seed, string part,
                                            Dictionary<string, SkinVeinModel> allVeins, Dictionary<string, SkinVeinPatternModel> patternRules,
                                            int veinSize, bool dump, List<string> log)
        {
            if (allVeins == null)
                return null;
            // this mesh's veins (the rule's mesh: body unless it says face)
            List<SkinVeinModel> partVeins = allVeins.Values.Where(v => v != null && string.Equals(v.Mesh ?? "body", part, StringComparison.OrdinalIgnoreCase)).ToList();
            if (partVeins.Count == 0)
                return null;
            float mm = 1f / unitsToMm; // mesh units in a millimetre
            var vertexGrid = new VertexGrid(vertices, 16f * mm);
            vertexGrid.SetTriangles(mesh.Triangles);

            Dictionary<string, Vector3> bonePos = BonePositions(mesh);
            Frame(bonePos, vertices, part, mm, out Vector3 up, out Vector3 left, out Vector3 front, out bool frontChecked);

            // the veins' courses on the skin, left and right. Each follows its anatomical course (the rule pack's path) but winds a
            // little to either side, is thinner where it starts (veins gather towards the heart), sinks and surfaces along the way,
            // and has a few side branches; a network (the back of the hand) takes one of its patterns per hand (arcuate, network,
            // isolated, by their frequencies) with a few oblique connections between neighbours. All of it random from seed, per
            // side: the same card always has the same veins, its left and right hands differ, as people's do (real veins are
            // tortuous and individual, and the back of the hand falls into a few anatomical patterns: 20261102)
            var names = new List<string>();
            foreach (SkinVeinModel vein in partVeins)
                names.Add(vein?.Name ?? "?");
            int connectionBucket = names.Count; // the stats' row for the connections
            var chosen = new Dictionary<string, SkinVeinPatternModel>(StringComparer.Ordinal); // network|copy -> its pattern
            SkinVeinPatternModel PatternOf(string network, int copy)
            {
                if (string.IsNullOrEmpty(network) || patternRules == null)
                    return null;
                string key = network + "|" + copy;
                if (chosen.TryGetValue(key, out SkinVeinPatternModel known))
                    return known;
                var options = patternRules.Values.Where(p => p != null && p.Network == network && (p.Weight ?? 1.0) > 0.0).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
                SkinVeinPatternModel pick = null;
                if (options.Count > 0)
                {
                    var rng = new System.Random(Hash(seed, "pattern " + network, copy));
                    double total = options.Sum(p => p.Weight ?? 1.0), roll = rng.NextDouble() * total;
                    pick = options[options.Count - 1];
                    foreach (SkinVeinPatternModel p in options)
                    {
                        roll -= p.Weight ?? 1.0;
                        if (roll <= 0.0)
                        {
                            pick = p;
                            break;
                        }
                    }
                }
                chosen[key] = pick;
                return pick;
            }

            var courses = new List<VeinCourse>();
            var missing = new HashSet<string>();
            int veinIndex = -1;
            foreach (SkinVeinModel vein in partVeins)
            {
                veinIndex++;
                if (vein?.Path == null || vein.Path.Count < 2)
                    continue;
                for (int copy = 0; copy < 2; copy++)
                {
                    SkinVeinPatternModel pattern = PatternOf(vein.Network, copy);
                    if (vein.Patterns != null && vein.Patterns.Count > 0 && (pattern == null || !vein.Patterns.Contains(pattern.Pattern)))
                        continue; // not in this hand's pattern
                    string suffix = copy == 0 ? "_L" : "_R";
                    Vector3 outward = copy == 0 ? left : -left; // the left copy's outside is the body's left
                    var anchors = new List<Vector3>();
                    var sides = new List<Vector3>();
                    bool ok = true;
                    foreach (SkinVeinPointModel point in vein.Path)
                    {
                        if (point == null || !Resolve(point.Bone, suffix, bonePos, out Vector3 a))
                        {
                            missing.Add(point?.Bone ?? "?");
                            ok = false;
                            break;
                        }
                        Vector3 q = a;
                        if (!string.IsNullOrEmpty(point.Toward))
                        {
                            if (!Resolve(point.Toward, suffix, bonePos, out Vector3 b))
                            {
                                missing.Add(point.Toward);
                                ok = false;
                                break;
                            }
                            q = Vector3.Lerp(a, b, (float)(point.T ?? 0.5));
                        }
                        // its frame: the body's, or turned to aim at a bone (the breast's own axis, to the nipple: the ring round
                        // the areola was off its centre on the body's front, 20261102)
                        Vector3 aimFront = front, aimUp = up, aimOut = outward;
                        if (!string.IsNullOrEmpty(point.Aim))
                        {
                            if (!Resolve(point.Aim, suffix, bonePos, out Vector3 aimAt))
                            {
                                missing.Add(point.Aim);
                                ok = false;
                                break;
                            }
                            if ((aimAt - a).sqrMagnitude > 1e-12f)
                            {
                                aimFront = (aimAt - a).normalized;
                                aimUp = (up - aimFront * Vector3.Dot(up, aimFront)).normalized;
                                aimOut = outward - aimFront * Vector3.Dot(outward, aimFront) - aimUp * Vector3.Dot(outward, aimUp);
                                aimOut = aimOut.sqrMagnitude > 1e-8f ? aimOut.normalized : Vector3.Cross(aimFront, aimUp);
                            }
                        }
                        Vector3 side = up;
                        if (point.Side != null && point.Side.Count >= 3)
                            side = (float)point.Side[0] * aimFront + (float)point.Side[1] * aimUp + (float)point.Side[2] * aimOut;
                        anchors.Add(q);
                        sides.Add(side.sqrMagnitude > 1e-6f ? side.normalized : up);
                    }
                    if (!ok)
                        continue;

                    var rng = new System.Random(Hash(seed, vein.Name, copy));
                    var course = new VeinCourse
                    {
                        Vein = veinIndex, Network = vein.Network, Copy = copy,
                        Diameter = (float)(vein.Diameter ?? 2.5), Depth = (float)(vein.Depth ?? 1.5), Strength = (float)(vein.Strength ?? 1.0),
                        Taper = true, Dive = Mathf.Clamp01((float)(vein.Dive ?? 0.0)),
                    };

                    // the ray at g (anchor pair i = floor g, f = its fraction): from between the two anchors, its side turning
                    // from one's to the other's
                    bool Ray(float g, out Vector3 q, out Vector3 s)
                    {
                        int i = Mathf.Clamp((int)g, 0, anchors.Count - 2);
                        float f = Mathf.Clamp01(g - i);
                        q = Vector3.Lerp(anchors[i], anchors[i + 1], f);
                        s = Vector3.Lerp(sides[i], sides[i + 1], f);
                        Vector3 axis = anchors[i + 1] - anchors[i];
                        if (axis.sqrMagnitude > 1e-10f)
                        {
                            axis.Normalize();
                            s -= axis * Vector3.Dot(s, axis);
                        }
                        if (s.sqrMagnitude < 1e-6f)
                            return false;
                        s.Normalize();
                        return true;
                    }

                    // first the course on the skin without its winding, sampled where the skin points move apart: a ray swept
                    // over a big breast or from deep in the chest moves its skin point much further than its origin moves, and
                    // sampled by the anchors' distance alone its points lay over 2 cm apart, taken for gaps and not drawn (the
                    // breast's veins stopped halfway out, 20261102_042904)
                    var gs = new List<float>();
                    var ps = new List<Vector3>();
                    var ns = new List<Vector3>();
                    for (int i = 0; i + 1 < anchors.Count; i++)
                    {
                        int steps = Mathf.Clamp(Mathf.CeilToInt(Vector3.Distance(anchors[i], anchors[i + 1]) / (4f * mm)), 3, 300);
                        int last = i + 2 == anchors.Count ? steps : steps - 1;
                        for (int k = 0; k <= last; k++)
                        {
                            float g = i + k / (float)steps;
                            if (Ray(g, out Vector3 q, out Vector3 s) && SurfaceAlong(q, s, vertexGrid, normals, mm, out Vector3 p, out Vector3 n))
                            {
                                gs.Add(g);
                                ps.Add(p);
                                ns.Add(n);
                            }
                        }
                    }
                    for (int pass = 0; pass < 7 && ps.Count >= 2 && ps.Count < 4000; pass++)
                    {
                        bool finer = false;
                        var g2 = new List<float>();
                        var p2 = new List<Vector3>();
                        var n2 = new List<Vector3>();
                        for (int j = 0; j < ps.Count; j++)
                        {
                            g2.Add(gs[j]);
                            p2.Add(ps[j]);
                            n2.Add(ns[j]);
                            if (j + 1 >= ps.Count || gs[j + 1] - gs[j] < 1e-4f || Vector3.Distance(ps[j], ps[j + 1]) <= 4.5f * mm)
                                continue;
                            float g = 0.5f * (gs[j] + gs[j + 1]);
                            if (Ray(g, out Vector3 q, out Vector3 s) && SurfaceAlong(q, s, vertexGrid, normals, mm, out Vector3 p, out Vector3 n))
                            {
                                g2.Add(g);
                                p2.Add(p);
                                n2.Add(n);
                                finer = true;
                            }
                        }
                        gs = g2;
                        ps = p2;
                        ns = n2;
                        if (!finer)
                            break;
                    }
                    if (ps.Count < 2)
                        continue;
                    // its length on the skin (millimetres; a jump to another part, over 2 cm, counts nothing)
                    var arc = new float[ps.Count];
                    for (int j = 1; j < ps.Count; j++)
                    {
                        float step = Vector3.Distance(ps[j - 1], ps[j]) / mm;
                        arc[j] = arc[j - 1] + (step < 20f ? step : 0f);
                    }
                    float total = arc[ps.Count - 1];
                    course.Total = total;
                    Wave wind = Wave.Random(rng, 14f + 6f * course.Diameter, (float)(vein.Tortuosity ?? course.Diameter) * Range(rng, 0.6f, 1.4f));
                    course.Caliber = Wave.Random(rng, 40f, 0.15f);
                    course.Sink = Wave.Random(rng, 75f, 0.25f);

                    // then every 3 mm along the skin, wound to either side (across the course, in the skin's plane); not at its
                    // ends, where it meets other veins
                    int at0 = 0;
                    int samples = Mathf.Max(1, Mathf.CeilToInt(total / 3f));
                    for (int k = 0; k <= samples; k++)
                    {
                        float at = total * k / samples;
                        while (at0 + 2 < ps.Count && arc[at0 + 1] < at)
                            at0++;
                        int j = Mathf.Min(at0, ps.Count - 2);
                        float span = arc[j + 1] - arc[j];
                        float t = span > 1e-4f ? Mathf.Clamp01((at - arc[j]) / span) : 0f;
                        float g = Mathf.Lerp(gs[j], gs[j + 1], t);
                        if (!Ray(g, out Vector3 q, out Vector3 s))
                            continue;
                        Vector3 tangent = ps[j + 1] - ps[j];
                        Vector3 normal = Vector3.Lerp(ns[j], ns[j + 1], t).normalized;
                        Vector3 lateral = Vector3.Cross(tangent, normal);
                        if (lateral.sqrMagnitude > 1e-12f)
                        {
                            float ends = Mathf.SmoothStep(0f, 1f, at / 8f) * Mathf.SmoothStep(0f, 1f, (total - at) / 8f);
                            q += lateral.normalized * (wind.At(at) * ends * mm);
                        }
                        course.Tried++;
                        if (SurfaceAlong(q, s, vertexGrid, normals, mm, out Vector3 p, out Vector3 n))
                            course.Add(q, s, p, n, at);
                    }
                    if (course.P.Count < 2)
                        continue;
                    courses.Add(course);

                    // side branches: tributaries that join it at an angle, thin, sink and fade towards their far end
                    float expected = (float)(vein.Branches ?? 1.0) * total / 100f;
                    int count = (int)expected + (rng.NextDouble() < expected - (int)expected ? 1 : 0);
                    for (int n = 0; n < count && course.P.Count >= 8; n++)
                    {
                        // a course that does not dive: exactly as before the dive (the other veins' branches where they were)
                        int last = course.Dive > 1e-3f ? Mathf.Max(course.P.Count / 6 + 1, Mathf.RoundToInt(course.P.Count * Mathf.Min(5f / 6f, 1f - course.Dive))) : course.P.Count * 5 / 6;
                        int j = rng.Next(course.P.Count / 6, last);
                        Vector3 tangent = (course.P[Mathf.Min(j + 1, course.P.Count - 1)] - course.P[Mathf.Max(j - 1, 0)]).normalized;
                        Vector3 s = course.S[j];
                        Vector3 d = Quaternion.AngleAxis(Range(rng, 35f, 75f) * (rng.Next(2) == 0 ? 1f : -1f), s) * (rng.Next(2) == 0 ? tangent : -tangent);
                        d = (d - s * Vector3.Dot(d, s)).normalized;
                        Vector3 lateral = Vector3.Cross(tangent, s).normalized;
                        float radius = (course.P[j] - course.Q[j]).magnitude;
                        float reach = Range(rng, 10f, 28f) * Mathf.Clamp(course.Diameter / 2.5f, 0.7f, 1.4f) * mm;
                        float across = Mathf.Abs(Vector3.Dot(d, lateral));
                        if (across > 1e-3f)
                            reach = Mathf.Min(reach, 0.7f * radius / across); // stays on this side of the limb
                        int steps = Mathf.Max(2, Mathf.CeilToInt(reach / (4f * mm)));
                        float baseDiameter = course.DiameterAt(course.Along[j]), baseDepth = course.DepthAt(course.Along[j]);
                        var branch = new VeinCourse
                        {
                            Vein = veinIndex, Copy = copy, Diameter = 0.55f * baseDiameter, Depth = baseDepth, Strength = 0.8f * course.Strength,
                            Fade = true, Total = reach / mm,
                        };
                        Wave bend = Wave.Random(rng, 12f + 6f * branch.Diameter, 0.8f * branch.Diameter);
                        branch.Add(course.Q[j], s, course.P[j], course.N[j], 0f);
                        for (int k = 1; k <= steps; k++)
                        {
                            float at = k * reach / steps / mm;
                            Vector3 q = course.Q[j] + d * (k * reach / steps) + Vector3.Cross(d, s).normalized * (bend.At(at) * Mathf.Min(1f, at / 6f) * mm);
                            branch.Tried++;
                            if (SurfaceAlong(q, s, vertexGrid, normals, mm, out Vector3 p, out Vector3 hitNormal))
                                branch.Add(q, s, p, hitNormal, at);
                        }
                        if (branch.P.Count >= 2)
                            courses.Add(branch);
                    }
                }
            }

            // a network's neighbours joined by a few oblique connections (as many as its pattern has: a hand's arcuate pattern few,
            // its network pattern more), from a point on one to a point further along the other, so they meet it at an angle
            foreach (IGrouping<string, VeinCourse> group in courses.Where(c => !c.Fade && !string.IsNullOrEmpty(c.Network)).GroupBy(c => c.Network + "|" + c.Copy))
            {
                List<VeinCourse> members = group.ToList();
                SkinVeinPatternModel pattern = PatternOf(members[0].Network, members[0].Copy);
                int fewest = pattern?.Connections != null && pattern.Connections.Count > 0 ? (int)pattern.Connections[0] : 0;
                int most = pattern?.Connections != null && pattern.Connections.Count > 1 ? (int)pattern.Connections[1] : fewest;
                if (most <= 0)
                    continue;
                float linkReach = (float)(pattern?.ConnectionReach ?? 30.0) * mm;
                for (int a = 0; a < members.Count; a++)
                    for (int b = a + 1; b < members.Count; b++)
                    {
                        VeinCourse first = members[a], second = members[b];
                        if (first.P.Count < 5 || second.P.Count < 5 || Nearest(first, second) > linkReach)
                            continue;
                        var rng = new System.Random(Hash(seed, names[first.Vein] + "~" + names[second.Vein], first.Copy));
                        int count = rng.Next(fewest, most + 1);
                        for (int n = 0; n < count; n++)
                        {
                            VeinCourse from = rng.Next(2) == 0 ? first : second, to = from == first ? second : first;
                            int i = rng.Next(from.P.Count / 5, from.P.Count * 4 / 5);
                            Vector3 tangent = (from.P[Mathf.Min(i + 1, from.P.Count - 1)] - from.P[Mathf.Max(i - 1, 0)]).normalized;
                            Vector3 aim = from.P[i] + tangent * (Range(rng, 10f, 22f) * mm * (rng.Next(2) == 0 ? 1f : -1f)); // oblique, not rungs
                            int k = 0;
                            float best = float.MaxValue;
                            for (int m = 0; m < to.P.Count; m++)
                            {
                                float d2 = (to.P[m] - aim).sqrMagnitude;
                                if (d2 < best)
                                {
                                    best = d2;
                                    k = m;
                                }
                            }
                            float distance = Vector3.Distance(from.P[i], to.P[k]);
                            if (distance < 6f * mm || distance > linkReach)
                                continue;
                            var link = new VeinCourse
                            {
                                Vein = connectionBucket, Copy = from.Copy, Diameter = 0.6f * Mathf.Min(from.Diameter, to.Diameter),
                                Depth = 1.1f * Mathf.Max(from.Depth, to.Depth), Strength = 0.8f * Mathf.Min(from.Strength, to.Strength), Total = distance / mm,
                            };
                            Wave bend = Wave.Random(rng, 12f + 6f * link.Diameter, 0.6f * link.Diameter);
                            Vector3 direction = (to.P[k] - from.P[i]).normalized;
                            int steps = Mathf.Max(2, Mathf.CeilToInt(distance / (4f * mm)));
                            link.Add(from.Q[i], from.S[i], from.P[i], from.N[i], 0f);
                            for (int m = 1; m < steps; m++)
                            {
                                float f = m / (float)steps, at = f * distance / mm;
                                Vector3 s = Vector3.Lerp(from.S[i], to.S[k], f).normalized;
                                Vector3 q = Vector3.Lerp(from.Q[i], to.Q[k], f) + Vector3.Cross(direction, s).normalized * (bend.At(at) * Mathf.Sin(Mathf.PI * f) * mm);
                                link.Tried++;
                                if (SurfaceAlong(q, s, vertexGrid, normals, mm, out Vector3 p, out Vector3 hitNormal))
                                    link.Add(q, s, p, hitNormal, at);
                            }
                            link.Add(to.Q[k], to.S[k], to.P[k], to.N[k], distance / mm);
                            courses.Add(link);
                        }
                    }
            }

            // the courses as segments: their width (half the calibre and the depth: the red light spreads the shadow of a deeper
            // vein wider and fainter), depth and strength where each begins
            var segments = new List<VeinSeg>();
            foreach (VeinCourse c in courses)
                for (int j = 0; j + 1 < c.P.Count; j++)
                {
                    if (Vector3.Distance(c.P[j], c.P[j + 1]) >= 20f * mm) // not across a gap
                        continue;
                    float at = 0.5f * (c.Along[j] + c.Along[j + 1]);
                    float diameter = c.DiameterAt(at), depth = c.DepthAt(at), strength = c.StrengthAt(at);
                    segments.Add(new VeinSeg
                    {
                        A = c.P[j], B = c.P[j + 1], Side = (c.N[j] + c.N[j + 1]).normalized, Width = (diameter * 0.5f + depth) * mm, Depth = depth, Strength = strength, Vein = c.Vein,
                    });
                }
            var stats = new List<string>();
            for (int n = 0; n < names.Count; n++)
            {
                VeinCourse main = courses.FirstOrDefault(c => c.Vein == n && c.Copy == 0 && !c.Fade);
                int branchCount = courses.Count(c => c.Vein == n && c.Fade);
                stats.Add(names[n] + (main == null ? " not drawn (left)" : " " + main.P.Count + "/" + main.Tried + " on skin, " + branchCount + " branches"));
            }
            int connections = courses.Count(c => c.Vein == connectionBucket);
            names.Add("connections");
            stats.Add("connections " + connections);
            int drawn = courses.Count(c => !c.Fade && c.Vein < connectionBucket);
            string patternsChosen = string.Join(", ", chosen.Where(p => p.Value != null).Select(p => p.Key + " " + p.Value.Pattern).ToArray());
            if (segments.Count == 0)
            {
                log.Add("Skin: no veins drawn" + (missing.Count > 0 ? " (bones not found: " + string.Join(", ", missing.ToArray()) + ")" : ""));
                return null;
            }

            // every texel's place on the body (bind pose), its normal and its region's vein visibility
            var texPos = new Vector3[Size * Size];
            var texNormal = new Vector3[Size * Size];
            var texVisible = new float[Size * Size];
            var texStretch = new float[Size * Size];
            var texThin = new float[Size * Size];
            var has = new bool[Size * Size];
            var uvClash = new int[1];
            for (int sub = 0; sub < mesh.Triangles.Length; sub++)
            {
                int[] tris = mesh.Triangles[sub];
                for (int t = 0; t + 2 < tris.Length; t += 3)
                {
                    int a = tris[t], b = tris[t + 1], c = tris[t + 2];
                    FillGeometry(texPos, texNormal, texVisible, has, uv[a], uv[b], uv[c], vertices[a], vertices[b], vertices[c],
                                 normals[a], normals[b], normals[c], props[a].Veins * vertexStrength[a], props[b].Veins * vertexStrength[b],
                                 props[c].Veins * vertexStrength[c], uvClash, 20f * mm);
                    FillScalars(texStretch, texThin, uv[a], uv[b], uv[c],
                                vertexStretch != null ? vertexStretch[a] : 1f, vertexStretch != null ? vertexStretch[b] : 1f, vertexStretch != null ? vertexStretch[c] : 1f,
                                props[a].StretchThin, props[b].StretchThin, props[c].StretchThin);
                }
            }

            // 2026-12-16: a texel's size on this character's skin (to its right and lower neighbours, x its stretch). Where it is
            // bigger than a vein is wide (big breasts: the body's map covers them with texels of several millimetres), the
            // vein was a row of blocks, softened into grey-blue patches as wide as bruises. There the vein is drawn as wide as
            // the map can hold and as much fainter (the same amount of shadow over a wider band: what a thin line looks like
            // through a coarse map)
            var texSize = new float[Size * Size];
            float widestBind = 0f, widestSkin = 0f; // the biggest texel, in bind-pose distance and on this skin
            int atLimit = 0, visibleTexels = 0;
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    int i = y * Size + x;
                    if (!has[i])
                        continue;
                    // the smaller of the two steps: at a seam one of the neighbours is another island's texel, up to 2 cm away
                    // on the body (the biggest "texel" was 16-23 mm: seams, not skin; 2026-12-16), and no texel
                    // counts for more than 4 mm - beyond that a vein would be a centimetre-wide band
                    float right = x + 1 < Size && has[i + 1] ? Vector3.Distance(texPos[i], texPos[i + 1]) : 0f;
                    float down = y + 1 < Size && has[i + Size] ? Vector3.Distance(texPos[i], texPos[i + Size]) : 0f;
                    float step = right > 0f && down > 0f ? Mathf.Min(right, down) : 0f;
                    step = Mathf.Min(step, 4f * mm);
                    texSize[i] = Mathf.Min(step * (texStretch[i] > 0f ? texStretch[i] : 1f), 4f * mm);
                    widestBind = Mathf.Max(widestBind, step);
                    if (texVisible[i] > 0.05f)
                    {
                        widestSkin = Mathf.Max(widestSkin, texSize[i]);
                        if (texSize[i] >= 3.99f * mm)
                            atLimit++;
                        visibleTexels++;
                    }
                }
            float coarseReach = Mathf.Min(2.5f * 0.75f * widestBind, 40f * mm);

            // texels by 1 cm cells
            float cell = 10f * mm;
            var grid = new Dictionary<long, List<int>>();
            long Key(int x, int y, int z) => ((long)(x & 0x1FFFFF) << 42) | ((long)(y & 0x1FFFFF) << 21) | (long)(z & 0x1FFFFF);
            for (int i = 0; i < has.Length; i++)
            {
                if (!has[i])
                    continue;
                Vector3 p = texPos[i];
                long key = Key(Mathf.FloorToInt(p.x / cell), Mathf.FloorToInt(p.y / cell), Mathf.FloorToInt(p.z / cell));
                if (!grid.TryGetValue(key, out List<int> list))
                    grid[key] = list = new List<int>();
                list.Add(i);
            }

            var strengthMap = new float[Size * Size];
            var depthMap = new float[Size * Size];
            var winner = new int[Size * Size];
            foreach (VeinSeg seg in segments)
            {
                // distances on this character's skin (a texel's bind-pose distance x its stretch): a vein keeps its real calibre
                // on a bigger part (it was stretched with the texture: the big breasts' veins too thick, 20261102)
                float reach = 2.5f * seg.Width, depthSlack = 6f * mm;
                float box = Mathf.Max(Mathf.Max(reach / 0.5f, depthSlack), coarseReach);
                Vector3 lo = Vector3.Min(seg.A, seg.B) - Vector3.one * box, hi = Vector3.Max(seg.A, seg.B) + Vector3.one * box;
                for (int x = Mathf.FloorToInt(lo.x / cell); x <= Mathf.FloorToInt(hi.x / cell); x++)
                    for (int y = Mathf.FloorToInt(lo.y / cell); y <= Mathf.FloorToInt(hi.y / cell); y++)
                        for (int z = Mathf.FloorToInt(lo.z / cell); z <= Mathf.FloorToInt(hi.z / cell); z++)
                        {
                            if (!grid.TryGetValue(Key(x, y, z), out List<int> list))
                                continue;
                            foreach (int i in list)
                            {
                                if (Vector3.Dot(texNormal[i], seg.Side) < 0.2f)
                                    continue; // the far side of a thin part
                                float stretch = texStretch[i] > 0f ? texStretch[i] : 1f;
                                // where a bigger part thins the skin (the breasts), the vein's spread narrows with it: a big breast's
                                // veins no thicker than a typical one's (2026-11-02: limit the big-breasted characters' veins)
                                float narrowed = Mathf.Pow(stretch, -texThin[i]);
                                float width = seg.Width * narrowed;
                                float shown = Mathf.Max(width, 0.75f * texSize[i]); // as wide as the map can hold (see texSize)
                                float d = DistanceAcross(texPos[i], seg.A, seg.B, seg.Side, out float radial) * stretch;
                                if (d > 2.5f * shown || Mathf.Abs(radial) > depthSlack)
                                    continue;
                                float v = seg.Strength * (width / shown) * Mathf.Exp(-(d * d) / (shown * shown));
                                if (v > strengthMap[i])
                                {
                                    strengthMap[i] = v;
                                    // a bigger part's skin stretched thinner over its veins (stretchThinning: the breasts)
                                    depthMap[i] = seg.Depth * narrowed;
                                    winner[i] = seg.Vein;
                                }
                            }
                        }
            }

            // where the skin thins with its stretch (the breasts): the texels' sizes on the skin and the share of them under a vein
            {
                var sizes = new List<float>();
                int under = 0, faint = 0;
                for (int i = 0; i < has.Length; i++)
                    if (has[i] && texThin[i] > 0.01f && texSize[i] > 0f)
                    {
                        sizes.Add(texSize[i] / mm);
                        float sv = strengthMap[i] * texVisible[i];
                        if (sv > 0.3f) under++;
                        if (sv > 0.05f) faint++;
                    }
                if (sizes.Count > 0)
                {
                    sizes.Sort();
                    log.Add("Skin: " + part + " veins where the skin thins (breasts): " + sizes.Count + " texels, sizes 10% " + sizes[sizes.Count / 10].ToString("0.0") +
                            " mm, median " + sizes[sizes.Count / 2].ToString("0.0") + " mm, 90% " + sizes[sizes.Count * 9 / 10].ToString("0.0") + " mm; under a vein (over 0.3) " +
                            (100f * under / sizes.Count).ToString("0") + " %, over 0.05 " + (100f * faint / sizes.Count).ToString("0") + " %");
                }
            }

            var map = new Color[Size * Size];
            int covered = 0;
            var perVein = new int[names.Count];
            for (int i = 0; i < map.Length; i++)
            {
                float s = Mathf.Clamp01(strengthMap[i] * texVisible[i]);
                if (s > 0.05f)
                {
                    covered++;
                    perVein[winner[i]]++;
                }
                map[i] = new Color(s, Mathf.Clamp01(depthMap[i] / 4f), 0f, 0f);
            }
            for (int n = 0; n < names.Count; n++)
                if (n < stats.Count)
                    stats[n] += ", " + perVein[n] + " texels";
            log.Add("Skin: " + part + " veins (seed " + seed + ", left side): " + string.Join("; ", stats.ToArray()));
            Soften(map); // 身体贴图一个像素约 1.5 mm：手背的细静脉不出锯齿
            // the video memory tier's size (VeinSize: the Low tier 512, docs/skin/显存.md L5): built at 1024, each texel then the
            // mean of its block
            int outSize = Mathf.Clamp(Mathf.ClosestPowerOfTwo(veinSize), 64, Size);
            Color[] upload = map;
            if (outSize < Size)
            {
                int k = Size / outSize;
                upload = new Color[outSize * outSize];
                float share = 1f / (k * k);
                for (int y = 0; y < outSize; y++)
                    for (int x = 0; x < outSize; x++)
                    {
                        Color sum = Color.clear;
                        for (int dy = 0; dy < k; dy++)
                            for (int dx = 0; dx < k; dx++)
                                sum += map[(y * k + dy) * Size + x * k + dx];
                        upload[y * outSize + x] = sum * share;
                    }
            }
            var result = new VeinBuild { Map = map, Upload = upload, OutSize = outSize, Name = "KKSU skin veins (" + part + ", " + mesh.Name + ", seed " + seed + ")" };
            if (dump)
            {
                result.RegionColours = regionColours;
                result.DumpName = part + "_" + seed;
                result.DumpRegionsName = part + "_" + Safe(mesh.Name) + "_" + mesh.VertexCount;
            }
            if (vertexStretch != null)
            {
                var thinned = new List<float>();
                for (int v = 0; v < vertexStretch.Length; v++)
                    if (props[v].StretchThin > 0.01f)
                        thinned.Add(vertexStretch[v]);
                var sorted = vertexStretch.OrderBy(x => x).ToArray();
                log.Add("Skin: " + part + " stretch on this character (against the body's median): 10% " + sorted[sorted.Length / 10].ToString("0.00") +
                             ", 90% " + sorted[sorted.Length * 9 / 10].ToString("0.00") + ", max " + sorted[sorted.Length - 1].ToString("0.00") +
                             (thinned.Count > 0 ? "; where it thins the skin (breasts) mean " + thinned.Average().ToString("0.00") : ""));
            }
            else
                log.Add("Skin: " + part + " stretch: not measured (the mesh's own sizes)");
            if (dump && part == "body" && bonePos.TryGetValue("cf_s_spine03", out Vector3 origin))
                log.Add("Skin: bones in the bind pose (mm from cf_s_spine03: front, up, left): " + string.Join("; ",
                    new[] { "cf_s_neck", "cf_s_spine02", "cf_s_bust00_L", "cf_s_bust01_L", "cf_s_bust02_L", "cf_s_bust03_L", "cf_s_bnip01_L", "cf_s_shoulder02_L", "cf_s_arm01_L" }
                        .Where(bonePos.ContainsKey).Select(b => BoneAt(b, (bonePos[b] - origin) * unitsToMm, front, up, left)).ToArray()));
            log.Add("Skin: " + part + " veins: " + drawn + " drawn (left and right), " + segments.Count + " segments, " + covered + " texels, the biggest texel where veins show " + (widestSkin / mm).ToString("0.0") + " mm (" + atLimit + " of " + visibleTexels + " at the 4 mm limit); front " +
                         Fmt(front) + (frontChecked ? "" : " (not checked)") + ", up " + Fmt(up) + ", left " + Fmt(left) +
                         (patternsChosen.Length > 0 ? "; patterns " + patternsChosen : "") +
                         (missing.Count > 0 ? "; bones not found: " + string.Join(", ", missing.ToArray()) : "") +
                         (uvClash[0] > 0 ? "; " + uvClash[0] + " texels shared by places over 2 cm apart (UV islands overlap: the maps there hold one of them)" : ""));
            return result;
        }

        // skin debug view 9: the character's nipple overlay (the body's _overtex1, as the game draws the nipple and areola) saved as
        // PNG with its placement on the material (_nipsize, _nip, _overtex1_ST, _overcolor1), to work out the nipple's and the
        // areola's shape from it
        private void DumpNipple(ChaControl character, Material m)
        {
            try
            {
                Texture t = m.HasProperty("_overtex1") ? m.GetTexture("_overtex1") : null;
                string Mat(string p) => m.HasProperty(p) ? m.GetFloat(p).ToString("0.###") : "-";
                Vector4 st = m.HasProperty("_overtex1_ST") ? m.GetVector("_overtex1_ST") : Vector4.zero;
                Color colour = m.HasProperty("_overcolor1") ? m.GetColor("_overcolor1") : Color.clear;
                _log.LogInfo("Skin: nipple overlay of " + Who(character) + ": " + (t != null ? t.name + " " + t.width + "x" + t.height : "none") +
                             ", _nipsize " + Mat("_nipsize") + ", _nip " + Mat("_nip") + ", _overtex1_ST " + st + ", _overcolor1 " + colour + ", _tex1mask " + Mat("_tex1mask"));
                if (t == null)
                    return;
                string folder = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "KKS_RTBridge_dump");
                System.IO.Directory.CreateDirectory(folder);
                RenderTexture rt = RenderTexture.GetTemporary(t.width, t.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                RenderTexture before = RenderTexture.active;
                Graphics.Blit(t, rt);
                RenderTexture.active = rt;
                var copy = new Texture2D(t.width, t.height, TextureFormat.RGBA32, false, false);
                copy.ReadPixels(new Rect(0, 0, t.width, t.height), 0, 0);
                copy.Apply(false, false);
                RenderTexture.active = before;
                RenderTexture.ReleaseTemporary(rt);
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "skin_nipple_" + SeedOf(character) + "_" + Safe(t.name) + ".png"), copy.EncodeToPNG());
                UnityEngine.Object.Destroy(copy);
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: nipple overlay dump failed: " + e.Message);
            }
        }

        private void Dump(Color[] map, Color[] regionColours, string name, string regionsName)
        {
            try
            {
                string folder = System.IO.Path.Combine(BepInEx.Paths.BepInExRootPath, "KKS_RTBridge_dump");
                System.IO.Directory.CreateDirectory(folder);
                var copy = new Texture2D(Size, Size, TextureFormat.RGBA32, false, true);
                var shown = new Color[map.Length];
                for (int i = 0; i < map.Length; i++)
                    shown[i] = new Color(map[i].r, map[i].r * (1f - map[i].g), map[i].r * map[i].g + 0.1f * (map[i].r > 0f ? 0f : 1f), 1f);
                copy.SetPixels(shown);
                copy.Apply(false, false);
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "skin_veins_" + name + ".png"), copy.EncodeToPNG());
                UnityEngine.Object.Destroy(copy);
                if (regionColours != null)
                {
                    var colours = new Texture2D(Size, Size, TextureFormat.RGBA32, false, false);
                    colours.SetPixels(regionColours);
                    colours.Apply(false, false);
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(folder, "skin_regions_" + regionsName + ".png"), colours.EncodeToPNG());
                    UnityEngine.Object.Destroy(colours);
                }
                _log.LogInfo("Skin: vein map dumped to " + folder);
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: vein map dump failed: " + e.Message);
            }
        }

        // a triangle into the texel maps: its place, normal and region's vein visibility interpolated (the last triangle wins)
        // clash[0]: texels already holding a place further than clashDistance from this one (UV islands sharing texture, a mirrored
        // mesh's left and right: the maps there hold one of them; generality review K4, logged)
        private static void FillGeometry(Vector3[] pos, Vector3[] nrm, float[] visible, bool[] has, Vector2 a, Vector2 b, Vector2 c,
                                         Vector3 pa, Vector3 pb, Vector3 pc, Vector3 na, Vector3 nb, Vector3 nc, float va, float vb, float vc,
                                         int[] clash, float clashDistance)
        {
            WrapTriangle(a, b, c, out a, out b, out c);
            var at = new Vector2[9];
            for (int k = Repeats(a, b, c, at) - 1; k >= 0; k--)
                FillGeometryOnce(pos, nrm, visible, has, a + at[k], b + at[k], c + at[k], pa, pb, pc, na, nb, nc, va, vb, vc, clash, clashDistance);
        }

        private static void FillGeometryOnce(Vector3[] pos, Vector3[] nrm, float[] visible, bool[] has, Vector2 a, Vector2 b, Vector2 c,
                                             Vector3 pa, Vector3 pb, Vector3 pc, Vector3 na, Vector3 nb, Vector3 nc, float va, float vb, float vc,
                                             int[] clash, float clashDistance)
        {
            a *= Size; b *= Size; c *= Size;
            int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x))) - 1);
            int x1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x))) + 1);
            int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y))) - 1);
            int y1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y))) + 1);
            float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
            if (Mathf.Abs(area) < 1e-6f)
                return;
            float edge = 0.5f / Mathf.Sqrt(Mathf.Abs(area));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float l1 = ((c.x - b.x) * (py - b.y) - (px - b.x) * (c.y - b.y)) / area;
                    float l2 = ((a.x - c.x) * (py - c.y) - (px - c.x) * (a.y - c.y)) / area;
                    float l3 = 1f - l1 - l2;
                    if (l1 < -edge || l2 < -edge || l3 < -edge)
                        continue;
                    float w1 = Mathf.Clamp01(l1), w2 = Mathf.Clamp01(l2), w3 = Mathf.Clamp01(l3);
                    float sum = w1 + w2 + w3;
                    if (sum <= 1e-5f)
                        continue;
                    w1 /= sum; w2 /= sum; w3 /= sum;
                    int i = y * Size + x;
                    Vector3 place = pa * w1 + pb * w2 + pc * w3;
                    if (has[i] && clash != null && l1 >= 0f && l2 >= 0f && l3 >= 0f && (pos[i] - place).sqrMagnitude > clashDistance * clashDistance)
                        clash[0]++;
                    pos[i] = place;
                    nrm[i] = (na * w1 + nb * w2 + nc * w3).normalized;
                    visible[i] = va * w1 + vb * w2 + vc * w3;
                    has[i] = true;
                }
        }

        // two more values of a triangle into the texel maps (the stretch and its thinning), as FillGeometry places them
        private static void FillScalars(float[] first, float[] second, Vector2 a, Vector2 b, Vector2 c, float fa, float fb, float fc, float sa, float sb, float sc)
        {
            WrapTriangle(a, b, c, out a, out b, out c);
            var at = new Vector2[9];
            for (int k = Repeats(a, b, c, at) - 1; k >= 0; k--)
                FillScalarsOnce(first, second, a + at[k], b + at[k], c + at[k], fa, fb, fc, sa, sb, sc);
        }

        private static void FillScalarsOnce(float[] first, float[] second, Vector2 a, Vector2 b, Vector2 c, float fa, float fb, float fc, float sa, float sb, float sc)
        {
            a *= Size; b *= Size; c *= Size;
            int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x))) - 1);
            int x1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x))) + 1);
            int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y))) - 1);
            int y1 = Mathf.Min(Size - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y))) + 1);
            float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
            if (Mathf.Abs(area) < 1e-6f)
                return;
            float edge = 0.5f / Mathf.Sqrt(Mathf.Abs(area));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float l1 = ((c.x - b.x) * (py - b.y) - (px - b.x) * (c.y - b.y)) / area;
                    float l2 = ((a.x - c.x) * (py - c.y) - (px - c.x) * (a.y - c.y)) / area;
                    float l3 = 1f - l1 - l2;
                    if (l1 < -edge || l2 < -edge || l3 < -edge)
                        continue;
                    float w1 = Mathf.Clamp01(l1), w2 = Mathf.Clamp01(l2), w3 = Mathf.Clamp01(l3);
                    float sum = w1 + w2 + w3;
                    if (sum <= 1e-5f)
                        continue;
                    w1 /= sum; w2 /= sum; w3 /= sum;
                    int i = y * Size + x;
                    first[i] = fa * w1 + fb * w2 + fc * w3;
                    second[i] = sa * w1 + sb * w2 + sc * w3;
                }
        }

        // 2026-11-12 (the face a hollow plastic shell; the skin's blood by region did nothing on 安洁莉娜): a mod head's
        // vertices may all follow the face's base bone (cf_J_FaceBase, 2117 of 2145 on her head): no face regions at all, and so no
        // flush. The face's blood by the game's anchors instead (a_n_nose, a_n_mouth, a_n_megane between the eyes, a_n_earrings_L /
        // R; the mesh's own space, millimetres): smooth bumps round the nose's tip, the cheeks, the mouth, the eyes and the ears,
        // their heights the rule packs' face regions' blood (face.nose, face.cheeks, face.mouth, face.eyes, face.ears). The cheeks
        // and the eyes by the face's front view (across it and up it from the nose: the depth would put them inside the head), only
        // on its front; the nose, the mouth and the ears by the distance itself. The cheeks a third of the ears' span out from the
        // nose and a fifth of the eyes-to-mouth height below it (the blush of a face, estimate), 18 mm wide (sigma); the nose 10,
        // the mouth 12, the eyes 10, the ears 15. Replaces the bones' blend on the face for every head (the same heights, smoother).
        // Without the nose's anchor: the bones' blend stays.
        // 2026-11-12 (f11: the flush never reached 安洁莉娜 - her head has the nose's and the mouth's anchors only, no ears', no
        // glasses'; the flush seen in f10 was the man's face): without both ears' anchors the face's frame as its regions take it
        // (Frame: the brow and chin bones, else the mesh's own up), front from the head's middle (its vertices' mean) towards the
        // nose, and the ears' span from the mesh itself - its width across at the nose's height (within 15 mm), times the share the
        // ears' anchors span of that width on heads that have both (logged there as "the mesh's width"); the ears at its two sides
        private static void FaceBlood(RegionInput input, Props[] props, float unitsToMm, List<string> log)
        {
            Dictionary<string, Vector3> a = input.Anchors;
            if (a == null || !a.TryGetValue("@a_n_nose", out Vector3 nose))
            {
                log.Add("Skin: face blood: no nose anchor on " + input.MeshName + ": by the bones' regions");
                return;
            }
            float Height(string region)
            {
                SkinRegionModel r = input.Regions?.FirstOrDefault(x => x.Name == region);
                return Mathf.Log(Mathf.Clamp((float)BloodOf(r), 0.25f, 4f), 2f);
            }
            float hNose = Height("face.nose"), hCheeks = Height("face.cheeks"), hMouth = Height("face.mouth"), hEyes = Height("face.eyes"),
                  hEars = Height("face.ears");
            Vector3[] v = input.Vertices;
            bool haveMouth = a.TryGetValue("@a_n_mouth", out Vector3 mouth);
            bool haveEyes = a.TryGetValue("@a_n_megane", out Vector3 eyes);
            bool haveEars = a.TryGetValue("@a_n_earrings_L", out Vector3 earL) & a.TryGetValue("@a_n_earrings_R", out Vector3 earR) &&
                            (earL - earR).sqrMagnitude >= 1e-10f;
            Vector3 earMid, left, front, up;
            float span;
            string how;
            if (haveEars)
            {
                earMid = (earL + earR) * 0.5f;
                left = (earL - earR).normalized;
                front = Vector3.ProjectOnPlane(nose - earMid, left).normalized;
                up = Vector3.Cross(front, left).normalized; // left x up = front (a right-handed face frame)
                span = (earL - earR).magnitude * unitsToMm;
                how = "by its anchors";
            }
            else
            {
                Dictionary<string, Vector3> bonePos = BonePositions(new MeshData { Bind = input.Bind ?? new Matrix4x4[0],
                                                                                   BoneNames = input.BoneNames ?? new string[0], Anchors = a });
                Frame(bonePos, v, "face", 1f / Mathf.Max(unitsToMm, 1e-6f), out up, out _, out _, out _);
                Vector3 centre = Vector3.zero;
                foreach (Vector3 p in v)
                    centre += p;
                centre /= Mathf.Max(v.Length, 1);
                front = Vector3.ProjectOnPlane(nose - centre, up);
                if (front.sqrMagnitude < 1e-12f)
                {
                    log.Add("Skin: face blood: no ear anchors on " + input.MeshName + " and its nose at its middle: by the bones' regions");
                    return;
                }
                front.Normalize();
                left = Vector3.Cross(up, front).normalized; // its sign does not matter: every bump across comes in a pair
                span = WidthAtNose(v, nose, up, left, unitsToMm) * EarsShareOfWidth;
                if (span < 60f || span > 400f)
                {
                    log.Add("Skin: face blood: no ear anchors on " + input.MeshName + " and its width at the nose " + span.ToString("0") +
                            " mm unlike a head's: by the bones' regions");
                    return;
                }
                earMid = centre + up * Vector3.Dot(nose - centre, up);
                earL = earMid + left * (span * 0.5f / unitsToMm);
                earR = earMid - left * (span * 0.5f / unitsToMm);
                how = "by its mesh (no ear anchors; the mesh's width at the nose " + (span / EarsShareOfWidth).ToString("0") + " mm x " +
                      EarsShareOfWidth.ToString("0.00") + ", up " + (haveMouth ? Vector3.Angle(nose - mouth, up).ToString("0") + " degrees off mouth-to-nose" : "unchecked") + ")";
            }
            if (haveEyes && Vector3.Dot(eyes - nose, up) < 0f || haveMouth && Vector3.Dot(mouth - nose, up) > 0f)
                up = -up;
            if (haveEars)
                how += " (the mesh's width at the nose " + WidthAtNose(v, nose, up, left, unitsToMm).ToString("0") + " mm)";
            float eyesUp = haveEyes ? Vector3.Dot(eyes - nose, up) * unitsToMm : span * 0.2f;
            float mouthDown = haveMouth ? -Vector3.Dot(mouth - nose, up) * unitsToMm : span * 0.15f;
            float cheekAcross = span / 3f, cheekDown = (eyesUp + mouthDown) * 0.2f;
            float eyesAcross = span * 0.17f;
            int changed = 0;
            for (int i = 0; i < props.Length && i < v.Length; i++)
            {
                Vector3 d = v[i] - nose;
                float across = Vector3.Dot(d, left) * unitsToMm, upMm = Vector3.Dot(d, up) * unitsToMm;
                float onFront = Mathf.Clamp01(Vector3.Dot(v[i] - earMid, front) * unitsToMm / 20f); // its front half, fading over 2 cm
                float h = 0f;
                h += hNose * Bump(d.magnitude * unitsToMm, 10f);
                if (haveMouth)
                    h += hMouth * Bump((v[i] - mouth).magnitude * unitsToMm, 12f);
                h += hEars * Mathf.Max(Bump((v[i] - earL).magnitude * unitsToMm, 15f), Bump((v[i] - earR).magnitude * unitsToMm, 15f));
                float cheek = Mathf.Max(Bump2(across - cheekAcross, upMm + cheekDown, 18f), Bump2(across + cheekAcross, upMm + cheekDown, 18f));
                float eye = haveEyes ? Mathf.Max(Bump2(across - eyesAcross, upMm - eyesUp, 10f), Bump2(across + eyesAcross, upMm - eyesUp, 10f)) : 0f;
                h += onFront * (hCheeks * cheek + hEyes * eye);
                props[i].BloodLog = h;
                changed += Mathf.Abs(h) > 0.02f ? 1 : 0;
            }
            log.Add("Skin: face blood of " + input.MeshName + " " + how + ": ears' span " + span.ToString("0") + " mm, cheeks " +
                    cheekAcross.ToString("0") + " mm out and " + cheekDown.ToString("0") + " mm below the nose; " + changed + " of " + v.Length +
                    " vertices flushed or paler");
        }

        // the share of the head mesh's width at the nose's height that the ears' anchors (the lobes) span, for a head without them:
        // 0.79 and 0.75 on the two game heads of renders 20261112_194606_author_cards_d1 (139 of 176 mm, 129 of 171); the heads
        // with both log the two
        private const float EarsShareOfWidth = 0.77f;

        // the mesh's width across (left) among its vertices within 15 mm of the nose's height, millimetres
        private static float WidthAtNose(Vector3[] v, Vector3 nose, Vector3 up, Vector3 left, float unitsToMm)
        {
            float lo = float.MaxValue, hi = float.MinValue;
            foreach (Vector3 p in v)
            {
                Vector3 d = p - nose;
                if (Mathf.Abs(Vector3.Dot(d, up)) * unitsToMm > 15f)
                    continue;
                float x = Vector3.Dot(d, left);
                lo = Mathf.Min(lo, x);
                hi = Mathf.Max(hi, x);
            }
            return hi > lo ? (hi - lo) * unitsToMm : 0f;
        }

        // 2026-12-16 (close views must hold up; the references' knees and elbows are pinker than the limbs around
        // them): the flush over the kneecap and over the elbow's tip - the skin stretched over a joint's extensor side, its dermis'
        // blood showing more (rule packs skinRegions body.knee and body.elbow: their blood, no bones - no bone's weights lead there,
        // cf_d_kneeF and cf_s_elboback lead no vertex). Placed by the game's own anchors (a_n_knee, a_n_elbo: every body has them,
        // whatever its bones are called): from the anchor to the skin on the joint's outer side - the furthest vertex within 8 cm
        // of the anchor along the anchor's direction from the limb's axis (the mean of the vertices within 8 cm) - and a bump round
        // that point, 28 mm wide (sigma) on a knee, 20 mm on an elbow (estimates: a patella about 45 mm across). Added to the
        // bones' blend (in octaves). Without an anchor that joint has none
        private static void JointBlood(RegionInput input, Props[] props, float unitsToMm, List<string> log)
        {
            Dictionary<string, Vector3> a = input.Anchors;
            Vector3[] v = input.Vertices;
            if (a == null || v == null)
                return;
            float Height(string region)
            {
                SkinRegionModel r = input.Regions?.FirstOrDefault(x => x.Name == region);
                return Mathf.Log(Mathf.Clamp((float)BloodOf(r), 0.25f, 4f), 2f);
            }
            float hKnee = Height("body.knee"), hElbow = Height("body.elbow");
            var said = new List<string>();
            foreach (string key in new[] { "@a_n_knee_L", "@a_n_knee_R", "@a_n_elbo_L", "@a_n_elbo_R" })
            {
                bool knee = key.Contains("knee");
                float h = knee ? hKnee : hElbow, sigma = knee ? 28f : 20f;
                if (Mathf.Abs(h) < 1e-3f || !a.TryGetValue(key, out Vector3 at))
                    continue;
                float reach = 80f / unitsToMm;
                Vector3 axis = Vector3.zero;
                int near = 0;
                for (int i = 0; i < v.Length; i++)
                    if ((v[i] - at).sqrMagnitude < reach * reach)
                    {
                        axis += v[i];
                        near++;
                    }
                if (near < 8)
                    continue;
                axis /= near;
                Vector3 centre = at;
                Vector3 outward = at - axis;
                float off = outward.magnitude * unitsToMm;
                if (off > 5f) // an anchor at the joint's middle (no outer side to tell): the bump round the anchor itself
                {
                    outward.Normalize();
                    float best = float.MinValue;
                    for (int i = 0; i < v.Length; i++)
                    {
                        Vector3 d = v[i] - at;
                        if (d.sqrMagnitude >= reach * reach)
                            continue;
                        // along the outer side, not far off its line
                        float along = Vector3.Dot(d, outward), across = (d - outward * along).magnitude;
                        float score = along - 2f * across;
                        if (score > best)
                        {
                            best = score;
                            centre = v[i];
                        }
                    }
                }
                int changed = 0;
                for (int i = 0; i < props.Length && i < v.Length; i++)
                {
                    float add = h * Bump((v[i] - centre).magnitude * unitsToMm, sigma);
                    if (Mathf.Abs(add) < 0.01f)
                        continue;
                    props[i].BloodLog += add;
                    changed++;
                }
                said.Add(key.Substring(1) + " " + off.ToString("0") + " mm off the limb's middle, skin " +
                         ((centre - at).magnitude * unitsToMm).ToString("0") + " mm from it, " + changed + " vertices");
            }
            if (said.Count > 0)
                log.Add("Skin: joint blood of " + input.MeshName + ": " + string.Join("; ", said));
        }

        private static float Bump(float mm, float sigma)
        {
            return Mathf.Exp(-0.5f * mm * mm / (sigma * sigma));
        }

        private static float Bump2(float x, float y, float sigma)
        {
            return Mathf.Exp(-0.5f * (x * x + y * y) / (sigma * sigma));
        }

        // a vertex's properties: its bones' regions mixed by the skinning weights
        private static Props Blend(BoneWeight w, Props[] boneProps, int bones)
        {
            float sum = 0f, sebum = 0f, vellus = 0f, follicles = 0f, size = 0f, glabrous = 0f, veins = 0f, thin = 0f, mucus = 0f, blood = 0f;
            void Add(int index, float weight)
            {
                if (weight <= 0f || index < 0 || index >= bones)
                    return;
                Props p = boneProps[index];
                sum += weight;
                sebum += p.Sebum * weight;
                vellus += p.Vellus * weight;
                follicles += p.Follicles * weight;
                size += p.PoreSize * weight;
                veins += p.Veins * weight;
                thin += p.StretchThin * weight;
                mucus += p.Mucus * weight;
                blood += p.BloodLog * weight;
                glabrous += p.Glabrous ? weight : 0f;
            }
            Add(w.boneIndex0, w.weight0);
            Add(w.boneIndex1, w.weight1);
            Add(w.boneIndex2, w.weight2);
            Add(w.boneIndex3, w.weight3);
            if (sum <= 1e-6f)
                return Props.Default;
            return new Props
            {
                Sebum = sebum / sum, Vellus = vellus / sum, Follicles = follicles / sum, PoreSize = size / sum, Veins = veins / sum, StretchThin = thin / sum,
                Mucus = mucus / sum, Glabrous = glabrous / sum > 0.5f, BloodLog = blood / sum,
            };
        }

        // a vertex's properties as the map holds them, with this triangle's grid cell size (mm)
        private static Color Encode(Props p, float cellMm)
        {
            float chance = 0f, radius = 0f;
            if (!p.Glabrous && cellMm > 0f)
            {
                // follicles a cm^2 -> a mm^2, x a cell's area; 2026-11-12: never under 1.5 / 255 (2 in the byte) on skin with pores - a
                // texel with no chance at all is glabrous, and its A holds the vulva's and the cleft's shares (KKSU_SkinCleft): sparse
                // pores at small cells (the fingers, about 0.004 a cell with the measured units) read as the skin round the vulva and
                // took its pigment, triangle by triangle
                chance = Mathf.Max(Mathf.Clamp01(p.Follicles / 100f * cellMm * cellMm), 1.5f / 255f);
                radius = Mathf.Clamp(p.PoreSize * 0.5f / cellMm, 0f, 0.45f);
            }
            // R the surface film, -1..2 over 0..1: the sebum (-1 dry .. +1 the T-zone), on to 2 where a mucus film covers mucosa.
            // Only where the mucosa's bones lead the vertex (from half its weight, all of it from 0.9): the genital bones also
            // pull at the mons pubis with smaller weights, and blended straight the mucus spread over that skin (hair-bearing,
            // not mucosa) as a broad smoother, "oilier" band (skin_covered_check, 20261102_121048, debug views 3 and 10)
            float mucus = Mathf.Max(Mathf.Clamp01((p.Mucus - 0.5f) / 0.4f), Mathf.Clamp01(p.MucosaShare));
            // the mucus as the shader reads it (KKSU_SkinMucus: film - 1) equal to the share: 1 + share from a share of 0.1, the
            // sebum's below it. It was sebum + (2 - sebum) x share: a share under a half read as no mucus at all, and most of the
            // visible mucosa (openness 0.3 - 0.5, partly mucosa) was as dry as the skin (the first test, 2026-11-03)
            float film = mucus > 0f ? Mathf.Lerp(p.Sebum, 1f + mucus, Mathf.Clamp01(mucus / 0.1f)) : p.Sebum;
            // A: the pores' radius; where there are none (glabrous: no chance) the vulva's cleft skin instead (2026-11-12; the shader
            // reads it where B is 0: KKSUSkin.cginc KKSU_SkinCleft)
            // 2.12: both the vulva's skin around (0.35 of it) and its cleft skin (0.65): the shader takes them apart (KKSU_SkinCleft,
            // KKSU_VulvaPigment; the cleft skin lies within the vulva's, so the sum rises with each)
            return new Color(Mathf.Clamp01((film + 1f) / 3f), Mathf.Clamp01(p.Vellus * 0.5f), chance,
                             p.Glabrous ? Mathf.Clamp01(0.35f * Mathf.Clamp01(p.VulvaShare) + 0.65f * Mathf.Clamp01(p.CleftShare)) : radius * 2f);
        }

        private static Vector2 Wrap(Vector2 p)
        {
            return new Vector2(p.x - Mathf.Floor(p.x), p.y - Mathf.Floor(p.y));
        }

        // 2026-11-12 (generality review K4): a triangle's texture coordinates brought into the texture together, by the whole part of
        // its centre, not each vertex on its own (a triangle across u or v = 1, a tiling mod mesh's, stayed one small triangle, not
        // one across the whole texture)
        private static void WrapTriangle(Vector2 a, Vector2 b, Vector2 c, out Vector2 wa, out Vector2 wb, out Vector2 wc)
        {
            Vector2 centre = (a + b + c) / 3f;
            var o = new Vector2(Mathf.Floor(centre.x), Mathf.Floor(centre.y));
            wa = a - o;
            wb = b - o;
            wc = c - o;
        }

        // the offsets a wrapped triangle is drawn at: itself, and again a texture away where it reaches over an edge (the texture
        // repeats); at least its own
        private static int Repeats(Vector2 a, Vector2 b, Vector2 c, Vector2[] at)
        {
            float x0 = Mathf.Min(a.x, Mathf.Min(b.x, c.x)), x1 = Mathf.Max(a.x, Mathf.Max(b.x, c.x));
            float y0 = Mathf.Min(a.y, Mathf.Min(b.y, c.y)), y1 = Mathf.Max(a.y, Mathf.Max(b.y, c.y));
            int n = 0;
            at[n++] = Vector2.zero;
            for (int dx = -1; dx <= 1; dx++)
                for (int dy = -1; dy <= 1; dy++)
                    if ((dx != 0 || dy != 0) && x1 + dx > 0f && x0 + dx < 1f && y1 + dy > 0f && y0 + dy < 1f)
                        at[n++] = new Vector2(dx, dy);
            return n;
        }

        // a triangle in texture space (row 0 = v 0), its vertices' values interpolated; overlapping triangles averaged
        // size: the map's (Size, or DetailSize for the mucosa's finer one); rect: the part of the texture it covers (zero: all of it)
        // low / high (2026-11-12, optional): each texel's lowest and highest value over the triangles that cover it (OverlapSkinWins)
        private static void Fill(Color[] map, float[] weightSum, Vector2 a, Vector2 b, Vector2 c, Color ca, Color cb, Color cc, int size = Size, Vector4 rect = default(Vector4),
                                 Color[] low = null, Color[] high = null)
        {
            WrapTriangle(a, b, c, out a, out b, out c);
            var at = new Vector2[9];
            for (int k = Repeats(a, b, c, at) - 1; k >= 0; k--)
                FillOnce(map, weightSum, a + at[k], b + at[k], c + at[k], ca, cb, cc, size, rect, low, high);
        }

        private static void FillOnce(Color[] map, float[] weightSum, Vector2 a, Vector2 b, Vector2 c, Color ca, Color cb, Color cc, int size, Vector4 rect,
                                     Color[] low, Color[] high)
        {
            if (rect.z > 0f && rect.w > 0f)
            {
                Vector2 o = new Vector2(rect.x, rect.y), k = new Vector2(1f / rect.z, 1f / rect.w);
                a = Vector2.Scale(a - o, k); b = Vector2.Scale(b - o, k); c = Vector2.Scale(c - o, k);
            }
            a *= size; b *= size; c *= size;
            int x0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.x, Mathf.Min(b.x, c.x))) - 1);
            int x1 = Mathf.Min(size - 1, Mathf.CeilToInt(Mathf.Max(a.x, Mathf.Max(b.x, c.x))) + 1);
            int y0 = Mathf.Max(0, Mathf.FloorToInt(Mathf.Min(a.y, Mathf.Min(b.y, c.y))) - 1);
            int y1 = Mathf.Min(size - 1, Mathf.CeilToInt(Mathf.Max(a.y, Mathf.Max(b.y, c.y))) + 1);
            float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
            if (Mathf.Abs(area) < 1e-6f)
                return;
            float edge = 0.5f / Mathf.Sqrt(Mathf.Abs(area));
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    float px = x + 0.5f, py = y + 0.5f;
                    float l1 = ((c.x - b.x) * (py - b.y) - (px - b.x) * (c.y - b.y)) / area;
                    float l2 = ((a.x - c.x) * (py - c.y) - (px - c.x) * (a.y - c.y)) / area;
                    float l3 = 1f - l1 - l2;
                    if (l1 < -edge || l2 < -edge || l3 < -edge)
                        continue;
                    float w1 = Mathf.Clamp01(l1), w2 = Mathf.Clamp01(l2), w3 = Mathf.Clamp01(l3);
                    float sum = w1 + w2 + w3;
                    if (sum <= 1e-5f)
                        continue;
                    int i = y * size + x;
                    Color value = (ca * w1 + cb * w2 + cc * w3) / sum;
                    map[i] += value;
                    weightSum[i] += 1f;
                    if (low != null && high != null)
                    {
                        // low: the whole sample of the covering triangle with the lowest film (the skin's, all its channels: its own
                        // cleft share in alpha, not the least alpha of any - batch 6: the clitoral hood lost its cleft skin where the
                        // walls overlap it, a straight line across it); high: its highest film
                        if (weightSum[i] < 1.5f || value.r < low[i].r)
                            low[i] = value;
                        if (weightSum[i] < 1.5f || value.r > high[i].r)
                            high[i] = value;
                    }
                }
        }

        // 2026-11-12 (docs/skin/私处与乳房.md 2.11): two surfaces of a mesh can share the same part of the texture (overlapping UV
        // islands: a body mesh's vulva maps its inner walls, all mucosa, over the same texels as the clitoral hood's skin). The map
        // averaged them, and the hood took the walls' mucus in blocks the shape of their triangles: the red specks after the
        // tissue's colour and flush (RT2 batch 4, debug view 3: magenta in straight-edged blocks on the hood). Where the triangles
        // covering a texel disagree on the surface film by more than half a mucosa (its red: (film + 1) / 3, mucosa's full span a
        // third), the skin's wins - the film and the alpha of the triangle with the lowest film (batch 6; not each channel's least): as the
        // shape test, the mucosa rather missed than put on skin. Returns how many texels it settled
        private static int OverlapSkinWins(Color[] map, float[] weightSum, Color[] low, Color[] high)
        {
            int settled = 0;
            for (int i = 0; i < map.Length; i++)
                if (weightSum[i] > 1.5f && high[i].r - low[i].r > 0.15f)
                {
                    map[i].r = low[i].r;
                    map[i].a = low[i].a;
                    settled++;
                }
            return settled;
        }

        // a 3 x 3 box: soft edges between regions (no seam in the highlight)
        // the islands' values grown a few texels into the empty texture around them (each empty texel takes the average of its
        // filled neighbours, ring by ring): the shader's bilinear reads and Soften at an island's edge then stay on that island's
        // values. Left at the neutral default, every UV seam mixed in sebum 0 and vellus 1 - a faint line of other smoothness and
        // of stronger peach fuzz along the seams (the side of the torso, 2026-11-02)
        private static void Dilate(Color[] map, bool[] filled, int rings, int size = Size)
        {
            var next = new List<int>();
            for (int ring = 0; ring < rings; ring++)
            {
                next.Clear();
                for (int y = 0; y < size; y++)
                    for (int x = 0; x < size; x++)
                    {
                        int i = y * size + x;
                        if (filled[i])
                            continue;
                        Color sum = Color.clear;
                        int n = 0;
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            int yy = y + dy;
                            if (yy < 0 || yy >= size)
                                continue;
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                int xx = x + dx;
                                if (xx < 0 || xx >= size || !filled[yy * size + xx])
                                    continue;
                                sum += map[yy * size + xx];
                                n++;
                            }
                        }
                        if (n > 0)
                        {
                            map[i] = sum / n;
                            next.Add(i);
                        }
                    }
                if (next.Count == 0)
                    break;
                foreach (int i in next)
                    filled[i] = true;
            }
        }

        private static void Soften(Color[] map)
        {
            var copy = (Color[])map.Clone();
            for (int y = 0; y < Size; y++)
                for (int x = 0; x < Size; x++)
                {
                    Color sum = Color.clear;
                    int n = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int yy = y + dy;
                        if (yy < 0 || yy >= Size)
                            continue;
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int xx = x + dx;
                            if (xx < 0 || xx >= Size)
                                continue;
                            sum += copy[yy * Size + xx];
                            n++;
                        }
                    }
                    map[y * Size + x] = sum / n;
                }
        }
    }
}
