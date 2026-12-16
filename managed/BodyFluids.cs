// KKS RT Bridge, stage 2 (the skin line): the H scene's semen from the bridge's own liquid simulation instead of Obi Fluid
// (docs/skin/体液.md). The liquid line does the physics only (particles, collisions with the real meshes, films); which liquid,
// where and when is this file's.
//
// How the game shoots it (Assembly-CSharp, read with Mono.Cecil 2026-11-03): ObiCtrl.Proc decides by the H animation when and
// calls ObiEmitterCtrl.Play(index, height). Play takes one of the emitter's split patterns (the index, or a random one) and runs a
// coroutine through its parts: for part i it enables the i-th Obi emitter (obiEmitters[i]) at the part's speed (Speed(height),
// metres a second), waits until that emitter has let out its whole particle pool, stops it, waits the part's Wait seconds, and
// goes on. Obi's disk shape sends the particles along the emitter's local +Z. ObiCtrl.Clear calls Stop. Obi collides only with
// capsules and spheres on the body (not the skinned mesh): the stream went into the body or hung in the air.
//
// Here, with [Skin] Semen by the liquid simulation on (off by default until the liquid line draws the liquid itself and it was
// seen on a graphics card): Play runs the same parts on the same emitters' transforms, at the same speeds and waits, but as the
// liquid line's emitters (LiquidApi, reached by reflection: it is in this DLL once the liquid branch is merged; without it Obi
// plays as before), and Obi emits nothing. As much as the game shoots (its Obi pools' particles x their volume;
// 2026-11-03: the game's amounts are far beyond a real one's, its scenes are drawn for them), shared over the parts as the game
// shares it, or the setting's millilitres; the first spurt the thin first fraction, the rest the fresh ejaculate that gels (two
// liquid types, real semen's physics). The condom's, the urine's and the female characters' emitters stay on Obi for now.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class BodyFluids
    {
        internal static ConfigEntry<bool> SemenSimulated;
        internal static ConfigEntry<float> SemenMillilitres;
        internal static ConfigEntry<float> SemenLimit;
        internal static ConfigEntry<float> SemenThinShare;
        internal static ConfigEntry<float> SemenPressureFirst;
        internal static ConfigEntry<float> SemenPressureLast;

        // one part's spurt lasts this long (seconds; an estimate: the contractions come about 0.6 s apart, measured, and the game's
        // parts about as far; docs/skin/体液.md)
        private const float SpurtSeconds = 0.15f;
        // the urethral opening's flow area while it ejaculates (m²; an estimate: a man's urine stream, measured, peaks at about
        // 20 - 25 mL/s leaving at 2.5 - 3 m/s, about 8 mm² of jet; the ejaculate leaves through the same opening). With the game's
        // 1 - 1.5 m/s it gives about 9 - 12 mL/s; each spurt's volume sets how long it flows (docs/skin/体液.md)
        private const float MaleOpening = 8e-6f;
        // the jet's half angle (degrees): 0, a coherent jet. The liquid engine gives each particle its own direction within the
        // angle, so any spread is a spray (3 degrees: a 2 cm wide shower of separate drops at 35 cm); a real jet stays one stream
        // and breaks into drops by itself (surface tension), its direction following the body's motion
        private const float SpreadDegrees = 0f;
        // each spurt this share of the one before: measured, an ejaculate comes in about 7 spurts and the first carries about 20 %,
        // which a ratio of 0.88 gives (over the game's 5 - 8 parts the first then carries 18 - 25 %; 0.65 before 2026-11-03 gave it 37 %)
        private const float SpurtDecay = 0.88f;
        // the liquid types tried in order (the rule packs': the skin line's body-fluids.yaml): the first spurt the thin, watery first
        // fraction (prostatic fluid, it does not gel), the rest the fresh ejaculate that gels within a minute
        private static readonly string[] FirstNames = { "semen.thin", "semen", "milk" };
        private static readonly string[] LiquidNames = { "semen", "lotion", "milk" };

        private static ManualLogSource _log;
        private static Harmony _harmony;
        private static readonly HashSet<int> _loggedCtrls = new HashSet<int>();

        // the game's ObiEmitterCtrl (private fields) and its nested split pattern
        private static FieldInfo _splitInfos, _obiEmitters, _coroutineNow, _urine, _isCondom;
        private static PropertyInfo _params, _paramWait, _particleCount;
        private static MethodInfo _paramSpeed;

        // the liquid line's API, found by name in this assembly
        private static bool _liquidLooked;
        private static PropertyInfo _available;
        private static MethodInfo _findType, _create, _remove;
        private static FieldInfo _eSpace, _ePosition, _eDirection, _eDuration;
        private static object _localSpace;

        // what this file started, per game emitter (its instance id): the liquid emitters, removed by Stop, and the coroutine
        // shooting the parts, stopped by it
        private static readonly Dictionary<int, List<object>> _running = new Dictionary<int, List<object>>();
        private static readonly Dictionary<int, Coroutine> _shooting = new Dictionary<int, Coroutine>();

        internal static void Init(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            SemenSimulated = config.Bind(SkinScattering.Section, "Semen by the liquid simulation", true,
                "Stage 2 (the skin line): the H scene's semen shot by the bridge's own liquid simulation (it lands on and runs over the real " +
                "skinned bodies) instead of Obi Fluid (which collides with capsules and goes into the body). Same timing, directions, " +
                "speeds and amounts as the game's; real semen's physics. Without the liquid simulation in the build (or with it off) the " +
                "game's Obi plays as before (docs/skin/体液.md).");
            SemenMillilitres = config.Bind(SkinScattering.Section, "Semen volume (millilitres)", 0f,
                new ConfigDescription("Stage 2 (the skin line): the volume of one ejaculation, shared out over its spurts as the game shares it. " +
                                      "0: as much as the game shoots (its Obi emitters' particles; the game's amounts are far beyond a real " +
                                      "one's 1.5 - 6 mL, as its scenes are drawn for them), up to the limit below.", new AcceptableValueRange<float>(0f, 200f)));
            SemenLimit = config.Bind(SkinScattering.Section, "Semen volume limit (millilitres)", 30f,
                new ConfigDescription("Stage 2 (the skin line): the most one ejaculation shoots when it follows the game. The game's Obi particles " +
                                      "are 12.6 mm across: its pools come to some 900 mL, an artefact of Obi's coarse particles, not what its " +
                                      "scenes show. 30 mL: about ten times a real one. Each mL is some 300 of the liquid's fine particles " +
                                      "(the third test: 20 000 of them cost the liquid 30 - 55 ms a frame).", new AcceptableValueRange<float>(1f, 200f)));
            SemenThinShare = config.Bind(SkinScattering.Section, "Semen thin first fraction (share of the volume)", ThinShareMeasured,
                new ConfigDescription("Retired 2026-11-14: not read (semen gels within seconds; all of it goes as the gel).",
                                      new AcceptableValueRange<float>(0f, 0.8f)));
            SemenPressureFirst = config.Bind(SkinScattering.Section, "Ejaculation pressure first spurt (cmH2O)", PressureFirstMeasured,
                new ConfigDescription("Stage 2 (the skin line): the urethral driving pressure of the first, strongest spurt. Measured rapid " +
                                      "contractions: 50 - 200 cmH2O; 50 gives the thin first fraction about 2.4 m/s. The spurts between run on a " +
                                      "constant ratio down to the last one's. The panel's slider.", new AcceptableValueRange<float>(5f, 500f)));
            SemenPressureLast = config.Bind(SkinScattering.Section, "Ejaculation pressure last spurt (cmH2O)", PressureLastMeasured,
                new ConfigDescription("Stage 2 (the skin line): the driving pressure of the last, weakest spurt (of 7). 13 cmH2O gives the gelling " +
                                      "semen about 0.55 m/s. The panel's slider.", new AcceptableValueRange<float>(1f, 500f)));
            try
            {
                Type ctrl = AccessTools.TypeByName("ObiEmitterCtrl");
                Type split = ctrl?.GetNestedType("SplitInfo", BindingFlags.Public | BindingFlags.NonPublic);
                Type param = split?.GetNestedType("Param", BindingFlags.Public | BindingFlags.NonPublic);
                if (ctrl == null || split == null || param == null)
                {
                    log.LogInfo("Skin: body fluids: no ObiEmitterCtrl in this game, the semen stays Obi's");
                    return;
                }
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _splitInfos = ctrl.GetField("splitInfos", all);
                _obiEmitters = ctrl.GetField("obiEmitters", all);
                _coroutineNow = ctrl.GetField("coroutineNow", all);
                _urine = ctrl.GetField("Urine", all);
                _isCondom = ctrl.GetField("isCondom", all);
                _params = split.GetProperty("Params", all);
                _paramWait = param.GetProperty("Wait", all);
                _paramSpeed = param.GetMethod("Speed", all, null, new[] { typeof(float) }, null);
                MethodInfo play = AccessTools.Method(ctrl, "Play", new[] { typeof(int), typeof(float) });
                MethodInfo stop = AccessTools.Method(ctrl, "Stop", Type.EmptyTypes);
                if (_splitInfos == null || _obiEmitters == null || _coroutineNow == null || _params == null || _paramWait == null || _paramSpeed == null ||
                    play == null || stop == null)
                {
                    log.LogWarning("Skin: body fluids: ObiEmitterCtrl is not as read (2026-11-03), the semen stays Obi's");
                    return;
                }
                _harmony = new Harmony("kks.rtbridge.bodyfluids");
                _harmony.Patch(play, prefix: new HarmonyMethod(typeof(BodyFluids).GetMethod(nameof(BeforePlay), BindingFlags.Static | BindingFlags.NonPublic)));
                _harmony.Patch(stop, postfix: new HarmonyMethod(typeof(BodyFluids).GetMethod(nameof(AfterStop), BindingFlags.Static | BindingFlags.NonPublic)));
                // whose an emitter is: the game keeps them under its ObiManager's solver, not under the characters (the first
                // test, 2026-11-03: 'ObiManager/solver/emitterDef(Clone)' of no character, so every shot stayed Obi's). ObiCtrl
                // lists the male characters' (obiFluidCtrlMale), the female ones' and an item's apart: read from it as Proc runs
                Type obiCtrl = AccessTools.TypeByName("ObiCtrl");
                Type fluidCtrl = AccessTools.TypeByName("ObiFluidCtrl");
                _ctrlMale = obiCtrl?.GetField("obiFluidCtrlMale", all);
                _ctrlFemale = obiCtrl?.GetField("obiFluidCtrlFemale", all);
                _fluidCtrls = fluidCtrl?.GetProperty("ObiEmitterCtrls", all);
                MethodInfo proc = obiCtrl != null ? AccessTools.Method(obiCtrl, "Proc") : null;
                if (proc != null && _ctrlMale != null && _fluidCtrls != null)
                    _harmony.Patch(proc, prefix: new HarmonyMethod(typeof(BodyFluids).GetMethod(nameof(BeforeProc), BindingFlags.Static | BindingFlags.NonPublic)));
                else
                    log.LogWarning("Skin: body fluids: ObiCtrl's male list not as read: only emitters under a male character are taken over");
            }
            catch (Exception e)
            {
                log.LogWarning("Skin: body fluids: " + e.GetType().Name + ": " + e.Message + " (the semen stays Obi's)");
            }
        }

        // the characters' emitters as the H scene's ObiCtrl lists them (their instance ids), looked at again every 2 s or when the
        // scene's ObiCtrl changes. The female characters' too (2026-11-03): what she lets out of her mouth (Vomit after a finish
        // in the mouth) or her body (after one inside) is the same semen; on Obi it hung on the hidden male's capsules and slid
        // down them (seen in a test)
        private static FieldInfo _ctrlMale, _ctrlFemale;
        private static PropertyInfo _fluidCtrls;
        private static object _obiCtrl;
        private static float _maleListedAt = -10f;
        private static readonly HashSet<int> _maleCtrls = new HashSet<int>();
        private static readonly HashSet<int> _femaleCtrls = new HashSet<int>();

        private static void BeforeProc(object __instance)
        {
            if (__instance == null || (ReferenceEquals(__instance, _obiCtrl) && Time.unscaledTime - _maleListedAt < 2f))
                return;
            _obiCtrl = __instance;
            _maleListedAt = Time.unscaledTime;
            List(_ctrlMale, __instance, _maleCtrls);
            List(_ctrlFemale, __instance, _femaleCtrls);
        }

        private static void List(FieldInfo field, object obiCtrl, HashSet<int> into)
        {
            into.Clear();
            try
            {
                if (field?.GetValue(obiCtrl) is Array fluids)
                    foreach (object fluid in fluids)
                        if (fluid != null && _fluidCtrls.GetValue(fluid, null) is Array ctrls)
                            foreach (object c in ctrls)
                                if (c is MonoBehaviour mb && mb != null)
                                    into.Add(mb.GetInstanceID());
            }
            catch (Exception)
            {
            }
        }

        // the liquid line's LiquidApi, if this DLL has it and it runs
        private static bool LiquidReady()
        {
            if (!_liquidLooked)
            {
                _liquidLooked = true;
                try
                {
                    Assembly own = typeof(BodyFluids).Assembly;
                    Type api = own.GetType("KKSRTBridge.Liquid.LiquidApi", false);
                    Type emitter = own.GetType("KKSRTBridge.Liquid.LiquidEmitter", false);
                    Type space = own.GetType("KKSRTBridge.Liquid.EmitterSpace", false);
                    if (api != null && emitter != null && space != null)
                    {
                        _available = api.GetProperty("Available", BindingFlags.Static | BindingFlags.Public);
                        // by their parameters: the liquid line adds overloads (b38a466: CreateEmitter with a particle spacing), and a
                        // lookup by name alone then throws AmbiguousMatchException - caught, the semen fell back to Obi without a word
                        // (2026-11-03)
                        const BindingFlags api0 = BindingFlags.Static | BindingFlags.Public;
                        _findType = api.GetMethod("FindLiquidType", api0, null, new[] { typeof(string) }, null);
                        _create = api.GetMethod("CreateEmitter", api0, null, new[] { typeof(int), typeof(float), typeof(float), typeof(float), typeof(Transform) }, null);
                        _remove = api.GetMethod("RemoveEmitter", api0, null, new[] { emitter }, null);
                        _simTime = api.GetProperty("SimulationTime", api0); // 4765138: the liquid's own clock (null before it)
                        _eSpace = emitter.GetField("Space");
                        _ePosition = emitter.GetField("Position");
                        _eDirection = emitter.GetField("Direction");
                        _eDuration = emitter.GetField("Duration");
                        _localSpace = Enum.Parse(space, "Local");
                    }
                    _log.LogInfo("Skin: body fluids: the liquid simulation is " +
                                 (api == null ? "not in this build (the liquid line's branch not merged)" :
                                  _create != null && _findType != null && _remove != null ? "in this build" :
                                  "in this build, but its API is not as read (CreateEmitter, FindLiquidType, RemoveEmitter): the semen stays Obi's"));
                }
                catch (Exception e)
                {
                    _create = null;
                    _log.LogWarning("Skin: body fluids: the liquid simulation's API: " + e.Message);
                }
            }
            if (_create == null || _findType == null || _available == null || _remove == null || _eSpace == null || _ePosition == null ||
                _eDirection == null || _eDuration == null)
                return false;
            try
            {
                return (bool)_available.GetValue(null, null);
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static Type _shapeType;

        // the liquid's clock (LiquidApi.SimulationTime, seconds simulated): the waits between spurts and stream parts run on it,
        // not on the game's, as the emitters' durations do since the liquid line's 4765138. When the liquid falls behind (a slow
        // frame simulates at most so many substeps) or a capture stalls the game, the game's clock runs ahead; a spurt pattern
        // timed on it came out short and squeezed (the first test lost two thirds of a 0.15 s spurt at 13 frames a second).
        // Without the property (an older liquid build): the game's clock
        private static PropertyInfo _simTime;

        internal static double LiquidClock()
        {
            if (_simTime != null && LiquidReady())
            {
                try { return (double)_simTime.GetValue(null, null); }
                catch (Exception) { }
            }
            return Time.time; // Unity 2019.4: no timeAsDouble
        }

        // wait this many seconds of the liquid's clock; given up after ten times as long on the game's (the liquid switched off:
        // its clock stops, and the game's effect would stay hidden)
        internal static IEnumerator WaitLiquid(float seconds)
        {
            double until = LiquidClock() + seconds;
            float giveUp = Time.time + Mathf.Max(10f * seconds, 5f);
            while (LiquidClock() < until && Time.time < giveUp)
                yield return null;
        }

        // the opening an Obi emitter's shape stands for (m²): a disk's pi r², its radius scaled with the transform; 0 when unknown
        private static float OpeningArea(Transform at)
        {
            try
            {
                if (at == null)
                    return 0f;
                if (_shapeType == null)
                    _shapeType = AccessTools.TypeByName("Obi.ObiEmitterShape");
                Component shape = _shapeType != null ? at.GetComponent(_shapeType) : null;
                if (shape == null)
                    return 0f;
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                object r = shape.GetType().GetField("radius", all)?.GetValue(shape) ?? shape.GetType().GetProperty("radius", all)?.GetValue(shape, null);
                if (!(r is float radius) || radius <= 0f)
                    return 0f;
                float scale = Mathf.Abs(at.lossyScale.x);
                radius *= scale > 1e-6f ? scale : 1f;
                return Mathf.PI * radius * radius;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        // the size of an Obi emitter's fluid particles (metres): Obi's ObiEmitterBlueprintBase.GetParticleSize in 3D,
        // 1 / (10 resolution^(1/3)), its emitterBlueprint's resolution (Obi.dll, read 2026-11-03); a particle stands for that
        // size cubed. 0 when it cannot be read. (ObiEmitterCtrl.ParticleRadius read 0 in the second test: the game does not set it)
        private static FieldInfo _emitterBlueprint, _resolution;
        private static float ParticleSize(Component emitter)
        {
            try
            {
                if (_emitterBlueprint == null)
                    _emitterBlueprint = emitter.GetType().GetField("emitterBlueprint", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                object blueprint = _emitterBlueprint?.GetValue(emitter);
                if (blueprint == null)
                    return 0f;
                if (_resolution == null)
                    _resolution = blueprint.GetType().GetField("resolution", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                float resolution = _resolution != null && _resolution.GetValue(blueprint) is float r ? r : 0f;
                if (resolution <= 0f)
                    return 0f;
                float size = 1f / (10f * Mathf.Pow(resolution, 1f / 3f));
                return size > 1e-5f && size < 0.1f ? size : 0f;
            }
            catch (Exception)
            {
                return 0f;
            }
        }

        private static readonly HashSet<string> _typeWarned = new HashSet<string>();

        // whether the rule packs have this liquid type (the liquid simulation running)
        internal static bool HasLiquidType(string name)
        {
            try
            {
                return LiquidReady() && _findType != null && (int)_findType.Invoke(null, new object[] { name }) >= 0;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static int SemenType(string[] names)
        {
            foreach (string name in names)
            {
                int index = (int)_findType.Invoke(null, new object[] { name });
                if (index >= 0)
                {
                    // said once: the rule packs did not give the first one (body-fluids.yaml not in kksrt-default's include list
                    // until 2026-11-03: every test shot lotion or water)
                    if (name != names[0] && _typeWarned.Add(names[0]))
                        _log.LogWarning("Skin: body fluids: no liquid type '" + names[0] + "' in the rule packs: '" + name + "' instead");
                    return index;
                }
            }
            if (_typeWarned.Add(names[0]))
                _log.LogWarning("Skin: body fluids: none of " + string.Join(", ", names) + " in the rule packs: water instead");
            return 0;
        }

        // ObiEmitterCtrl.Play(index, height): a male character's semen played by the liquid simulation (false: Obi does not)
        private static bool BeforePlay(MonoBehaviour __instance, int _idx, float _height)
        {
            try
            {
                if (SemenSimulated == null || !SemenSimulated.Value || __instance == null || !LiquidReady())
                    return true;
                // the urine's (HLiquids.cs) and the condom's (the game drops a filled condom) stay Obi's
                ChaControl owner = __instance.GetComponentInParent<ChaControl>();
                bool urine = _urine != null && (bool)_urine.GetValue(__instance), condom = _isCondom != null && (bool)_isCondom.GetValue(__instance);
                int id = __instance.GetInstanceID();
                // a male character's or a female one's (what she lets out of her mouth or body) as the H scene's ObiCtrl lists them
                // first (the scene's roles, generality review K15: a character in the other role keeps it); an emitter in neither
                // list by the sex of the character it is under
                bool listed = _maleCtrls.Contains(id) || _femaleCtrls.Contains(id);
                bool male = listed ? _maleCtrls.Contains(id) : owner != null && owner.sex == 0;
                bool female = listed ? _femaleCtrls.Contains(id) : owner != null && owner.sex == 1;
                if (_loggedCtrls.Add(id))
                    _log.LogInfo("Skin: body fluids: Obi emitter control '" + Path(__instance.transform) + "' of " +
                                 (owner != null ? owner.name + " (sex " + owner.sex + ")" : male ? "a male character (ObiCtrl's list)" :
                                  female ? "a female character (ObiCtrl's list)" :
                                  "no character (" + _maleCtrls.Count + " male, " + _femaleCtrls.Count + " female emitters listed)") +
                                 (urine ? ", urine" : "") + (condom ? ", condom" : ""));
                if (urine || condom || !(male || female))
                    return true;
                var splits = _splitInfos.GetValue(__instance) as IList;
                var emitters = _obiEmitters.GetValue(__instance) as IList;
                if (splits == null || splits.Count == 0 || emitters == null || emitters.Count == 0)
                    return true; // the game's other way (one emitter, no split pattern): Obi's
                int pick = _idx >= 0 && _idx < splits.Count ? _idx : UnityEngine.Random.Range(0, splits.Count);
                var parts = _params.GetValue(splits[pick], null) as Array;
                if (parts == null || parts.Length == 0)
                    return true;

                // the parts: the emitter's transform, speed and the wait after it as the game's, and as much as the game shoots: each
                // part's Obi pool (its particles) x an Obi particle's volume (ParticleSize cubed; 2026-11-03: the game's
                // amounts are not a real one's). The setting's millilitres instead when set; each spurt SpurtDecay of the one before
                // when the pools cannot be read
                int count = Math.Min(parts.Length, emitters.Count);
                var transforms = new Transform[count];
                var speeds = new float[count];
                var waits = new float[count];
                var pools = new int[count];
                var volumes = new float[count];
                float shares = 0f, gameLitres = 0f, sizeShown = 0f;
                for (int i = 0; i < count; i++)
                {
                    var component = emitters[i] as Component;
                    // the shape's transform: Obi sends the particles from its disk along the SHAPE's local +Z, and the shape can be
                    // a child of the emitter turned its own way (the second test's liquid went through a body to the floor: one
                    // possible cause is a jet sent along the emitter's own +Z; the log below gives where it starts and where it goes)
                    if (_shapeType == null)
                        _shapeType = AccessTools.TypeByName("Obi.ObiEmitterShape");
                    Component shape = component != null && _shapeType != null ? component.GetComponentInChildren(_shapeType, true) : null;
                    transforms[i] = shape != null ? shape.transform : component != null ? component.transform : __instance.transform;
                    speeds[i] = (float)_paramSpeed.Invoke(parts.GetValue(i), new object[] { _height });
                    waits[i] = (float)_paramWait.GetValue(parts.GetValue(i), null);
                    if (component != null)
                    {
                        if (_particleCount == null)
                            _particleCount = component.GetType().GetProperty("particleCount", BindingFlags.Instance | BindingFlags.Public);
                        if (_particleCount != null && _particleCount.GetValue(component, null) is int n)
                            pools[i] = n;
                        float size = ParticleSize(component);
                        if (size > 0f && pools[i] > 0)
                        {
                            gameLitres += pools[i] * size * size * size * 1000f;
                            sizeShown = size;
                        }
                    }
                }
                int poolSum = 0;
                foreach (int n in pools)
                    poolSum += Math.Max(n, 0);
                bool byPools = poolSum > 0 && Array.TrueForAll(pools, n => n > 0);
                for (int i = 0; i < count; i++)
                {
                    volumes[i] = byPools ? pools[i] : Mathf.Pow(SpurtDecay, i);
                    shares += volumes[i];
                }
                if (!byPools)
                    gameLitres = 0f;
                // held to the limit (the game's pools x Obi's coarse particles came to 900 mL in the third test)
                float limit = Mathf.Clamp(SemenLimit.Value, 1f, 200f) * 0.001f;
                if (gameLitres > limit)
                {
                    _log.LogInfo("Skin: body fluids: the game's amount " + (gameLitres * 1000f).ToString("0") + " mL held to the limit, " +
                                 (limit * 1000f).ToString("0") + " mL");
                    gameLitres = limit;
                }
                float set = SemenMillilitres.Value;
                float litres = set > 0f ? Mathf.Min(set, 200f) * 0.001f : gameLitres > 0f ? gameLitres : 0.003f;
                for (int i = 0; i < count; i++)
                    volumes[i] *= litres / Mathf.Max(shares, 1e-6f);

                // how long each part flows: a male's spurt is a contraction (SpurtSeconds); what she lets out flows through the
                // emitter's opening at the part's speed, Q = v A (A the Obi disk's area), for V / Q (a spurt's 0.15 s would have
                // thrown it out of her mouth as a jet)
                // his too (2026-11-03): through the urethral opening at the game's speed, Q = v A, for V / Q; a fixed 0.15 s put
                // the game's 13 mL first spurt out at 89 mL/s, a jet some 10 mm thick (measured ejaculate flows are of the order of
                // 10 mL/s; the liquid line). A: MaleOpening
                var durations = new float[count];
                for (int i = 0; i < count; i++)
                {
                    float area = male ? MaleOpening : OpeningArea(transforms[i]);
                    durations[i] = area <= 0f || speeds[i] <= 0f ? SpurtSeconds : Mathf.Clamp(volumes[i] / (speeds[i] * area * 1000f), male ? 0.05f : 0.1f, 20f);
                }

                // his: the measured spurt train in place of the game's parts (their speeds aim at her body by her height, a look);
                // the amount and the emitter stay the game's (SpurtTrain)
                string gameSpeeds = string.Join(" / ", Array.ConvertAll(speeds, s => s.ToString("0.00")));
                float delay = 0f;
                string train = "";
                if (male && transforms.Length > 0 && transforms[0] != null)
                {
                    SpurtTrain(transforms[0], litres, out transforms, out speeds, out waits, out volumes, out durations, out delay, out float[] peaks,
                               out float[] spurtLitres, out float[] spurtSeconds);
                    train = "; his spurt train (measured rhythm): " + SpurtCount + " spurts from " + delay.ToString("0.0") + " s, peak speeds " +
                            string.Join(" / ", Array.ConvertAll(peaks, s => s.ToString("0.00"))) + " m/s, " +
                            string.Join(" / ", Array.ConvertAll(spurtLitres, v => (v * 1000f).ToString("0.0"))) + " mL, each over " +
                            string.Join(" / ", Array.ConvertAll(spurtSeconds, t => t.ToString("0.00"))) + " s (half a sine)";
                }

                // the game's own coroutine stopped as Play stops it, Obi's emitters stopped, ours in its place (Play's next call stops it)
                if (_coroutineNow.GetValue(__instance) is Coroutine before)
                    __instance.StopCoroutine(before);
                RemoveRunning(id);
                Coroutine shooting = __instance.StartCoroutine(Shoot(id, transforms, speeds, waits, volumes, durations, male, delay));
                _coroutineNow.SetValue(__instance, shooting);
                _shooting[id] = shooting;
                if (male)
                    _log.LogInfo("Skin: body fluids: " + (owner != null ? owner.name : Path(__instance.transform)) + " (his) pattern " + pick + " of " + splits.Count +
                                 ": " + (litres * 1000f).ToString("0.0") + " mL (the game's speeds " + gameSpeeds + " m/s not used)" + train + "; from " +
                                 Path(transforms[0]) + " at " + transforms[0].position.ToString("F3") + " towards " + transforms[0].forward.ToString("F2") + ", " +
                                 NearestBody(transforms[0]));
                else
                _log.LogInfo("Skin: body fluids: " + (owner != null ? owner.name : Path(__instance.transform)) + (male ? " (his)" : " (hers)") + " pattern " + pick + " of " + splits.Count + ": " + count + " parts, " +
                             (litres * 1000f).ToString("0.0") + " mL, flowing " + string.Join(" / ", Array.ConvertAll(durations, d => d.ToString("0.00"))) +
                             " s, speeds " + string.Join(" / ", Array.ConvertAll(speeds, s => s.ToString("0.00"))) +
                             " m/s, waits " + string.Join(" / ", Array.ConvertAll(waits, w => w.ToString("0.00"))) + " s, height " + _height.ToString("0.00") +
                             " (Obi's pools " + string.Join(" / ", Array.ConvertAll(pools, p => p.ToString())) + " particles of " +
                             (sizeShown * 1000f).ToString("0.00") + " mm: the game's " + (gameLitres * 1000f).ToString("0.0") + " mL; " +
                             (set > 0f ? "the setting's" : gameLitres > 0f ? "the game's" : "3 mL, the game's not readable") + " shot); first from " +
                             (transforms[0] != null ? Path(transforms[0]) + " at " + transforms[0].position.ToString("F3") + " towards " +
                                                      transforms[0].forward.ToString("F2") : "-") + ", " + NearestBody(transforms[0]));
                return false;
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: body fluids: " + e.GetType().Name + ": " + e.Message + " (this one Obi's)");
                return true;
            }
        }

        // the share of an ejaculate that leaves first as the thin fraction (prostatic fluid, it does not gel): measured, the first
        // fraction carries about 20 % of the volume (docs/skin/体液物性.md, split collection). By volume, whatever the game's split: its first part
        // is 44 % of its amount (Obi's pools 200 / 150 / 100), and all of it as the thin fraction spread over her like water (the
        // test of 2026-11-03: it looked thin)
        // (2026-11-03: a setting, the panel's slider; 0.20 the measured default)
        internal const float ThinShareMeasured = 0.20f;
        // 2026-11-14 (after the live test: Ω-shaped edges are what water does): no thin
        // fraction apart. Semen coagulates within seconds of ejaculation and liquefies only after 15 - 30 min (实测, the time
        // course of the coagulum); the 4 - 13 mPa s of semen.thin are liquefied semen's, a state no H scene reaches, and its 20 %
        // ran over her as separate watery lobes and dots beside the gel. The whole ejaculate leaves as the coagulum (its measured
        // rheology, through AMPM), the volume kept; the setting and its slider are read no more
        private static float ThinShare => 0f;

        // the driving pressure -> exit speed (kp\notes\ejaculation_dynamics_2026-11-03.md, "压力 -> 出口速度": the pressure less the
        // urethra's viscous loss, a shear-thinning flow, and the opening's; estimates from the measured rheology). The thin first
        // fraction (about 4 mPa s, the urethra full of it) and the gelling semen (its Cross fit, a 2 cm plug of it)
        private static readonly float[] PressureCm = { 20f, 50f, 100f, 200f, 400f, 500f };          // cmH2O
        private static readonly float[] ThinSpeed = { 1.45f, 2.37f, 3.37f, 4.81f, 6.77f, 7.58f };   // m/s
        private static readonly float[] GelSpeed = { 0.79f, 1.65f, 2.66f, 4.12f, 6.20f, 7.04f };    // m/s

        // log-log between the table's points; beyond its ends the end segment's own power law (to 0 at 0)
        internal static float SpeedFromPressure(float cmH2O, bool thin)
        {
            float[] v = thin ? ThinSpeed : GelSpeed;
            float p = Mathf.Max(cmH2O, 1e-3f);
            int k = 0;
            while (k < PressureCm.Length - 2 && p > PressureCm[k + 1])
                k++;
            float alpha = Mathf.Log(v[k + 1] / v[k]) / Mathf.Log(PressureCm[k + 1] / PressureCm[k]);
            return v[k] * Mathf.Pow(p / PressureCm[k], alpha);
        }

        // his spurts: the first ThinShare of the volume as the thin first fraction, the rest the semen that gels (a part that holds
        // the switch flows thin, then gel, at its own rate); what she lets out is the whole ejaculate, mixed
        // his spurt train (2026-11-03: start at a higher pressure; the measurements and the reasoning in
        // kp\notes\ejaculation_dynamics_2026-11-03.md):
        //   - the pelvic floor contracts first 0.6 s after the last, each next 0.1 s later (measured: anal pressure, 11 young men);
        //     the first contraction usually expels nothing (measured, 5 of 7 men), so the first spurt comes at the second, 0.6 s on;
        //   - about 7 spurts (measured), each carrying SpurtDecay of the volume before (the first about 20 %, measured);
        //   - each spurt's exit speed from its driving pressure (SpeedFromPressure: the measured urethral pressure pulses of
        //     50 - 200 cmH2O less the urethra's viscous loss for a shear-thinning ejaculate; the thin first fraction faster than the
        //     gelling semen at the same pressure); the first spurt's pressure the highest, the last's the lowest (settings and the
        //     panel's sliders; the muscle's force does not fade, measured, but its reflex grows with the volume in the urethral bulb,
        //     measured, so a smaller spurt is pushed less hard);
        //   - within a spurt the exit speed rises and falls as half a sine (estimate: no human waveform measured), its peak the spurt's
        //     speed, over T = pi V / (2 A v) so that A v 2T / pi carries its volume V through the opening A (MaleOpening); in
        //     PulseSegments steps of constant speed, each its share of the sine's volume.
        // The game's amount stays (by choice; a real ejaculate is about 3 mL, measured): a larger amount makes each spurt
        // longer, not faster
        // 2026-11-03 (sliders for the thin share, the volume and the highest and lowest pressure): each spurt's speed from
        // its driving pressure (SpeedFromPressure), the first spurt's the highest, the last's the lowest, the ones between on the
        // geometric line (a constant ratio a spurt). Defaults: 50 cmH2O first (the low end of the measured rapid contractions,
        // 50 - 200 cmH2O; 2.4 m/s for the thin first fraction), 13 cmH2O last (the last gel spurt at about 0.55 m/s, as before)
        private const int SpurtCount = 7, PulseSegments = 6;
        private const float FirstContraction = 0.6f, ContractionLonger = 0.1f;
        internal const float PressureFirstMeasured = 50f, PressureLastMeasured = 13f;

        private static void SpurtTrain(Transform at, float litres, out Transform[] transforms, out float[] speeds, out float[] waits,
                                       out float[] volumes, out float[] durations, out float delay, out float[] peaks, out float[] spurtLitres,
                                       out float[] spurtSeconds)
        {
            int n = SpurtCount * PulseSegments;
            transforms = new Transform[n];
            speeds = new float[n];
            waits = new float[n];
            volumes = new float[n];
            durations = new float[n];
            peaks = new float[SpurtCount];
            spurtLitres = new float[SpurtCount];
            spurtSeconds = new float[SpurtCount];
            float shares = 0f, sines = 0f;
            for (int i = 0; i < SpurtCount; i++)
                shares += Mathf.Pow(SpurtDecay, i);
            for (int j = 0; j < PulseSegments; j++)
                sines += Mathf.Sin(Mathf.PI * (j + 0.5f) / PulseSegments);
            delay = FirstContraction; // the first contraction expels nothing: the first spurt at the second
            float pFirst = SemenPressureFirst != null ? Mathf.Max(SemenPressureFirst.Value, 1f) : PressureFirstMeasured;
            float pLast = SemenPressureLast != null ? Mathf.Max(SemenPressureLast.Value, 1f) : PressureLastMeasured;
            float thinLeft = ThinShare * litres, before = 0f;
            for (int i = 0; i < SpurtCount; i++)
            {
                float volume = litres * Mathf.Pow(SpurtDecay, i) / Mathf.Max(shares, 1e-6f); // litres
                // its pressure on the geometric line from the first to the last; the speed by the liquid most of it is
                float pressure = pFirst * Mathf.Pow(pLast / pFirst, SpurtCount > 1 ? i / (float)(SpurtCount - 1) : 0f);
                bool thin = thinLeft - before >= 0.5f * volume;
                before += volume;
                float v = Mathf.Max(SpeedFromPressure(pressure, thin), 0.05f);
                float seconds = Mathf.Max(Mathf.PI * volume * 0.001f / (2f * MaleOpening * v), 0.03f);
                peaks[i] = v;
                spurtLitres[i] = volume;
                spurtSeconds[i] = seconds;
                // from this spurt's contraction to the next: FirstContraction + ContractionLonger (i + 1)
                float gap = FirstContraction + ContractionLonger * (i + 1);
                for (int j = 0; j < PulseSegments; j++)
                {
                    int k = i * PulseSegments + j;
                    float share = Mathf.Sin(Mathf.PI * (j + 0.5f) / PulseSegments) / Mathf.Max(sines, 1e-6f);
                    transforms[k] = at;
                    volumes[k] = volume * share;
                    durations[k] = seconds / PulseSegments;
                    // Q = v A: the step's speed from its own flow
                    speeds[k] = volumes[k] * 0.001f / (durations[k] * MaleOpening);
                    waits[k] = j + 1 < PulseSegments ? 0f : Mathf.Max(gap - seconds, 0f);
                }
            }
        }

        private static IEnumerator Shoot(int id, Transform[] transforms, float[] speeds, float[] waits, float[] volumes, float[] durations, bool his,
                                         float delay = 0f)
        {
            if (delay > 0f)
                yield return WaitLiquid(delay);
            int rest = SemenType(LiquidNames), first = his ? SemenType(FirstNames) : rest;
            float total = 0f;
            foreach (float v in volumes)
                total += Mathf.Max(v, 0f);
            float thinLeft = his ? ThinShare * total : 0f;
            for (int i = 0; i < transforms.Length; i++)
            {
                float seconds = Mathf.Max(durations[i], 0.01f);
                float rate = Mathf.Max(volumes[i], 0f) / seconds; // litres a second through the opening
                float thin = Mathf.Min(Mathf.Max(volumes[i], 0f), thinLeft);
                thinLeft -= thin;
                float thinSeconds = rate > 0f ? thin / rate : 0f, gelSeconds = Mathf.Max(seconds - thinSeconds, 0f);
                if (thinSeconds > 0.005f)
                {
                    StartPart(id, first, rate, speeds[i], thinSeconds, transforms[i]);
                    yield return WaitLiquid(thinSeconds);
                }
                if (gelSeconds > 0.005f)
                {
                    StartPart(id, rest, rate, speeds[i], gelSeconds, transforms[i]);
                    yield return WaitLiquid(gelSeconds);
                }
                if (i + 1 < transforms.Length)
                    yield return WaitLiquid(Mathf.Max(waits[i], 0f));
            }
            RemoveRunning(id);
            _shooting.Remove(id);
        }

        private static void StartPart(int id, int type, float litresPerSecond, float speed, float seconds, Transform at)
        {
            if (at == null || !LiquidReady())
                return;
            object e = _create.Invoke(null, new object[] { type, litresPerSecond, Mathf.Max(speed, 0f), SpreadDegrees, at });
            _eSpace.SetValue(e, _localSpace);
            _ePosition.SetValue(e, Vector3.zero);
            _eDirection.SetValue(e, Vector3.forward); // Obi's disk emits along local +Z
            _eDuration.SetValue(e, seconds);
            if (!_running.TryGetValue(id, out List<object> list))
                _running[id] = list = new List<object>();
            list.Add(e);
        }

        // for the H scene's other liquids (HLiquids.cs): whether the liquid simulation runs, and a liquid emitter of it at a transform
        // (its local direction), the first liquid type of the list the rule packs have, kept under an owner's id until
        // StopEmitting(owner) or its seconds pass (seconds 0: until stopped)
        internal static bool LiquidOn()
        {
            return LiquidReady();
        }

        internal static object Emit(int owner, string[] types, float litresPerSecond, float speed, float seconds, Transform at, Vector3 localDirection)
        {
            if (at == null || !LiquidReady())
                return null;
            object e = _create.Invoke(null, new object[] { SemenType(types), litresPerSecond, Mathf.Max(speed, 0f), 0f, at });
            _eSpace.SetValue(e, _localSpace);
            _ePosition.SetValue(e, Vector3.zero);
            _eDirection.SetValue(e, localDirection);
            _eDuration.SetValue(e, seconds > 0f ? seconds : 3600f);
            if (!_running.TryGetValue(owner, out List<object> list))
                _running[owner] = list = new List<object>();
            list.Add(e);
            return e;
        }

        internal static void StopEmitting(int owner)
        {
            RemoveRunning(owner);
        }

        // every frame (SkinScattering.Frame): while the liquid simulation shoots the semen it lands on the skin and the clothes as
        // liquid and stays, so the game's own painted semen (the materials' _liquidftop ... _liquidface, set all at once by its H
        // events and gone at once later) is not drawn too (KKPCoom.cginc, KKPItemCoom.cginc)
        private static readonly int GameSemenHiddenId = Shader.PropertyToID("_KKSU_GameSemenHidden");
        private static bool _gameSemenHidden;

        internal static void Frame()
        {
            bool hide = SemenSimulated != null && SemenSimulated.Value && LiquidReady();
            if (hide == _gameSemenHidden)
                return;
            _gameSemenHidden = hide;
            Shader.SetGlobalFloat(GameSemenHiddenId, hide ? 1f : 0f);
            _log?.LogInfo("Skin: body fluids: the game's painted semen " + (hide ? "hidden (the liquid simulation's lands instead)" : "drawn"));
        }

        // ObiCtrl.Clear stops every emitter (a new position, the scene's end): ours too, and the parts not shot yet
        private static void AfterStop(MonoBehaviour __instance)
        {
            if (__instance == null)
                return;
            int id = __instance.GetInstanceID();
            if (_shooting.TryGetValue(id, out Coroutine shooting))
            {
                _shooting.Remove(id);
                if (shooting != null)
                    __instance.StopCoroutine(shooting);
            }
            RemoveRunning(id);
        }

        private static void RemoveRunning(int id)
        {
            if (!_running.TryGetValue(id, out List<object> list))
                return;
            _running.Remove(id);
            if (_remove == null)
                return;
            foreach (object e in list)
                try
                {
                    _remove.Invoke(null, new[] { e });
                }
                catch (Exception)
                {
                }
        }

        // where the jet starts against the female characters' bodies (to check it does not start inside one: the second test's
        // liquid went through a body to the floor)
        private static string NearestBody(Transform t)
        {
            if (t == null)
                return "";
            try
            {
                var parts = new List<string>();
                foreach (ChaControl c in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                {
                    if (c == null || c.sex != 1 || c.rendBody == null)
                        continue;
                    Bounds b = c.rendBody.bounds;
                    float d = Mathf.Sqrt(b.SqrDistance(t.position));
                    parts.Add(c.name + (d <= 0f ? " (inside its body's box)" : " " + (d * 1000f).ToString("0") + " mm from its body's box"));
                }
                return parts.Count > 0 ? string.Join("; ", parts.ToArray()) : "no female character";
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static string Path(Transform t)
        {
            string path = t != null ? t.name : "";
            for (Transform p = t != null ? t.parent : null; p != null && path.Length < 160; p = p.parent)
                path = p.name + "/" + path;
            return path;
        }
    }
}
