// KKS RT Bridge, the liquid line: the plugin's side of the GPU particle liquid (docs/liquid/设计.md, docs/liquid/接口.md).
//
// Each camera frame (OnCameraPreCull, right after the bridge's own commit) it sends the native side the game's clock (the
// sum of Time.deltaTime: paused when the game is, never the number of traced frames), the emitters' world positions (bones
// followed) and the characters' boxes (where the inside test runs). It also pushes the [Liquid] settings, the liquid types and
// wetting profiles from the rule packs (profiles.liquids / profiles.wetting), which character meshes are closed solids, the
// test emitter (for the render bot: set=Liquid|Test emitter|true), the debug points over the picture and the statistics line.
using System;
using System.Collections.Generic;
using System.Globalization;
using BepInEx.Configuration;
using BepInEx.Logging;
using KKSRT.Sdk.Materials;
using KKSRT.Sdk.Materials.Engine;
using UnityEngine;
using UnityEngine.Rendering;

namespace KKSRTBridge.Liquid
{
    // what colours the debug points: their state (free, on a surface, pushed out) or their liquid (its rule pack's debugColor)
    internal enum DebugPointColour
    {
        State,
        LiquidType,
    }

    internal enum DebugFlip
    {
        Auto,
        Flip,
        Keep,
    }

    // P2: the liquid surface's size against the depth's (native: 0 the tier's, 1, 2, 4)
    // the liquid surface's terms on their own, to see which makes what (Liquid|Surface terms; the render bot sets it)
    internal enum LiquidSurfaceTerms
    {
        All,              // the surface as drawn
        NoRefraction,     // the picture behind seen straight through (no refraction's shift)
        NoSurroundings,   // without the reflection of its surroundings (Fresnel x the indirect light round it)
        NoHighlights,     // without the lights' highlights
        BodyOnly,         // only what comes through it and from inside it (no reflection, no highlight)
        SurroundingsOnly, // only the reflection of its surroundings
        HighlightsOnly,   // only the lights' highlights
        Behind,           // only the picture behind where the refracted ray leaves it
        Fresnel,          // grey: the Fresnel reflectance
        Thickness,        // grey: its thickness, 0 - 5 mm
        Normals,          // its normals (world, 0.5 + 0.5 n)
        LiesOn,           // where it lies: green on the skin (the skin's optics under it), blue on another surface, red in the air
        Glow,             // the glowing surface its mirror ray meets, as the room draws that surface (black: none)
        LitGround,        // the light its body is lit with (the ground's: the skin pass's where skin is under it)
        Marks,            // red: skin under it by the skin pass's mark; green: how much it touches the ground; blue: near a surface
    }

    internal enum LiquidSurfaceSize
    {
        Auto,    // half the screen's size (a quarter on the low memory tier)
        Full,
        Half,
        Quarter,
    }

    // the VRAM tier the liquid sizes itself by (docs/显存与性能方案.md 2.1; native TierLimits)
    internal enum LiquidMemoryTier
    {
        Auto,   // the bridge's [Performance] VRAM tier (RtBridgePlugin.VramTier)
        High,   // 16 GB and more
        Medium, // 12 GB
        Low,    // 8 GB: the liquid within 128 MB and 1 ms
    }

    internal sealed partial class LiquidSystem
    {
        internal const string Section = "Liquid";
        internal static LiquidSystem Instance;

        private readonly ManualLogSource _log;
        private readonly Func<string, Shader> _bundleShader;

        internal readonly ConfigEntry<bool> On;
        internal readonly ConfigEntry<int> Capacity;
        internal readonly ConfigEntry<float> SpacingMm;
        internal readonly ConfigEntry<float> FineSpacingMm;
        internal readonly ConfigEntry<int> FineCapacity;
        internal readonly ConfigEntry<float> SubstepRate;
        internal readonly ConfigEntry<int> MostSubsteps;
        internal readonly ConfigEntry<int> Iterations;
        internal readonly ConfigEntry<bool> SurfaceDensity;
        internal readonly ConfigEntry<bool> FilmFlow;
        internal readonly ConfigEntry<bool> AdaptiveMpm;
        internal readonly ConfigEntry<float> AmpmLeakHeight;
        internal readonly ConfigEntry<int> ViscosityIterations;
        internal readonly ConfigEntry<float> InsideLength;
        internal readonly ConfigEntry<bool> DebugPoints;
        internal readonly ConfigEntry<DebugFlip> DebugPointsFlip;
        internal readonly ConfigEntry<DebugPointColour> DebugPointsColour;
        internal readonly ConfigEntry<bool> DebugPointsThrough;
        internal readonly ConfigEntry<bool> Verify;
        internal readonly ConfigEntry<bool> HiddenPassThrough;
        internal readonly ConfigEntry<bool> ExportWorld;
        internal readonly ConfigEntry<bool> ExportWorldOnEmit;
        internal readonly ConfigEntry<LiquidMemoryTier> MemoryTier;
        internal readonly ConfigEntry<bool> Wetness;
        internal readonly ConfigEntry<float> StatsEvery;
        internal readonly ConfigEntry<bool> TestOn;
        internal readonly ConfigEntry<bool> SurfaceOn;
        internal readonly ConfigEntry<LiquidSurfaceSize> SurfaceSize;
        internal readonly ConfigEntry<DebugFlip> SurfaceFlip;
        internal readonly ConfigEntry<LiquidSurfaceTerms> SurfaceTerms;
        internal readonly ConfigEntry<bool> SurfaceShadow;
        // P2: the liquid on the picture (docs/liquid, the design, section 15): its two textures, the composite and its optics
        private Camera _surfaceCamera;
        private CommandBuffer _surfaceBuffer;
        private Material _surfaceMaterial;
        private Texture2D _surfaceA, _surfaceB;
        // (2026-11-18) the native views each wrapper was made for: a new view gets a new wrapper. UpdateExternalTexture onto
        // another view kept the old one's texture alive - the bridge restarts twice a scene load, each time a new atlas (128 MB)
        // and liquid surface (71 MB) of the same size: ~270 MB a load stayed with the wrappers' Destroy at Detach alone
        private IntPtr _atlasView, _atlasTypesView, _surfaceAView, _surfaceBView, _debugView;
        private bool _surfaceShaderMissing;
        private readonly Vector4[] _optics = new Vector4[LiquidNative.MaxTypes];
        private readonly Vector4[] _scatter = new Vector4[LiquidNative.MaxTypes];
        private readonly Vector4[] _debugColours = new Vector4[LiquidNative.MaxTypes]; // the highlight view (skin debug view 15)
        private readonly float[] _lightData = new float[48];
        private readonly List<Vector4> _lightScratch = new List<Vector4>();
        private static readonly int SurfaceAId = Shader.PropertyToID("_KKSU_LiquidA");
        private static readonly int SurfaceBId = Shader.PropertyToID("_KKSU_LiquidB");
        private static readonly int SurfaceSizeId = Shader.PropertyToID("_KKSU_LiquidSize");
        private static readonly int GrabId = Shader.PropertyToID("_KKSU_LiquidGrab");
        private static readonly int ViewProjId = Shader.PropertyToID("_KKSU_LiquidViewProj");
        private static readonly int InvViewProjId = Shader.PropertyToID("_KKSU_LiquidInvViewProj");
        private static readonly int CameraId = Shader.PropertyToID("_KKSU_LiquidCamera");
        private static readonly int ForwardId = Shader.PropertyToID("_KKSU_LiquidForward");
        private static readonly int TermsId = Shader.PropertyToID("_KKSU_LiquidTerms");
        private static readonly int ShadowId = Shader.PropertyToID("_KKSU_LiquidShadow");
        private static readonly int OpticsId = Shader.PropertyToID("_KKSU_LiquidOptics");
        private static readonly int ScatterId = Shader.PropertyToID("_KKSU_LiquidScatter");
        private static readonly int DebugColoursId = Shader.PropertyToID("_KKSU_LiquidDebug");
        // the wetness atlas' films' optics for the materials that draw them (skin, room): global, set each frame. Clear film:
        // water's (type 0); turbid film: the liquid type the atlas' turbid channel is (the turbid type emitted last; one
        // for the whole atlas). xyz sigma_a (per mm), w index of refraction; the turbid film's sigma_s' (per mm) apart
        private static readonly int WetFilmClearId = Shader.PropertyToID("_KKSU_WetFilmClear");
        private static readonly int WetFilmTurbidId = Shader.PropertyToID("_KKSU_WetFilmTurbid");
        private static readonly int WetFilmTurbidScatterId = Shader.PropertyToID("_KKSU_WetFilmTurbidScatter");
        private static readonly int LightPosId = Shader.PropertyToID("_KKSU_LightPos");
        private static readonly int LightColorId = Shader.PropertyToID("_KKSU_LightColor");
        private static readonly int LightSpotId = Shader.PropertyToID("_KKSU_LightSpot");
        private static readonly int LightParamsId = Shader.PropertyToID("_KKSU_LightParams");
        internal readonly ConfigEntry<string> TestBone;
        internal readonly ConfigEntry<EmitterSpace> TestSpace;
        internal readonly ConfigEntry<string> TestOffset;
        internal readonly ConfigEntry<string> TestDirection;
        internal readonly ConfigEntry<float> TestRate;
        internal readonly ConfigEntry<float> TestSpeed;
        internal readonly ConfigEntry<float> TestSpread;
        internal readonly ConfigEntry<string> TestLiquid;
        internal readonly ConfigEntry<float> TestDuration;

        internal bool Running { get; private set; }
        internal readonly List<string> TypeNames = new List<string> { "water" };
        private readonly List<string> _wettingNames = new List<string> { "default", "room" };
        private RuleSet _rulesSent;
        private bool _defaultsSent;
        private readonly float[] _settings = new float[26];
        private readonly float[] _settingsSent = new float[26];
        // P1, the wetness atlas: the texture Unity's shaders read, the rectangles given to renderers
        private Texture2D _atlasTexture;
        private Texture2D _atlasTypesTexture; // the liquid of each texel's films (design section 50)
        private int _atlasGeneration = -1;
        private float _nextRects;
        private readonly Dictionary<int, Renderer> _renderersById = new Dictionary<int, Renderer>();
        // (diagnostics, 2026-11-17, LIQUID_AMPM_MOTION_PROBE=1: the solid surface speed's spikes as the thrusting starts) each
        // character's animator state, transition and root position as last seen
        private static readonly bool MotionProbe = Environment.GetEnvironmentVariable("LIQUID_AMPM_MOTION_PROBE") == "1";
        // 12-13 (a test knob): LIQUID_TEST_FPS=N caps the game's frame rate while the liquid runs - how much of the neural
        // MPM's time in the game is the game taking the whole card (an uncapped game: every window 4x slower than alone)
        private static readonly int TestFps = ParseTestFps();
        private static int ParseTestFps() { int n; return int.TryParse(Environment.GetEnvironmentVariable("LIQUID_TEST_FPS"), out n) ? n : 0; }
        private readonly Dictionary<int, string> _probeState = new Dictionary<int, string>();
        private readonly Dictionary<int, Vector3> _probeRoot = new Dictionary<int, Vector3>();
        // (2026-11-17) each character's body animator as last seen (its state, the one it blends to, whether it blends), the
        // meshes whose pose this frame is a jump (NoteJumps)
        private readonly Dictionary<int, AnimSeen> _animSeen = new Dictionary<int, AnimSeen>();
        private int[] _jumpIds = new int[256];
        private struct AnimSeen
        {
            public int State, Next;
            public bool Blending;
        }
        private readonly HashSet<int> _rectApplied = new HashSet<int>();
        private readonly HashSet<int> _rectNow = new HashSet<int>();
        private MaterialPropertyBlock _block;
        private int[] _rectIds = new int[256];
        private float[] _rectSt = new float[1024];
        private int[] _rectUv = new int[256];
        private readonly List<bool> _turbidTypes = new List<bool>();
        private static readonly int WetAtlasId = Shader.PropertyToID("_KKSU_WetAtlas"), WetAtlasSizeId = Shader.PropertyToID("_KKSU_WetAtlasSize"),
            WetAtlasOnId = Shader.PropertyToID("_KKSU_WetAtlasOn"), WetAtlasEncodingId = Shader.PropertyToID("_KKSU_WetAtlasEncoding"),
            WetRectId = Shader.PropertyToID("_KKSU_WetRect"), WetUvId = Shader.PropertyToID("_KKSU_WetUV"),
            WetAtlasTypesId = Shader.PropertyToID("_KKSU_WetAtlasTypes"), WetAtlasTypesOnId = Shader.PropertyToID("_KKSU_WetAtlasTypesOn");
        private int _bridgeTier = -1; // the bridge's VRAM tier (SetVramTier), -1 none yet
        private int _tierLogged = -1;
        private bool _settingsEverSent;
        private double _gameTime;
        // the simulated time (the host's STAT_SIM_TICKS): its total, what it moved on since the last frame's stats
        internal double SimulatedSeconds { get; private set; }
        private double _simulatedStep;
        private int _lastSimTicks = -1;
        // emitters that started this frame (sent now, not in the 31 frames before): LogSolids tells where they are
        private readonly List<string> _started = new List<string>();
        private readonly List<Vector3> _startedAt = new List<Vector3>();
        private readonly HashSet<int> _unseenSaid = new HashSet<int>(); // closed meshes warned about (design section 55)
        // (design section 54) the world's picture on its way: asked for when, around what, the emitters then
        private bool _worldPending;
        private float _worldAskedAt;
        private Vector3 _worldCentre;
        private float _worldExtent, _worldRoom;
        private readonly List<Vector3> _worldEmitters = new List<Vector3>(); // position, direction in turn
        private uint[] _worldTexels = new uint[0];
        private readonly float[] _wettingCapacity = new float[LiquidNative.MaxProfiles];
        private Mesh _bakeScratch; // NearestVertex's
        private readonly List<Vector3> _vertexScratch = new List<Vector3>();
        private readonly float[] _emitterData = new float[LiquidNative.MaxEmitters * 16];
        private readonly float[] _boxData = new float[LiquidNative.MaxBoxes * 6];
        private readonly List<LiquidEmitter> _emitterScratch = new List<LiquidEmitter>();
        private LiquidEmitter _testEmitter;
        private string _testKey = "";
        private float _nextStats, _nextMeshScan, _nextFullWarning;
        private readonly Dictionary<int, int> _meshesSent = new Dictionary<int, int>();
        // the characters the liquid passes through (hidden by the user or the game), by instance id: their renderers' ids
        private readonly Dictionary<int, List<int>> _passThrough = new Dictionary<int, List<int>>();
        private readonly Dictionary<int, int> _materialsSent = new Dictionary<int, int>();
        private readonly HashSet<string> _unknownWetting = new HashSet<string>();
        private readonly List<Renderer> _rendererScratch = new List<Renderer>();
        private readonly List<Material> _materialScratch = new List<Material>();
        private readonly Func<IEnumerable<Renderer>> _roomRenderers;
        private float _nextRoomScan;
        private readonly Dictionary<Transform, Dictionary<string, Transform>> _boneCache = new Dictionary<Transform, Dictionary<string, Transform>>();
        private int _depositRequests;
        internal LiquidStats Stats;
        private readonly int[] _counts = new int[LiquidNative.StatCount];
        private readonly float[] _ms = new float[LiquidNative.MsCount];
        // the debug points over the picture
        private Camera _debugCamera;
        private CommandBuffer _debugBuffer;
        private Material _debugMaterial;
        private Texture2D _debugTexture;
        private bool _debugShaderMissing;
        private static readonly int FlipId = Shader.PropertyToID("_KKSU_LiquidFlip");

