// KKS RT Bridge, VRAM line (2026-11-14). Releases the clothes composites the game drops.
//
// The game's own code (Assembly-CSharp IL, read 2026-11-13): every clothes change calls
// ChaControl.ReleaseBaseCustomTextureClothes(main, parts, createTex) before InitBaseCustomTextureClothes. With createTex
// false it destroys only the composite's material and empties the slot; the composite render texture itself is left for a
// later Resources.UnloadUnusedAssets. The reload that follows runs that unload only when Character.enableCharaLoadGCClear
// is on, and the main game switches it off around exactly the re-dressing that happens most (NPC.SynchroCoordinate on a
// location change, NPCLoadAll, MapMove). Measured 2026-11-13: 17 characters kept, three rounds of four outfit changes left
// 849 such composites alive, 10.3 GB (about 12 MB each, two per character reload).
//
// This takes over that one moment, the game's own type at the game's own point (the "夺舍" rule): a prefix on that method
// records each composite it is about to drop when createTex is false, and releases it - Object.Destroy - only when, at
// least DelaySeconds of real time later, nothing live references it:
//   - no material on any renderer that exists (every state: disabled, inactive, outside a scene) has it in a texture property;
//   - it is not the current createTex or texMain of any CustomTextureCreate a character the game lists holds (ctCreateClothes,
//     ctCreateClothesSub, the face's and body's CustomTextureControl);
//   - not RenderTexture.active, not a camera's target, not a drawn RawImage's texture (UGUI's registry);
//   - not a texture Material Editor's container holds (TextureContainerManager._textureHolder), nor on the skybox, a
//     terrain's material template or a projector's material.
// The renderer part is walked in slices (RoundFrameMs a frame); a candidate is judged only by a walk that started after it was
// old enough, and the cheap checks are made again at the moment of destruction. One log line per round.
//
// Behind [Performance] Release composites the game drops, on by default since 2026-11-14 after its evidence (portraits of 17
// characters before and after outfit changes, the maker's coordinate switching, frame time and errors A/B; docs/vram section 10).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class DroppedComposites
    {
        private const float DelaySeconds = 10f;
        private const double RoundFrameMs = 1.0;
        // 2026-11-14: 16 a frame with the full cheap check after every batch cost 4-7 ms frames (one 41 ms) in the first
        // evidence run; now 4 a frame, and between batches only the active render texture and the cameras are checked again
        private const int DestroyPerFrame = 4;

        private static ConfigEntry<bool> _on, _ownerOn;
        // 2026-12-12 (fix E): composites whose owner - the character root every creator passes as the parent transform - is
        // destroyed while the composite lives on (idle user: some dead material still references it). By instance id, with no
        // strong reference to the texture, so tracking never keeps one alive
        private static FieldInfo _parent;
        private struct Owned
        {
            internal Transform Owner;
            internal float GoneAt; // when its owner was first seen gone (0: alive)
        }
        private static readonly Dictionary<int, Owned> OwnedTextures = new Dictionary<int, Owned>();
        private static float _nextOwnerScan;
        private static int _ownersGone;
        private static long _ownersGoneBytes;
        private static ManualLogSource _log;
        private static Harmony _harmony;
        private static FieldInfo _createTex, _texMain;
        private static PropertyInfo _clothes, _clothesSub;
        private static PropertyInfo _faceCtrl, _bodyCtrl;
        private static FieldInfo _meHolder, _meTokenTexture;
        private static bool _meLooked;

        private struct Dropped
        {
            internal RenderTexture Texture;
            internal float At;
        }

        private static readonly List<Dropped> Pending = new List<Dropped>();
        private static readonly HashSet<int> PendingIds = new HashSet<int>();
        private static int _released, _kept, _recorded;
        private static long _releasedBytes;

        private static void ForgetPending()
        {
            int had = Pending.Count;
            Pending.Clear();
            PendingIds.Clear();
            if (had > 0)
                _log?.LogInfo("Dropped composites: switched off, " + had + " waiting composites left to the game");
        }

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            // 2026-11-14: on by default after its evidence. A new key, not the old one with a new default:
            // every config written since f50ab4e holds "Release dropped clothes composites = false", and BepInEx keeps a file's
            // value over a changed default
            _on = config.Bind("Performance", "Release composites the game drops", true,
                "2026-11-14 (VRAM line): when the game drops a clothes composite on an outfit change and leaves it for a later unload " +
                "(which the main game skips while re-dressing NPCs), release it once nothing live references it - no renderer's " +
                "material, no character's current composite, no camera, UI or Material Editor container - at least " + DelaySeconds +
                " s later. On by default since 2026-11-14 (its evidence: docs/vram section 10).");
            // 2026-11-14 (review): off clears the queue - it holds strong references, so while it holds them the game's own
            // unload cannot take those composites, and with the switch off nothing would ever let them go
            _ownerOn = config.Bind("Performance", "Release composites of characters gone", true,
                "2026-12-12 (VRAM line): when a character is destroyed but composites made for her live on - UncensorSelector and other " +
                "plugins make their own through the game's CustomTextureCreate, and nothing releases them - release those nothing live " +
                "uses any more, " + DelaySeconds + " s after she went (the same checks as composites the game drops).");
            _on.SettingChanged += (s, e) =>
            {
                if (_on.Value)
                    Patch();
                else
                    ForgetPending();
            };
            if (_on.Value)
                Patch();
            var host = new GameObject("KKS RT Bridge: dropped composites");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<Runner>();
        }

        private static void Patch()
        {
            if (_harmony != null)
                return;
            _createTex = AccessTools.Field(typeof(CustomTextureCreate), "createTex");
            _parent = AccessTools.Field(typeof(CustomTextureCreate), "trfParent");
            _texMain = AccessTools.Field(typeof(CustomTextureCreate), "texMain");
            _clothes = AccessTools.Property(typeof(ChaInfo), "ctCreateClothes");
            _clothesSub = AccessTools.Property(typeof(ChaInfo), "ctCreateClothesSub");
            // 2026-11-14 (review): auto-properties, not fields - AccessTools.Field found nothing and these checks never ran
            _faceCtrl = AccessTools.Property(typeof(ChaInfo), "customTexCtrlFace");
            _bodyCtrl = AccessTools.Property(typeof(ChaInfo), "customTexCtrlBody");
            MethodInfo target = AccessTools.Method(typeof(ChaControl), "ReleaseBaseCustomTextureClothes", new[] { typeof(bool), typeof(int), typeof(bool) });
            if (_createTex == null || _clothes == null || _clothesSub == null || target == null)
            {
                _log.LogWarning("Dropped composites: the game's ReleaseBaseCustomTextureClothes / composite fields not found (another game version?): not released");
                return;
            }
            // 2026-11-14 (review): a failed patch is logged and leaves the fix off; it must never escape into the caller (the
            // plugin's Update, when switched on at run time) nor leave _harmony set as if it had worked
            try
            {
                _harmony = new Harmony("kks.rtbridge.vram.droppedcomposites");
                _harmony.Patch(target, prefix: new HarmonyMethod(typeof(DroppedComposites).GetMethod(nameof(BeforeRelease), BindingFlags.Static | BindingFlags.NonPublic)));
                if (_parent != null)
                    foreach (MethodInfo m in typeof(CustomTextureCreate).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                        if (m.Name == "Initialize")
                            _harmony.Patch(m, postfix: new HarmonyMethod(typeof(DroppedComposites).GetMethod(nameof(AfterInitialize), BindingFlags.Static | BindingFlags.NonPublic)));
            }
            catch (Exception e)
            {
                _log.LogWarning("Dropped composites: the patch failed (" + e.GetType().Name + ": " + e.Message + "): not released");
                try { _harmony?.UnpatchSelf(); } catch (Exception) { }
                _harmony = null;
                return;
            }
            _log.LogInfo("Dropped composites: watching the game's clothes composite release (released " + DelaySeconds + " s after, when nothing live uses them)");
        }

        // a composite just made: remembered with the character root it was made for (a creator that passes none is left alone)
        private static void AfterInitialize(object __instance)
        {
            if (_ownerOn == null || !_ownerOn.Value)
                return;
            try
            {
                if (_createTex.GetValue(__instance) is RenderTexture rt && rt != null && _parent.GetValue(__instance) is Transform owner && owner != null)
                    OwnedTextures[rt.GetInstanceID()] = new Owned { Owner = owner };
            }
            catch (Exception)
            {
                // never let this break a character's textures
            }
        }

        // every 10 s: the composites whose owner went DelaySeconds ago or more go to the same round as the dropped ones (its
        // liveness checks decide); those that no longer exist are forgotten
        private static void ScanOwners()
        {
            float now = Time.realtimeSinceStartup;
            if (now < _nextOwnerScan || OwnedTextures.Count == 0)
                return;
            _nextOwnerScan = now + 10f;
            if (_ownerOn == null || !_ownerOn.Value || _harmony == null)
                return;
            var gone = new List<int>();
            foreach (KeyValuePair<int, Owned> kv in OwnedTextures)
                if (kv.Value.Owner == null && (kv.Value.GoneAt <= 0f || now - kv.Value.GoneAt >= DelaySeconds))
                    gone.Add(kv.Key);
            if (gone.Count == 0)
                return;
            var byId = new Dictionary<int, RenderTexture>();
            foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                if (rt != null)
                    byId[rt.GetInstanceID()] = rt;
            var dead = new List<int>();
            foreach (int id in OwnedTextures.Keys)
                if (!byId.ContainsKey(id))
                    dead.Add(id);
            foreach (int id in dead)
                OwnedTextures.Remove(id);
            foreach (int id in gone)
            {
                if (!OwnedTextures.TryGetValue(id, out Owned o) || !byId.TryGetValue(id, out RenderTexture rt))
                    continue;
                if (o.GoneAt <= 0f)
                {
                    o.GoneAt = now;
                    OwnedTextures[id] = o;
                    continue;
                }
                OwnedTextures.Remove(id);
                if (!rt.IsCreated() || !PendingIds.Add(id))
                    continue;
                Pending.Add(new Dropped { Texture = rt, At = o.GoneAt });
                _recorded++;
                _ownersGone++;
                _ownersGoneBytes += MemoryLedger.Bytes(rt);
            }
        }

        // the game's (main, parts, createTex): with createTex false the composites of that slot are dropped, not destroyed
        private static void BeforeRelease(ChaControl __instance, bool main, int parts, bool createTex)
        {
            if (createTex || _on == null || !_on.Value)
                return;
            try
            {
                if (!((main ? _clothes : _clothesSub).GetValue(__instance, null) is CustomTextureCreate[,] slots))
                    return;
                if (parts < 0 || parts >= slots.GetLength(0))
                    return;
                for (int i = 0; i < slots.GetLength(1); i++)
                {
                    CustomTextureCreate c = slots[parts, i];
                    if (c == null || !(_createTex.GetValue(c) is RenderTexture rt) || rt == null || !PendingIds.Add(rt.GetInstanceID()))
                        continue;
                    Pending.Add(new Dropped { Texture = rt, At = Time.realtimeSinceStartup });
                    _recorded++;
                }
            }
            catch (Exception)
            {
                // never let this break an outfit change
            }
        }

        private sealed class Runner : MonoBehaviour
        {
            private bool _running;

            private void Update()
            {
                if (_on != null && _on.Value)
                    ScanOwners();
                if (_running || Pending.Count == 0 || _on == null || !_on.Value)
                    return;
                float now = Time.realtimeSinceStartup;
                foreach (Dropped d in Pending)
                    if (now - d.At >= DelaySeconds)
                    {
                        StartCoroutine(Round());
                        return;
                    }
            }

            private IEnumerator Round()
            {
                _running = true;
                var watch = System.Diagnostics.Stopwatch.StartNew();
                // 2026-11-14: each step's worst frame apart (the first rounds' 5-10 ms frames were not the renderer list, 0.3-0.6 ms)
                double worstMs = 0, findMs = 0, walkMs = 0, extrasMs = 0, meMs = 0, charsMs = 0, destroyMs = 0, uiMs = 0, charsListMs = 0;
                int rendererCount = 0;
                int roundReleased = 0, roundKept = 0;
                long roundBytes = 0;
                try
                {
                    float started = Time.realtimeSinceStartup;
                    // the candidates: old enough when this walk starts
                    var due = new List<Dropped>();
                    foreach (Dropped d in Pending)
                        if (started - d.At >= DelaySeconds)
                            due.Add(d);
                    // every renderer that exists, its materials' textures, in slices
                    var live = new HashSet<int>();
                    var ids = new List<int>();
                    var materials = new List<Material>();
                    var find = System.Diagnostics.Stopwatch.StartNew();
                    Renderer[] renderers = Resources.FindObjectsOfTypeAll<Renderer>();
                    findMs = find.Elapsed.TotalMilliseconds; // 2026-11-14: one native call, not sliceable - reported on its own
                    yield return null;
                    var slice = new System.Diagnostics.Stopwatch();
                    RestartSlice(slice);
                    rendererCount = renderers.Length;
                    for (int i = 0; i < renderers.Length; i++)
                    {
                        Renderer r = renderers[i];
                        if (r != null)
                        {
                            r.GetSharedMaterials(materials);
                            foreach (Material m in materials)
                                AddTextures(m, live, ids);
                        }
                        if (slice.Elapsed.TotalMilliseconds >= RoundFrameMs)
                        {
                            walkMs = Math.Max(walkMs, Measured(slice));
                            yield return null;
                            RestartSlice(slice);
                        }
                    }
                    walkMs = Math.Max(walkMs, Measured(slice));
                    yield return null;
                    // each further step in a frame of its own
                    RestartSlice(slice);
                    if (RenderSettings.skybox != null)
                        AddTextures(RenderSettings.skybox, live, ids);
                    foreach (Terrain t in Terrain.activeTerrains)
                        if (t != null)
                            AddTextures(t.materialTemplate, live, ids);
                    foreach (Projector p in UnityEngine.Object.FindObjectsOfType<Projector>())
                        if (p != null)
                            AddTextures(p.material, live, ids);
                    extrasMs = Measured(slice);
                    yield return null;
                    RestartSlice(slice);
                    AddMaterialEditorHeld(live);
                    meMs = Measured(slice);
                    yield return null;
                    // characters' composites and UI textures, just before destruction. 2026-11-14: in one frame this step cost
                    // 3.3-4.1 ms with 19 characters: the UI, the character list and the characters each in frames of their own
                    RestartSlice(slice);
                    // 2026-11-14: UGUI's registry still meant 2.5 ms for the native checks of every Graphic in one frame.
                    // 2026-11-14: taking every Graphic in one frame was still 1.4-2.4 ms: the canvases' sets are listed first
                    // (one per canvas), then walked one canvas at a time between frame checks. A set is never held across a
                    // frame boundary, so one UGUI changes meanwhile is simply read as it is then
                    List<IEnumerable> sets = GraphicSets(out bool scanned, live);
                    uiMs = Measured(slice);
                    if (!scanned)
                        foreach (IEnumerable set in sets)
                        {
                            try
                            {
                                foreach (object g in set)
                                    if (g is UnityEngine.UI.RawImage image && image != null && image.texture != null)
                                        live.Add(image.texture.GetInstanceID());
                            }
                            catch (Exception)
                            {
                                // changed under the walk: read again at the next round
                            }
                            if (slice.Elapsed.TotalMilliseconds >= RoundFrameMs)
                            {
                                uiMs = Math.Max(uiMs, Measured(slice));
                                yield return null;
                                RestartSlice(slice);
                            }
                        }
                    uiMs = Math.Max(uiMs, Measured(slice));
                    yield return null;
                    RestartSlice(slice);
                    List<ChaControl> characters = Characters();
                    charsListMs = Measured(slice);
                    yield return null;
                    RestartSlice(slice);
                    foreach (ChaControl cha in characters)
                    {
                        AddCharacter(cha, live);
                        if (slice.Elapsed.TotalMilliseconds >= RoundFrameMs)
                        {
                            charsMs = Math.Max(charsMs, Measured(slice));
                            yield return null;
                            RestartSlice(slice);
                        }
                    }
                    charsMs = Math.Max(charsMs, Measured(slice));
                    yield return null;
                    RestartSlice(slice);
                    // the active render texture and the cameras, checked at every frame of destruction: a small set of its own
                    // (2026-11-14: copying the whole live set into a new one each frame was a frame cost of its own)
                    var now = new HashSet<int>();
                    AddActiveAndCameras(now);
                    int done = 0;
                    foreach (Dropped d in due)
                    {
                        if (!_on.Value)
                            break; // 2026-11-14 (review): switched off during the round - nothing more is destroyed
                        RenderTexture rt = d.Texture;
                        int id = ReferenceEquals(rt, null) ? 0 : rt.GetInstanceID();
                        Pending.Remove(d);
                        PendingIds.Remove(id);
                        if (rt == null)
                            continue; // gone already: the game's unload took it
                        if (live.Contains(id) || now.Contains(id))
                        {
                            roundKept++;
                            continue; // still in use: not ours to release; it stays the game's
                        }
                        long bytes = MemoryLedger.Bytes(rt);
                        UnityEngine.Object.Destroy(rt);
                        roundReleased++;
                        roundBytes += bytes;
                        if (++done >= DestroyPerFrame || slice.Elapsed.TotalMilliseconds >= RoundFrameMs)
                        {
                            destroyMs = Math.Max(destroyMs, Measured(slice));
                            yield return null;
                            done = 0;
                            RestartSlice(slice);
                            now.Clear();
                            AddActiveAndCameras(now); // and again after every frame between
                        }
                    }
                    destroyMs = Math.Max(destroyMs, Measured(slice));
                    worstMs = Math.Max(Math.Max(Math.Max(walkMs, extrasMs), Math.Max(meMs, charsMs)), Math.Max(Math.Max(destroyMs, findMs), Math.Max(uiMs, charsListMs)));
                }
                finally
                {
                    _running = false;
                }
                _released += roundReleased;
                _kept += roundKept;
                _releasedBytes += roundBytes;
                if (roundReleased > 0 || roundKept > 0)
                    _log.LogInfo("Dropped composites: released " + roundReleased + " (" + (roundBytes / 1048576.0).ToString("0") + " MB), kept " + roundKept +
                                 " still in use; round " + watch.ElapsedMilliseconds + " ms over frames, worst frame " + worstMs.ToString("0.00") +
                                 " ms (renderer list " + findMs.ToString("0.00") + " ms for " + rendererCount + ", walk slice " + walkMs.ToString("0.00") +
                                 ", sky / terrains / projectors " + extrasMs.ToString("0.00") + ", Material Editor's container " + meMs.ToString("0.00") +
                                 ", UI " + uiMs.ToString("0.00") + ", character list " + charsListMs.ToString("0.00") + ", characters " + charsMs.ToString("0.00") + ", destruction " + destroyMs.ToString("0.00") + "); " +
                                 Pending.Count + " waiting; this session " + _released + " released (" + (_releasedBytes / 1048576.0).ToString("0") +
                                 " MB), " + _kept + " kept, " + _recorded + " recorded (" + _ownersGone + " of them of characters gone, " +
                                 (_ownersGoneBytes / 1048576.0).ToString("0") + " MB); slices over " + LongSliceMs +
                                 " ms this session " + _longSlices + ", " + _longWithGc + " of them with a garbage collection inside, the longest without one " +
                                 _longestWithoutGc.ToString("0.00") + " ms");
            }
        }

        // 2026-11-14 (to explain the 3.2-3.5 ms frames, or show they are not B's): every measured slice over LongSliceMs
        // is counted, apart by whether a garbage collection ran inside it - a collection stops the whole managed world, so its
        // time lands in whatever was being timed, not in B's own work
        private const double LongSliceMs = 2.0;
        private static int _gcAtSlice, _longSlices, _longWithGc;
        private static double _longestWithoutGc;

        private static void RestartSlice(System.Diagnostics.Stopwatch slice)
        {
            _gcAtSlice = GC.CollectionCount(0);
            slice.Reset();
            slice.Start();
        }

        private static double Measured(System.Diagnostics.Stopwatch slice)
        {
            double ms = slice.Elapsed.TotalMilliseconds;
            if (ms >= LongSliceMs)
            {
                _longSlices++;
                if (GC.CollectionCount(0) != _gcAtSlice)
                    _longWithGc++;
                else
                    _longestWithoutGc = Math.Max(_longestWithoutGc, ms);
            }
            return ms;
        }

        private static void AddTextures(Material m, HashSet<int> live, List<int> ids)
        {
            if (m == null)
                return;
            m.GetTexturePropertyNameIDs(ids);
            foreach (int p in ids)
            {
                Texture t = m.GetTexture(p);
                if (t != null)
                    live.Add(t.GetInstanceID());
            }
        }

        // the active render texture and the cameras' targets: checked again at every frame of destruction
        private static void AddActiveAndCameras(HashSet<int> live)
        {
            if (RenderTexture.active != null)
                live.Add(RenderTexture.active.GetInstanceID());
            foreach (Camera c in Camera.allCameras)
                if (c != null && c.targetTexture != null)
                    live.Add(c.targetTexture.GetInstanceID());
        }

        // characters' current composites and UI textures (a RawImage shows a render texture; other Graphics show sprites)
        // 2026-11-14: the object scans for these two cost 2.1-2.2 ms (FindObjectsOfType<RawImage>) and 1.4-1.7 ms
        // (FindObjectsOfTypeAll<ChaControl>) in one frame each with 19 characters. The game and UGUI keep registries of their
        // own - Manager.Character's list of characters, UGUI's GraphicRegistry of every drawn Graphic per canvas - read in
        // microseconds. The scans stay as the fallback when a registry is not found (another game or UGUI version), said once.
        private static PropertyInfo _gameCharacters, _graphicRegistry;
        private static FieldInfo _graphicsByCanvas;
        private static bool _registriesLooked;

        private static void LookForRegistries()
        {
            if (_registriesLooked)
                return;
            _registriesLooked = true;
            _gameCharacters = AccessTools.Property(typeof(Manager.Character), "ChaControls") ?? AccessTools.Property(typeof(Manager.Character), "chaControls");
            _graphicRegistry = AccessTools.Property(typeof(UnityEngine.UI.GraphicRegistry), "instance");
            _graphicsByCanvas = AccessTools.Field(typeof(UnityEngine.UI.GraphicRegistry), "m_Graphics");
            if (_gameCharacters == null)
                _log.LogInfo("Dropped composites: the game's character list not found: characters found by an object scan instead");
            if (_graphicRegistry == null || _graphicsByCanvas == null)
                _log.LogInfo("Dropped composites: UGUI's GraphicRegistry not found: UI textures found by an object scan instead");
        }

        private static List<ChaControl> Characters()
        {
            LookForRegistries();
            var list = new List<ChaControl>();
            try
            {
                if (_gameCharacters != null && _gameCharacters.GetValue(null, null) is IEnumerable registered)
                {
                    foreach (object o in registered)
                        if (o is ChaControl c && c != null)
                            list.Add(c);
                    return list;
                }
            }
            catch (Exception)
            {
                list.Clear();
            }
            list.AddRange(Resources.FindObjectsOfTypeAll<ChaControl>());
            return list;
        }

        // UGUI's registry of drawn Graphics, one set per canvas (a RawImage shows a render texture; other Graphics show
        // sprites). Without the registry (another UGUI version) the RawImages are found by an object scan, added at once, and
        // scanned is true
        private static List<IEnumerable> GraphicSets(out bool scanned, HashSet<int> live)
        {
            LookForRegistries();
            var sets = new List<IEnumerable>();
            scanned = false;
            try
            {
                if (_graphicRegistry != null && _graphicsByCanvas != null &&
                    _graphicsByCanvas.GetValue(_graphicRegistry.GetValue(null, null)) is IDictionary byCanvas)
                {
                    foreach (DictionaryEntry e in byCanvas)
                        if (e.Value is IEnumerable set)
                            sets.Add(set);
                    return sets;
                }
            }
            catch (Exception)
            {
                sets.Clear();
            }
            scanned = true;
            foreach (UnityEngine.UI.RawImage image in UnityEngine.Object.FindObjectsOfType<UnityEngine.UI.RawImage>())
                if (image != null && image.texture != null)
                    live.Add(image.texture.GetInstanceID());
            return sets;
        }

        // one character's current composites
        private static void AddCharacter(ChaControl cha, HashSet<int> live)
        {
            if (cha == null)
                return;
            try
            {
                AddComposites((_clothes.GetValue(cha, null)) as CustomTextureCreate[,], live);
                AddComposites((_clothesSub.GetValue(cha, null)) as CustomTextureCreate[,], live);
                AddComposite(_faceCtrl?.GetValue(cha, null) as CustomTextureCreate, live);
                AddComposite(_bodyCtrl?.GetValue(cha, null) as CustomTextureCreate, live);
            }
            catch (Exception)
            {
            }
        }

        private static void AddComposites(CustomTextureCreate[,] slots, HashSet<int> live)
        {
            if (slots == null)
                return;
            foreach (CustomTextureCreate c in slots)
                AddComposite(c, live);
        }

        private static void AddComposite(CustomTextureCreate c, HashSet<int> live)
        {
            if (c == null)
                return;
            if (_createTex.GetValue(c) is Texture t && t != null)
                live.Add(t.GetInstanceID());
            if (_texMain != null && _texMain.GetValue(c) is Texture main && main != null)
                live.Add(main.GetInstanceID());
        }

        // Material Editor's texture container (static TextureContainerManager._textureHolder: key -> token holding _texture)
        private static void AddMaterialEditorHeld(HashSet<int> live)
        {
            if (!_meLooked)
            {
                _meLooked = true;
                foreach (Assembly a in AppDomain.CurrentDomain.GetAssemblies())
                {
                    Type manager = a.GetType("KK_Plugins.TextureContainerManager", false);
                    if (manager == null)
                        continue;
                    _meHolder = AccessTools.Field(manager, "_textureHolder");
                    Type token = manager.GetNestedType("Token", BindingFlags.Public | BindingFlags.NonPublic);
                    _meTokenTexture = token != null ? AccessTools.Field(token, "_texture") : null;
                    break;
                }
            }
            if (_meHolder == null || _meTokenTexture == null)
                return;
            try
            {
                if (!(_meHolder.GetValue(null) is IDictionary holder))
                    return;
                foreach (DictionaryEntry e in holder)
                    if (e.Value != null && _meTokenTexture.GetValue(e.Value) is Texture t && t != null)
                        live.Add(t.GetInstanceID());
            }
            catch (Exception)
            {
            }
        }
    }
}
