// KKS RT Bridge, the liquid line: the public interface other lines and plugins use (docs/liquid/接口.md).
//
// The liquid itself is physics only: particles of a liquid type, emitted somewhere, falling, flowing, sticking to the
// characters' and the room's real surfaces by their wetting. What a liquid is used for is up to the caller. Everything here
// is for Unity's main thread.
//
//   int water = LiquidApi.FindLiquidType("water");
//   LiquidEmitter e = LiquidApi.CreateEmitter(water, 0.1f, 1.5f);      // 0.1 L/s at 1.5 m/s
//   e.Follow = someBone; e.Position = new Vector3(0, 0.1f, 0); e.Direction = Vector3.forward; // in the bone's frame
//   ... LiquidApi.RemoveEmitter(e);
using System;
using System.Collections.Generic;
using UnityEngine;

namespace KKSRTBridge.Liquid
{
    /// <summary>Where a following emitter's position and direction are given.</summary>
    public enum EmitterSpace
    {
        /// <summary>In the followed transform's own frame (turns with it).</summary>
        Local,
        /// <summary>World axes, from the followed transform's position (only moves with it).</summary>
        WorldAxes,
    }

    /// <summary>A source of liquid: a nozzle that sends a liquid type out at a rate and speed for a time.</summary>
    public sealed class LiquidEmitter
    {
        private static int _nextId = 1;

        public LiquidEmitter()
        {
            Id = _nextId++;
        }

        /// <summary>Unique for the session.</summary>
        public int Id { get; }

        /// <summary>The transform (a bone) it follows; null: Position and Direction are world space.</summary>
        public Transform Follow;
        public EmitterSpace Space = EmitterSpace.Local;
        /// <summary>The nozzle's position (metres): in Follow's frame or world (see Space), or world when Follow is null.</summary>
        public Vector3 Position;
        /// <summary>Where the jet goes (normalised when used).</summary>
        public Vector3 Direction = Vector3.down;
        /// <summary>Litres per second (0: paused).</summary>
        public float Rate;
        /// <summary>The jet's speed, m/s (0: it drips; the nozzle's size then follows from the rate).</summary>
        public float Speed;
        /// <summary>Half angle of the jet's cone, degrees (0: a straight jet).</summary>
        public float Spread;
        /// <summary>Index of the liquid type (LiquidApi.FindLiquidType).</summary>
        public int LiquidType;
        /// <summary>Seconds of simulated time it runs from its first frame (0 or less: until removed). Simulated, not the
        /// game's: a frame the liquid fell behind on (a slow frame, a screenshot's hitch) covers less, and the emitter runs on
        /// until its time has been simulated, so it lets out Rate x Duration litres at any frame rate.</summary>
        public float Duration;
        /// <summary>false: kept but sends nothing.</summary>
        public bool Active = true;
        /// <summary>The particle spacing it asks for, millimetres (2.5 or less: the fine layer); 0: its liquid type's.</summary>
        public float SpacingMillimetres;

        internal double SimulatedRun; // simulated seconds it has run (the frames it was sent in, as the stats tell them)
        internal uint SentHistory;    // bit 0: sent last frame, bit 1: the frame before (the stats a frame behind)
        internal Vector3 LastWorld;
        internal bool HasLast;

        /// <summary>true once its duration has run out (it is then removed by the bridge).</summary>
        public bool Finished { get; internal set; }
    }

    /// <summary>What the liquid did in the last frames (the GPU's counters, a few frames late).</summary>
    public struct LiquidStats
    {
        public bool Running;
        public int Alive, Free, OnSurfaces, PushedOut, InsideAfterStep, Floating, Hits, NewOnSurfaces, LeftSurfaces, Died, Dropped, Substeps;
        public float FastestMetresPerSecond, GpuMilliseconds;
        /// <summary>Of Alive, the particles in the fine layer (small amounts of thick liquid: docs/liquid, the design, section 16).</summary>
        public int FineAlive;
    }

    public static class LiquidApi
    {
        /// <summary>true while the bridge and its liquid run.</summary>
        public static bool Available => LiquidSystem.Instance != null && LiquidSystem.Instance.Running;

        /// <summary>The liquid's simulated time so far, seconds. It runs behind the game's clock when the liquid falls behind
        /// (it simulates at most a frame's worth of substeps a frame); time liquid things by it, not by Time.time.</summary>
        public static double SimulationTime => LiquidSystem.Instance != null ? LiquidSystem.Instance.SimulatedSeconds : 0.0;

        /// <summary>The liquid types the rule packs define (profiles.liquids), in index order.</summary>
        public static string[] LiquidTypes => LiquidSystem.Instance != null ? LiquidSystem.Instance.TypeNames.ToArray() : new[] { "water" };

        /// <summary>A liquid type's index by its name (profiles.liquids); -1 when there is none of that name.</summary>
        public static int FindLiquidType(string name) => LiquidSystem.Instance != null ? LiquidSystem.Instance.TypeIndex(name) : name == "water" ? 0 : -1;

