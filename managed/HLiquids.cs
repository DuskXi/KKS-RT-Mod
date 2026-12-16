// KKS RT Bridge, stage 2 (the skin line): the H scene's liquids other than the male semen, found and logged (docs/skin/体液.md
// section 3) before they move to the liquid simulation as the semen did (BodyFluids.cs).
//
// What the game has (read from its IL with Mono.Cecil, 2026-11-03):
//   - HParticleCtrl.Play(id): Unity particle systems on the female body (h_particle asset lists: id, the prefab, the bone it hangs
//     from, its position and rotation), played by HAibu.Proc (caressing), ObiCtrl.Proc and MetaballCtrl.Proc (at a climax) and the
//     peeping scenes. Which liquid each id is shows only at run time: this file logs every id's particle system once (its name,
//     bone, speed, size, lifetime, gravity, how many, its shape) and each time one plays (who played it)
//   - ObiEmitterCtrl.UrinePlay(speed) / UrineSpeedChange / Stop: the female characters' Obi emitters marked Urine (ObiCtrl's
//     obiFluidCtrlFemale): urination, a stream at a speed the scene sets
// Two test settings play them on demand for the render bot (the scenes that trigger them are hard to reach unattended).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge
{
    internal static class HLiquids
    {
        internal static ConfigEntry<int> TestParticle;
        internal static ConfigEntry<bool> TestUrine;
        internal static ConfigEntry<bool> TestSemen;
        internal static ConfigEntry<bool> TestFinish;
        internal static ConfigEntry<bool> TestFinishInside;
        internal static ConfigEntry<bool> Simulated;
        internal static ConfigEntry<float> SquirtMillilitres;
        internal static ConfigEntry<float> UrineFlow;
        internal static ConfigEntry<bool> TestMucus;
        internal static ConfigEntry<float> TestMucusMillilitres;

        // the game's H particle effects this file plays with the liquid simulation, by the particle system's name (its prefab in
        // h/common/01.unity3d): the liquid types tried in order. Others (a mod's) stay the game's
        private static readonly Dictionary<string, string[]> Taken = new Dictionary<string, string[]>
        {
            { "LiquidSio", new[] { "squirt", "urine", "water" } },   // squirting at a climax (at cf_n_pee, 3 s, 1.5 m/s)
            { "LiquidToilet", new[] { "urine", "water" } },          // urinating (at cf_n_pee, 9 s, its rate a curve)
        };

        private static ManualLogSource _log;
        private static Harmony _harmony;
        private static Type _particleCtrl, _emitterCtrl;
        private static FieldInfo _dicParticle, _infoParticle, _infoParent, _infoFile, _infoAsset, _urine;
        private static MethodInfo _play, _urinePlay, _stop;
        private static readonly HashSet<int> _listed = new HashSet<int>();
        private static readonly HashSet<string> _playedFrom = new HashSet<string>();

        internal static void Init(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            TestParticle = config.Bind(SkinScattering.Section, "H liquids test particle", -1,
                new ConfigDescription("Test (the render bot): play the H scene's particle effect with this id now (HParticleCtrl.Play; the log lists " +
                                      "the ids). -1 off.", new AcceptableValueRange<int>(-1, 999)));
            TestUrine = config.Bind(SkinScattering.Section, "H liquids test urine", false,
                "Test (the render bot): on, the female character's urine stream plays (her Obi emitter marked Urine, UrinePlay); off, it stops.");
            TestSemen = config.Bind(SkinScattering.Section, "H liquids test semen", false,
                "Test (the render bot): on, the male character ejaculates now the way the game's finish does it: Play(-1, her body shape) " +
                "on his first Obi emitter of the H scene's ObiCtrl (its solver woken, no condom), so the semen's takeover (BodyFluids) shoots " +
                "it from his emitter in his pose. Only where the position has his emitter (insertion and service positions). Off: nothing.");
            TestFinishInside = config.Bind(SkinScattering.Section, "H liquids test finish inside", false,
                "Test (the render bot): on, the H scene plays its inside finish now (M_IN_Start, as its own flow does after the inside " +
                "click): the male's emitter shoots inside her at the animation's own moment, and what comes out of her afterwards is the " +
                "game's own (taken over as the game's, BodyFluids). Off: nothing.");
            TestFinish = config.Bind(SkinScattering.Section, "H liquids test finish", false,
                "Test (the render bot): on, the H scene plays its outside finish now (the mode's action processor plays M_OUT_Start, as " +
                "its own flow does after the outside click): both characters move as in the game and its Obi control shoots at the " +
                "animation's own moment, taken over as the game's (BodyFluids). Off: nothing.");
            Simulated = config.Bind(SkinScattering.Section, "H liquids by the liquid simulation", true,
                "Stage 2 (the skin line): the H scene's squirting and urination (the game's particle effects LiquidSio and LiquidToilet, and the " +
                "female characters' Obi urine) shot by the bridge's liquid simulation at the same place, direction, speed and time, with real " +
                "urine's physics; the game's own effect is still played but not drawn. Off, or without the liquid simulation: the game's.");
            SquirtMillilitres = config.Bind(SkinScattering.Section, "Squirt volume (millilitres)", 30f,
                new ConfigDescription("Stage 2 (the skin line): how much one squirting shoots over the game's effect's time (measured: about " +
                                      "10 mL by definition to a few hundred; a representative 30; docs/skin/体液物性.md).", new AcceptableValueRange<float>(1f, 500f)));
            UrineFlow = config.Bind(SkinScattering.Section, "Urine flow (millilitres per second)", 13f,
                new ConfigDescription("Stage 2 (the skin line): a urine stream's mean flow (measured, healthy women: 13 +- 6 mL/s on average, " +
                                      "23.5 at most; docs/skin/体液物性.md); the game's effect's own rate curve shapes it over time.",
                                      new AcceptableValueRange<float>(1f, 60f)));
            TestMucus = config.Bind(SkinScattering.Section, "H liquids test vaginal mucus", false,
                "Test (2026-11-03: an ultra-viscous vaginal secretion at the right place, to see the liquid engine with it): on, " +
                "the female character's vaginal opening oozes the rule packs' mucus.vaginal (cervicovaginal mucus, a soft gel: measured " +
                "G' 110 - 250 Pa, about 143 Pa s at 1 /s) slowly for a few seconds; off, it stops. Also a button in the panel's skin part.");
            TestMucusMillilitres = config.Bind(SkinScattering.Section, "H liquids test vaginal mucus volume (millilitres)", 2f,
                new ConfigDescription("How much the vaginal mucus test oozes (measured: about 0.5 g held in the vagina, 0.1 - 1.5 g; about 6 g " +
                                      "a day made; docs/skin/体液物性.md 4.2).", new AcceptableValueRange<float>(0.1f, 10f)));
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                _particleCtrl = AccessTools.TypeByName("HParticleCtrl");
                _emitterCtrl = AccessTools.TypeByName("ObiEmitterCtrl");
                Type info = _particleCtrl?.GetNestedType("ParticleInfo", BindingFlags.Public | BindingFlags.NonPublic);
                _dicParticle = _particleCtrl?.GetField("dicParticle", all);
                _infoParticle = info?.GetField("particle", all);
                _infoParent = info?.GetField("nameParent", all);
                _infoFile = info?.GetField("file", all);
                _infoAsset = info?.GetField("assetPath", all);
                _play = _particleCtrl != null ? AccessTools.Method(_particleCtrl, "Play", new[] { typeof(int) }) : null;
                _urine = _emitterCtrl?.GetField("Urine", all);
                _urinePlay = _emitterCtrl != null ? AccessTools.Method(_emitterCtrl, "UrinePlay", new[] { typeof(float) }) : null;
                _stop = _emitterCtrl != null ? AccessTools.Method(_emitterCtrl, "Stop", Type.EmptyTypes) : null;
                _harmony = new Harmony("kks.rtbridge.hliquids");
                if (_play != null)
                    _harmony.Patch(_play, prefix: new HarmonyMethod(typeof(HLiquids).GetMethod(nameof(BeforeParticle), BindingFlags.Static | BindingFlags.NonPublic)),
                                   postfix: new HarmonyMethod(typeof(HLiquids).GetMethod(nameof(AfterParticle), BindingFlags.Static | BindingFlags.NonPublic)));
                _obiEmitter = _emitterCtrl?.GetField("obiEmitter", all);
                MethodInfo speedChange = _emitterCtrl != null ? AccessTools.Method(_emitterCtrl, "UrineSpeedChange", new[] { typeof(float) }) : null;
                if (speedChange != null)
                    _harmony.Patch(speedChange, prefix: new HarmonyMethod(typeof(HLiquids).GetMethod(nameof(BeforeUrineSpeed), BindingFlags.Static | BindingFlags.NonPublic)));
                if (_urinePlay != null)
                    _harmony.Patch(_urinePlay, prefix: new HarmonyMethod(typeof(HLiquids).GetMethod(nameof(BeforeUrine), BindingFlags.Static | BindingFlags.NonPublic)));
                log.LogInfo("Skin: H liquids: " + (_play != null ? "HParticleCtrl.Play" : "no HParticleCtrl.Play") + ", " +
                            (_urinePlay != null ? "ObiEmitterCtrl.UrinePlay" : "no ObiEmitterCtrl.UrinePlay") + " watched");
                TestParticle.SettingChanged += (s, e) => PlayTestParticle();
                TestUrine.SettingChanged += (s, e) => PlayTestUrine();
                TestSemen.SettingChanged += (s, e) => { if (TestSemen.Value) PlayTestSemen(); };
                TestFinish.SettingChanged += (s, e) => { if (TestFinish.Value) PlayTestFinish("M_OUT_Start"); };
                TestFinishInside.SettingChanged += (s, e) => { if (TestFinishInside.Value) PlayTestFinish("M_IN_Start"); };
                TestMucus.SettingChanged += (s, e) => { if (TestMucus.Value) PlayTestMucus(); else BodyFluids.StopEmitting(MucusOwner); };
            }
            catch (Exception e)
            {
                log.LogWarning("Skin: H liquids: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // every frame (SkinScattering): an H scene's particle controls listed once each
        // 2026-11-12 (a studio scene of 33 characters and 2309 props, the skin's step 90 - 140 ms on some frames;
        // measured on the skin line's build, renders 20261112_211754_session: this scan 87 - 105 ms every 60 frames, the rest of
        // the skin's step about 1 ms): FindObjectsOfType walks every object of the scene. A controller is listed now the first
        // time it plays (BeforeParticle; HParticleCtrl.Play is watched anyway), no scan
        internal static void Frame()
        {
        }

        private static void List(UnityEngine.Object ctrl)
        {
            if (!(_dicParticle.GetValue(ctrl) is IDictionary dic))
                return;
            var text = new StringBuilder("Skin: H liquids: particle effects of '" + ctrl.name + "' (" + dic.Count + "):");
            foreach (DictionaryEntry entry in dic)
                text.Append("\n  ").Append(entry.Key).Append(": ").Append(Describe(entry.Value));
            _log.LogInfo(text.ToString());
        }

        private static string Describe(object info)
        {
            if (info == null)
                return "-";
            string file = _infoFile?.GetValue(info) as string, asset = _infoAsset?.GetValue(info) as string, parent = _infoParent?.GetValue(info) as string;
            var ps = _infoParticle?.GetValue(info) as ParticleSystem;
            var s = new StringBuilder(asset + "/" + file + " at " + parent);
            if (ps == null)
                return s.Append(", not loaded").ToString();
            try
            {
                ParticleSystem.MainModule m = ps.main;
                ParticleSystem.EmissionModule em = ps.emission;
                ParticleSystem.ShapeModule sh = ps.shape;
                s.Append(" | '").Append(ps.name).Append("' duration ").Append(m.duration.ToString("0.##")).Append(m.loop ? " loop" : "")
                 .Append(", speed ").Append(Range(m.startSpeed)).Append(" m/s, size ").Append(Range(m.startSize))
                 .Append(" m, life ").Append(Range(m.startLifetime)).Append(" s, gravity x").Append(Range(m.gravityModifier))
                 .Append(", max ").Append(m.maxParticles).Append(", rate ").Append(Range(em.rateOverTime)).Append("/s, bursts ").Append(em.burstCount)
                 .Append(", shape ").Append(sh.enabled ? sh.shapeType + " angle " + sh.angle.ToString("0.#") + " radius " + sh.radius.ToString("0.###") : "none")
                 .Append(", collision ").Append(ps.collision.enabled ? "on" : "off").Append(", sub-emitters ").Append(ps.subEmitters.subEmittersCount)
                 .Append(", renderer ");
                var r = ps.GetComponent<ParticleSystemRenderer>();
                s.Append(r != null && r.sharedMaterial != null ? r.sharedMaterial.name + " (" + r.sharedMaterial.shader.name + ", " + r.renderMode + ")" : "-");
                s.Append(", children ").Append(ps.transform.childCount);
            }
            catch (Exception e)
            {
                s.Append(" | ").Append(e.GetType().Name);
            }
            return s.ToString();
        }

        private static string Range(ParticleSystem.MinMaxCurve c)
        {
            switch (c.mode)
            {
                case ParticleSystemCurveMode.Constant: return c.constant.ToString("0.###");
                case ParticleSystemCurveMode.TwoConstants: return c.constantMin.ToString("0.###") + "-" + c.constantMax.ToString("0.###");
                default: return c.mode + " x" + c.curveMultiplier.ToString("0.###");
            }
        }

        // HParticleCtrl.Play(id): logged with who played it, once per caller and id
        private static void BeforeParticle(object __instance, int _particle)
        {
            try
            {
                if (__instance is UnityEngine.Object ctrl && ctrl != null && _listed.Add(ctrl.GetInstanceID()))
                    List(ctrl);
                string from = Caller();
                if (_playedFrom.Add(_particle + " " + from))
                {
                    object info = _dicParticle?.GetValue(__instance) is IDictionary dic && dic.Contains(_particle) ? dic[_particle] : null;
                    _log.LogInfo("Skin: H liquids: particle " + _particle + " played by " + from + ": " + Describe(info));
                }
            }
            catch (Exception)
            {
            }
        }

        // after HParticleCtrl.Play(id): a liquid this file takes over plays as the liquid simulation's from the particle system's
        // place, along its local +Z (the game's effects have no shape module: Unity sends the particles along it), at its start
        // speed, for its duration; the game's system keeps playing (the scenes ask IsPlaying) but is not drawn
        // each stream with the control it runs on: a coroutine stops only on the MonoBehaviour that started it (two HParticleCtrl
        // share the game's effects; the second Play stopped the first's stream on itself, Unity said "Coroutine continue failure"
        // and both streams ran: twice the flow, 2026-11-03)
        private static readonly Dictionary<int, KeyValuePair<MonoBehaviour, Coroutine>> _streams = new Dictionary<int, KeyValuePair<MonoBehaviour, Coroutine>>();

        private static void AfterParticle(MonoBehaviour __instance, int _particle)
        {
            try
            {
                object info = _dicParticle?.GetValue(__instance) is IDictionary dic && dic.Contains(_particle) ? dic[_particle] : null;
                var ps = _infoParticle?.GetValue(info) as ParticleSystem;
                if (ps == null || !Taken.TryGetValue(ps.name.Replace("(Clone)", "").Trim(), out string[] types))
                    return;
                bool ours = Simulated.Value && BodyFluids.LiquidOn();
                int owner = ps.GetInstanceID();
                if (!ours)
                {
                    Release(owner);
                    return;
                }
                Suppress(owner, ps.transform);
                if (_streams.TryGetValue(owner, out KeyValuePair<MonoBehaviour, Coroutine> before) && before.Key != null && before.Value != null)
                    before.Key.StopCoroutine(before.Value);
                BodyFluids.StopEmitting(owner);
                _streams[owner] = new KeyValuePair<MonoBehaviour, Coroutine>(__instance, __instance.StartCoroutine(Stream(owner, ps, types)));
                __instance.StartCoroutine(LogPlaceAtFrameEnd(ps.transform));
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: " + e.GetType().Name + ": " + e.Message + " (the game's effect)");
            }
        }

        // the stream over the effect's duration in half-second parts, each part's flow as the effect's rate curve has it there
        // (normalised to its mean: the game's curve gives the shape - a urine stream rising and falling -, the measured flow the
        // amount); squirting: its measured volume over the duration
        private static IEnumerator Stream(int owner, ParticleSystem ps, string[] types)
        {
            ParticleSystem.MainModule main = ps.main;
            ParticleSystem.MinMaxCurve rate = ps.emission.rateOverTime;
            float duration = Mathf.Max(main.duration, 0.5f);
            bool urine = types[0] == "urine";
            // the exit speed: the game's effects' (0.5 m/s urinating, 1.5 squirting) are a look; a stream from the bladder leaves at
            // about sqrt(2 p / rho) less its losses: urinating about 2 m/s (estimated from the measured flow through an effective
            // 4 mm opening), squirting 2 - 4 m/s (estimated from a bladder pressure of 40 - 100 cmH2O; never measured): 3
            float speed = urine ? UrineSpeed : SquirtSpeed;
            float mean = 0f;
            const int samples = 16;
            for (int i = 0; i < samples; i++)
                mean += Mathf.Max(rate.Evaluate((i + 0.5f) / samples), 0f);
            mean = Mathf.Max(mean / samples, 1e-6f);
            float litresPerSecond = urine ? UrineFlow.Value * 0.001f : SquirtMillilitres.Value * 0.001f / duration;
            _log.LogInfo("Skin: H liquids: " + ps.name + " by the liquid simulation (" + types[0] + "): " + duration.ToString("0.#") + " s at " +
                         speed.ToString("0.##") + " m/s, " + (litresPerSecond * 1000f).ToString("0.#") + " mL/s on average, from " + Path(ps.transform) +
                         " (its place at the frame's end below)");
            const float part = 0.5f;
            bool listed = false;
            for (float t = 0f; t < duration; t += part)
            {
                if (ps != null)
                    Suppress(owner, ps.transform); // a mod's effect may start a moment after the game's
                if (!listed && t >= 1f)
                {
                    listed = true;
                    ListLiveParticles(ps.name);
                }
                float shape = Mathf.Max(rate.Evaluate(Mathf.Clamp01((t + 0.5f * part) / duration)), 0f) / mean;
                BodyFluids.StopEmitting(owner);
                if (shape > 0.01f && ps != null)
                    BodyFluids.Emit(owner, types, litresPerSecond * shape, speed, part, ps.transform, Vector3.forward);
                yield return BodyFluids.WaitLiquid(part); // the liquid's clock, as the emitter's duration
            }
            BodyFluids.StopEmitting(owner);
            _streams.Remove(owner);
            Release(owner);
        }

        private const float UrineSpeed = 2f, SquirtSpeed = 3f; // m/s, estimates (Stream)

        // While the liquid simulation plays a liquid at a place, any other particle effect there is not drawn: by place, not by
        // name, so a content mod's effect is covered too (KKS_BetterSquirt hangs its own SprayRefractive under the same
        // bone and plays it with the game's squirt: the white streaks of 20261103_120532 - 122706). Every system under the bone the
        // game's effect hangs from, and every playing system within 5 cm of it; their renderers off and their emission stopped
        // (live particles cleared) for the stream's time, back on after it (the liquid line's suggestion, 2026-11-03)
        private static readonly Dictionary<int, List<ParticleSystem>> _suppressed = new Dictionary<int, List<ParticleSystem>>();

        private static void Suppress(int owner, Transform at)
        {
            if (at == null)
                return;
            if (!_suppressed.TryGetValue(owner, out List<ParticleSystem> list))
                _suppressed[owner] = list = new List<ParticleSystem>();
            Transform bone = at.parent != null ? at.parent : at;
            int added = 0;
            var names = new List<string>();
            foreach (ParticleSystem p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
            {
                if (p == null || list.Contains(p))
                    continue;
                bool under = p.transform.IsChildOf(bone);
                bool near = p.isPlaying && (p.transform.position - at.position).sqrMagnitude < 0.05f * 0.05f;
                if (!under && !near)
                    continue;
                Drawn(p, false);
                list.Add(p);
                added++;
                if (names.Count < 8)
                    names.Add(p.name);
            }
            if (added > 0 && _playedFrom.Add("suppressed " + owner + " " + string.Join(",", names.ToArray())))
                _log.LogInfo("Skin: H liquids: not drawn while the liquid simulation plays at " + at.name + ": " + added + " particle systems (" +
                             string.Join(", ", names.ToArray()) + (added > names.Count ? ", ..." : "") + ")");
        }

        private static void Release(int owner)
        {
            if (!_suppressed.TryGetValue(owner, out List<ParticleSystem> list))
                return;
            _suppressed.Remove(owner);
            foreach (ParticleSystem p in list)
                if (p != null)
                    Drawn(p, true);
        }

        private static void Drawn(ParticleSystem p, bool on)
        {
            var r = p.GetComponent<ParticleSystemRenderer>();
            if (r != null)
                r.enabled = on;
            ParticleSystem.EmissionModule em = p.emission;
            em.enabled = on;
            if (!on)
                p.Clear(false);
        }

        // once a second into a stream (the first few times): every particle system with live particles and every Obi emitter with
        // active particles in the scene, and whether they are drawn - which effect still draws the white streak the takeover was
        // to replace (20261103_122258: LiquidSio's emission and renderers off, the liquid surface off, the streak still there)
        private static int _liveLists;
        private static void ListLiveParticles(string why)
        {
            if (_liveLists++ >= 3)
                return;
            try
            {
                var text = new StringBuilder("Skin: H liquids: live particles during " + why + ":");
                foreach (ParticleSystem p in UnityEngine.Object.FindObjectsOfType<ParticleSystem>())
                {
                    if (p == null || p.particleCount == 0)
                        continue;
                    var r = p.GetComponent<ParticleSystemRenderer>();
                    text.Append("\n  ").Append(Path(p.transform)).Append(": ").Append(p.particleCount).Append(" particles, renderer ")
                        .Append(r == null ? "none" : r.enabled ? "on (" + (r.sharedMaterial != null ? r.sharedMaterial.name : "-") + ", " + r.renderMode + ")" : "off");
                }
                Type obiEmitter = AccessTools.TypeByName("Obi.ObiEmitter");
                if (obiEmitter != null)
                {
                    PropertyInfo active = obiEmitter.GetProperty("activeParticleCount", BindingFlags.Instance | BindingFlags.Public);
                    foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(obiEmitter))
                    {
                        object n = active?.GetValue(o, null);
                        if (n is int count && count > 0 && o is Component c)
                            text.Append("\n  Obi ").Append(Path(c.transform)).Append(": ").Append(count).Append(" active particles");
                    }
                }
                _log.LogInfo(text.ToString());
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: live particles: " + e.Message);
            }
        }

        // ObiEmitterCtrl.UrinePlay(speed): the female character's Obi urine as the liquid simulation's stream from the Obi emitter's
        // shape (its disc sends along local +Z), the measured flow times the scene's speed, until Stop (BodyFluids.AfterStop) or
        // UrineSpeedChange; Obi does not emit (false)
        private static FieldInfo _obiEmitter;
        private static Type _shapeType;

        private static bool BeforeUrine(MonoBehaviour __instance, float speed)
        {
            try
            {
                if (_playedFrom.Add("urine " + __instance.GetInstanceID()))
                    _log.LogInfo("Skin: H liquids: urine on '" + Path(__instance.transform) + "' at speed " + speed.ToString("0.###") + ", played by " + Caller());
                if (!Simulated.Value || !BodyFluids.LiquidOn())
                    return true;
                return !StartUrine(__instance, speed);
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: urine: " + e.GetType().Name + ": " + e.Message + " (Obi's)");
                return true;
            }
        }

        private static bool BeforeUrineSpeed(MonoBehaviour __instance, float speed)
        {
            try
            {
                if (!Simulated.Value || !BodyFluids.LiquidOn())
                    return true;
                return !StartUrine(__instance, speed);
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static bool StartUrine(MonoBehaviour ctrl, float speed)
        {
            var emitter = _obiEmitter?.GetValue(ctrl) as Component;
            if (_shapeType == null)
                _shapeType = AccessTools.TypeByName("Obi.ObiEmitterShape");
            Component shape = emitter != null && _shapeType != null ? emitter.GetComponentInChildren(_shapeType, true) : null;
            Transform at = shape != null ? shape.transform : emitter != null ? emitter.transform : null;
            if (at == null)
                return false;
            int owner = ctrl.GetInstanceID();
            BodyFluids.StopEmitting(owner);
            // the scene's speed scales the flow; through the same opening the jet's speed goes with it (v = Q / A)
            float scale = Mathf.Clamp(speed, 0f, 3f);
            float flow = UrineFlow.Value * 0.001f * scale;
            float jet = UrineSpeed * scale;
            if (flow > 0f)
                BodyFluids.Emit(owner, new[] { "urine", "water" }, flow, jet, 0f, at, Vector3.forward);
            _log.LogInfo("Skin: H liquids: urine by the liquid simulation: " + (flow * 1000f).ToString("0.#") + " mL/s at " + jet.ToString("0.##") +
                         " m/s from " + Path(at) + " at " + at.position.ToString("F3") + " towards " + at.forward.ToString("F2"));
            return true;
        }

        private static string Caller()
        {
            var trace = new System.Diagnostics.StackTrace(2, false);
            for (int i = 0; i < trace.FrameCount && i < 8; i++)
            {
                MethodBase m = trace.GetFrame(i).GetMethod();
                if (m != null && m.DeclaringType != null && !m.DeclaringType.FullName.StartsWith("HarmonyLib") && !m.Name.Contains("Patch"))
                    return m.DeclaringType.Name + "." + m.Name;
            }
            return "?";
        }

        private static void PlayTestParticle()
        {
            if (TestParticle.Value < 0 || _play == null)
                return;
            int played = 0;
            foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(_particleCtrl))
                if (o != null && (bool)_play.Invoke(o, new object[] { TestParticle.Value }))
                    played++;
            _log.LogInfo("Skin: H liquids: test: particle " + TestParticle.Value + " played on " + played + " controls");
        }

        private static void PlayTestUrine()
        {
            if (_emitterCtrl == null || _urine == null || _urinePlay == null)
                return;
            int n = 0;
            foreach (UnityEngine.Object o in UnityEngine.Object.FindObjectsOfType(_emitterCtrl))
            {
                if (!(o is MonoBehaviour mb) || mb == null || !(bool)_urine.GetValue(mb))
                    continue;
                if (TestUrine.Value)
                    _urinePlay.Invoke(mb, new object[] { 1f });
                else
                    _stop?.Invoke(mb, null);
                n++;
            }
            _log.LogInfo("Skin: H liquids: test: urine " + (TestUrine.Value ? "played" : "stopped") + " on " + n + " emitters");
        }

        // the game's ejaculation on demand (2026-11-03: an ejaculation is an event, call it rather than drive the scene to
        // it): HSceneProc.ctrlObi -> obiFluidCtrlMale[0].ObiEmitterCtrls[0], its solver's object woken and isCondom off as ObiCtrl.Proc
        // does before it shoots, then Play(-1, the heroine's GetShapeBodyValue(0)) - ObiCtrl.Proc's own call (read from
        // Assembly-CSharp's IL, notes/kks_h_position_api.md). BodyFluids takes it over from there
        private static void PlayTestSemen()
        {
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
                object obiCtrl = h != null ? typeof(HSceneProc).GetField("ctrlObi", all)?.GetValue(h) : null;
                if (obiCtrl == null)
                {
                    _log.LogInfo("Skin: H liquids: test: semen: no H scene with an Obi control");
                    return;
                }
                Type ctrlType = obiCtrl.GetType();
                var males = ctrlType.GetField("obiFluidCtrlMale", all)?.GetValue(obiCtrl) as Array;
                object fluid = males != null && males.Length > 0 ? males.GetValue(0) : null;
                var emitters = fluid?.GetType().GetProperty("ObiEmitterCtrls", all)?.GetValue(fluid, null) as Array;
                var emitter = emitters != null && emitters.Length > 0 ? emitters.GetValue(0) as MonoBehaviour : null;
                if (emitter == null)
                {
                    _log.LogInfo("Skin: H liquids: test: semen: this position has no male emitter (caressing has none)");
                    return;
                }
                if (ctrlType.GetField("solver", all)?.GetValue(obiCtrl) is Component solver && solver != null)
                    solver.gameObject.SetActive(true);
                emitter.GetType().GetField("isCondom", all)?.SetValue(emitter, false);
                var females = typeof(HSceneProc).GetField("lstFemale", all)?.GetValue(h) as List<ChaControl>;
                float shape = females != null && females.Count > 0 && females[0] != null ? females[0].GetShapeBodyValue(0) : 0.5f;
                MethodInfo play = emitter.GetType().GetMethod("Play", all, null, new[] { typeof(int), typeof(float) }, null);
                play?.Invoke(emitter, new object[] { -1, shape });
                _log.LogInfo("Skin: H liquids: test: semen: " + (play != null ? "played" : "no Play") + " on " + Path(emitter.transform) +
                             " (her body shape " + shape.ToString("0.00") + ")");
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: test: semen: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // the game's own outside finish: the current mode's action processor (HSceneProc.lstProc[flags.mode]) plays "M_OUT_Start",
        // the state HSonyu/HHoushi play after the outside click; the female's animator reaching it is what ObiCtrl.Proc shoots on
        // (its ShootInfo: M_OUT_Start at 0.8 of the animation), with the male's animator synced (a visibleAll male: shown or a
        // silhouette). The live tests went through this; the direct emitter call (test semen) skips the finish's motion
        // state: M_OUT_Start (outside) or M_IN_Start (inside; HSonyu.Proc plays it after the inside click, the same way)
        private static void PlayTestFinish(string state)
        {
            try
            {
                const BindingFlags all = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var h = UnityEngine.Object.FindObjectOfType<HSceneProc>();
                var procs = h != null ? typeof(HSceneProc).GetField("lstProc", all)?.GetValue(h) as IList : null;
                int mode = h != null ? (int)h.flags.mode : -1;
                object proc = procs != null && mode >= 0 && mode < procs.Count ? procs[mode] : null;
                MethodInfo setPlay = proc?.GetType().GetMethod("SetPlay", all, null, new[] { typeof(string), typeof(bool) }, null);
                if (setPlay == null)
                {
                    _log.LogInfo("Skin: H liquids: test: finish: no H scene action processor for mode " + mode);
                    return;
                }
                object played = setPlay.Invoke(proc, new object[] { state, true });
                _log.LogInfo("Skin: H liquids: test: finish: " + h.flags.mode + " plays " + state + " (" + played + ")");
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: test: finish: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // the vaginal mucus test (2026-11-03): rules/kksrt-default/body-fluids.yaml mucus.vaginal oozing from the vaginal
        // opening. Where: between the urethral opening (cf_n_pee, where the game's own squirt and urine hang) and the anus (a_n_ana,
        // the accessory point every body has), 0.3 of the way: 实测 the anus to the posterior fourchette about 2.5 - 3 cm and the
        // urethral opening about 5 cm from the anus, the opening's middle about 1.4 cm behind the urethral one. From the body's own
        // bones, so it follows the pose and any body mesh (a content mod's uncensor too); born inside the body the liquid comes out
        // onto its nearest surface (the liquid line's outlet rule). How fast: Q = v A, the given volume over Seconds through an
        // opening of OpeningArea (估计: a closed introitus's slit, about 10 x 2 mm)
        private const int MucusOwner = -73010;
        private const float MucusShare = 0.3f, MucusSeconds = 4f, MucusOpeningArea = 2e-5f; // -, s, m2
        private const string MucusType = "mucus.vaginal";

        internal static void PlayTestMucus()
        {
            try
            {
                if (!BodyFluids.LiquidOn())
                {
                    _log.LogInfo("Skin: H liquids: test: vaginal mucus: the liquid simulation is not running");
                    return;
                }
                if (!BodyFluids.HasLiquidType(MucusType))
                {
                    _log.LogWarning("Skin: H liquids: test: vaginal mucus: no liquid type '" + MucusType + "' in the rule packs");
                    return;
                }
                ChaControl female = null;
                foreach (ChaControl c in UnityEngine.Object.FindObjectsOfType<ChaControl>())
                    if (c != null && c.sex == 1 && c.visibleAll && (female == null || c.GetInstanceID() < female.GetInstanceID()))
                        female = c;
                if (female == null)
                {
                    _log.LogInfo("Skin: H liquids: test: vaginal mucus: no female character shown");
                    return;
                }
                Transform pee = null, ana = null;
                foreach (Transform t in female.GetComponentsInChildren<Transform>(true))
                {
                    if (pee == null && t.name == "cf_n_pee")
                        pee = t;
                    else if (ana == null && t.name == "a_n_ana")
                        ana = t;
                }
                if (pee == null)
                {
                    _log.LogInfo("Skin: H liquids: test: vaginal mucus: " + female.name + " has no cf_n_pee");
                    return;
                }
                Transform at = pee.Find("KKSU_VaginalOpening");
                if (at == null)
                {
                    at = new GameObject("KKSU_VaginalOpening").transform;
                    at.SetParent(pee, false);
                }
                float span = ana != null ? Vector3.Distance(pee.position, ana.position) : 0f;
                // a span far from the measured 5 cm (scaled with the body) is not the perineum: the urethral opening itself
                bool between = ana != null && span > 0.02f && span < 0.12f;
                at.position = between ? Vector3.Lerp(pee.position, ana.position, MucusShare) : pee.position;
                at.localRotation = Quaternion.identity; // out of the body as the game's own squirt (cf_n_pee's +Z)
                float litres = TestMucusMillilitres.Value * 0.001f;
                float litresPerSecond = litres / MucusSeconds;
                float speed = litresPerSecond * 0.001f / MucusOpeningArea; // m3/s over m2
                BodyFluids.StopEmitting(MucusOwner);
                object e = BodyFluids.Emit(MucusOwner, new[] { MucusType }, litresPerSecond, speed, MucusSeconds, at, Vector3.forward);
                _log.LogInfo("Skin: H liquids: test: vaginal mucus: " + female.name + ", " + (TestMucusMillilitres.Value).ToString("0.0#") + " mL over " +
                             MucusSeconds.ToString("0") + " s (" + (litresPerSecond * 1000f).ToString("0.00") + " mL/s at " + (speed * 1000f).ToString("0.0") +
                             " mm/s) at " + at.position.ToString("F3") + " towards " + at.forward.ToString("F2") + "; cf_n_pee at " + pee.position.ToString("F3") +
                             (ana != null ? ", a_n_ana at " + ana.position.ToString("F3") + " (" + (span * 1000f).ToString("0") + " mm apart" +
                                            (between ? ")" : ": not a perineum's span, at the urethral opening instead)") : ", no a_n_ana: at the urethral opening") +
                             (e == null ? "; no emitter made" : ""));
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: test: vaginal mucus: " + e.GetType().Name + ": " + e.Message);
            }
        }

        // where the effect hangs, read at the frame's end: during Update an H scene's bones are in the pose before the animator
        // writes them, the same in every position (the lying test, 2026-11-03, read her hips at 1.047 m standing and lying
        // alike and the log said the squirt came from her standing crotch height; the liquid follows the bone at the camera's
        // pre-cull, after the animation, and it came from where she lay). Each parent up to the character with its place and
        // whether it is active, and every transform of that name under the character
        private static IEnumerator LogPlaceAtFrameEnd(Transform t)
        {
            yield return new WaitForEndOfFrame();
            if (t != null)
                LogPlace(t);
        }

        private static void LogPlace(Transform t)
        {
            try
            {
                var text = new System.Text.StringBuilder("Skin: H liquids: " + t.name + " at the frame's end " + t.position.ToString("F3") +
                                                         " towards " + t.forward.ToString("F2") + ", hangs at");
                ChaControl owner = t.GetComponentInParent<ChaControl>();
                for (Transform p = t.parent; p != null; p = p.parent)
                {
                    text.Append("\n  ").Append(p.name).Append(" ").Append(p.position.ToString("F3")).Append(p.gameObject.activeInHierarchy ? "" : " (inactive)");
                    if (owner != null && p == owner.transform)
                        break;
                }
                if (owner != null && t.parent != null)
                {
                    string bone = t.parent.name;
                    foreach (Transform same in owner.GetComponentsInChildren<Transform>(true))
                        if (same.name == bone)
                            text.Append("\n  ").Append(owner.name).Append(" has ").Append(Path(same)).Append(" at ").Append(same.position.ToString("F3"))
                                .Append(same == t.parent ? " (the effect's)" : "").Append(same.gameObject.activeInHierarchy ? "" : " (inactive)");
                    if (owner.objBodyBone != null)
                        text.Append("\n  her body bone ").Append(Path(owner.objBodyBone.transform)).Append(owner.objBodyBone.activeInHierarchy ? "" : " (inactive)");
                    Animator animator = owner.animBody;
                    if (animator != null)
                        text.Append("\n  her animator on ").Append(Path(animator.transform)).Append(animator.enabled ? "" : " (off)");
                }
                _log.LogInfo(text.ToString());
            }
            catch (Exception e)
            {
                _log.LogWarning("Skin: H liquids: place: " + e.Message);
            }
        }

        private static string Path(Transform t)
        {
            string path = t.name;
            for (Transform p = t.parent; p != null; p = p.parent)
                path = p.name + "/" + path;
            return path;
        }
    }
}
