// KKS RT Bridge, release prep M1 (docs/release/性能优化方案.md; 2026-11-11). The game's dynamic bones (DynamicBone: hair,
// skirts, accessories) computed together, the arithmetic on worker threads, with the game's own results.
//
// Measured (tools/rtbot/scripts/perf_profile.py, the beach with twelve characters, 4K): DynamicBone.LateUpdate took 50.5 ms of
// the game's 63.7 ms frame without this plugin, 418 instances one after another on the main thread. The game's version
// (Assembly-CSharp, read from its IL) reads the bones' and the colliders' transforms inside its loops - every particle, every
// collider, every one of up to three steps a frame - each a call into the engine; the arithmetic itself is small.
//
// Here, once a frame, at the first DynamicBone.LateUpdate (all of them run last in LateUpdate, after KKABMX, the IK
// corrections and the look controllers: their inputs are ready):
//   1. main thread: every chain's state read once - the particles from the component itself (other mods that push or
//      reset them keep working), the bones' local poses, the colliders' world shapes (once per collider, not per particle)
//   2. worker threads: the game's UpdateDynamicBones step for step (UpdateParticles1 / 2, SkipUpdateParticles,
//      ApplyParticlesToTransforms, the colliders' Collide), on the copies, in plain C# (no engine calls off the main thread)
//   3. main thread: the bones' new local rotations and positions written, the particles and the component's own fields
//      (time, movement) given back.
// A chain whose root hangs under another chain's bones waits for that one's result (levels), as the game's order gives
// it. Instances the batch does not know yet run the game's own code that frame. Anything unexpected (a chain whose bones
// are not each other's parents, another mod patching DynamicBone's steps, an exception) leaves it to the game's code.
//
// [Performance] Dynamic bones: compare with the game - the game's code runs, and each chain's result is computed here
// beside it from the same state and compared (logged every few seconds): the check that this is the game's arithmetic.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class ParallelDynamicBones
    {
        private static ManualLogSource _log;
        private static ConfigEntry<bool> _enabled, _compare;
        private static Harmony _harmony;
        private static bool _broken;

        // the component's private fields and its private Particle class's fields
        private static Func<object, IList> GetParticles;
        private static Func<object, float> GetWeight, GetTime;
        private static Action<object, float> SetTime, SetObjectScale;
        private static Func<object, bool> GetDistantDisabled;
        private static Func<object, Vector3> GetObjectPrev, GetLocalGravity;
        private static Action<object, Vector3> SetObjectPrev, SetObjectMove;
        private static Func<object, Transform> _pTransform;
        private static Func<object, int> _pParent;
        private static Func<object, float> _pDamping, _pElasticity, _pStiffness, _pInert, _pRadius;
        private static Func<object, Vector3> _pPosition, _pPrevPosition, _pEndOffset;
        private static Action<object, Vector3> _setPPosition, _setPPrevPosition;
        private static Action<DynamicBone> _checkDistance;

        private static readonly Dictionary<DynamicBone, Chain> Chains = new Dictionary<DynamicBone, Chain>();
        private static readonly List<Chain> Live = new List<Chain>();
        private static readonly List<Chain> LevelList = new List<Chain>();
        private static readonly List<DynamicBone> Dead = new List<DynamicBone>();
        private static bool _structureChanged = true;
        // another mod turned SkipUpdateParticles into nothing (a prefix that only returns false: IllusionFixes' DynamicBonesFix)
        private static volatile bool _skipIsNothing;
        private static int _batchFrame = -1, _frames, _patchCheckFrame;
        private static Pool _pool;

        // the frame's colliders (the world shapes, per level)
        private static readonly Dictionary<DynamicBoneCollider, int> ColliderIndex = new Dictionary<DynamicBoneCollider, int>();
        private static readonly Dictionary<DynamicBoneCollider, Transform> ColliderTransforms = new Dictionary<DynamicBoneCollider, Transform>();
        private static ColliderShape[] Shapes = new ColliderShape[64];
        private static int ShapeCount;
        private static readonly List<DynamicBoneCollider> DeadColliders = new List<DynamicBoneCollider>();

        /// <summary>2026-11-18 (the reload leak scan: 226 -> 678 destroyed colliders after three loads): the colliders whose
        /// component is gone, forgotten. From the bridge's room scan (main thread).</summary>
        internal static void PruneDestroyed()
        {
            DeadColliders.Clear();
            foreach (KeyValuePair<DynamicBoneCollider, Transform> kv in ColliderTransforms)
                if (kv.Key == null || kv.Value == null)
                    DeadColliders.Add(kv.Key);
            foreach (DynamicBoneCollider c in DeadColliders)
                ColliderTransforms.Remove(c);
            DeadColliders.Clear();
        }

        // the log's sums
        private static double _gatherMs, _simulateMs, _writeMs;
        private static int _sumChains, _sumParticles, _sumColliders, _sumLevels, _sumGame;
        private static float _nextReport;
        // the comparison's
        private static float _cmpPosition, _cmpLocalPosition, _cmpLocalAngle;
        private static string _cmpWorst = "";
        private static int _cmpChains, _cmpOver;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _enabled = config.Bind("Performance", "Dynamic bones in parallel", true,
                "M1 (2026-11-11): the game's dynamic bones (hair, skirts, accessories: DynamicBone) computed together once a frame, the " +
                "arithmetic on worker threads, every bone and collider read once instead of in every step: the same results as the " +
                "game's own code (its arithmetic, step for step). Twelve characters: about 50 ms a frame of the game's main thread. " +
                "Off: the game's code.");
            _compare = config.Bind("Performance", "Dynamic bones: compare with the game", false,
                "Debugging: the game's own code runs (no speed-up) and each chain's result is also computed here from the same state; " +
                "the largest differences are logged every few seconds (they should stay below a micrometre).");
            try
            {
                Type db = typeof(DynamicBone);
                const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                Type particle = db.GetNestedType("Particle", BindingFlags.Public | BindingFlags.NonPublic);
                if (particle == null)
                    throw new MissingMemberException("DynamicBone.Particle");
                FieldInfo F(Type t, string name) => t.GetField(name, Any) ?? throw new MissingFieldException(t.Name, name);
                GetParticles = Getter<IList>(F(db, "m_Particles"));
                GetWeight = Getter<float>(F(db, "m_Weight"));
                GetTime = Getter<float>(F(db, "m_Time"));
                SetTime = Setter<float>(F(db, "m_Time"));
                SetObjectScale = Setter<float>(F(db, "m_ObjectScale"));
                GetDistantDisabled = Getter<bool>(F(db, "m_DistantDisabled"));
                GetObjectPrev = Getter<Vector3>(F(db, "m_ObjectPrevPosition"));
                SetObjectPrev = Setter<Vector3>(F(db, "m_ObjectPrevPosition"));
                SetObjectMove = Setter<Vector3>(F(db, "m_ObjectMove"));
                GetLocalGravity = Getter<Vector3>(F(db, "m_LocalGravity"));
                _pTransform = Getter<Transform>(F(particle, "m_Transform"));
                _pParent = Getter<int>(F(particle, "m_ParentIndex"));
                _pDamping = Getter<float>(F(particle, "m_Damping"));
                _pElasticity = Getter<float>(F(particle, "m_Elasticity"));
                _pStiffness = Getter<float>(F(particle, "m_Stiffness"));
                _pInert = Getter<float>(F(particle, "m_Inert"));
                _pRadius = Getter<float>(F(particle, "m_Radius"));
                _pPosition = Getter<Vector3>(F(particle, "m_Position"));
                _pPrevPosition = Getter<Vector3>(F(particle, "m_PrevPosition"));
                _pEndOffset = Getter<Vector3>(F(particle, "m_EndOffset"));
                _setPPosition = Setter<Vector3>(F(particle, "m_Position"));
                _setPPrevPosition = Setter<Vector3>(F(particle, "m_PrevPosition"));
                MethodInfo check = db.GetMethod("CheckDistance", Any, null, Type.EmptyTypes, null);
                MethodInfo late = db.GetMethod("LateUpdate", Any, null, Type.EmptyTypes, null);
                if (check == null || late == null)
                    throw new MissingMethodException("DynamicBone", "CheckDistance / LateUpdate");
                _checkDistance = (Action<DynamicBone>)Delegate.CreateDelegate(typeof(Action<DynamicBone>), check);
                _harmony = new Harmony("kks.rtbridge.dynamicbones");
                // last among prefixes: a timing prefix (the bot's profiler) still sees the batch inside the first call
                _harmony.Patch(late, new HarmonyMethod(typeof(ParallelDynamicBones).GetMethod(nameof(LatePrefix), BindingFlags.Static | BindingFlags.NonPublic)) { priority = Priority.Last },
                               new HarmonyMethod(typeof(ParallelDynamicBones).GetMethod(nameof(LatePostfix), BindingFlags.Static | BindingFlags.NonPublic)));
                _pool = new Pool(Mathf.Clamp(Environment.ProcessorCount - 2, 1, 8));
                _log.LogInfo("Dynamic bones in parallel: ready (" + _pool.Workers + " worker threads)" + (_enabled.Value ? "" : "; off in the settings"));
            }
            catch (Exception e)
            {
                _broken = true;
                _log.LogWarning("Dynamic bones in parallel: not available, the game's own code runs (" + e.Message + ")");
            }
        }

        private static Func<object, T> Getter<T>(FieldInfo f)
        {
            var dm = new DynamicMethod("kksrt_get_" + f.Name, typeof(T), new[] { typeof(object) }, typeof(ParallelDynamicBones).Module, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, f.DeclaringType);
            il.Emit(OpCodes.Ldfld, f);
            il.Emit(OpCodes.Ret);
            return (Func<object, T>)dm.CreateDelegate(typeof(Func<object, T>));
        }

        private static Action<object, T> Setter<T>(FieldInfo f)
        {
            var dm = new DynamicMethod("kksrt_set_" + f.Name, null, new[] { typeof(object), typeof(T) }, typeof(ParallelDynamicBones).Module, true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, f.DeclaringType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, f);
            il.Emit(OpCodes.Ret);
            return (Action<object, T>)dm.CreateDelegate(typeof(Action<object, T>));
        }

        // ---------------------------------------------------------------------------------------------------------------
        // the hook

        private static bool LatePrefix(DynamicBone __instance)
        {
            if (_broken || __instance == null)
                return true;
            try
            {
                if (!_enabled.Value && !_compare.Value)
                    return true;
                int frame = Time.frameCount;
                // other mods' patches on what this replaces, at the start and every 600 frames (mods patch late too)
                if (frame >= _patchCheckFrame)
                {
                    _patchCheckFrame = frame + 600;
                    CheckForeignPatches();
                    if (_broken)
                        return true;
                }
                if (_compare.Value)
                {
                    PredictForCompare(__instance);
                    return true;
                }
                if (frame != _batchFrame)
                {
                    _batchFrame = frame;
                    RunBatch(frame);
                }
                if (Chains.TryGetValue(__instance, out Chain chain))
                {
                    if (chain.HandledFrame == frame)
                        return false;
                    if (chain.GameCodeOnly)
                        return true;
                }
                else
                {
                    // new this frame: the game's code now, the batch from the next frame
                    Chains[__instance] = new Chain(__instance);
                    _structureChanged = true;
                }
                _sumGame++;
                return true;
            }
            catch (Exception e)
            {
                _broken = true;
                _log.LogError("Dynamic bones in parallel: stopped, the game's own code runs from now on: " + e);
                return true;
            }
        }

        private static void LatePostfix(DynamicBone __instance)
        {
            if (!_broken && _compare.Value && __instance != null && Chains.TryGetValue(__instance, out Chain chain) && chain.PredictedFrame == Time.frameCount)
                CompareWithGame(chain);
        }

        // ---------------------------------------------------------------------------------------------------------------
        // the batch

        private static void RunBatch(int frame)
        {
            long t0 = Stopwatch.GetTimestamp();
            _frames++;
            // the chains alive and enabled (the game calls LateUpdate on exactly these)
            Live.Clear();
            Dead.Clear();
            foreach (KeyValuePair<DynamicBone, Chain> entry in Chains)
            {
                if (entry.Key == null)
                {
                    Dead.Add(entry.Key);
                    continue;
                }
                if (entry.Key.isActiveAndEnabled && !entry.Value.GameCodeOnly)
                    Live.Add(entry.Value);
            }
            foreach (DynamicBone gone in Dead)
                Chains.Remove(gone);
            if (Dead.Count > 0)
                _structureChanged = true;
            float dt = Time.deltaTime;
            for (int i = 0; i < Live.Count; i++)
                if (Live[i].ReadStructure(frame))
                    _structureChanged = true;
            if (_structureChanged)
            {
                _structureChanged = false;
                AssignLevels();
            }
            long tGather = 0, tSim = 0, tWrite = 0;
            int maxLevel = 0;
            foreach (Chain c in Live)
                maxLevel = Math.Max(maxLevel, c.Level);
            for (int level = 0; level <= maxLevel; level++)
            {
                long a = Stopwatch.GetTimestamp();
                LevelList.Clear();
                ColliderIndex.Clear();
                ShapeCount = 0;
                foreach (Chain c in Live)
                    if (c.Level == level && !c.GameCodeOnly && c.Gather(dt))
                        LevelList.Add(c);
                long b = Stopwatch.GetTimestamp();
                _pool.Run(SimulateAt, LevelList.Count);
                long d = Stopwatch.GetTimestamp();
                foreach (Chain c in LevelList)
                {
                    if (c.Failed != null)
                    {
                        _log.LogWarning("Dynamic bones in parallel: '" + c.Name + "' left to the game's code: " + c.Failed);
                        c.GameCodeOnly = true;
                        continue;
                    }
                    c.Write();
                    c.HandledFrame = frame;
                    _sumParticles += c.Count;
                }
                long e = Stopwatch.GetTimestamp();
                tGather += b - a;
                tSim += d - b;
                tWrite += e - d;
                _sumChains += LevelList.Count;
                _sumColliders += ShapeCount;
            }
            // chains the batch found unusable this frame run the game's code (their prefix lets them through)
            foreach (Chain c in Live)
                if (c.GameCodeOnly && c.HandledFrame != frame)
                    c.HandledFrame = -1;
            double toMs = 1000.0 / Stopwatch.Frequency;
            _gatherMs += tGather * toMs;
            _simulateMs += tSim * toMs;
            _writeMs += tWrite * toMs;
            _sumLevels += maxLevel + 1;
            if (Time.unscaledTime >= _nextReport)
                Report();
        }

        private static readonly Action<int> SimulateAt = i => LevelList[i].Simulate();

        private static void Report()
        {
            if (_frames > 0 && _nextReport > 0f)
                _log.LogInfo("Dynamic bones in parallel: " + (_sumChains / (float)_frames).ToString("0") + " chains, " + (_sumParticles / (float)_frames).ToString("0") +
                             " particles, " + (_sumColliders / (float)_frames).ToString("0") + " colliders, " + (_sumLevels / (float)_frames).ToString("0.#") +
                             " levels a frame; main thread reading " + (_gatherMs / _frames).ToString("0.00") + " ms, workers " + (_simulateMs / _frames).ToString("0.00") +
                             " ms, writing " + (_writeMs / _frames).ToString("0.00") + " ms; the game's code for " + (_sumGame / (float)_frames).ToString("0.#") + " a frame");
            _nextReport = Time.unscaledTime + 30f;
            _frames = _sumChains = _sumParticles = _sumColliders = _sumLevels = _sumGame = 0;
            _gatherMs = _simulateMs = _writeMs = 0.0;
        }

        // a chain whose root sits under another chain's bones runs after that one (the game ran the dynamic bones one
        // after another: a hat's ribbon on a swinging lock of hair followed the lock in the same frame)
        private static void AssignLevels()
        {
            var owner = new Dictionary<Transform, Chain>();
            foreach (Chain c in Chains.Values)
                if (!c.GameCodeOnly)
                    for (int i = 0; i < c.Count; i++)
                        if (c.T[i] != null)
                            owner[c.T[i]] = c;
            foreach (Chain c in Chains.Values)
            {
                c.Above = null;
                c.Level = 0;
                if (c.GameCodeOnly || c.Count == 0 || c.T[0] == null)
                    continue;
                for (Transform up = c.T[0].parent; up != null; up = up.parent)
                    if (owner.TryGetValue(up, out Chain above) && above != c)
                    {
                        c.Above = above;
                        break;
                    }
            }
            foreach (Chain c in Chains.Values)
            {
                int level = 0;
                for (Chain a = c.Above; a != null && level < 16; a = a.Above)
                    level++;
                c.Level = level;
            }
        }

        private static void CheckForeignPatches()
        {
            Type db = typeof(DynamicBone);
            foreach (string name in new[] { "LateUpdate", "UpdateDynamicBones", "UpdateParticles1", "UpdateParticles2", "SkipUpdateParticles", "ApplyParticlesToTransforms", "CheckDistance" })
            {
                MethodInfo m = AccessTools.Method(db, name);
                Patches info = m != null ? Harmony.GetPatchInfo(m) : null;
                if (info == null)
                    continue;
                foreach (string owner in info.Owners)
                {
                    if (owner == "kks.rtbridge.dynamicbones" || owner == "kks.rtbot.scriptprofile")
                        continue;
                    string kind = Changes(info, owner, name == "LateUpdate");
                    if (kind == "prefix" && name == "SkipUpdateParticles" && OnlyReturnsFalse(info, owner))
                    {
                        if (!_skipIsNothing)
                            _log.LogInfo("Dynamic bones in parallel: " + Who(info, owner) + " makes DynamicBone.SkipUpdateParticles do nothing; done the same here");
                        _skipIsNothing = true;
                        continue;
                    }
                    if (kind == null)
                    {
                        if (_toleratedLogged.Add(owner + name))
                            _log.LogInfo("Dynamic bones in parallel: " + Who(info, owner) + " on DynamicBone." + name + " kept (" +
                                         (name == "LateUpdate" ? "it runs around the call" : "an exception handler: a chain with a destroyed bone runs the game's code, where it acts") + ")");
                        continue;
                    }
                    _broken = true;
                    _log.LogWarning("Dynamic bones in parallel: off, " + Who(info, owner) + " has a " + kind + " on DynamicBone." + name + " (skipped here, its change " +
                                    "would be lost); the game's code runs");
                    return;
                }
            }
            MethodInfo collide = AccessTools.Method(typeof(DynamicBoneCollider), "Collide");
            Patches cinfo = collide != null ? Harmony.GetPatchInfo(collide) : null;
            if (cinfo != null)
                foreach (string owner in cinfo.Owners)
                    if (Changes(cinfo, owner, false) != null)
                    {
                        _broken = true;
                        _log.LogWarning("Dynamic bones in parallel: off, " + Who(cinfo, owner) + " patches DynamicBoneCollider.Collide; the game's code runs");
                        return;
                    }
        }

        private static readonly HashSet<string> _toleratedLogged = new HashSet<string>();

        // what another mod's patch does to a method this replaces: null when nothing the replacement skips - a finalizer (it
        // only acts on an exception: IllusionFixes' NullChecks repairs a chain whose bone was destroyed, and such a chain
        // runs the game's code), or a prefix / postfix on LateUpdate itself (they still run around the call); else what it has
        // a prefix whose whole body is "return false" (ldc.i4.0, ret): the method it patches does nothing at all
        private static bool OnlyReturnsFalse(Patches info, string owner)
        {
            bool any = false;
            foreach (Patch p in info.Prefixes)
            {
                if (p.owner != owner)
                    continue;
                MethodBody body = p.PatchMethod?.GetMethodBody();
                byte[] il = body?.GetILAsByteArray();
                if (il == null || il.Length != 2 || il[0] != 0x16 || il[1] != 0x2A || p.PatchMethod.ReturnType != typeof(bool))
                    return false;
                any = true;
            }
            foreach (Patch p in info.Postfixes)
                if (p.owner == owner)
                    return false;
            return any;
        }

        private static string Changes(Patches info, string owner, bool aroundIsFine)
        {
            foreach (Patch p in info.Transpilers)
                if (p.owner == owner)
                    return "transpiler";
            if (!aroundIsFine)
            {
                foreach (Patch p in info.Prefixes)
                    if (p.owner == owner)
                        return "prefix";
                foreach (Patch p in info.Postfixes)
                    if (p.owner == owner)
                        return "postfix";
            }
            return null;
        }

        private static string Who(Patches info, string owner)
        {
            foreach (IEnumerable<Patch> list in new IEnumerable<Patch>[] { info.Prefixes, info.Postfixes, info.Transpilers, info.Finalizers })
                foreach (Patch p in list)
                    if (p.owner == owner && p.PatchMethod != null && p.PatchMethod.DeclaringType != null)
                        return "'" + p.PatchMethod.DeclaringType.FullName + "' (" + p.PatchMethod.DeclaringType.Assembly.GetName().Name + ")";
            return "'" + owner + "'";
        }

        // ---------------------------------------------------------------------------------------------------------------
        // the comparison (debugging): the game's code runs; this chain's result computed beside it from the same state

        private static void PredictForCompare(DynamicBone bone)
        {
            if (!Chains.TryGetValue(bone, out Chain c))
                Chains[bone] = c = new Chain(bone);
            int frame = Time.frameCount;
            c.PredictedFrame = -1;
            c.ReadStructure(frame);
            if (c.GameCodeOnly)
                return;
            ColliderIndex.Clear();
            ShapeCount = 0;
            if (!c.Gather(Time.deltaTime, true))
                return;
            c.Simulate();
            if (c.Failed != null)
            {
                _log.LogWarning("Dynamic bones compare: '" + c.Name + "' failed: " + c.Failed);
                c.GameCodeOnly = true;
                return;
            }
            c.PredictedFrame = frame;
        }

        private static void CompareWithGame(Chain c)
        {
            IList list = GetParticles(c.Bone);
            if (list == null || list.Count != c.Count)
                return;
            float worst = 0f;
            for (int i = 0; i < c.Count; i++)
            {
                float d = (_pPosition(list[i]) - c.Pos[i]).magnitude;
                worst = Mathf.Max(worst, d);
                Transform t = c.T[i];
                if (t == null)
                    continue;
                if (c.PosWritten[i])
                    _cmpLocalPosition = Mathf.Max(_cmpLocalPosition, (t.localPosition - c.CurLocalPos[i]).magnitude);
                if (c.RotWritten[i])
                    _cmpLocalAngle = Mathf.Max(_cmpLocalAngle, Quaternion.Angle(t.localRotation, c.CurLocalRot[i]));
            }
            _cmpChains++;
            if (worst > 1e-4f)
                _cmpOver++;
            if (worst > _cmpPosition)
            {
                _cmpPosition = worst;
                _cmpWorst = c.Name;
            }
            if (Time.unscaledTime >= _nextReport)
            {
                _log.LogInfo("Dynamic bones compare: " + _cmpChains + " chain-frames; largest particle difference " + (_cmpPosition * 1000f).ToString("0.0000") +
                             " mm ('" + _cmpWorst + "'), local position " + (_cmpLocalPosition * 1000f).ToString("0.0000") + " mm, local rotation " +
                             _cmpLocalAngle.ToString("0.0000") + " degrees; chains over 0.1 mm: " + _cmpOver);
                _nextReport = Time.unscaledTime + 5f;
                _cmpChains = _cmpOver = 0;
                _cmpPosition = _cmpLocalPosition = _cmpLocalAngle = 0f;
            }
        }

        // ---------------------------------------------------------------------------------------------------------------
        // colliders: their world shape once a level (DynamicBoneCollider.Collide reads its transform for every particle)

        private struct ColliderShape
        {
            public int Kind; // 0 outside sphere, 1 inside sphere, 2 outside capsule, 3 inside capsule
            public Vector3 C0, C1;
            public float Radius;
        }

        private static int ColliderOf(DynamicBoneCollider c)
        {
            // a list entry that is null outright (not a destroyed collider) is skipped as the game skips it; as a dictionary
            // key it threw (once a session, in the studio)
            if ((object)c == null)
                return -1;
            if (ColliderIndex.TryGetValue(c, out int index))
                return index;
            index = -1;
            // the game's test, per particle per step: not null, enabled
            if (c != null && c.enabled)
            {
                if (!ColliderTransforms.TryGetValue(c, out Transform t) || t == null)
                    ColliderTransforms[c] = t = c.transform;
                Matrix4x4 m = t.localToWorldMatrix;
                float radius = c.m_Radius * Mathf.Abs(t.lossyScale.z);
                float h = (c.m_Height - c.m_Radius) * 0.5f;
                var shape = new ColliderShape { Radius = radius };
                if (!(h > 0f) && !float.IsNaN(h))
                {
                    shape.Kind = c.m_Bound == DynamicBoneCollider.Bound.Outside ? 0 : 1;
                    shape.C0 = m.MultiplyPoint3x4(c.m_Center);
                }
                else
                {
                    Vector3 c0 = c.m_Center, c1 = c.m_Center;
                    switch (c.m_Direction)
                    {
                        case DynamicBoneCollider.Direction.X:
                            c0.x -= h;
                            c1.x += h;
                            break;
                        case DynamicBoneCollider.Direction.Y:
                            c0.y -= h;
                            c1.y += h;
                            break;
                        case DynamicBoneCollider.Direction.Z:
                            c0.z -= h;
                            c1.z += h;
                            break;
                    }
                    shape.Kind = c.m_Bound == DynamicBoneCollider.Bound.Outside ? 2 : 3;
                    shape.C0 = m.MultiplyPoint3x4(c0);
                    shape.C1 = m.MultiplyPoint3x4(c1);
                }
                if (ShapeCount == Shapes.Length)
                    Array.Resize(ref Shapes, Shapes.Length * 2);
                index = ShapeCount++;
                Shapes[index] = shape;
            }
            if (c != null)
                ColliderIndex[c] = index;
            return index;
        }

        // DynamicBoneCollider.Collide and its four shapes, as the game has them
        private static void Collide(ref Vector3 p, float particleRadius, ref ColliderShape s)
        {
            switch (s.Kind)
            {
                case 0:
                    OutsideSphere(ref p, particleRadius, s.C0, s.Radius);
                    break;
                case 1:
                    InsideSphere(ref p, particleRadius, s.C0, s.Radius);
                    break;
                case 2:
                    OutsideCapsule(ref p, particleRadius, s.C0, s.C1, s.Radius);
                    break;
                default:
                    InsideCapsule(ref p, particleRadius, s.C0, s.C1, s.Radius);
                    break;
            }
        }

        private static void OutsideSphere(ref Vector3 p, float pr, Vector3 center, float sr)
        {
            float r = sr + pr;
            float r2 = r * r;
            Vector3 d = p - center;
            float len2 = d.sqrMagnitude;
            if (len2 > 0f && len2 < r2)
            {
                float len = Mathf.Sqrt(len2);
                p = center + d * (r / len);
            }
        }

        private static void InsideSphere(ref Vector3 p, float pr, Vector3 center, float sr)
        {
            float r = sr + pr;
            float r2 = r * r;
            Vector3 d = p - center;
            float len2 = d.sqrMagnitude;
            if (len2 > r2)
            {
                float len = Mathf.Sqrt(len2);
                p = center + d * (r / len);
            }
        }

        private static void OutsideCapsule(ref Vector3 p, float pr, Vector3 c0, Vector3 c1, float cr)
        {
            float r = cr + pr;
            float r2 = r * r;
            Vector3 dir = c1 - c0;
            Vector3 d = p - c0;
            float t = Vector3.Dot(d, dir);
            if (t <= 0f)
            {
                float len2 = d.sqrMagnitude;
                if (len2 > 0f && len2 < r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p = c0 + d * (r / len);
                }
                return;
            }
            float dl = dir.sqrMagnitude;
            if (t >= dl)
            {
                d = p - c1;
                float len2 = d.sqrMagnitude;
                if (len2 > 0f && len2 < r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p = c1 + d * (r / len);
                }
                return;
            }
            if (dl > 0f)
            {
                t /= dl;
                d -= dir * t;
                float len2 = d.sqrMagnitude;
                if (len2 > 0f && len2 < r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p += d * ((r - len) / len);
                }
            }
        }

        private static void InsideCapsule(ref Vector3 p, float pr, Vector3 c0, Vector3 c1, float cr)
        {
            float r = cr + pr;
            float r2 = r * r;
            Vector3 dir = c1 - c0;
            Vector3 d = p - c0;
            float t = Vector3.Dot(d, dir);
            if (t <= 0f)
            {
                float len2 = d.sqrMagnitude;
                if (len2 > r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p = c0 + d * (r / len);
                }
                return;
            }
            float dl = dir.sqrMagnitude;
            if (t >= dl)
            {
                d = p - c1;
                float len2 = d.sqrMagnitude;
                if (len2 > r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p = c1 + d * (r / len);
                }
                return;
            }
            if (dl > 0f)
            {
                t /= dl;
                d -= dir * t;
                float len2 = d.sqrMagnitude;
                if (len2 > r2)
                {
                    float len = Mathf.Sqrt(len2);
                    p += d * ((r - len) / len);
                }
            }
        }

        // ---------------------------------------------------------------------------------------------------------------
        // one DynamicBone

        private sealed class Chain
        {
            internal readonly DynamicBone Bone;
            internal readonly Transform Self;
            internal readonly string Name;
            internal int Count, Level, HandledFrame = -1, PredictedFrame = -1;
            internal Chain Above;
            internal bool GameCodeOnly;
            internal volatile string Failed;
            private IList _list;
            private int _listCount = -1, _checkedFrame = -1000;

            internal object[] P = new object[0];
            internal Transform[] T = new Transform[0];
            internal int[] Parent = new int[0];
            private bool[] _isParent = new bool[0];
            private float[] _damping = new float[0], _elasticity = new float[0], _stiffness = new float[0], _inert = new float[0], _radius = new float[0];
            internal Vector3[] Pos = new Vector3[0], Prev = new Vector3[0];
            private Vector3[] _endOffset = new Vector3[0], _localPos = new Vector3[0], _localScale = new Vector3[0];
            private Quaternion[] _localRot = new Quaternion[0];
            private int[] _childCount = new int[0];
            private Affine[] _world = new Affine[0];
            internal Vector3[] CurLocalPos = new Vector3[0];
            internal Quaternion[] CurLocalRot = new Quaternion[0];
            internal bool[] RotWritten = new bool[0], PosWritten = new bool[0];
            private int[] _colliders = new int[16];
            private int _colliderCount;
            private bool _hasColliders;

            private Affine _rootParent;
            private Quaternion _rootParentRot, _rootRot;
            private bool _rootIsFirst;
            private float _weight, _time, _objectScale;
            private Vector3 _objectMove, _objectPrev, _gravity, _force, _localGravity;
            private int _freeze, _loops;
            private bool _mirrorX, _mirrorY, _mirrorZ;
            private Vector3 _right, _up, _forward;
            private float _dt;

            internal Chain(DynamicBone bone)
            {
                Bone = bone;
                Self = bone.transform;
                Name = bone.name;
            }

            // the particle list and its shape: read again when the component built a new list or changed its length, and
            // every 64 frames (the bones' parents checked: the arithmetic below takes each particle's bone as a child of its
            // parent particle's, as the game's SetupParticles builds them). True when the chain's shape changed
            internal bool ReadStructure(int frame)
            {
                IList list = GetParticles(Bone);
                int count = list != null ? list.Count : 0;
                bool changed = !ReferenceEquals(list, _list) || count != _listCount;
                if (!changed && frame - _checkedFrame < 64)
                    return false;
                _checkedFrame = frame;
                _list = list;
                _listCount = count;
                Ensure(count);
                Count = count;
                for (int i = 0; i < count; i++)
                {
                    P[i] = list[i];
                    T[i] = _pTransform(P[i]);
                    Parent[i] = _pParent(P[i]);
                    _isParent[i] = false;
                }
                string problem = null;
                for (int i = 0; i < count && problem == null; i++)
                {
                    int parent = Parent[i];
                    if (i == 0)
                    {
                        if (parent != -1 || T[0] == null)
                            problem = "its first particle is not the root bone";
                        continue;
                    }
                    if (parent < 0 || parent >= i)
                        problem = "particle " + i + " has parent " + parent;
                    else if (T[parent] == null)
                        problem = "particle " + i + "'s parent has no bone";
                    else if (T[i] != null && T[i].parent != T[parent])
                        problem = "particle " + i + "'s bone is not a child of its parent's";
                    else
                        _isParent[parent] = true;
                }
                if (problem != null)
                {
                    if (!GameCodeOnly)
                        _log.LogInfo("Dynamic bones in parallel: '" + Name + "' left to the game's code (" + problem + ")");
                    GameCodeOnly = true;
                }
                else if (GameCodeOnly && changed)
                    GameCodeOnly = false; // rebuilt: try again
                return changed;
            }

            private void Ensure(int n)
            {
                if (P.Length >= n)
                    return;
                int size = Math.Max(n, 8);
                P = new object[size];
                T = new Transform[size];
                Parent = new int[size];
                _isParent = new bool[size];
                _damping = new float[size];
                _elasticity = new float[size];
                _stiffness = new float[size];
                _inert = new float[size];
                _radius = new float[size];
                Pos = new Vector3[size];
                Prev = new Vector3[size];
                _endOffset = new Vector3[size];
                _localPos = new Vector3[size];
                _localScale = new Vector3[size];
                _localRot = new Quaternion[size];
                _childCount = new int[size];
                _world = new Affine[size];
                CurLocalPos = new Vector3[size];
                CurLocalRot = new Quaternion[size];
                RotWritten = new bool[size];
                PosWritten = new bool[size];
            }

            // main thread: LateUpdate's distance check and weight test as the game's, then everything the step reads. False:
            // the game's code would do nothing more this frame (weight 0, too far, no root)
            internal bool Gather(float dt, bool forCompare = false)
            {
                Failed = null;
                DynamicBone b = Bone;
                if (b.m_DistantDisable)
                    _checkDistance(b);
                float weight = GetWeight(b);
                if (!(weight > 0f) || (b.m_DistantDisable && GetDistantDisabled(b)))
                {
                    HandledFrame = forCompare ? HandledFrame : Time.frameCount; // nothing to do, as the game's would do
                    return false;
                }
                if (b.m_Root == null || Count == 0)
                {
                    HandledFrame = forCompare ? HandledFrame : Time.frameCount;
                    return false;
                }
                _weight = weight;
                _dt = dt;
                // UpdateDynamicBones' start
                _objectScale = Mathf.Abs(Self.lossyScale.x);
                Vector3 position = Self.position;
                _objectMove = position - GetObjectPrev(b);
                _objectPrev = position;
                _time = GetTime(b);
                _gravity = b.m_Gravity;
                _force = b.m_Force;
                _localGravity = GetLocalGravity(b);
                _freeze = (int)b.m_FreezeAxis;
                // ApplyParticlesToTransforms' mirrored axes (a negative scale on the component or its parent)
                Vector3 ls = Self.localScale;
                _mirrorX = ls.x < 0f;
                _mirrorY = ls.y < 0f;
                _mirrorZ = ls.z < 0f;
                _right = _mirrorX ? Self.right : Vector3.right;
                _up = _mirrorY ? Self.up : Vector3.up;
                _forward = _mirrorZ ? Self.forward : Vector3.forward;
                Transform parentOfSelf = Self.parent;
                if (parentOfSelf != null)
                {
                    Vector3 pls = parentOfSelf.localScale;
                    if (!_mirrorX && pls.x < 0f)
                    {
                        _mirrorX = true;
                        _right = parentOfSelf.right;
                    }
                    if (!_mirrorY && pls.y < 0f)
                    {
                        _mirrorY = true;
                        _up = parentOfSelf.up;
                    }
                    if (!_mirrorZ && pls.z < 0f)
                    {
                        _mirrorZ = true;
                        _forward = parentOfSelf.forward;
                    }
                }
                // the particles (from the component: other mods may have moved them) and their bones' local poses
                for (int i = 0; i < Count; i++)
                {
                    object p = P[i];
                    _damping[i] = _pDamping(p);
                    _elasticity[i] = _pElasticity(p);
                    _stiffness[i] = _pStiffness(p);
                    _inert[i] = _pInert(p);
                    _radius[i] = _pRadius(p);
                    Pos[i] = _pPosition(p);
                    Prev[i] = _pPrevPosition(p);
                    _endOffset[i] = _pEndOffset(p);
                    Transform t = T[i];
                    if (!ReferenceEquals(t, null) && t == null)
                    {
                        // a bone destroyed (an accessory taken off): the game's code this frame (where IllusionFixes' NullChecks
                        // rebuilds the particles), the list read again next frame
                        _checkedFrame = -1000;
                        return false;
                    }
                    if (t != null)
                    {
                        _localPos[i] = t.localPosition;
                        _localRot[i] = t.localRotation;
                        _localScale[i] = t.localScale;
                        _childCount[i] = _isParent[i] ? t.childCount : 0;
                    }
                }
                Transform rootParent = T[0].parent;
                if (rootParent != null)
                {
                    _rootParent = Affine.From(rootParent.localToWorldMatrix);
                    _rootParentRot = rootParent.rotation;
                }
                else
                {
                    _rootParent = Affine.Identity;
                    _rootParentRot = Quaternion.identity;
                }
                _rootIsFirst = b.m_Root == T[0];
                _rootRot = _rootIsFirst ? Quaternion.identity : b.m_Root.rotation;
                // the colliders, in the component's order
                List<DynamicBoneCollider> colliders = b.m_Colliders;
                _hasColliders = colliders != null;
                _colliderCount = 0;
                if (colliders != null)
                {
                    if (_colliders.Length < colliders.Count)
                        _colliders = new int[colliders.Count * 2];
                    for (int k = 0; k < colliders.Count; k++)
                    {
                        int index = ColliderOf(colliders[k]);
                        if (index >= 0)
                            _colliders[_colliderCount++] = index;
                    }
                }
                return true;
            }

            // worker thread: UpdateDynamicBones from the loop count on, the arithmetic only
            internal void Simulate()
            {
                try
                {
                    SimulateSteps();
                }
                catch (Exception e)
                {
                    Failed = e.GetType().Name + ": " + e.Message;
                }
            }

            private void SimulateSteps()
            {
                int n = Count;
                // the bones' world matrices as the game's transforms give them now (nothing moves them during the steps)
                for (int i = 0; i < n; i++)
                {
                    if (T[i] == null)
                        continue;
                    Affine parent = i == 0 ? _rootParent : _world[Parent[i]];
                    _world[i] = Affine.Mul(parent, Affine.TRS(_localPos[i], _localRot[i], _localScale[i]));
                    CurLocalPos[i] = _localPos[i];
                    CurLocalRot[i] = _localRot[i];
                    RotWritten[i] = false;
                    PosWritten[i] = false;
                }
                if (_rootIsFirst)
                    _rootRot = WorldRot(0); // else m_Root's own rotation, read on the main thread
                // the steps' count (UpdateDynamicBones)
                int loop = 1;
                float rate = Bone.m_UpdateRate;
                if (rate > 0f)
                {
                    float step = 1f / rate;
                    _time += _dt;
                    loop = 0;
                    while (_time >= step)
                    {
                        _time -= step;
                        if (++loop >= 3)
                        {
                            _time = 0f;
                            break;
                        }
                    }
                }
                _loops = loop;
                if (loop > 0)
                {
                    for (int i = 0; i < loop; i++)
                    {
                        UpdateParticles1();
                        UpdateParticles2();
                        _objectMove = Vector3.zero;
                    }
                }
                else
                    if (!_skipIsNothing)
                        SkipUpdateParticles();
                ApplyParticlesToTransforms();
            }

            private Vector3 BonePosition(int i) => _world[i].Translation;

            private void UpdateParticles1()
            {
                Vector3 force = _gravity;
                Vector3 fdir = _gravity.normalized;
                Vector3 rf = _rootRot * _localGravity; // m_Root.TransformDirection (rotation only)
                Vector3 pf = fdir * Mathf.Max(Vector3.Dot(rf, fdir), 0f);
                force -= pf;
                force = (force + _force) * _objectScale;
                for (int i = 0; i < Count; i++)
                {
                    if (Parent[i] >= 0)
                    {
                        Vector3 v = Pos[i] - Prev[i];
                        Vector3 rmove = _objectMove * _inert[i];
                        Prev[i] = Pos[i] + rmove;
                        Pos[i] = Pos[i] + (v * (1f - _damping[i]) + force + rmove);
                    }
                    else
                    {
                        Prev[i] = Pos[i];
                        Pos[i] = BonePosition(i);
                    }
                }
            }

            private float RestLength(int i, int p0)
            {
                return T[i] != null ? (BonePosition(p0) - BonePosition(i)).magnitude : _world[p0].MultiplyVector(_endOffset[i]).magnitude;
            }

            private Vector3 RestPosition(int i, int p0)
            {
                Affine m0 = _world[p0];
                m0.SetTranslation(Pos[p0]);
                return m0.MultiplyPoint(T[i] != null ? _localPos[i] : _endOffset[i]);
            }

            private void UpdateParticles2()
            {
                var movePlane = new Plane();
                for (int i = 1; i < Count; i++)
                {
                    int p0 = Parent[i];
                    float restLen = RestLength(i, p0);
                    // keep shape
                    float stiffness = Mathf.Lerp(1f, _stiffness[i], _weight);
                    if (stiffness > 0f || _elasticity[i] > 0f)
                    {
                        Vector3 restPos = RestPosition(i, p0);
                        Vector3 d = restPos - Pos[i];
                        Pos[i] += d * _elasticity[i];
                        if (stiffness > 0f)
                        {
                            d = restPos - Pos[i];
                            float len = d.magnitude;
                            float maxlen = restLen * (1f - stiffness) * 2f;
                            if (len > maxlen)
                                Pos[i] += d * ((len - maxlen) / len);
                        }
                    }
                    // collide
                    if (_hasColliders)
                    {
                        float particleRadius = _radius[i] * _objectScale;
                        for (int k = 0; k < _colliderCount; k++)
                            Collide(ref Pos[i], particleRadius, ref Shapes[_colliders[k]]);
                    }
                    // freeze axis, project to plane
                    if (_freeze != 0)
                    {
                        Quaternion r0 = WorldRot(p0);
                        switch (_freeze)
                        {
                            case 1:
                                movePlane.SetNormalAndPosition(r0 * Vector3.right, Pos[p0]);
                                break;
                            case 2:
                                movePlane.SetNormalAndPosition(r0 * Vector3.up, Pos[p0]);
                                break;
                            case 3:
                                movePlane.SetNormalAndPosition(r0 * Vector3.forward, Pos[p0]);
                                break;
                        }
                        Pos[i] -= movePlane.normal * movePlane.GetDistanceToPoint(Pos[i]);
                    }
                    // keep length
                    Vector3 dd = Pos[p0] - Pos[i];
                    float leng = dd.magnitude;
                    if (leng > 0f)
                        Pos[i] += dd * ((leng - restLen) / leng);
                }
            }

            private void SkipUpdateParticles()
            {
                for (int i = 0; i < Count; i++)
                {
                    if (Parent[i] >= 0)
                    {
                        Prev[i] += _objectMove;
                        Pos[i] += _objectMove;
                        int p0 = Parent[i];
                        float restLen = RestLength(i, p0);
                        // keep shape
                        float stiffness = Mathf.Lerp(1f, _stiffness[i], _weight);
                        if (stiffness > 0f)
                        {
                            Vector3 restPos = RestPosition(i, p0);
                            Vector3 d = restPos - Pos[i];
                            float len = d.magnitude;
                            float maxlen = restLen * (1f - stiffness) * 2f;
                            if (len > maxlen)
                                Pos[i] += d * ((len - maxlen) / len);
                        }
                        // keep length
                        Vector3 dd = Pos[p0] - Pos[i];
                        float leng = dd.magnitude;
                        if (leng > 0f)
                            Pos[i] += dd * ((leng - restLen) / leng);
                    }
                    else
                    {
                        Prev[i] = Pos[i];
                        Pos[i] = BonePosition(i);
                    }
                }
            }

            private static Vector3 Mirror(Vector3 v, Vector3 axis)
            {
                return v - axis * (Vector3.Dot(v, axis) * 2f);
            }

            // the game sets p0.rotation (world) and p.position (world) bone after bone; here the local values those leave,
            // with the hierarchy carried along as it changes (Unity: localRotation = inverse(parent.rotation) * rotation,
            // localPosition = parent's inverse world matrix * position)
            private void ApplyParticlesToTransforms()
            {
                for (int i = 1; i < Count; i++)
                {
                    int p0 = Parent[i];
                    if (_childCount[p0] <= 1)
                    {
                        Vector3 v = T[i] != null ? CurLocalPos[i] : _endOffset[i];
                        Vector3 v2 = Pos[i] - Pos[p0];
                        if (_mirrorX)
                            v2 = Mirror(v2, _right);
                        if (_mirrorY)
                            v2 = Mirror(v2, _up);
                        if (_mirrorZ)
                            v2 = Mirror(v2, _forward);
                        Quaternion world0 = WorldRot(p0);
                        Quaternion rot = MathX.FromToRotation(world0 * v, v2);
                        Quaternion turned = rot * world0;
                        Quaternion parentRot = p0 == 0 ? _rootParentRot : WorldRot(Parent[p0]);
                        CurLocalRot[p0] = MathX.Normalized(MathX.Conjugate(parentRot) * turned);
                        RotWritten[p0] = true;
                    }
                    if (T[i] != null)
                    {
                        CurLocalPos[i] = WorldMatrix(p0).Inverse().MultiplyPoint(Pos[i]);
                        PosWritten[i] = true;
                    }
                }
            }

            // a bone's world rotation / matrix from the current local values (Unity composes rotations without scale)
            private Quaternion WorldRot(int k)
            {
                Quaternion r = CurLocalRot[k];
                for (int up = Parent[k]; up >= 0; up = Parent[up])
                    r = CurLocalRot[up] * r;
                return _rootParentRot * r;
            }

            private Affine WorldMatrix(int k)
            {
                Affine m = Affine.TRS(CurLocalPos[k], CurLocalRot[k], _localScale[k]);
                for (int up = Parent[k]; up >= 0; up = Parent[up])
                    m = Affine.Mul(Affine.TRS(CurLocalPos[up], CurLocalRot[up], _localScale[up]), m);
                return Affine.Mul(_rootParent, m);
            }

            // main thread: the bones and the component's own state
            internal void Write()
            {
                DynamicBone b = Bone;
                for (int i = 0; i < Count; i++)
                {
                    Transform t = T[i];
                    if (t != null)
                    {
                        if (RotWritten[i])
                            t.localRotation = CurLocalRot[i];
                        if (PosWritten[i])
                            t.localPosition = CurLocalPos[i];
                    }
                    object p = P[i];
                    _setPPosition(p, Pos[i]);
                    _setPPrevPosition(p, Prev[i]);
                }
                SetObjectScale(b, _objectScale);
                SetObjectPrev(b, _objectPrev);
                SetObjectMove(b, _loops > 0 ? Vector3.zero : _objectMove);
                SetTime(b, _time);
            }
        }

        // ---------------------------------------------------------------------------------------------------------------
        // plain-C# math (the engine's own TRS, inverse and FromToRotation are native calls, main thread only)

        private struct Affine
        {
            public float M00, M01, M02, M03, M10, M11, M12, M13, M20, M21, M22, M23;

            public static readonly Affine Identity = new Affine { M00 = 1f, M11 = 1f, M22 = 1f };

            public Vector3 Translation => new Vector3(M03, M13, M23);

            public void SetTranslation(Vector3 t)
            {
                M03 = t.x;
                M13 = t.y;
                M23 = t.z;
            }

            public static Affine From(Matrix4x4 m)
            {
                return new Affine
                {
                    M00 = m.m00, M01 = m.m01, M02 = m.m02, M03 = m.m03,
                    M10 = m.m10, M11 = m.m11, M12 = m.m12, M13 = m.m13,
                    M20 = m.m20, M21 = m.m21, M22 = m.m22, M23 = m.m23,
                };
            }

            // Unity's Matrix4x4.TRS: translation, rotation (its quaternion-to-matrix), scale per column
            public static Affine TRS(Vector3 p, Quaternion q, Vector3 s)
            {
                float x = q.x * 2f, y = q.y * 2f, z = q.z * 2f;
                float xx = q.x * x, yy = q.y * y, zz = q.z * z;
                float xy = q.x * y, xz = q.x * z, yz = q.y * z;
                float wx = q.w * x, wy = q.w * y, wz = q.w * z;
                return new Affine
                {
                    M00 = (1f - (yy + zz)) * s.x, M10 = (xy + wz) * s.x, M20 = (xz - wy) * s.x,
                    M01 = (xy - wz) * s.y, M11 = (1f - (xx + zz)) * s.y, M21 = (yz + wx) * s.y,
                    M02 = (xz + wy) * s.z, M12 = (yz - wx) * s.z, M22 = (1f - (xx + yy)) * s.z,
                    M03 = p.x, M13 = p.y, M23 = p.z,
                };
            }

            public static Affine Mul(Affine a, Affine b)
            {
                return new Affine
                {
                    M00 = a.M00 * b.M00 + a.M01 * b.M10 + a.M02 * b.M20,
                    M01 = a.M00 * b.M01 + a.M01 * b.M11 + a.M02 * b.M21,
                    M02 = a.M00 * b.M02 + a.M01 * b.M12 + a.M02 * b.M22,
                    M03 = a.M00 * b.M03 + a.M01 * b.M13 + a.M02 * b.M23 + a.M03,
                    M10 = a.M10 * b.M00 + a.M11 * b.M10 + a.M12 * b.M20,
                    M11 = a.M10 * b.M01 + a.M11 * b.M11 + a.M12 * b.M21,
                    M12 = a.M10 * b.M02 + a.M11 * b.M12 + a.M12 * b.M22,
                    M13 = a.M10 * b.M03 + a.M11 * b.M13 + a.M12 * b.M23 + a.M13,
                    M20 = a.M20 * b.M00 + a.M21 * b.M10 + a.M22 * b.M20,
                    M21 = a.M20 * b.M01 + a.M21 * b.M11 + a.M22 * b.M21,
                    M22 = a.M20 * b.M02 + a.M21 * b.M12 + a.M22 * b.M22,
                    M23 = a.M20 * b.M03 + a.M21 * b.M13 + a.M22 * b.M23 + a.M23,
                };
            }

            // Matrix4x4.MultiplyPoint3x4 / MultiplyVector, in their order of terms
            public Vector3 MultiplyPoint(Vector3 v)
            {
                return new Vector3(M00 * v.x + M01 * v.y + M02 * v.z + M03, M10 * v.x + M11 * v.y + M12 * v.z + M13, M20 * v.x + M21 * v.y + M22 * v.z + M23);
            }

            public Vector3 MultiplyVector(Vector3 v)
            {
                return new Vector3(M00 * v.x + M01 * v.y + M02 * v.z, M10 * v.x + M11 * v.y + M12 * v.z, M20 * v.x + M21 * v.y + M22 * v.z);
            }

            public Affine Inverse()
            {
                float c00 = M11 * M22 - M12 * M21, c01 = M02 * M21 - M01 * M22, c02 = M01 * M12 - M02 * M11;
                float c10 = M12 * M20 - M10 * M22, c11 = M00 * M22 - M02 * M20, c12 = M02 * M10 - M00 * M12;
                float c20 = M10 * M21 - M11 * M20, c21 = M01 * M20 - M00 * M21, c22 = M00 * M11 - M01 * M10;
                float det = M00 * c00 + M01 * c10 + M02 * c20;
                float inv = det != 0f ? 1f / det : 0f;
                var r = new Affine
                {
                    M00 = c00 * inv, M01 = c01 * inv, M02 = c02 * inv,
                    M10 = c10 * inv, M11 = c11 * inv, M12 = c12 * inv,
                    M20 = c20 * inv, M21 = c21 * inv, M22 = c22 * inv,
                };
                r.M03 = -(r.M00 * M03 + r.M01 * M13 + r.M02 * M23);
                r.M13 = -(r.M10 * M03 + r.M11 * M13 + r.M12 * M23);
                r.M23 = -(r.M20 * M03 + r.M21 * M13 + r.M22 * M23);
                return r;
            }
        }

        private static class MathX
        {
            public static Quaternion Conjugate(Quaternion q) => new Quaternion(-q.x, -q.y, -q.z, q.w);

            public static Quaternion Normalized(Quaternion q)
            {
                float m = Mathf.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
                return m > 1e-12f ? new Quaternion(q.x / m, q.y / m, q.z / m, q.w / m) : Quaternion.identity;
            }

            // the shortest rotation taking the direction of from to that of to (Quaternion.FromToRotation: identity for a zero
            // vector; half a turn about a perpendicular axis for opposite ones)
            public static Quaternion FromToRotation(Vector3 from, Vector3 to)
            {
                float fl = from.magnitude, tl = to.magnitude;
                if (fl < 1e-6f || tl < 1e-6f)
                    return Quaternion.identity;
                Vector3 f = from / fl, t = to / tl;
                float d = Vector3.Dot(f, t);
                if (d >= 1f - 1e-6f)
                    return Quaternion.identity;
                if (d <= -1f + 1e-6f)
                {
                    Vector3 axis = Vector3.Cross(Vector3.right, f);
                    if (axis.sqrMagnitude < 1e-6f)
                        axis = Vector3.Cross(Vector3.up, f);
                    axis = axis.normalized;
                    return new Quaternion(axis.x, axis.y, axis.z, 0f);
                }
                Vector3 c = Vector3.Cross(f, t);
                float s = Mathf.Sqrt((1f + d) * 2f);
                float inv = 1f / s;
                return new Quaternion(c.x * inv, c.y * inv, c.z * inv, s * 0.5f);
            }
        }

        // ---------------------------------------------------------------------------------------------------------------
        // a few worker threads that wait between batches; the main thread works along

        private sealed class Pool
        {
            private readonly AutoResetEvent[] _start;
            private readonly ManualResetEvent _done = new ManualResetEvent(false);
            private Action<int> _work;
            private int _next, _count, _pending;
            internal int Workers => _start.Length;

            internal Pool(int workers)
            {
                _start = new AutoResetEvent[workers];
                for (int k = 0; k < workers; k++)
                {
                    _start[k] = new AutoResetEvent(false);
                    int index = k;
                    new Thread(() => Loop(index)) { IsBackground = true, Name = "KKSRT dynamic bones " + k }.Start();
                }
            }

            internal void Run(Action<int> work, int count)
            {
                if (count <= 0)
                    return;
                _work = work;
                _count = count;
                _next = -1;
                int helpers = Math.Min(_start.Length, count - 1);
                _pending = helpers;
                _done.Reset();
                Thread.MemoryBarrier();
                for (int k = 0; k < helpers; k++)
                    _start[k].Set();
                Drain();
                if (helpers > 0)
                    _done.WaitOne();
                _work = null;
            }

            private void Drain()
            {
                Action<int> work = _work;
                int i;
                while ((i = Interlocked.Increment(ref _next)) < _count)
                    work(i);
            }

            private void Loop(int k)
            {
                while (true)
                {
                    _start[k].WaitOne();
                    try
                    {
                        Drain();
                    }
                    catch (Exception)
                    {
                        // the work catches its own (Chain.Simulate)
                    }
                    if (Interlocked.Decrement(ref _pending) == 0)
                        _done.Set();
                }
            }
        }
    }
}
