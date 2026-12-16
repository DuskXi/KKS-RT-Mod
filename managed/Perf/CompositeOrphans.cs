// KKS RT Bridge, VRAM line (2026-11-13). Measures - does not change - composites the game orphans.
//
// What the game's own code says (Assembly-CSharp, read from its IL on 2026-11-13): CustomTextureCreate.Initialize assigns a
// new matCreate, then `new RenderTexture(...)` into createTex - without destroying the createTex it already had. Its
// Release() does destroy createTex, and ChaControl.OnDestroy reaches it (ReleaseAll -> ReleaseInfoAll -> Release); but a
// composite initialised again replaces the old one, and that one is no longer reachable from her fields, so nothing ever
// releases it. Who initialises again, by the census's maker strings: UncensorSelector's SetSkinColor, outfit and coordinate
// changes, the render bot's dressing, ClothesToAccessories, RandomCoordinate.
//
// At the title after a four-map walk on 2026-11-13, 5691 MB of render textures made by CustomTextureCreate.Initialize were
// still alive with no character left, and Unity's unload freed none of it. This records each composite an Initialize
// replaces - its instance id, size and the caller, never a reference, so the measurement cannot keep alive what it counts -
// and each census reports how many of them, and how many MB, still exist. If that is most of the 5.7 GB, the orphans are the
// leak, and the fix belongs where they are made.
//
// Installed with the render texture ledger (on in the development build); a field read per Initialize while on.

using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class CompositeOrphans
    {
        private static Harmony _harmony;
        private static FieldInfo _createTex;
        // instance id -> (bytes, caller) of a composite an Initialize replaced
        private static readonly Dictionary<int, KeyValuePair<long, string>> Orphaned = new Dictionary<int, KeyValuePair<long, string>>();
        private static int _initialised, _replaced;
        private static long _replacedBytes; // since the start, whether they still exist or not
        // what the prefix itself costs the main thread: every call, and the calls that replaced one
        // (those also take the caller's stack trace, the expensive part)
        private static long _ticksAll, _ticksReplaced;

        internal static void Install(ManualLogSource log)
        {
            if (_harmony != null)
                return;
            Type type = typeof(CustomTextureCreate);
            _createTex = AccessTools.Field(type, "createTex");
            if (_createTex == null || _createTex.FieldType != typeof(RenderTexture))
            {
                log.LogInfo("Composite orphans: CustomTextureCreate.createTex not found (another game version?): not measured");
                return;
            }
            _harmony = new Harmony("kks.rtbridge.vram.compositeorphans");
            var prefix = new HarmonyMethod(typeof(CompositeOrphans).GetMethod(nameof(BeforeInitialize), BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0;
            // the base's and CustomTextureControl's own (face and body): if the derived one calls the base, the replaced
            // composite is counted once (BeforeInitialize de-duplicates by instance id)
            var methods = new List<MethodInfo>(type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            methods.AddRange(typeof(CustomTextureControl).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly));
            foreach (MethodInfo m in methods)
            {
                if (m.Name != "Initialize")
                    continue;
                try
                {
                    _harmony.Patch(m, prefix: prefix);
                    patched++;
                }
                catch (Exception e)
                {
                    log.LogWarning("Composite orphans: " + m + " not patched: " + e.Message);
                }
            }
            log.LogInfo("Composite orphans: " + patched + " CustomTextureCreate.Initialize overloads watched (measuring only)");
        }

        // before the game overwrites createTex: if it holds a live composite, that one is about to be orphaned
        private static void BeforeInitialize(object __instance)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            bool replacing = false;
            try
            {
                _initialised++;
                if (!(_createTex.GetValue(__instance) is RenderTexture old) || old == null)
                    return;
                int id = old.GetInstanceID();
                if (Orphaned.ContainsKey(id))
                    return; // a derived Initialize calling the base: counted once
                replacing = true;
                long bytes = MemoryLedger.Bytes(old);
                _replaced++;
                _replacedBytes += bytes;
                Orphaned[id] = new KeyValuePair<long, string>(bytes, TextureOrigins.Caller());
            }
            catch (Exception)
            {
                // never let a measurement break a character's textures
            }
            finally
            {
                long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                _ticksAll += ticks;
                if (replacing)
                    _ticksReplaced += ticks;
            }
        }

        /// <summary>The prefix's own cost so far: microseconds per call on average, and per call that replaced a composite.</summary>
        internal static string Cost()
        {
            double us = 1e6 / System.Diagnostics.Stopwatch.Frequency;
            int plain = _initialised - _replaced;
            return "prefix cost " + (_ticksAll * us / 1000.0).ToString("0.0") + " ms in all: " +
                   (plain > 0 ? ((_ticksAll - _ticksReplaced) * us / plain).ToString("0.0") : "-") + " us a call with nothing to replace, " +
                   (_replaced > 0 ? (_ticksReplaced * us / _replaced).ToString("0.0") : "-") + " us a call that replaced one";
        }

        /// <summary>Whether the prefix is in place: without it every count is 0 because nothing was watched, not because nothing leaked.</summary>
        internal static bool Installed => _harmony != null;

        internal sealed class Report
        {
            internal int Initialised, Replaced, Alive;
            internal long ReplacedBytes, AliveBytes;
            // the alive ones by the ledger's hold classes (2026-11-13 evening), when the caller passes its holders: [0] on a
            // material of an enabled renderer on an active object, [1] only on some other material (a hidden or inactive
            // renderer's, a stored original, a destroyed character's), [2] on no material and no camera target at all - the only
            // part a "nothing references it" release could take
            internal readonly long[] AliveBytesByHold = new long[3];
            internal readonly int[] AliveByHold = new int[3];
            internal readonly List<KeyValuePair<string, long>> AliveByCaller = new List<KeyValuePair<string, long>>();
        }

        /// <summary>How many replaced composites still exist now, and how many MB, by who replaced them. Main thread.</summary>
        internal static Report Measure(Dictionary<int, int> holders = null)
        {
            var r = new Report { Initialised = _initialised, Replaced = _replaced, ReplacedBytes = _replacedBytes };
            if (Orphaned.Count == 0)
                return r;
            var byCaller = new Dictionary<string, long>();
            var alive = new HashSet<int>();
            foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (rt == null)
                    continue;
                int id = rt.GetInstanceID();
                if (!Orphaned.TryGetValue(id, out KeyValuePair<long, string> info) || !alive.Add(id))
                    continue;
                long bytes = MemoryLedger.Bytes(rt);
                r.Alive++;
                r.AliveBytes += bytes;
                if (holders != null)
                {
                    int hold = holders.TryGetValue(id, out int h) ? Math.Min(h, 1) : 2;
                    r.AliveByHold[hold]++;
                    r.AliveBytesByHold[hold] += bytes;
                }
                byCaller.TryGetValue(info.Value, out long had);
                byCaller[info.Value] = had + bytes;
            }
            // what no longer exists is forgotten, so the table only ever holds the living
            var gone = new List<int>();
            foreach (int id in Orphaned.Keys)
                if (!alive.Contains(id))
                    gone.Add(id);
            foreach (int id in gone)
                Orphaned.Remove(id);
            r.AliveByCaller.AddRange(byCaller);
            r.AliveByCaller.Sort((a, b) => b.Value.CompareTo(a.Value));
            return r;
        }
    }
}