        internal LiquidSystem(ManualLogSource log, ConfigFile config, Func<string, Shader> bundleShader, Func<IEnumerable<Renderer>> roomRenderers)
        {
            for (int i = 0; i < _optics.Length; i++)
                _optics[i] = new Vector4(0.00034f, 0.000057f, 0.0000092f, 1.333f); // water (measured)
            _log = log;
            _bundleShader = bundleShader;
            _roomRenderers = roomRenderers;
            Instance = this;
            On = config.Bind(Section, "Liquid simulation", true,
                "The bridge's own liquid: GPU particles (Position Based Fluids) that collide with the characters' and the room's real surfaces, " +
                "stay on them by their wetting and follow the skinning. Costs nothing while there is no liquid.");
            Capacity = config.Bind(Section, "Max particles", 65536, new ConfigDescription(
                "How many particles the liquid can hold (the GPU buffers are made for this many; changing it starts over).",
                new AcceptableValueRange<int>(4096, 262144)));
            SpacingMm = config.Bind(Section, "Particle spacing (mm)", 5f, new ConfigDescription(
                "The particles' spacing: 5 mm is 0.125 mL a particle (20 000 particles: 2.5 L). Smaller: finer, more particles for the same volume.",
                new AcceptableValueRange<float>(2f, 20f)));
            FineSpacingMm = config.Bind(Section, "Fine particle spacing (mm)", 1.5f, new ConfigDescription(
                "The fine layer: small amounts of thick liquid (syrup, lotion: the liquid types that ask for it, or an emitter) are " +
                "simulated apart with this spacing, 1.5 mm is 3.4 uL a particle. It runs more substeps (960 a second at 1.5 mm).",
                new AcceptableValueRange<float>(1f, 2.5f)));
            FineCapacity = config.Bind(Section, "Max fine particles", 65536, new ConfigDescription(
                "How many particles the fine layer can hold (1.5 mm: 65536 are 220 mL). Each memory tier caps it (65536 / 32768 / 16384). " +
                "When it is full, what more is poured is not emitted (a warning in the log).",
                new AcceptableValueRange<int>(4096, 131072)));
            SubstepRate = config.Bind(Section, "Substeps per second", 480f, new ConfigDescription(
                "Fixed simulation steps per second of game time (not per traced frame). 480 keeps resting water level at 5 mm " +
                "spacing; 120 lets it sink into itself (the solver backend experiment).", new AcceptableValueRange<float>(60f, 960f)));
            MostSubsteps = config.Bind(Section, "Most substeps a frame", 16, new ConfigDescription(
                "16 at 480 per second keeps up down to 30 frames a second. Fewer than a frame needs: the liquid runs slower than " +
                "the game (a substep is never made longer). After a stall or a load the rest of the time is dropped.",
                new AcceptableValueRange<int>(1, 16)));
            Iterations = config.Bind(Section, "Solver iterations", 3, new ConfigDescription(
                "Density constraint iterations per substep (Position Based Fluids). At least 2: 1 cannot hold resting water up. " +
                "Deep water (half a metre and more) needs more than 3. More substeps help far more than more iterations.",
                new AcceptableValueRange<int>(2, 8)));
            SurfaceDensity = config.Bind(Section, "Surfaces in density", true,
                "Solid surfaces next to a particle count in its density, as if the liquid went on beyond them (short rays each " +
                "substep). Off: the liquid packs against floors and walls.");
            ViscosityIterations = config.Bind(Section, "Viscosity iterations", 8, new ConfigDescription(
                "Viscosity passes per substep: each pass exchanges momentum between neighbouring particles along their line " +
                "(only while a thick liquid is about).", new AcceptableValueRange<int>(0, 32)));
            InsideLength = config.Bind(Section, "Inside test length (m)", 0.1f, new ConfigDescription(
                "How far the rays look for the way out of a body a particle ended up inside (the body moved onto it).",
                new AcceptableValueRange<float>(0f, 0.5f)));
            DebugPoints = config.Bind(Section, "Debug points", false,
                "Draw every particle as a point over the picture: blue free, green on a surface, red pushed out of a body this frame.");
            DebugPointsFlip = config.Bind(Section, "Debug points flip", DebugFlip.Auto,
                "If the debug points are upside down: Flip or Keep instead of Auto (which follows the depth's row order).");
            DebugPointsColour = config.Bind(Section, "Debug points colour", DebugPointColour.State,
                "State: blue free, green on a surface, red pushed out of a body this frame. LiquidType: each liquid in its rule " +
                "pack's debugColor (semen magenta, water blue ...), brighter the faster it moves.");
            DebugPointsThrough = config.Bind(Section, "Debug points through solids", false,
                "Also draw the points a solid hides (dimmed, every other pixel): liquid inside a body or behind it shows.");
            Verify = config.Bind(Section, "Verify", false,
                "Every frame, count the particles still inside a body after the step (both layers; costs a few rays per particle near a character: for finding faults).");
            // skin line, integration (2026-11-03, to control the variable: with the filtering switched off every body counts, the
            // see-through man too): off, no character is passed through, whatever the game shows of it
            HiddenPassThrough = config.Bind(Section, "Hidden characters let the liquid through", true,
                "On: a character the user hides or draws as a see-through silhouette is no solid for the liquid (design section 46). " +
                "Off: every character is solid, shown or not (a test: the liquid as if the filter were not there).");
            ExportWorld = config.Bind(Section, "Export the liquid world", false,
                "Set on: one picture of what the liquid collides with now, from nine directions, as its rays meet it (each mesh its " +
                "own colour, and by uv), the particles and emitters over it, and a legend of every record; into UserData\\kks_rt " +
                "(liquid_world_<time>.png / .txt). Sets itself off again.");
            ExportWorldOnEmit = config.Bind(Section, "Export the liquid world when an emitter starts", false,
                "On: the same picture each time an emitter starts (the moment of a shot).");
            Wetness = config.Bind(Section, "Surface wetness", true,
                "Liquid on a surface wets it (the wetness atlas): sliding drops leave a film, porous materials soak it up, films " +
                "evaporate and soaked materials dry. The shaders read it as _KKSU_WetAtlas (KKSULiquid.cginc). Off frees its memory.");
            FilmFlow = config.Bind(Section, "Film flow", true,
                "Films on the surfaces flow down (thin-film flow) and, on surfaces they only partly wet such as skin, gather into " +
                "beads that hang until they are big enough to run (contact angle hysteresis). Needs Surface wetness.");
            AdaptiveMpm = config.Bind(Section, "Adaptive MPM for semen", false,
                "Design section 85: the semen (the MPM liquids) on AMPM, the adaptive MPM of the port kit (a multi-level grid, " +
                "semi-implicit pressure and viscosity, the semen model with its gels): on a compute queue of its own, in parallel " +
                "with the frame, so its picture is one or two frames behind. Off: the MPM solver in the frame.");
            AmpmLeakHeight = config.Bind(Section, "Debug AMPM leak height (m)", 0f,
                "Diagnostics (2026-11-14): a world height; AMPM logs the first particle to fall below it (where, how fast, the "
                + "solid there). 0: off.");
            MemoryTier = config.Bind(Section, "Memory tier", LiquidMemoryTier.Auto,
                "How much video memory and GPU time the liquid may take: Auto follows the bridge's [Performance] VRAM tier; Low keeps " +
                "it within 128 MB and 1 ms for 8 GB cards. Each tier caps the settings above.");
            StatsEvery = config.Bind(Section, "Statistics every (s)", 5f, new ConfigDescription(
                "A Liquid: line in the log this often while there is liquid (0: never).", new AcceptableValueRange<float>(0f, 120f)));
            SurfaceOn = config.Bind(Section, "Liquid surface", true,
                "Draw the liquid itself: the particles as one surface (smoothed over about two particle spacings), lit by the bridge " +
                "and seen through by its type's optics (clear or milky), hidden behind what stands in front of it.");
            SurfaceSize = config.Bind(Section, "Surface resolution", LiquidSurfaceSize.Auto,
                "The liquid surface's size against the screen: Auto is half (a quarter on the low memory tier); Full for close-ups of " +
                "small amounts (1.5 mm particles are under a pixel across at half size from half a metre).");
            SurfaceFlip = config.Bind(Section, "Surface flip", DebugFlip.Auto,
                "If the liquid comes out upside down or off its place: Flip or Keep instead of Auto (which follows Unity's render target).");
            SurfaceTerms = config.Bind(Section, "Surface terms", LiquidSurfaceTerms.All,
                "Debug: the liquid surface's terms on their own (All: as drawn). NoRefraction, NoSurroundings, NoHighlights leave one " +
                "out; BodyOnly, SurroundingsOnly, HighlightsOnly, Behind show one; Fresnel, Thickness (0 - 5 mm) and Normals show " +
                "what it is drawn from; LiesOn: green on the skin, blue on another surface, red in the air.");
            // (2026-11-18) off until it is smooth: followed in screen space per pixel it comes out hard-edged and in ribs
            // (renders 20261118_224613), and it costs every pixel of the picture a march per light
            SurfaceShadow = config.Bind(Section, "Liquid shadow", false,
                "Experimental: the liquid casts a shadow on what lies behind it and on liquid lying under it (a jet over the skin). " +
                "Followed in screen space: hard-edged for now.");
            TestOn = config.Bind(Section, "Test emitter", false,
                "A test emitter on the first heroine (for the render bot: set=Liquid|Test emitter|true).");
            TestBone = config.Bind(Section, "Test emitter bone", "cf_j_head",
                "The bone it follows (a name in the character's skeleton); empty: the character's root.");
            TestSpace = config.Bind(Section, "Test emitter space", EmitterSpace.WorldAxes,
                "Local: offset and direction turn with the bone. WorldAxes: world axes from the bone's position.");
            TestOffset = config.Bind(Section, "Test emitter offset", "0 0.35 0.05", "x y z in metres from the bone.");
            TestDirection = config.Bind(Section, "Test emitter direction", "0 -1 0", "x y z: where the jet goes.");
            TestRate = config.Bind(Section, "Test emitter rate (litres per second)", 0.1f, new ConfigDescription(
                "0.1 L/s at 5 mm spacing is 800 particles a second.", new AcceptableValueRange<float>(0f, 5f)));
            TestSpeed = config.Bind(Section, "Test emitter speed (m per s)", 1f, new ConfigDescription(
                "The jet's speed (0: it drips).", new AcceptableValueRange<float>(0f, 20f)));
            TestSpread = config.Bind(Section, "Test emitter spread (degrees)", 10f, new ConfigDescription(
                "Half angle of the jet's cone.", new AcceptableValueRange<float>(0f, 60f)));
            TestLiquid = config.Bind(Section, "Test emitter liquid", "water", "The liquid type by name (profiles.liquids: water, milk, oil, syrup, lotion).");
            TestDuration = config.Bind(Section, "Test emitter duration (s)", 0f, new ConfigDescription(
                "Seconds it runs after it is turned on (0: until turned off).", new AcceptableValueRange<float>(0f, 600f)));
        }

        internal int TypeIndex(string name)
        {
            if (string.IsNullOrEmpty(name))
                return -1;
            return TypeNames.IndexOf(name);
        }

        internal int WettingIndex(string name)
        {
            if (string.IsNullOrEmpty(name))
                return -1;
            int i = _wettingNames.IndexOf(name);
            return i < LiquidNative.MaxProfiles ? i : -1;
        }

        // a tier from outside instead of RtBridgePlugin.VramTier (tests): 0 high, 1 medium, 2 low; -1 the bridge's again
        internal void SetVramTier(int tier)
        {
            _bridgeTier = tier < 0 ? -1 : Mathf.Clamp(tier, 0, 2);
        }

        private int EffectiveTier()
        {
            int tier;
            switch (MemoryTier.Value)
            {
                case LiquidMemoryTier.High: tier = 0; break;
                case LiquidMemoryTier.Medium: tier = 1; break;
                case LiquidMemoryTier.Low: tier = 2; break;
                default:
                    // the bridge's [Performance] VRAM tier (0.10.68: RtBridgePlugin.VramTier, by the process's video memory budget)
                    tier = Mathf.Clamp(_bridgeTier >= 0 ? _bridgeTier : RtBridgePlugin.VramTier, 0, 2);
                    break;
            }
            if (tier != _tierLogged)
            {
                _tierLogged = tier;
                _log.LogInfo("Liquid: memory tier " + (tier == 0 ? "high" : tier == 1 ? "medium" : "low") + " (" + MemoryTier.Value +
                             (MemoryTier.Value == LiquidMemoryTier.Auto ? ", the bridge's VRAM tier" : "") + ")");
            }
            return tier;
        }

        // ---- P1: the wetness atlas

        internal bool DepositSurface(Renderer renderer, Rect uv, float clear, float turbid, int liquidType)
        {
            _depositRequests++;
            _renderersById[renderer.GetInstanceID()] = renderer;
            if (liquidType >= 0)
            {
                bool isTurbid = liquidType < _turbidTypes.Count && _turbidTypes[liquidType];
                float total = Mathf.Max(clear, 0f) + Mathf.Max(turbid, 0f);
                clear = isTurbid ? 0f : total;
                turbid = isTurbid ? total : 0f;
            }
            return LiquidNative.RTB_LiquidDepositSurface(renderer.GetInstanceID(), uv.xMin, uv.yMin, uv.xMax, uv.yMax, clear, turbid) == 0;
        }