        /// <summary>A wetting profile's index by its name (profiles.wetting); -1 when there is none.</summary>
        public static int FindWetting(string name) => LiquidSystem.Instance != null ? LiquidSystem.Instance.WettingIndex(name) : -1;

        /// <summary>A new emitter (at most 16 run at once: the oldest active ones win).</summary>
        public static LiquidEmitter CreateEmitter(int liquidType, float litresPerSecond, float speed, float spreadDegrees = 0f, Transform follow = null)
        {
            var e = new LiquidEmitter { LiquidType = Math.Max(liquidType, 0), Rate = litresPerSecond, Speed = speed, Spread = spreadDegrees, Follow = follow };
            Emitters.Add(e);
            return e;
        }

        /// <summary>A new emitter whose particles have the given spacing (millimetres): 2.5 or less puts them in the fine layer
        /// (a few millilitres of a thick liquid), more in the scene's; 0 as its liquid type says.</summary>
        public static LiquidEmitter CreateEmitter(int liquidType, float litresPerSecond, float speed, float spreadDegrees, Transform follow, float spacingMillimetres)
        {
            LiquidEmitter e = CreateEmitter(liquidType, litresPerSecond, speed, spreadDegrees, follow);
            e.SpacingMillimetres = Math.Max(spacingMillimetres, 0f);
            return e;
        }

        public static void RemoveEmitter(LiquidEmitter emitter)
        {
            if (emitter != null)
                Emitters.Remove(emitter);
        }

        /// <summary>A volume of liquid let go at once (spread over a few frames): litres at a point with a velocity.</summary>
        public static LiquidEmitter Burst(int liquidType, float litres, Vector3 worldPosition, Vector3 velocity, float spreadDegrees = 20f)
        {
            const float seconds = 0.1f;
            float speed = velocity.magnitude;
            var e = new LiquidEmitter
            {
                LiquidType = Math.Max(liquidType, 0),
                Rate = Mathf.Max(litres, 0f) / seconds,
                Speed = speed,
                Spread = spreadDegrees,
                Position = worldPosition,
                Direction = speed > 1e-4f ? velocity / speed : Vector3.down,
                Duration = seconds,
            };
            Emitters.Add(e);
            return e;
        }

        /// <summary>Every particle removed (a new scene does this by itself).</summary>
        public static void ClearAll()
        {
            if (Available)
                LiquidNative.RTB_LiquidClear();
        }

        /// <summary>(2026-11-18) Everything the liquid holds back to a scene just entered: every particle (as ClearAll), and
        /// the wetness on every surface (films, soaked, dried residue), the volume ledger, the liquid's clocks. ClearAll keeps
        /// the wetness. Done with the next frame.</summary>
        public static void ResetAll()
        {
            if (Available)
                LiquidNative.RTB_LiquidReset();
        }

        /// <summary>How a renderer's mesh takes liquid: a wetting profile by name, and whether it is a closed solid (the body:
        /// liquid found inside it is pushed out). By default the characters' body and face are solid skin; everything else
        /// uses the defaults (or the material's kksrt.wetting).</summary>
        public static void SetMeshWetting(Renderer renderer, string wetting, bool solid)
        {
            if (renderer == null || !Available)
                return;
            LiquidNative.RTB_LiquidSetMesh(renderer.GetInstanceID(), solid ? 1 : 0, FindWetting(wetting));
        }

        /// <summary>The wetting profile of a material as the bridge knows it (its id in RTB_SetMeshSurfaces' materials); -1 removes it.</summary>
        public static void SetMaterialWetting(int bridgeMaterialId, string wetting)
        {
            if (Available)
                LiquidNative.RTB_LiquidSetMaterial(bridgeMaterialId, wetting == null ? -1 : FindWetting(wetting));
        }

        /// <summary>Liquid put straight onto a mesh's surface (the wetness atlas, P1): a rectangle of its texture coordinates (uv0;
        /// a room mesh with lightmap coordinates: uv1), films in micrometres, clear and turbid (the liquid type says which it is
        /// when liquidType >= 0: then the whole amount goes into its channel). Applied over the next frames; false when it
        /// could not be queued (the liquid off, too many waiting).</summary>
        public static bool DepositSurface(Renderer renderer, Rect uvRect, float clearMicrometres, float turbidMicrometres, int liquidType = -1)
        {
            if (renderer == null || !Available || LiquidSystem.Instance == null)
                return false;
            return LiquidSystem.Instance.DepositSurface(renderer, uvRect, clearMicrometres, turbidMicrometres, liquidType);
        }

        public static LiquidStats GetStats() => LiquidSystem.Instance != null ? LiquidSystem.Instance.Stats : new LiquidStats();

        internal static readonly List<LiquidEmitter> Emitters = new List<LiquidEmitter>();
    }
}