        // the atlas as a global texture; every renderer with a rectangle gets _KKSU_WetRect (uv scale xy, offset zw) and
        // _KKSU_WetUV (0 uv0, 1 uv1) in its property block (read first: the skin line's body masks share the block)
        private void UpdateAtlas()
        {
            IntPtr view = LiquidNative.RTB_LiquidGetAtlas(out int width, out int height, out int encoding, out int generation);
            // each liquid's debug colour for every shader (the skin's highlight view colours the films by their liquid)
            Shader.SetGlobalVectorArray(DebugColoursId, _debugColours);
            if (view == IntPtr.Zero || width <= 0 || height <= 0)
            {
                Shader.SetGlobalFloat(WetAtlasOnId, 0f);
                Shader.SetGlobalFloat(WetAtlasTypesOnId, 0f);
                if (_atlasTexture != null)
                {
                    UnityEngine.Object.Destroy(_atlasTexture);
                    _atlasTexture = null;
                }
                if (_atlasTypesTexture != null)
                {
                    UnityEngine.Object.Destroy(_atlasTypesTexture);
                    _atlasTypesTexture = null;
                }
                if (_rectApplied.Count > 0)
                    ApplyRects(0);
                return;
            }
            if (_atlasTexture == null || _atlasView != view || _atlasTexture.width != width || _atlasTexture.height != height)
            {
                if (_atlasTexture != null)
                    UnityEngine.Object.Destroy(_atlasTexture);
                _atlasView = view;
                _atlasTexture = Texture2D.CreateExternalTexture(width, height, encoding == 0 ? TextureFormat.RGBAHalf : TextureFormat.RGBA32, false, true, view);
                _atlasTexture.name = "KKS RT liquid wetness atlas";
                _atlasTexture.filterMode = FilterMode.Bilinear;
                _atlasTexture.wrapMode = TextureWrapMode.Clamp;
            }
            Shader.SetGlobalTexture(WetAtlasId, _atlasTexture);
            Shader.SetGlobalVector(WetAtlasSizeId, new Vector4(width, height, 1f / width, 1f / height));
            Shader.SetGlobalFloat(WetAtlasEncodingId, encoding);
            Shader.SetGlobalFloat(WetAtlasOnId, 1f);
            // the films' liquids: point sampled (a type does not blend), the atlas' texel addressing
            IntPtr types = LiquidNative.RTB_LiquidGetAtlasTypes();
            if (types != IntPtr.Zero)
            {
                if (_atlasTypesTexture == null || _atlasTypesView != types || _atlasTypesTexture.width != width || _atlasTypesTexture.height != height)
                {
                    if (_atlasTypesTexture != null)
                        UnityEngine.Object.Destroy(_atlasTypesTexture);
                    _atlasTypesView = types;
                    _atlasTypesTexture = Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBA32, false, true, types);
                    _atlasTypesTexture.name = "KKS RT liquid wetness atlas, the films' liquids";
                    _atlasTypesTexture.filterMode = FilterMode.Point;
                    _atlasTypesTexture.wrapMode = TextureWrapMode.Clamp;
                }
                Shader.SetGlobalTexture(WetAtlasTypesId, _atlasTypesTexture);
                Shader.SetGlobalFloat(WetAtlasTypesOnId, 1f);
            }
            else
                Shader.SetGlobalFloat(WetAtlasTypesOnId, 0f);
            if (generation != _atlasGeneration || Time.unscaledTime >= _nextRects)
            {
                _atlasGeneration = generation;
                _nextRects = Time.unscaledTime + 1f;
                int n = LiquidNative.RTB_LiquidGetRects(_rectIds, _rectSt, _rectUv, _rectIds.Length);
                if (n > _rectIds.Length)
                {
                    _rectIds = new int[n + 64];
                    _rectSt = new float[(n + 64) * 4];
                    _rectUv = new int[n + 64];
                    n = LiquidNative.RTB_LiquidGetRects(_rectIds, _rectSt, _rectUv, _rectIds.Length);
                }
                ApplyRects(Math.Min(n, _rectIds.Length));
            }
        }

        private void ApplyRects(int count)
        {
            if (_block == null)
                _block = new MaterialPropertyBlock();
            _rectNow.Clear();
            for (int i = 0; i < count; i++)
            {
                if (!_renderersById.TryGetValue(_rectIds[i], out Renderer r) || r == null)
                    continue;
                r.GetPropertyBlock(_block);
                _block.SetVector(WetRectId, new Vector4(_rectSt[i * 4], _rectSt[i * 4 + 1], _rectSt[i * 4 + 2], _rectSt[i * 4 + 3]));
                _block.SetFloat(WetUvId, _rectUv[i]);
                r.SetPropertyBlock(_block);
                _rectNow.Add(_rectIds[i]);
            }
            // renderers that lost their rectangle (a new packing left them out, the atlas went): dry
            foreach (int id in _rectApplied)
                if (!_rectNow.Contains(id) && _renderersById.TryGetValue(id, out Renderer r) && r != null)
                {
                    r.GetPropertyBlock(_block);
                    _block.SetVector(WetRectId, Vector4.zero);
                    r.SetPropertyBlock(_block);
                }
            _rectApplied.Clear();
            foreach (int id in _rectNow)
                _rectApplied.Add(id);
            if (_renderersById.Count > 16384)
                _renderersById.Clear();
        }

        // a scene starts loading: the old map's liquid goes, the overlay comes off
        internal void SceneLoading()
        {
            if (Running)
                LiquidNative.RTB_LiquidClear();
            _meshesSent.Clear();
            _materialsSent.Clear();
            _boneCache.Clear();
            _renderersById.Clear();
            _rectApplied.Clear();
            TracesSceneLoading();
            Detach();
        }

        internal void Detach()
        {
            if (_debugCamera != null && _debugBuffer != null)
                _debugCamera.RemoveCommandBuffer(CameraEvent.AfterImageEffects, _debugBuffer);
            _debugCamera = null;
            DetachSurface();
            DropTextures();
        }

        // (2026-11-18: every scene load kept ~330 MB of the card's memory with the liquid on - the renderer line's
        // instance, 4 people, 5 - 6 loads in one process; the native side frees all of it on its own, a restart loop on one
        // device stays flat) Unity's wrappers of the native side's D3D11 views (the wetness atlas, its liquids, the liquid
        // surface's two targets, the debug points) lived on across the bridge's restarts and kept the old textures - the atlas
        // alone 256 MB at the high tier. Dropped whenever the liquid lets go (the bridge's shutdown and restart: Unhook; a
        // scene's load; the liquid off); the next frame wraps the views the native side has then
        private void DropTextures()
        {
            Shader.SetGlobalFloat(WetAtlasOnId, 0f);
            Shader.SetGlobalFloat(WetAtlasTypesOnId, 0f);
            if (_atlasTexture != null)
                UnityEngine.Object.Destroy(_atlasTexture);
            _atlasTexture = null;
            if (_atlasTypesTexture != null)
                UnityEngine.Object.Destroy(_atlasTypesTexture);
            _atlasTypesTexture = null;
            if (_surfaceA != null)
                UnityEngine.Object.Destroy(_surfaceA);
            if (_surfaceB != null)
                UnityEngine.Object.Destroy(_surfaceB);
            _surfaceA = _surfaceB = null;
            if (_debugTexture != null)
                UnityEngine.Object.Destroy(_debugTexture);
            _debugTexture = null;
            _atlasView = _atlasTypesView = _surfaceAView = _surfaceBView = _debugView = IntPtr.Zero;
        }

        private void DetachSurface()
        {
            if (_surfaceCamera != null && _surfaceBuffer != null)
                _surfaceCamera.RemoveCommandBuffer(CameraEvent.BeforeForwardAlpha, _surfaceBuffer);
            _surfaceCamera = null;
        }

        // ---- every camera frame, right after RTB_CommitFrame

        internal void Commit(int frame, Camera camera, ChaControl[] characters)
        {
            try
            {
                PushSettings();
                if (!On.Value)
                {
                    Running = false;
                    Detach();
                    return;
                }
                Running = true;
                _gameTime += Time.deltaTime;
                if (TestFps > 0 && (QualitySettings.vSyncCount != 0 || Application.targetFrameRate != TestFps))
                {
                    QualitySettings.vSyncCount = 0;
                    Application.targetFrameRate = TestFps;
                }
                if (MotionProbe)
                    ProbeMotion(characters);
                PushRules();
                if (Time.unscaledTime >= _nextMeshScan)
                {
                    _nextMeshScan = Time.unscaledTime + 1f;
                    ScanMeshes(characters);
                }
                UpdateTestEmitter(characters);
                _started.Clear();
                _startedAt.Clear();
                int emitters = FillEmitters();
                if (_started.Count > 0)
                    LogSolids(characters);
                UpdateWorldExport(characters, emitters);
                NoteJumps(characters);
                int boxes = FillBoxes(characters);
                SendLights();
                LiquidNative.RTB_LiquidCommit(frame, _gameTime, emitters, _emitterData, boxes, _boxData);
                UpdateDebug(camera);
                UpdateSurface(camera);
                UpdateAtlas();
                UpdateTraces(characters);
                UpdateStats();
            }
            catch (Exception e)
            {
                _log.LogError("Liquid: " + e);
                On.Value = false;
            }
        }

        // (2026-11-17: a change of motion is a jump, not motion) The characters whose pose this frame does not follow
        // from the last: their body animator went to another state with no blend (Play: the game's H scenes at every change of
        // motion, both characters at once - their meshes up to half a metre in that frame, read as 2 - 10 m/s, the liquid on and
        // beside them flung off; LIQUID_AMPM_MOTION_PROBE's records, every jump on a switch's frame), or began a blend shorter
        // than this frame (as abrupt). The end of a blend (the state it went to now the current one) is no jump. Their meshes go
        // to the native side for this frame: no velocity from their motion (where they went still carries what lies on them)
        private void NoteJumps(ChaControl[] characters)
        {
            int n = 0;
            if (characters != null)
            {
                foreach (ChaControl c in characters)
                {
                    if (c == null)
                        continue;
                    Animator a = c.animBody;
                    if (a == null || !a.isActiveAndEnabled || a.runtimeAnimatorController == null)
                        continue;
                    int id = c.GetInstanceID();
                    AnimatorStateInfo now = a.GetCurrentAnimatorStateInfo(0);
                    bool blending = a.IsInTransition(0);
                    var seen = new AnimSeen { State = now.fullPathHash, Next = blending ? a.GetNextAnimatorStateInfo(0).fullPathHash : 0, Blending = blending };
                    bool jumped = false;
                    if (_animSeen.TryGetValue(id, out AnimSeen was))
                    {
                        if (!blending)
                            jumped = seen.State != was.State && !(was.Blending && was.Next == seen.State);
                        else if (!was.Blending || was.Next != seen.Next)
                        {
                            AnimatorTransitionInfo t = a.GetAnimatorTransitionInfo(0);
                            float seconds = t.durationUnit == DurationUnit.Fixed ? t.duration : t.duration * now.length;
                            jumped = seconds < Time.deltaTime;
                        }
                    }
                    _animSeen[id] = seen;
                    if (!jumped)
                        continue;
                    int first = n;
                    foreach (Renderer r in c.GetComponentsInChildren<Renderer>(true))
                    {
                        if (r == null)
                            continue;
                        if (n == _jumpIds.Length)
                            Array.Resize(ref _jumpIds, n * 2);
                        _jumpIds[n++] = r.GetInstanceID();
                    }
                    if (MotionProbe)
                        _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "Liquid: motion probe: game time {0:0.000} s: {1}: a jump ({2} meshes, no velocity from them this frame)",
                            _gameTime, c.chaFile != null && c.chaFile.parameter != null ? c.chaFile.parameter.fullname : c.name, n - first));
                }
            }
            LiquidNative.RTB_LiquidSurfaceJumps(_jumpIds, n);
        }

        // (diagnostics, LIQUID_AMPM_MOTION_PROBE=1) a character's body animator changing state or starting / ending a transition, or
        // its root moving more than a centimetre in a frame: logged with the liquid's game time (the native motion probe's clock)
        private void ProbeMotion(ChaControl[] characters)
        {
            if (characters == null)
                return;
            foreach (ChaControl c in characters)
            {
                if (c == null)
                    continue;
                int id = c.GetInstanceID();
                string name = c.chaFile != null && c.chaFile.parameter != null ? c.chaFile.parameter.fullname : c.name;
                Animator a = c.animBody;
                if (a != null && a.isActiveAndEnabled)
                {
                    AnimatorStateInfo now = a.GetCurrentAnimatorStateInfo(0);
                    bool moving = a.IsInTransition(0);
                    string state = now.fullPathHash + (moving ? " -> " + a.GetNextAnimatorStateInfo(0).fullPathHash : "");
                    if (!_probeState.TryGetValue(id, out string was) || was != state)
                    {
                        _probeState[id] = state;
                        AnimatorTransitionInfo t = a.GetAnimatorTransitionInfo(0);
                        _log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                            "Liquid: motion probe: game time {0:0.000} s, step {1:0.0} ms: {2}: animator state {3} (was {4}; normalized time {5:0.00}, speed {6:0.00}{7})",
                            _gameTime, Time.deltaTime * 1000f, name, state, was ?? "-", now.normalizedTime, a.speed,
                            moving ? string.Format(CultureInfo.InvariantCulture, ", transition {0:0.000} s at {1:0.00}", t.duration, t.normalizedTime) : ""));
                    }
                }
                Vector3 root = c.transform.position;
                if (_probeRoot.TryGetValue(id, out Vector3 last) && (root - last).sqrMagnitude > 1e-4f)
                    _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "Liquid: motion probe: game time {0:0.000} s: {1}: root moved {2:0.000} m to ({3:0.000}, {4:0.000}, {5:0.000})",
                        _gameTime, name, (root - last).magnitude, root.x, root.y, root.z));
                _probeRoot[id] = root;
            }
        }

        private void PushSettings()
        {
            _settings[0] = On.Value ? 1f : 0f;
            _settings[1] = Capacity.Value;
            _settings[2] = SpacingMm.Value * 0.001f;
            _settings[3] = SubstepRate.Value;
            _settings[4] = MostSubsteps.Value;
            _settings[5] = Iterations.Value;
            _settings[6] = ViscosityIterations.Value;
            // 0 off; 1 by state, 2 by liquid type; + 4 the hidden ones too
            _settings[7] = DebugPoints.Value ? (DebugPointsColour.Value == DebugPointColour.LiquidType ? 2f : 1f) + (DebugPointsThrough.Value ? 4f : 0f) : 0f;
            _settings[8] = InsideLength.Value;
            _settings[9] = 15f;   // frames a contact is kept for the crossing test
            _settings[10] = 200f; // kill radius round the camera (m)
            _settings[11] = -50f; // kill height (m)
            _settings[12] = 0.05f;
            _settings[13] = 0.8f;
            _settings[14] = Verify.Value ? 1f : 0f;
            _settings[15] = EffectiveTier();
            _settings[16] = Wetness.Value ? 1f : 0f;
            _settings[17] = SurfaceDensity.Value ? 1f : 0f;
            _settings[18] = FilmFlow.Value ? 1f : 0f;
            _settings[19] = FineSpacingMm.Value;
            _settings[20] = FineCapacity.Value;
            _settings[21] = SurfaceOn.Value ? 1f : 0f;
            switch (SurfaceSize.Value)
            {
                case LiquidSurfaceSize.Full: _settings[22] = 1f; break;
                case LiquidSurfaceSize.Half: _settings[22] = 2f; break;
                case LiquidSurfaceSize.Quarter: _settings[22] = 4f; break;
                default: _settings[22] = 0f; break;
            }
            _settings[23] = 9.81f; // gravity (the checks set others)
            _settings[24] = AdaptiveMpm.Value ? 1f : 0f;
            _settings[25] = AmpmLeakHeight.Value;
            bool same = _settingsEverSent;
            for (int i = 0; i < _settings.Length && same; i++)
                same = _settings[i] == _settingsSent[i];
            if (same)
                return;
            LiquidNative.RTB_LiquidSettings(_settings, _settings.Length);
            Array.Copy(_settings, _settingsSent, _settings.Length);
            _settingsEverSent = true;
        }

        // ---- the rule packs' liquid types and wetting profiles (again whenever the packs are read again)

        private void PushRules()
        {
            RuleSet rules = MaterialHooks.Engine?.Rules;
            if (rules == null)
            {
                if (!_defaultsSent)
                {
                    _defaultsSent = true;
                    SendType(0, null); // water's built-in values
                }
                return;
            }
            if (ReferenceEquals(rules, _rulesSent))
                return;
            _rulesSent = rules;
            TypeNames.Clear();
            TypeNames.Add("water");
            foreach (string name in rules.LiquidOrder)
                if (name != "water" && TypeNames.Count < LiquidNative.MaxTypes)
                    TypeNames.Add(name);
            for (int i = 0; i < TypeNames.Count; i++)
                SendType(i, rules.Liquids.TryGetValue(TypeNames[i], out LiquidModel m) ? m : null);
            _wettingNames.Clear();
            _wettingNames.Add("default");
            _wettingNames.Add("room");
            foreach (string name in rules.WettingOrder)
                if (name != "default" && name != "room" && _wettingNames.Count < LiquidNative.MaxProfiles)
                    _wettingNames.Add(name);
            for (int i = 0; i < _wettingNames.Count; i++)
                SendWetting(i, rules.Wetting.TryGetValue(_wettingNames[i], out WettingModel w) ? w : null);
            _meshesSent.Clear(); // the profiles' indices may have moved
            _materialsSent.Clear();
            _log.LogInfo("Liquid: " + TypeNames.Count + " liquid types (" + string.Join(", ", TypeNames.ToArray()) + "), " + _wettingNames.Count +
                         " wetting profiles from the rule packs");
        }

        private static float F(double? v, double fallback) => (float)(v ?? fallback);

        private static void LiquidInstanceCapacity(int index, float capacity)
        {
            if (Instance != null)
                Instance._wettingCapacity[index] = capacity;
        }

        // ---- (design section 54) the liquid's world as a picture: asked for on the setting or an emitter's start, drawn by the
        // native side as the liquid's rays meet the world, read back a few frames later; the emitters drawn over it here, a PNG
        // and a legend written to UserData\kks_rt

        private void UpdateWorldExport(ChaControl[] characters, int emitters)
        {
            bool ask = ExportWorld.Value || ExportWorldOnEmit.Value && _started.Count > 0;
            if (ExportWorld.Value)
                ExportWorld.Value = false;
            if (ask && !_worldPending)
                AskWorld(characters, emitters);
            if (_worldPending)
                TakeWorld();
        }

        private void AskWorld(ChaControl[] characters, int emitters)
        {
            // round the characters (their bodies and faces as posed), else round the first emitter
            Bounds b = default;
            bool any = false;
            if (characters != null)
                foreach (ChaControl c in characters)
                    foreach (Renderer r in c != null ? new[] { c.rendBody, c.rendFace } : new Renderer[0])
                    {
                        if (r == null)
                            continue;
                        if (any)
                            b.Encapsulate(r.bounds);
                        else
                            b = r.bounds;
                        any = true;
                    }
            if (!any)
                b = new Bounds(emitters > 0 ? new Vector3(_emitterData[2], _emitterData[3], _emitterData[4]) : Vector3.zero, Vector3.one);
            _worldCentre = b.center;
            _worldExtent = Mathf.Max(Mathf.Max(b.extents.x, b.extents.y), Mathf.Max(b.extents.z, 0.15f)) * 1.1f;
            _worldRoom = Mathf.Max(_worldExtent * 3f, 1.5f);
            _worldEmitters.Clear();
            for (int i = 0; i < emitters; i++)
            {
                int at = i * 16;
                _worldEmitters.Add(new Vector3(_emitterData[at + 2], _emitterData[at + 3], _emitterData[at + 4]));
                _worldEmitters.Add(new Vector3(_emitterData[at + 5], _emitterData[at + 6], _emitterData[at + 7]));
            }
            if (LiquidNative.RTB_LiquidWorldRequest(_worldCentre.x, _worldCentre.y, _worldCentre.z, _worldExtent, _worldRoom, 640) != 0)
                return;
            _worldPending = true;
            _worldAskedAt = Time.unscaledTime;
            _log.LogInfo(string.Format(CultureInfo.InvariantCulture, "Liquid: the world's picture asked for, round ({0:0.000}, {1:0.000}, {2:0.000}), {3:0.00} m (the room {4:0.00} m)",
                _worldCentre.x, _worldCentre.y, _worldCentre.z, _worldExtent, _worldRoom));
        }

        private void TakeWorld()
        {
            int got = LiquidNative.RTB_LiquidWorldResult(out int w, out int h, null, 0);
            if (got == 0)
            {
                if (Time.unscaledTime - _worldAskedAt > 15f)
                {
                    _worldPending = false;
                    _log.LogWarning("Liquid: the world's picture did not come back (is the liquid running?)");
                }
                return;
            }
            if (w <= 0 || h <= 0)
                return;
            if (_worldTexels.Length < w * h)
                _worldTexels = new uint[w * h];
            if (LiquidNative.RTB_LiquidWorldResult(out w, out h, _worldTexels, _worldTexels.Length) != 1)
                return;
            _worldPending = false;
            try
            {
                DrawWorldEmitters(w, h);
                string folder = System.IO.Path.Combine(System.IO.Path.Combine(BepInEx.Paths.GameRootPath, "UserData"), "kks_rt");
                System.IO.Directory.CreateDirectory(folder);
                string stem = System.IO.Path.Combine(folder, "liquid_world_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture));
                var bytes = new byte[w * h * 4];
                for (int y = 0; y < h; y++)
                    Buffer.BlockCopy(_worldTexels, y * w * 4, bytes, (h - 1 - y) * w * 4, w * 4); // a texture's rows bottom-up
                var tex = new Texture2D(w, h, TextureFormat.RGBA32, false, false);
                tex.LoadRawTextureData(bytes);
                tex.Apply(false);
                System.IO.File.WriteAllBytes(stem + ".png", tex.EncodeToPNG());
                UnityEngine.Object.Destroy(tex);
                System.IO.File.WriteAllText(stem + ".txt", WorldLegend(w));
                _log.LogInfo("Liquid: the world's picture written: " + stem + ".png, its legend " + stem + ".txt");
            }
            catch (Exception e)
            {
                _log.LogWarning("Liquid: the world's picture could not be written: " + e.Message);
            }
        }

        // a cell's view, as the native side has it (Liquid.hlsl WorldView)
        private static void WorldView(int cell, out Vector3 dir, out Vector3 up, out Vector3 right)
        {
            Vector3[] dirs =
            {
                new Vector3(0f, 0f, 1f), new Vector3(0f, 0f, -1f), new Vector3(1f, 0f, 0f), new Vector3(-1f, 0f, 0f), new Vector3(0f, -1f, 0f),
                new Vector3(0f, 1f, 0f), new Vector3(0.5f, -0.70710678f, 0.5f).normalized, new Vector3(0f, 0f, 1f), new Vector3(0f, -1f, 0f)
            };
            dir = dirs[Mathf.Clamp(cell, 0, 8)];
            up = Mathf.Abs(dir.y) > 0.99f ? new Vector3(0f, 0f, 1f) : (Vector3.up - dir * Vector3.Dot(Vector3.up, dir)).normalized;
            right = Vector3.Cross(up, dir).normalized;
        }

        private static readonly string[] WorldViewNames =
            { "from -z (looking +z)", "from +z", "from -x", "from +x", "from above", "from below", "from above at 45 degrees", "the room from -z", "the room from above" };

        // each emitter over both pictures: its nozzle a white square, its direction an orange line (15 % of the cell)
        private void DrawWorldEmitters(int w, int h)
        {
            int cell = w / 3;
            for (int k = 0; k + 1 < _worldEmitters.Count; k += 2)
                for (int c = 0; c < 9; c++)
                {
                    WorldView(c, out Vector3 dir, out Vector3 up, out Vector3 right);
                    float e = c >= 7 ? _worldRoom : _worldExtent;
                    Vector2 a = WorldPixel(_worldEmitters[k], right, up, e, cell), b = WorldPixel(_worldEmitters[k] + _worldEmitters[k + 1].normalized * (0.3f * e), right, up, e, cell);
                    for (int grid = 0; grid < 2; grid++)
                    {
                        var at = new Vector2((c % 3) * cell, (c / 3) * cell + grid * 3 * cell);
                        for (int s = 0; s <= 64; s++)
                            WorldPut(Vector2.Lerp(a, b, s / 64f), at, cell, w, h, 0xFF2080FFu);
                        for (int dy = -3; dy <= 3; dy++)
                            for (int dx = -3; dx <= 3; dx++)
                                WorldPut(a + new Vector2(dx, dy), at, cell, w, h, 0xFFFFFFFFu);
                    }
                }
        }

        private Vector2 WorldPixel(Vector3 p, Vector3 right, Vector3 up, float extent, int cell)
        {
            Vector3 rel = p - _worldCentre;
            return new Vector2((Vector3.Dot(rel, right) / extent * 0.5f + 0.5f) * cell, (-Vector3.Dot(rel, up) / extent * 0.5f + 0.5f) * cell);
        }

        private void WorldPut(Vector2 local, Vector2 at, int cell, int w, int h, uint colour)
        {
            if (local.x < 0f || local.y < 0f || local.x >= cell || local.y >= cell)
                return;
            int x = (int)(at.x + local.x), y = (int)(at.y + local.y);
            if (x >= 0 && y >= 0 && x < w && y < h)
                _worldTexels[y * w + x] = colour;
        }

        private string WorldLegend(int width)
        {
            var t = new System.Text.StringBuilder();
            int cell = width / 3;
            t.AppendLine("KKS RT Bridge: the liquid's world (design section 54), " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            t.AppendLine(string.Format(CultureInfo.InvariantCulture, "centre ({0:0.000}, {1:0.000}, {2:0.000}) m; the characters' cells {3:0.00} m to each side, the room's {4:0.00} m; cells {5} texels",
                _worldCentre.x, _worldCentre.y, _worldCentre.z, _worldExtent, _worldRoom, cell));
            t.AppendLine("Cells, left to right, top to bottom (the top 3 rows by mesh, the bottom 3 the same by uv: u red, v green):");
            for (int c = 0; c < 9; c++)
                t.AppendLine("  " + (c / 3 + 1) + "," + (c % 3 + 1) + ": " + WorldViewNames[c]);
            t.AppendLine("By mesh: each mesh its own hue; a closed mesh (a body, a face) full, a character's other parts (hair, clothes) paler, the room greyish;");
            t.AppendLine("  white dots: a material that soaks liquid up; violet hatching: a character the liquid passes through (hidden or a silhouette);");
            t.AppendLine("  particles: cyan free, yellow on a surface, red pushed out of a body this frame; dim red on every other texel: behind or inside a surface;");
            t.AppendLine("  emitters: a white square at the nozzle, an orange line along the jet. Only what the liquid's rays meet is drawn (its masks, its pass-through).");
            int n = LiquidNative.RTB_LiquidWorldRecords(null, 0);
            var records = new int[Math.Max(n, 0) * 8];
            if (n > 0)
                LiquidNative.RTB_LiquidWorldRecords(records, records.Length);
            t.AppendLine();
            t.AppendLine(n + " records: record, mesh id, renderer of whom, class, passed through, wetting profile (absorbs), triangles, kind, mesh slot, material id");
            for (int i = 0; i < n; i++)
            {
                int at = i * 8, mesh = records[at], flags = records[at + 1], profile = flags & 31;
                string cls = (flags & 0x100) != 0 ? "body or face (closed)" : (flags & 0x200) != 0 ? "a character's other part" : "room";
                string wetting = profile < _wettingNames.Count ? _wettingNames[profile] : "profile " + profile;
                bool absorbs = profile < _wettingCapacity.Length && _wettingCapacity[profile] > 0f;
                t.AppendLine(string.Format(CultureInfo.InvariantCulture, "{0,4}  {1,11}  {2}  | {3} | passed {4} | {5}{6} | {7} triangles | kind {8} | slot {9} | material {10}",
                    records[at + 7], mesh, MeshName(mesh), cls, (flags & 0x400) != 0, wetting, absorbs ? " (absorbs)" : "", records[at + 5], records[at + 2],
                    records[at + 3], records[at + 6]));
            }
            return t.ToString();
        }

        private void SendType(int index, LiquidModel m)
        {
            double mu = m?.Viscosity ?? 0.001002;
            ShearThinningModel thinning = m?.ShearThinning; // only the Cross model so far
            var values = new float[22];
            values[0] = F(m?.Density, 998.2);
            values[1] = (float)mu;
            values[2] = thinning != null ? F(thinning.ViscosityInfinite, mu) : (float)mu;
            values[3] = thinning != null ? F(thinning.Time, 0.0) : 0f;
            values[4] = thinning != null ? F(thinning.Exponent, 1.0) : 1f;
            values[5] = F(m?.SurfaceTension, 0.0728);
            // [6 - 9] unused: the splash limit, rebound and smoothing follow from the liquid's own values (design section 23)
            List<double> c = m?.DebugColor;
            values[10] = c != null && c.Count >= 3 ? (float)c[0] : 0.25f;
            values[11] = c != null && c.Count >= 3 ? (float)c[1] : 0.55f;
            values[12] = c != null && c.Count >= 3 ? (float)c[2] : 1f;
            if (index < _debugColours.Length)
                _debugColours[index] = new Vector4(values[10], values[11], values[12], 1f);
            bool turbid = m?.Film == LiquidFilm.Turbid;
            values[13] = turbid ? 1f : 0f;
            values[14] = F(m?.Evaporation, turbid ? 0.04 : 0.05);
            values[15] = F(m?.Spacing, 0.0); // mm; 0: the scene's (2.5 or less: the fine layer)
            values[16] = F(m?.YieldStress, 0.0); // Pa; 0: none (a Bingham gel does not flow below it)
            values[17] = F(m?.Solids, 0.0); // its non-volatile volume fraction: what a dried film of it leaves
            // each liquid's own, for the trace its film leaves (LiquidTraces: the texel's turbid liquid). Until 2026-12-14 the
            // last turbid type sent set them for all: vaginal mucus's 30 Pa and 0.04 (a film of 3 mm held, 122.3 um of crust)
            if (index >= 0 && index < _typeSolids.Length)
            {
                _typeSolids[index] = values[17];
                _typeStaysUm[index] = values[16] > 0f ? values[16] / (1000f * 9.81f) * 1e6f : 400f;
            }
            if (turbid && values[17] > 0f && index < TypeNames.Count && string.Equals(TypeNames[index], "semen", StringComparison.OrdinalIgnoreCase))
            {
                _traceSolids = values[17];
                // what of a lying layer stays where it lies: as thick as its yield stress holds on a wall, tau_y / (rho g)
                // (the density water's within a few percent); none: the film's own 0.4 mm
                _traceStaysUm = values[16] > 0f ? values[16] / (1000f * 9.81f) * 1e6f : 400f;
            }
            // (design section 62) a gel's elastic network: shear modulus (Pa), relaxation time (s; 0 it does not fade),
            // breaking stress (Pa; 0 it never breaks)
            ElasticityModel elastic = m?.Elasticity;
            values[18] = elastic != null ? F(elastic.ShearModulus, 0.0) : 0f;
            values[19] = elastic != null ? F(elastic.RelaxationTime, 0.0) : 0f;
            values[20] = elastic != null ? F(elastic.BreakingStress, 0.0) : 0f;
            // (design section 72) how long the network takes to form after the liquid is shot, s (0: at once)
            values[21] = elastic != null ? F(elastic.CoagulationTime, 0.0) : 0f;
            // P2: its optics for the liquid surface (per mm; water's measured absorption when the pack has none)
            if (index < _optics.Length)
            {
                List<double> ab = m?.Absorption;
                List<double> sc = m?.Scattering;
                _optics[index] = ab != null && ab.Count >= 3
                    ? new Vector4((float)ab[0], (float)ab[1], (float)ab[2], F(m?.Ior, 1.333))
                    : new Vector4(0.00034f, 0.000057f, 0.0000092f, F(m?.Ior, 1.333));
                // w: the scattering's anisotropy g (the mean of the channels'): sigma_s = sigma_s' / (1 - g) dims what is seen
                // straight through it
                List<double> an = m?.Anisotropy;
                float g = 0f;
                if (an != null && an.Count > 0)
                {
                    double sum = 0.0;
                    foreach (double x in an)
                        sum += x;
                    g = Mathf.Clamp((float)(sum / an.Count), 0f, 0.99f);
                }
                _scatter[index] = sc != null && sc.Count >= 3 ? new Vector4((float)sc[0], (float)sc[1], (float)sc[2], g) : Vector4.zero;
            }
            while (_turbidTypes.Count <= index)
                _turbidTypes.Add(false);
            _turbidTypes[index] = turbid;
            LiquidNative.RTB_LiquidSetType(index, values, values.Length);
        }

        private static void SendWetting(int index, WettingModel w)
        {
            var values = new float[8];
            List<double> angle = w?.ContactAngle;
            values[0] = angle != null && angle.Count >= 1 ? (float)angle[0] : 80f;
            values[1] = angle != null && angle.Count >= 2 ? (float)angle[1] : values[0] - 30f;
            values[2] = F(w?.Capacity, 0.0);
            values[3] = F(w?.Sorptivity, 0.0);
            values[4] = F(w?.DryRate, 0.0);
            values[5] = F(w?.Porosity, 0.0);
            values[6] = F(w?.SpreadAnisotropy, 1.0);
            values[7] = F(w?.SlipLength, 0.0);
            if (index >= 0 && index < LiquidNative.MaxProfiles)
                LiquidInstanceCapacity(index, values[2]);
            LiquidNative.RTB_LiquidSetWetting(index, values, values.Length);
        }

        // ---- the meshes and materials: the characters' body and face are closed solids (liquid found inside is pushed out);
        // every material's wetting is the material system's final kksrt.wetting (the default pack names one per character class
        // and per map material name: wetting-defaults.yaml), sent by the material's id (the bridge's: its instance id)

        private void ScanMeshes(ChaControl[] characters)
        {
            bool rooms = Time.unscaledTime >= _nextRoomScan;
            if (rooms)
                _nextRoomScan = Time.unscaledTime + 3f;
            if (characters != null)
                foreach (ChaControl character in characters)
                {
                    if (character == null)
                        continue;
                    _rendererScratch.Clear();
                    character.GetComponentsInChildren(true, _rendererScratch);
                    foreach (Renderer r in _rendererScratch)
                        if (r != null)
                            _renderersById[r.GetInstanceID()] = r; // its name in the log (a passed-through one's too)
                    if (PassThrough(character))
                        continue; // its meshes stay flagged until it shows again
                    foreach (Renderer r in new[] { character.rendBody, character.rendFace })
                    {
                        if (r == null)
                            continue;
                        int id = r.GetInstanceID();
                        if (_meshesSent.ContainsKey(id))
                            continue;
                        LiquidNative.RTB_LiquidSetMesh(id, 1, -1);
                        _meshesSent[id] = 1;
                    }
                    _sendingCharacter = true;
                    foreach (Renderer r in _rendererScratch)
                        SendMaterials(r);
                    _sendingCharacter = false;
                }
            if (rooms && _roomRenderers != null)
                foreach (Renderer r in _roomRenderers())
                    SendMaterials(r);
            if (_densitySent.Count > 8192)
                _densitySent.Clear();
            if (_meshesSent.Count > 4096)
                _meshesSent.Clear();
            if (_materialsSent.Count > 16384)
                _materialsSent.Clear();
        }

        // a character the user (or the game) chose not to show is no solid for the liquid (design section 46): hidden
        // (visibleAll off, inactive) or drawn as a silhouette (visibleSimple, the H scene's "transparent" man, whatever its
        // colour's alpha: his is 0.69). Otherwise the liquid hung on an invisible body in the air and dripped
        // off its edges.
        // Its renderers (_rendererScratch, filled by the caller) are flagged for the rays to pass through, and set back when it
        // shows again; logged both ways. true: it is passed through now
        private bool PassThrough(ChaControl character)
        {
            int key = character.GetInstanceID();
            ChaFileStatus status = character.fileStatus;
            bool silhouette = status != null && status.visibleSimple;
            float alpha = status != null ? status.simpleColor.a : 1f;
            bool hidden = !character.visibleAll || !character.gameObject.activeInHierarchy || silhouette;
            if (!HiddenPassThrough.Value)
                hidden = false; // the filter off: shown or not, a solid (a hidden one already flagged is set back below)
            bool was = _passThrough.TryGetValue(key, out List<int> flagged);
            if (hidden == was)
            {
                if (hidden)
                    foreach (Renderer r in _rendererScratch)
                        if (r != null && !flagged.Contains(r.GetInstanceID()))
                        {
                            flagged.Add(r.GetInstanceID());
                            LiquidNative.RTB_LiquidSetMesh(r.GetInstanceID(), 2, -1); // one added while hidden (dressed anew)
                        }
                return hidden;
            }
            string name = character.chaFile != null && character.chaFile.parameter != null ? character.chaFile.parameter.fullname : character.name;
            if (hidden)
            {
                flagged = new List<int>();
                foreach (Renderer r in _rendererScratch)
                    if (r != null)
                    {
                        flagged.Add(r.GetInstanceID());
                        LiquidNative.RTB_LiquidSetMesh(r.GetInstanceID(), 2, -1);
                    }
                _passThrough[key] = flagged;
                _log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                    "Liquid: {0} is not shown (visibleAll {1}, active {2}, silhouette {3}, its alpha {4:0.00}): the liquid passes through its {5} meshes",
                    name, character.visibleAll, character.gameObject.activeInHierarchy, silhouette, alpha, flagged.Count));
            }
            else
            {
                foreach (int id in flagged)
                {
                    LiquidNative.RTB_LiquidSetMesh(id, 0, -1);
                    _meshesSent.Remove(id); // the body and face are sent as closed meshes again
                }
                _passThrough.Remove(key);
                _log.LogInfo("Liquid: " + name + " is shown again: a solid for the liquid");
            }
            return hidden;
        }

        // when an emitter starts: each character, whether the liquid takes it as a solid, and whether its body and face are among
        // the meshes the liquid collides with (the last frame's records: 0 = not in the traced world, and why the bridge may have
        // left it out: enabled, active, layer, shadows). Design section 48: in an H scene's insertion poses the woman took no hit
        private void LogSolids(ChaControl[] characters)
        {
            if (characters == null)
                return;
            var line = new System.Text.StringBuilder("Liquid: an emitter started: ");
            line.Append(string.Join("; ", _started.ToArray()));
            line.Append(". Solids for the liquid:");
            foreach (ChaControl c in characters)
            {
                if (c == null)
                    continue;
                string name = c.chaFile != null && c.chaFile.parameter != null ? c.chaFile.parameter.fullname : c.name;
                line.Append(" | ").Append(name).Append(_passThrough.ContainsKey(c.GetInstanceID()) ? " (passed through)" : " (solid)");
                // how far each starting emitter is from its body's and face's nearest vertex as posed now (the bounds were too
                // big to tell: 0 for both characters)
                foreach (Vector3 at in _startedAt)
                    line.Append(string.Format(CultureInfo.InvariantCulture, ", the emitter {0:0.000} m from its body's nearest vertex, {1:0.000} m from its face's",
                        NearestVertex(c.rendBody, at), NearestVertex(c.rendFace, at)));
                foreach (Renderer r in new[] { c.rendBody, c.rendFace })
                {
                    if (r == null)
                    {
                        line.Append(", a part missing");
                        continue;
                    }
                    int native = LiquidNative.RTB_LiquidMeshFlags(r.GetInstanceID());
                    line.Append(string.Format(CultureInfo.InvariantCulture, ", {0}: {1} records (enabled {2}, active {3}, layer {4}, shadows {5}, forced off {6}{7}; native {8})",
                        r.name, LiquidNative.RTB_LiquidMeshRecords(r.GetInstanceID()), r.enabled, r.gameObject.activeInHierarchy,
                        r.gameObject.layer, r.shadowCastingMode, r.forceRenderingOff, PassedBy(r.GetInstanceID(), c),
                        native < 0 ? "none" : ((native & 1) != 0 ? "closed" : "open") + ((native & 2) != 0 ? ", passed through" : "")));
                }
                // all its shown renderers (clothes, hair, accessories): how many are in the liquid's world, and the first few that
                // are not (whether a part of her is solid and another is not)
                _rendererScratch.Clear();
                c.GetComponentsInChildren(true, _rendererScratch);
                int shown = 0, solid = 0;
                var missing = new List<string>();
                foreach (Renderer r in _rendererScratch)
                {
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy || r is ParticleSystemRenderer)
                        continue;
                    shown++;
                    if (LiquidNative.RTB_LiquidMeshRecords(r.GetInstanceID()) > 0)
                        solid++;
                    else if (missing.Count < 8)
                        missing.Add(r.name + PassedBy(r.GetInstanceID(), c));
                }
                line.Append(string.Format(CultureInfo.InvariantCulture, "; {0} of its {1} shown renderers in the liquid's world{2}", solid, shown,
                    _passThrough.ContainsKey(c.GetInstanceID()) ? " (all of them passed through)" : ""));
                if (missing.Count > 0)
                    line.Append(", not: ").Append(string.Join(", ", missing.ToArray()));
            }
            _log.LogInfo(line.ToString());
        }

        // the distance from a point to a renderer's nearest vertex as posed now (m; -1 none): a skinned mesh baked, its vertices
        // to the world by its transform with or without its scale, whichever matches the renderer's bounds (BakeMesh applies
        // the scale in some Unity versions, not in others)
        private float NearestVertex(Renderer r, Vector3 at)
        {
            if (r == null)
                return -1f;
            Mesh mesh = null;
            if (r is SkinnedMeshRenderer skinned)
            {
                if (_bakeScratch == null)
                    _bakeScratch = new Mesh { name = "KKS RT liquid nearest vertex" };
                skinned.BakeMesh(_bakeScratch);
                mesh = _bakeScratch;
            }
            else
            {
                MeshFilter filter = r.GetComponent<MeshFilter>();
                mesh = filter != null ? filter.sharedMesh : null;
            }
            if (mesh == null)
                return -1f;
            mesh.GetVertices(_vertexScratch);
            if (_vertexScratch.Count == 0)
                return -1f;
            Transform t = r.transform;
            Matrix4x4 scaled = t.localToWorldMatrix, unscaled = Matrix4x4.TRS(t.position, t.rotation, Vector3.one);
            Matrix4x4 m = r is SkinnedMeshRenderer && BoundsMiss(unscaled, r.bounds) < BoundsMiss(scaled, r.bounds) ? unscaled : scaled;
            float best = float.MaxValue;
            foreach (Vector3 v in _vertexScratch)
                best = Mathf.Min(best, (m.MultiplyPoint3x4(v) - at).sqrMagnitude);
            return Mathf.Sqrt(best);
        }

        // how far the vertices (_vertexScratch) put through a transform are from the renderer's bounds: their box's centre and size
        private float BoundsMiss(Matrix4x4 m, Bounds b)
        {
            Vector3 lo = Vector3.positiveInfinity, hi = Vector3.negativeInfinity;
            foreach (Vector3 v in _vertexScratch)
            {
                Vector3 w = m.MultiplyPoint3x4(v);
                lo = Vector3.Min(lo, w);
                hi = Vector3.Max(hi, w);
            }
            return ((lo + hi) * 0.5f - b.center).magnitude + ((hi - lo) - b.size).magnitude;
        }

        // whether another character's pass-through list holds this renderer (its renderers under that one's hierarchy)
        private string PassedBy(int renderer, ChaControl owner)
        {
            foreach (KeyValuePair<int, List<int>> e in _passThrough)
                if (e.Key != owner.GetInstanceID() && e.Value.Contains(renderer))
                    return ", passed through as another character's";
            return "";
        }

        private readonly Dictionary<int, string> _garmentWetting = new Dictionary<int, string>();
        private int _garmentLogged;
        // words in a material's or a renderer's name that name a fabric (any card's or mod's: the fibre's own names)
        private static readonly KeyValuePair<string, string>[] FabricWords =
        {
            new KeyValuePair<string, string>("leather", "leather"), new KeyValuePair<string, string>("latex", "fabric.waterproof"),
            new KeyValuePair<string, string>("rubber", "fabric.waterproof"), new KeyValuePair<string, string>("vinyl", "fabric.waterproof"),
            new KeyValuePair<string, string>("enamel", "fabric.waterproof"), new KeyValuePair<string, string>("raincoat", "fabric.waterproof"),
            new KeyValuePair<string, string>("nylon", "cloth.synthetic"), new KeyValuePair<string, string>("polyester", "cloth.synthetic"),
            new KeyValuePair<string, string>("spandex", "cloth.synthetic"), new KeyValuePair<string, string>("lycra", "cloth.synthetic"),
            new KeyValuePair<string, string>("satin", "cloth.synthetic"), new KeyValuePair<string, string>("swim", "cloth.synthetic"),
            new KeyValuePair<string, string>("mizugi", "cloth.synthetic"), new KeyValuePair<string, string>("bikini", "cloth.synthetic"),
            new KeyValuePair<string, string>("stocking", "cloth.synthetic"), new KeyValuePair<string, string>("tights", "cloth.synthetic"),
            new KeyValuePair<string, string>("cotton", "cloth.cotton"), new KeyValuePair<string, string>("denim", "cloth.cotton"),
            new KeyValuePair<string, string>("jeans", "cloth.cotton"), new KeyValuePair<string, string>("towel", "cloth.cotton"),
            new KeyValuePair<string, string>("knit", "cloth.cotton"), new KeyValuePair<string, string>("tshirt", "cloth.cotton"),
            new KeyValuePair<string, string>("t-shirt", "cloth.cotton"), new KeyValuePair<string, string>("yukata", "cloth.cotton"),
        };

        // (2026-12-14: different fabrics take a liquid differently) Every garment of class cloth was one profile,
        // cloth.default. Told apart here by what the game itself knows of it, on any card: a fabric named in the material's or
        // the renderer's name; else the outfit worn (the game's swimsuit set: synthetic; its bath set: a cotton towel); else
        // the garment's slot (underwear and socks: cotton knit; pantyhose: nylon; shoes: leather; tops, bottoms and gloves stay
        // the unknown fibre). All estimates of what such garments are usually made of, a card's own kksrt.wetting above them.
        // null: nothing more is known
        private string GarmentWetting(Renderer renderer, Material material)
        {
            int id = renderer.GetInstanceID();
            if (_garmentWetting.TryGetValue(id, out string known))
                return known;
            if (_garmentWetting.Count > 8192)
                _garmentWetting.Clear();
            string found = null, why = null;
            string names = ((material != null ? material.name : "") + " " + renderer.name).ToLowerInvariant();
            foreach (KeyValuePair<string, string> word in FabricWords)
                if (names.Contains(word.Key))
                {
                    found = word.Value;
                    why = "named " + word.Key;
                    break;
                }
            ChaControl character = found == null ? renderer.GetComponentInParent<ChaControl>() : null;
            if (character != null)
            {
                int outfit = character.fileStatus != null ? character.fileStatus.coordinateType : 0;
                int slot = -1;
                GameObject[] clothes = character.objClothes;
                for (int i = 0; clothes != null && i < clothes.Length && slot < 0; i++)
                    if (clothes[i] != null && renderer.transform.IsChildOf(clothes[i].transform))
                        slot = i;
                if (slot >= 0)
                {
                    // the game's slots: 0 top, 1 bottom, 2 bra, 3 shorts, 4 gloves, 5 pantyhose, 6 socks, 7 / 8 shoes; its outfits:
                    // 1 swimsuit, 3 bath
                    if (slot == 7 || slot == 8) { found = "leather"; why = "shoes"; }
                    else if (slot == 5) { found = "cloth.synthetic"; why = "pantyhose"; }
                    // (not by the outfit's number: a card's set 3 was a kimono, taken for the bath towel - renders 20261214_210759)
                    else if (slot == 2 || slot == 3 || slot == 6) { found = "cloth.cotton"; why = slot == 6 ? "socks" : "underwear"; }
                }
            }
            if (found != null && WettingIndex(found) < 0)
                found = null;
            _garmentWetting[id] = found;
            if (_garmentLogged < 80)
            {
                _garmentLogged++;
                ChaControl whose = character != null ? character : renderer.GetComponentInParent<ChaControl>();
                _log.LogInfo("Liquid: " + renderer.name + " (" + (material != null ? material.name : "") + "; " +
                             (whose != null && whose.chaFile != null && whose.chaFile.parameter != null ? whose.chaFile.parameter.fullname : "no character") +
                             ", outfit " + (whose != null && whose.fileStatus != null ? whose.fileStatus.coordinateType : -1) + "): wetting " +
                             (found ?? "cloth.default (nothing more known)") + (why != null ? " (" + why + ")" : ""));
            }
            return found;
        }

        private bool _sendingCharacter;
        private readonly HashSet<int> _densitySent = new HashSet<int>();
        private int _densityLogged;

        // (2026-12-14: more of the wetness atlas for the clothes) A mesh's rectangle was sized as if its uv islands
        // filled 0.7 of their square evenly. Her top's fill a seventh of it, one panel stretched further: 8 mm a texel there,
        // a wet patch ten texels wide. From the mesh's own triangles: what they cover of the square (the mean density, for
        // the films' thickness too), and how much sparser its sparsest quarter (by surface) is than the mean; the rectangle's
        // side by both, 0.5 - 3 x the plain rule's. Hair at half of that: strands' cards share their texels, wetness on
        // hair is a strand's, not a drop's, and a head of hair held the atlas' largest rectangle
        private void SendMeshDensity(Renderer renderer, bool hair)
        {
            Mesh mesh = renderer is SkinnedMeshRenderer skinned ? skinned.sharedMesh : renderer.GetComponent<MeshFilter>()?.sharedMesh;
            if (mesh == null || !mesh.isReadable)
                return;
            Vector3[] v = mesh.vertices;
            Vector2[] uv = mesh.uv;
            int[] t = mesh.triangles;
            if (v == null || uv == null || t == null || uv.Length != v.Length || t.Length < 3)
                return;
            var density = new List<KeyValuePair<float, float>>(t.Length / 3); // uv per metre, surface
            double surface = 0.0, covered = 0.0;
            for (int i = 0; i + 2 < t.Length; i += 3)
            {
                int a = t[i], b = t[i + 1], c = t[i + 2];
                if (a < 0 || b < 0 || c < 0 || a >= v.Length || b >= v.Length || c >= v.Length)
                    continue;
                float area = 0.5f * Vector3.Cross(v[b] - v[a], v[c] - v[a]).magnitude;
                Vector2 d1 = uv[b] - uv[a], d2 = uv[c] - uv[a];
                float inUv = 0.5f * Mathf.Abs(d1.x * d2.y - d1.y * d2.x);
                if (!(area > 1e-10f) || float.IsNaN(inUv) || float.IsInfinity(inUv))
                    continue;
                surface += area;
                covered += inUv;
                density.Add(new KeyValuePair<float, float>(Mathf.Sqrt(inUv / area), area));
            }
            if (!(surface > 1e-8) || !(covered > 1e-8) || density.Count == 0)
                return;
            density.Sort((x, y) => x.Key.CompareTo(y.Key));
            double quarter = 0.0;
            float sparse = density[density.Count - 1].Key;
            foreach (KeyValuePair<float, float> d in density)
            {
                quarter += d.Value;
                if (quarter >= 0.25 * surface)
                {
                    sparse = d.Key;
                    break;
                }
            }
            float mean = Mathf.Sqrt((float)(covered / surface));
            float cover = Mathf.Clamp((float)covered, 0.01f, 1f);
            float spread = sparse > 1e-6f ? Mathf.Clamp(mean / sparse, 1f, 2f) : 2f;
            // (2 x at most: at 3 x an outfit of many pieces - half-off states, straps, piercings - took the atlas to 31 % of its
            // density and her body from 1008 to 576 texels, renders 20261214_210432)
            float scale = Mathf.Clamp(Mathf.Sqrt(0.7f / cover) * spread, 0.5f, 2f) * (hair ? 0.5f : 1f);
            LiquidNative.RTB_LiquidSetMeshDensity(renderer.GetInstanceID(), cover, scale);
            if (_densityLogged < 80)
            {
                _densityLogged++;
                _log.LogInfo("Liquid: " + renderer.name + ": its triangles cover " + cover.ToString("0.00") + " of the uv square, the sparsest quarter " +
                             spread.ToString("0.00") + " x sparser than the mean" + (hair ? ", hair" : "") + ": its wetness rectangle's side x " + scale.ToString("0.00"));
            }
        }

        private void SendMaterials(Renderer renderer)
        {
            if (renderer == null)
                return;
            _renderersById[renderer.GetInstanceID()] = renderer; // P1: who gets a wetness rectangle
            renderer.GetSharedMaterials(_materialScratch);
            foreach (Material m in _materialScratch)
            {
                if (m == null)
                    continue;
                ResolvedMaterial resolved = MaterialHooks.Describe(m);
                if (resolved == null)
                    continue; // the material system has not seen it (yet)
                string name = resolved.GetText(Params.Wetting);
                // a cloth of unknown fibre: what the garment is tells more (below)
                if (name == "cloth.default")
                    name = GarmentWetting(renderer, m) ?? name;
                if (_sendingCharacter && _densitySent.Add(renderer.GetInstanceID()))
                    SendMeshDensity(renderer, name == "hair");
                int profile = name != null ? WettingIndex(name) : -1;
                if (name != null && profile < 0 && _unknownWetting.Add(name))
                    _log.LogWarning("Liquid: kksrt.wetting '" + name + "' (material '" + m.name + "') is not in profiles.wetting: the default instead");
                int id = m.GetInstanceID();
                // the main line's cloth-wet: the same profile's look for the material's shader (ClothWet.cs)
                WettingModel look = null;
                _rulesSent?.Wetting.TryGetValue(profile >= 0 ? _wettingNames[profile] : "default", out look);
                ClothWet.Apply(m, look);
                if (_materialsSent.TryGetValue(id, out int sent) && sent == profile)
                    continue;
                LiquidNative.RTB_LiquidSetMaterial(id, profile);
                _materialsSent[id] = profile;
            }
        }

        // ---- emitters

        private static Vector3 ParseVector(string text, Vector3 fallback)
        {
            if (string.IsNullOrEmpty(text))
                return fallback;
            string[] parts = text.Split(new[] { ' ', ',', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 3)
                return fallback;
            var v = new Vector3();
            for (int i = 0; i < 3; i++)
            {
                if (!float.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out float f) || float.IsNaN(f) || float.IsInfinity(f))
                    return fallback;
                v[i] = f;
            }
            return v;
        }

        private Transform FindBone(ChaControl character, string name)
        {
            Transform root = character.transform;
            if (string.IsNullOrEmpty(name))
                return root;
            if (!_boneCache.TryGetValue(root, out Dictionary<string, Transform> bones))
                _boneCache[root] = bones = new Dictionary<string, Transform>(StringComparer.Ordinal);
            if (bones.TryGetValue(name, out Transform found) && found != null)
                return found;
            found = Find(root, name, 0);
            bones[name] = found;
            return found;
        }

        private static Transform Find(Transform t, string name, int depth)
        {
            if (t.name == name)
                return t;
            if (depth > 64)
                return null;
            for (int i = 0; i < t.childCount; i++)
            {
                Transform hit = Find(t.GetChild(i), name, depth + 1);
                if (hit != null)
                    return hit;
            }
            return null;
        }

        private void UpdateTestEmitter(ChaControl[] characters)
        {
            if (!TestOn.Value)
            {
                if (_testEmitter != null)
                {
                    LiquidApi.RemoveEmitter(_testEmitter);
                    _testEmitter = null;
                }
                return;
            }
            ChaControl heroine = null;
            if (characters != null)
                foreach (ChaControl c in characters)
                    if (c != null && c.visibleAll && c.gameObject.activeInHierarchy && (heroine == null || (heroine.sex != 1 && c.sex == 1)))
                        heroine = c;
            if (heroine == null)
                return;
            string key = heroine.GetInstanceID() + "|" + TestBone.Value + "|" + TestDuration.Value.ToString(CultureInfo.InvariantCulture);
            if (_testEmitter == null || key != _testKey || _testEmitter.Finished && TestDuration.Value <= 0f)
            {
                if (_testEmitter != null)
                    LiquidApi.RemoveEmitter(_testEmitter);
                Transform bone = FindBone(heroine, TestBone.Value);
                if (bone == null)
                {
                    if (key != _testKey)
                        _log.LogWarning("Liquid: test emitter bone '" + TestBone.Value + "' not found on " + heroine.name + ": the character's root instead");
                    bone = heroine.transform;
                }
                _testEmitter = LiquidApi.CreateEmitter(0, 0f, 0f, 0f, bone);
                _testKey = key;
                _log.LogInfo("Liquid: test emitter on " + heroine.name + " at " + bone.name);
            }
            if (_testEmitter.Finished)
                return;
            int type = TypeIndex(TestLiquid.Value);
            _testEmitter.LiquidType = type >= 0 ? type : 0;
            _testEmitter.Space = TestSpace.Value;
            _testEmitter.Position = ParseVector(TestOffset.Value, new Vector3(0f, 0.35f, 0.05f));
            _testEmitter.Direction = ParseVector(TestDirection.Value, Vector3.down);
            _testEmitter.Rate = TestRate.Value;
            _testEmitter.Speed = TestSpeed.Value;
            _testEmitter.Spread = TestSpread.Value;
            _testEmitter.Duration = TestDuration.Value;
        }

        private int FillEmitters()
        {
            _emitterScratch.Clear();
            _emitterScratch.AddRange(LiquidApi.Emitters);
            float dt = Time.deltaTime;
            int n = 0;
            foreach (LiquidEmitter e in _emitterScratch)
            {
                // its run in simulated time (design section 41): the step the stats tell is the one of the frame before the
                // last, counted when it was sent then (paused, it does not run; the native side counts the same time itself
                // and stops at the duration exactly: this only lets it go after)
                if ((e.SentHistory & 2u) != 0u)
                    e.SimulatedRun += _simulatedStep;
                e.SentHistory <<= 1;
                bool followGone = !ReferenceEquals(e.Follow, null) && e.Follow == null; // destroyed with its character
                if (followGone || e.Duration > 0f && e.SimulatedRun >= e.Duration)
                {
                    e.Finished = true;
                    LiquidApi.Emitters.Remove(e);
                    continue;
                }
                Vector3 position, direction;
                if (e.Follow != null)
                {
                    if (e.Space == EmitterSpace.Local)
                    {
                        position = e.Follow.TransformPoint(e.Position);
                        direction = e.Follow.TransformDirection(e.Direction);
                    }
                    else
                    {
                        position = e.Follow.position + e.Position;
                        direction = e.Direction;
                    }
                }
                else
                {
                    position = e.Position;
                    direction = e.Direction;
                }
                Vector3 velocity = e.HasLast && dt > 1e-5f ? (position - e.LastWorld) / dt : Vector3.zero;
                if (velocity.sqrMagnitude > 400f)
                    velocity = Vector3.zero; // a jump (the character placed anew), not a motion
                e.LastWorld = position;
                e.HasLast = true;
                if (!e.Active || !(e.Rate > 0f) || n >= LiquidNative.MaxEmitters)
                    continue;
                int at = n * 16;
                _emitterData[at] = e.Id;
                _emitterData[at + 1] = Mathf.Clamp(e.LiquidType, 0, LiquidNative.MaxTypes - 1);
                _emitterData[at + 2] = position.x;
                _emitterData[at + 3] = position.y;
                _emitterData[at + 4] = position.z;
                _emitterData[at + 5] = direction.x;
                _emitterData[at + 6] = direction.y;
                _emitterData[at + 7] = direction.z;
                _emitterData[at + 8] = e.Rate;
                _emitterData[at + 9] = Mathf.Max(e.Speed, 0f);
                _emitterData[at + 10] = Mathf.Clamp(e.Spread, 0f, 89f);
                _emitterData[at + 11] = velocity.x;
                _emitterData[at + 12] = velocity.y;
                _emitterData[at + 13] = velocity.z;
                _emitterData[at + 14] = Mathf.Max(e.SpacingMillimetres, 0f);
                _emitterData[at + 15] = Mathf.Max(e.Duration, 0f); // simulated seconds from its first frame (0: until removed)
                if (e.SentHistory == 0u)
                {
                    // starting: where it is as sent (the camera's pre-cull, the animated pose; design section 48)
                    _started.Add(string.Format(CultureInfo.InvariantCulture, "emitter {0} ({1}, following {2}) at ({3:0.000}, {4:0.000}, {5:0.000}) towards ({6:0.00}, {7:0.00}, {8:0.00}), {9:0.0} mL/s at {10:0.00} m/s",
                        e.Id, e.LiquidType >= 0 && e.LiquidType < TypeNames.Count ? TypeNames[e.LiquidType] : "type " + e.LiquidType, e.Follow != null ? e.Follow.name : "nothing", position.x, position.y, position.z,
                        direction.x, direction.y, direction.z, e.Rate * 1000f, e.Speed));
                    _startedAt.Add(position);
                }
                e.SentHistory |= 1u;
                n++;
            }
            return n;
        }

        // the characters' boxes (body and face, 15 cm round them): the inside test runs only there
        private int FillBoxes(ChaControl[] characters)
        {
            int n = 0;
            if (characters == null)
                return 0;
            foreach (ChaControl c in characters)
            {
                if (n >= LiquidNative.MaxBoxes)
                    break;
                if (c == null || !c.visibleAll || !c.gameObject.activeInHierarchy || c.rendBody == null)
                    continue;
                Bounds b = c.rendBody.bounds;
                if (c.rendFace != null)
                    b.Encapsulate(c.rendFace.bounds);
                b.Expand(0.3f);
                if (float.IsNaN(b.min.x) || float.IsInfinity(b.size.x) || b.size.sqrMagnitude > 100f)
                    continue;
                int at = n * 6;
                _boxData[at] = b.min.x;
                _boxData[at + 1] = b.min.y;
                _boxData[at + 2] = b.min.z;
                _boxData[at + 3] = b.max.x;
                _boxData[at + 4] = b.max.y;
                _boxData[at + 5] = b.max.z;
                n++;
            }
            return n;
        }

        // ---- the debug points: the native side's half-size texture, blended over the picture after the image effects (where
        // the render bot takes its shots, after this buffer)

        private void UpdateDebug(Camera camera)
        {
            IntPtr view = LiquidNative.RTB_LiquidGetDebugView(out int width, out int height);
            if (!DebugPoints.Value || view == IntPtr.Zero || width <= 0 || height <= 0 || camera == null)
            {
                Detach();
                // the native side lets its view go a little later: nothing here may hold it then
                if (_debugTexture != null && (!DebugPoints.Value || view == IntPtr.Zero))
                {
                    UnityEngine.Object.Destroy(_debugTexture);
                    _debugTexture = null;
                    _debugBuffer?.Release();
                    _debugBuffer = null;
                }
                return;
            }
            if (_debugMaterial == null)
            {
                Shader shader = _debugShaderMissing ? null : _bundleShader?.Invoke("LiquidDebug");
                if (shader == null)
                {
                    if (!_debugShaderMissing)
                        _log.LogWarning("Liquid: KKSUnified/LiquidDebug is not in kks_unified.unity3d (build_shaders.ps1): no debug points");
                    _debugShaderMissing = true;
                    return;
                }
                _debugMaterial = new Material(shader) { name = "KKS RT liquid debug points" };
            }
            if (_debugTexture == null || _debugView != view || _debugTexture.width != width || _debugTexture.height != height)
            {
                if (_debugTexture != null)
                    UnityEngine.Object.Destroy(_debugTexture);
                _debugView = view;
                _debugTexture = Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBA32, false, true, view);
                _debugTexture.name = "KKS RT liquid debug points";
                _debugTexture.filterMode = FilterMode.Point;
                if (_debugBuffer != null)
                {
                    Detach();
                    _debugBuffer.Release();
                    _debugBuffer = null;
                }
            }
            Native.RTB_GetShadowStats(out int bottomUp, out uint _, out uint _, out int _);
            bool flip = DebugPointsFlip.Value == DebugFlip.Flip || DebugPointsFlip.Value == DebugFlip.Auto && bottomUp != 1;
            _debugMaterial.SetFloat(FlipId, flip ? 1f : 0f);
            if (_debugBuffer == null)
            {
                _debugBuffer = new CommandBuffer { name = "KKS RT Bridge: liquid debug points" };
                _debugBuffer.Blit(_debugTexture, BuiltinRenderTextureType.CameraTarget, _debugMaterial);
            }
            if (_debugCamera != camera)
            {
                Detach();
                camera.AddCommandBuffer(CameraEvent.AfterImageEffects, _debugBuffer);
                _debugCamera = camera;
            }
        }

        // ---- P2: the liquid on the picture

        // lights 0 - 3 as the shaders have them (the bridge's _KKSU_LightPos / Color / Spot, last set by it): the liquid's own
        // shadow rays where it is away from the surfaces
        private void SendLights()
        {
            int count = Mathf.Clamp((int)Shader.GetGlobalVector(LightParamsId).x, 0, 4);
            int sent = 0;
            if (count > 0)
            {
                _lightScratch.Clear();
                Shader.GetGlobalVectorArray(LightPosId, _lightScratch);
                var pos = _lightScratch.ToArray();
                _lightScratch.Clear();
                Shader.GetGlobalVectorArray(LightColorId, _lightScratch);
                var colour = _lightScratch.ToArray();
                _lightScratch.Clear();
                Shader.GetGlobalVectorArray(LightSpotId, _lightScratch);
                var spot = _lightScratch.ToArray();
                for (int i = 0; i < count && i < pos.Length && i < colour.Length && i < spot.Length; i++)
                {
                    Vector4[] rows = { pos[i], colour[i], spot[i] };
                    for (int r = 0; r < 3; r++)
                        for (int c = 0; c < 4; c++)
                            _lightData[i * 12 + r * 4 + c] = rows[r][c];
                    sent = i + 1;
                }
            }
            LiquidNative.RTB_LiquidLights(_lightData, sent * 12);
        }

        // the composite: after the opaque pass (HDR, before the bridge's exposure), the opaque picture copied (what is behind
        // the liquid), then KKSUnified/LiquidSurface over the whole target, writing the liquid's depth
        private void UpdateSurface(Camera camera)
        {
            IntPtr a = LiquidNative.RTB_LiquidGetSurface(out IntPtr b, out int width, out int height);
            if (!SurfaceOn.Value || a == IntPtr.Zero || b == IntPtr.Zero || width <= 0 || height <= 0 || camera == null)
            {
                DetachSurface();
                // the native side lets its views go a little later: nothing here may hold them then
                if (_surfaceA != null && (!SurfaceOn.Value || a == IntPtr.Zero))
                {
                    UnityEngine.Object.Destroy(_surfaceA);
                    UnityEngine.Object.Destroy(_surfaceB);
                    _surfaceA = _surfaceB = null;
                }
                return;
            }
            if (_surfaceMaterial == null)
            {
                Shader shader = _surfaceShaderMissing ? null : _bundleShader?.Invoke("LiquidSurface");
                if (shader == null)
                {
                    if (!_surfaceShaderMissing)
                        _log.LogWarning("Liquid: KKSUnified/LiquidSurface is not in kks_unified.unity3d (build_shaders.ps1): the liquid is not drawn");
                    _surfaceShaderMissing = true;
                    return;
                }
                _surfaceMaterial = new Material(shader) { name = "KKS RT liquid surface" };
            }
            if (_surfaceA == null || _surfaceAView != a || _surfaceBView != b || _surfaceA.width != width || _surfaceA.height != height)
            {
                if (_surfaceA != null)
                    UnityEngine.Object.Destroy(_surfaceA);
                if (_surfaceB != null)
                    UnityEngine.Object.Destroy(_surfaceB);
                _surfaceAView = a;
                _surfaceBView = b;
                _surfaceA = Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBAHalf, false, true, a);
                _surfaceB = Texture2D.CreateExternalTexture(width, height, TextureFormat.RGBA32, false, true, b);
                _surfaceA.name = "KKS RT liquid surface (normal, distance, thickness)";
                _surfaceB.name = "KKS RT liquid surface (light reach, type, flags)";
                _surfaceA.filterMode = _surfaceB.filterMode = FilterMode.Point;
            }
            // The matrices the native side splatted with (the bridge's GPU projection, reversed Z), its rows. Under super
            // resolution the depth is drawn with this frame's sub-pixel jitter, which goes into the projection in
            // OnPreRender - after this, since Commit runs in the bridge's pre-cull. So the plain camera.projectionMatrix
            // here is the unjittered one, while the splat this composites (and the depth the shader reconstructs world
            // positions from, LiquidSurface.shader GpuToWorld) are in the jittered space. RayProjection multiplies this
            // frame's jitter onto the projection it is given, so it hands back the one the depth was drawn with only when it
            // is called after SuperResolution.PreCull and given the unjittered projection - which is the case here (pre-cull,
            // before OnPreRender). Called between OnPreRender and OnPostRender with camera.projectionMatrix it would jitter
            // twice; called before PreCull it would use last frame's jitter. Super resolution off or another camera: the
            // plain one (docs/liquid/设计.md section 86, COMPAT.md section 10 rule 2; the rays' own fix is 444467d)
            // (the jitter it also hands back, in screen UV, is what the liquid's own motion vectors will subtract once the
            // velocity buffer is in; the composite itself does not need it)
            Matrix4x4 projection = SuperResolution.Instance != null
                ? SuperResolution.Instance.RayProjection(camera, camera.projectionMatrix, out float _, out float _)
                : camera.projectionMatrix;
            Matrix4x4 viewProj = GL.GetGPUProjectionMatrix(projection, false) * camera.worldToCameraMatrix;
            Native.RTB_GetShadowStats(out int bottomUp, out uint _, out uint _, out int _);
            Vector3 position = camera.transform.position, forward = camera.transform.forward;
            float flip = SurfaceFlip.Value == DebugFlip.Flip ? -1f : SurfaceFlip.Value == DebugFlip.Keep ? 1f : 0f;
            _surfaceMaterial.SetTexture(SurfaceAId, _surfaceA);
            _surfaceMaterial.SetTexture(SurfaceBId, _surfaceB);
            _surfaceMaterial.SetVector(SurfaceSizeId, new Vector4(width, height, 1f / width, 1f / height));
            _surfaceMaterial.SetMatrix(ViewProjId, viewProj);
            _surfaceMaterial.SetMatrix(InvViewProjId, viewProj.inverse);
            _surfaceMaterial.SetVector(CameraId, new Vector4(position.x, position.y, position.z, bottomUp == 1 ? 1f : 0f));
            _surfaceMaterial.SetVector(ForwardId, new Vector4(forward.x, forward.y, forward.z, flip));
            _surfaceMaterial.SetVectorArray(OpticsId, _optics);
            _surfaceMaterial.SetVectorArray(ScatterId, _scatter);
            _surfaceMaterial.SetVectorArray(DebugColoursId, _debugColours);
            _surfaceMaterial.SetFloat(TermsId, (float)SurfaceTerms.Value);
            _surfaceMaterial.SetFloat(ShadowId, SurfaceShadow.Value ? 1f : 0f);
            // the buffer anew each frame (the camera's matrices back after the copy)
            if (_surfaceBuffer == null)
                _surfaceBuffer = new CommandBuffer { name = "KKS RT Bridge: liquid surface" };
            _surfaceBuffer.Clear();
            _surfaceBuffer.GetTemporaryRT(GrabId, -1, -1, 0, FilterMode.Bilinear, RenderTextureFormat.DefaultHDR);
            _surfaceBuffer.Blit(BuiltinRenderTextureType.CameraTarget, GrabId);
            _surfaceBuffer.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // The camera's matrices back after the copy changed them; the transparent queue drawn after the liquid keeps
            // them. They are baked here, in the bridge's pre-cull, so they must be the projection the frame really draws
            // with: under super resolution the plain camera.projectionMatrix is still unjittered at this point, and every
            // transparent drawn after the liquid lost its jitter (2026-11-13 review of 6ba6ef5; to be confirmed in game)
            _surfaceBuffer.SetViewProjectionMatrices(camera.worldToCameraMatrix, projection);
            _surfaceBuffer.DrawProcedural(Matrix4x4.identity, _surfaceMaterial, 0, MeshTopology.Triangles, 3);
            _surfaceBuffer.ReleaseTemporaryRT(GrabId);
            if (_surfaceCamera != camera)
            {
                DetachSurface();
                camera.AddCommandBuffer(CameraEvent.BeforeForwardAlpha, _surfaceBuffer);
                _surfaceCamera = camera;
            }
        }

        // ---- statistics (a few frames late: read back from the GPU)

        private void UpdateStats()
        {
            if (LiquidNative.RTB_LiquidGetStats(_counts, _counts.Length, _ms, _ms.Length) == 0)
            {
                Stats = new LiquidStats();
                _simulatedStep = 0.0;
                return;
            }
            int ticks = _counts[LiquidNative.CSimTicks];
            _simulatedStep = _lastSimTicks >= 0 ? ((ticks - _lastSimTicks) & 0x7FFFFFFF) * 1e-4 : 0.0;
            if (_simulatedStep > 10.0)
                _simulatedStep = 0.0; // the host started anew
            _lastSimTicks = ticks;
            SimulatedSeconds += _simulatedStep;
            int turbid = Mathf.Clamp(_counts[LiquidNative.CTurbidType], 0, _optics.Length - 1);
            Shader.SetGlobalVector(WetFilmClearId, _optics[0]);
            Shader.SetGlobalVector(WetFilmTurbidId, _optics[turbid]);
            Shader.SetGlobalVector(WetFilmTurbidScatterId, _scatter[turbid]);
            // every liquid's optics by type for whatever reads the atlas's per-texel liquid (_KKSU_WetAtlasTypes: skin,
            // clothes, hair); the surface material sets its own copy too, which overrides these for it
            Shader.SetGlobalVectorArray(OpticsId, _optics);
            Shader.SetGlobalVectorArray(ScatterId, _scatter);
            Stats = new LiquidStats
            {
                Running = true,
                Alive = _counts[LiquidNative.CAlive],
                Free = _counts[LiquidNative.CFree],
                OnSurfaces = _counts[LiquidNative.CAttached],
                PushedOut = _counts[LiquidNative.CPushed],
                InsideAfterStep = _counts[LiquidNative.CInside],
                Floating = _counts[LiquidNative.CFloating],
                Hits = _counts[LiquidNative.CHits],
                NewOnSurfaces = _counts[LiquidNative.CAttachedNew],
                LeftSurfaces = _counts[LiquidNative.CDetached],
                Died = _counts[LiquidNative.CDied],
                Dropped = _counts[LiquidNative.CDropped],
                Substeps = _counts[LiquidNative.CSubsteps],
                FastestMetresPerSecond = _counts[LiquidNative.CFastest] * 0.001f,
                GpuMilliseconds = _ms[0],
                FineAlive = _counts[LiquidNative.CFineAlive],
            };
            // (design section 55) a closed mesh taken as solid that the liquid's rays do not meet: said once a mesh
            int unseen = _counts[LiquidNative.CSolidUnseen], unseenMesh = _counts[LiquidNative.CSolidUnseenMesh];
            if (unseen > 0 && _unseenSaid.Add(unseenMesh))
                _log.LogWarning("Liquid: " + unseen + " closed meshes the liquid takes as solid are not met by its own rays, e.g. " + MeshName(unseenMesh) +
                                ": they are not among what it traces (the bridge filed them under an instance mask the liquid leaves out, " +
                                "such as a see-through card's), and liquid passes through them as through air");
            // poured into a full layer: not emitted (counted; said in the log at most every 30 s)
            if (Stats.Dropped > 0 && Time.unscaledTime >= _nextFullWarning)
            {
                _nextFullWarning = Time.unscaledTime + 30f;
                _log.LogWarning("Liquid: full - " + Stats.Dropped + " particles not emitted this frame (" + Stats.Alive + " alive, " + Stats.FineAlive +
                                " of them fine): [Liquid] Max particles / Max fine particles, or the memory tier, cap it");
            }
            if (StatsEvery.Value <= 0f || Time.unscaledTime < _nextStats || _counts[LiquidNative.CActive] == 0)
                return;
            _nextStats = Time.unscaledTime + StatsEvery.Value;
            _log.LogInfo(string.Format(CultureInfo.InvariantCulture,
                "Liquid: {0} particles ({1} free, {2} on surfaces), this frame: {3} pushed out of a body ({4} crossed back), {5} still inside{6}, " +
                "{7} floating, {8} hits, {9} new on surfaces{40}, {10} left surfaces{35}, {11} died, {12} not emitted (full), fastest {13:0.0} m/s, " +
                "busiest cell {14}, {15} substeps; GPU {16:0.00} ms (frame start {17:0.00}, sort + surfaces {18:0.00}, solve {19:0.00}, collisions {20:0.00}, " +
                "viscosity {21:0.00}, wetness {26:0.00}, debug {22:0.00}); fine layer {27} particles, {28} substeps, {29:0.00} ms " +
                "(sort + walls {31:0.00}, solve {32:0.00}, collisions {33:0.00}, forces + viscosity {34:0.00}); " +
                "memory {24:0.0} MB video, {25:0} KB system{23}; films left this frame: {36} columns, {37:0.###} mL ({38} of them all film){39}; running for: {30}",
                Stats.Alive, Stats.Free, Stats.OnSurfaces, Stats.PushedOut, _counts[LiquidNative.CCrossings], Stats.InsideAfterStep,
                Verify.Value ? "" : " (not checked: [Liquid] Verify off)", Stats.Floating, Stats.Hits, Stats.NewOnSurfaces, Stats.LeftSurfaces, Stats.Died,
                Stats.Dropped, Stats.FastestMetresPerSecond, _counts[LiquidNative.CMaxCell], Stats.Substeps, _ms[0], _ms[1], _ms[2], _ms[3], _ms[4], _ms[5],
                _ms[6], _depositRequests > 0 ? ", " + _depositRequests + " surface deposits asked for" : "",
                _counts[LiquidNative.CVideoKB] / 1024f, _counts[LiquidNative.CSystemKB], _ms[7], Stats.FineAlive, _counts[LiquidNative.CFineSubsteps],
                _ms[8], BusyReasons(_counts[LiquidNative.CBusy]), _ms[9], _ms[10], _ms[11], _ms[12],
                Stats.LeftSurfaces > 0 ? " (" + _counts[LiquidNative.CDetachEdge] + " at an edge, " + _counts[LiquidNative.CDetachPulled] + " pulled off, " +
                                         _counts[LiquidNative.CDetachInside] + " let go inside a body, " + _counts[LiquidNative.CDetachLost] +
                                         " lost their surface)" : "",
                _counts[LiquidNative.CTrailColumns], _counts[LiquidNative.CTrailNl] * 1e-6, _counts[LiquidNative.CFilmGone],
                (_counts[LiquidNative.CHandedOver] > 0 ? "; " + _counts[LiquidNative.CHandedOver] + " landed from the fine layer into the coarse" : "") +
                DepositLine() + LedgerLine() + SurfaceLine() + CarriedLine(), LandingLine()));
        }

        // (design section 60) the columns on characters: carried with the surface under them (its last positions known), or
        // left where they were (not known: the body moves on under them, they keep only to its height)
        private string CarriedLine()
        {
            int carried = _counts[LiquidNative.CCarried], uncarried = _counts[LiquidNative.CUncarried];
            if (carried + uncarried <= 0)
                return "";
            return string.Format(CultureInfo.InvariantCulture, "; on characters: {0} columns carried with the surface, {1} not (its last pose unknown)",
                carried, uncarried);
        }

        // (design section 48) where this frame's new columns landed: bodies and faces (closed meshes), characters' other parts
        // (hair, clothes, accessories), the room
        private string LandingLine()
        {
            if (_counts[LiquidNative.CAttachedNew] <= 0)
                return "";
            int parts = _counts[LiquidNative.CLandParts], room = _counts[LiquidNative.CLandRoom];
            int passed = _counts[LiquidNative.CLandPassed], unknown = _counts[LiquidNative.CLandUnknown];
            return string.Format(CultureInfo.InvariantCulture, " ({0} on bodies and faces, {1} on characters' other parts{2}, {3} on the room{4}{5}{6})",
                _counts[LiquidNative.CLandBody], parts, parts > 0 ? " (e.g. " + MeshName(_counts[LiquidNative.CLandPartsMesh]) + ")" : "",
                room, room > 0 ? " (e.g. " + MeshName(_counts[LiquidNative.CLandRoomMesh]) + ")" : "",
                passed > 0 ? ", " + passed + " on a passed-through character's" : "", unknown > 0 ? ", " + unknown + " on records the tables do not know" : "");
        }

        // a renderer by its id for the log: its name, whose (a character's, passed through or not, or the room), and the flags
        // the native side holds for it (closed, passed through)
        private string MeshName(int id)
        {
            string name = "mesh " + id;
            if (_renderersById.TryGetValue(id, out Renderer r) && r != null)
            {
                ChaControl owner = r.GetComponentInParent<ChaControl>();
                string who = owner == null ? "the room" : owner.chaFile != null && owner.chaFile.parameter != null ? owner.chaFile.parameter.fullname : owner.name;
                if (owner != null && _passThrough.ContainsKey(owner.GetInstanceID()))
                    who += ", passed through";
                name = r.name + " of " + who;
            }
            int flags = LiquidNative.RTB_LiquidMeshFlags(id);
            return name + (flags < 0 ? "" : string.Format(CultureInfo.InvariantCulture, "; native closed {0}, passed {1}", (flags & 1) != 0, (flags & 2) != 0));
        }

        // (design section 48) the fastest surface under an attached column at the frame's start (raw: before the most surface
        // speed), and whose: a surface far faster than a body moves is one whose last positions do not match its present ones
        private string SurfaceLine()
        {
            int mm = _counts[LiquidNative.CSurfaceFastest];
            if (mm <= 0)
                return "";
            int mesh = _counts[LiquidNative.CSurfaceMesh];
            string name = "mesh " + mesh;
            if (_renderersById.TryGetValue(mesh, out Renderer r) && r != null)
            {
                ChaControl owner = r.GetComponentInParent<ChaControl>();
                name = r.name + (owner != null && owner.chaFile != null && owner.chaFile.parameter != null ? " of " + owner.chaFile.parameter.fullname : owner == null ? " (the room)" : "");
            }
            // the game's time step and scale too: the surface's speed is its motion over the liquid's (game) time since the last frame
            return string.Format(CultureInfo.InvariantCulture, "; fastest surface under a column {0:0.00} m/s ({1}; game step {2:0.0} ms, time scale {3:0.##})",
                mm * 0.001f, name, Time.deltaTime * 1000f, Time.timeScale);
        }

        // the volume ledger (design section 41): what the emitters let out against where it is; the rest is in flight in a
        // queue (drops from films, particles handed between layers) or the ledger's rounding
        private string LedgerLine()
        {
            int emitted = _counts[LiquidNative.CVolEmitted];
            if (emitted <= 0)
                return "";
            int[] parts =
            {
                _counts[LiquidNative.CVolParticles], _counts[LiquidNative.CVolFilm], _counts[LiquidNative.CVolSoaked],
                _counts[LiquidNative.CVolResidue], _counts[LiquidNative.CVolEvaporated], _counts[LiquidNative.CVolLost]
            };
            int accounted = 0;
            foreach (int p in parts)
                accounted += p;
            return string.Format(CultureInfo.InvariantCulture,
                "; volume: emitted {0:0.000} mL = particles {1:0.000} + films {2:0.000} + soaked up {3:0.000} + residue {4:0.000} + evaporated {5:0.000} + lost {6:0.000} (unaccounted {7:0.000}, {8:0.0} %); simulated {9:0.00} s",
                emitted * 1e-3, parts[0] * 1e-3, parts[1] * 1e-3, parts[2] * 1e-3, parts[3] * 1e-3, parts[4] * 1e-3, parts[5] * 1e-3,
                (emitted - accounted) * 1e-3, 100.0 * (emitted - accounted) / emitted, SimulatedSeconds);
        }

        // the deposits' columns this frame: what the film behind them was made of (trail = film x rear x speed x time; where none
        // is left, which of them was zero)
        private string DepositLine()
        {
            int n = _counts[LiquidNative.CDepositColumns], unplaced = _counts[LiquidNative.CDepositUnplaced];
            if (n <= 0)
                return unplaced > 0 ? "; " + unplaced + " columns the atlas has no place for" : "";
            return string.Format(
                (unplaced > 0 ? "; " + unplaced + " columns the atlas has no place for" : "") + "; on the atlas {0} columns ({1} receding, {2} with the yield residue), mean height {3:0.00} mm, mean speed {4:0} mm/s, trail before the strip {5:0.###} mL",
                n, _counts[LiquidNative.CDepositRecedes], _counts[LiquidNative.CDepositResidue], _counts[LiquidNative.CDepositHeightUm] / 1000f / n,
                (float)_counts[LiquidNative.CDepositSpeedMm] / n, _counts[LiquidNative.CDepositTrailNl] * 1e-6);
        }

        // why the liquid ran (the host's STAT_BUSY bits): what keeps it working with nothing to show
        private static string BusyReasons(int bits)
        {
            string[] names =
            {
                "coarse emitters", "fine emitters", "a clear", "surface deposits waiting", "drops from films waiting", "coarse particles",
                "fine particles", "films in the atlas", "debug points"
            };
            var on = new List<string>();
            for (int i = 0; i < names.Length; i++)
                if ((bits & (1 << i)) != 0)
                    on.Add(names[i]);
            return on.Count > 0 ? string.Join(", ", on.ToArray()) : "nothing (idle)";
        }
    }
}
