// KKS RT Bridge, VRAM line (2026-11-13; docs/vram/测量计划_20261113.md B1 and B2). The probe's texture census writes the
// sixty largest groups and the sums by maker, of textures of 4 MB and more. That covers about 91 % of the texture mass, but
// render textures are the largest bucket by far (perf_*.csv render_textures_mb: 11 - 16 GB with seventeen characters, 8.7 GB
// in a one-character Studio scene) and the rest of them is a tail no record names. This writes the whole population instead:
//
//   B1  every RenderTexture Unity holds, whatever its size, grouped by maker (TextureOrigins) x size x format x flags, with
//       no top-N cut. Groups below the maker trace's floor (a million pixels) land under "(not traced)" with their total, so
//       the next round can tell whether that floor needs to come down.
//   B2  what still holds each one. The census's "user" column asks only whether some material or enabled camera names the
//       texture; a material on a destroyed character and a camera that has not rendered for minutes both read as a user. Here
//       a material counts only while some enabled renderer on an active object uses it, and a camera only while it has
//       actually rendered within the last few seconds (Camera.onPreRender, counted per camera).
//
// What the classes do NOT mean (the review of 2026-11-13, <notes>/reports/复查_20261113.md section 5). "idle-user" is
// not "its holder is dead" and "no-user-found" is not "leaked". It sees only renderers' materials and cameras' targets, so:
//   - a camera's MSAA buffer that is drawn every frame (Unity binds it internally, not as a target) reads as no-user-found;
//   - a material used through Graphics.Blit, a CommandBuffer, DrawMesh, a Projector, the skybox or UI (CanvasRenderer is
//     not a Renderer) reads as idle-user;
//   - a texture set through a MaterialPropertyBlock (the bridge's own SkinBodyMask does this), as a global shader texture,
//     on a RawImage, or held in the temporary render-texture pool reads as no-user-found;
//   - a texture a cache keeps for later reuse (Material Editor reuses card textures across outfits and reloads) reads as
//     idle-user or no-user-found while it waits.
// The classes rank where to look; they are never grounds for releasing anything. The camera rows are there for the same
// purpose: to look at by hand. The totals here and the probe's render_textures_mb come from the same enumeration and the
// same byte function, so their agreement shows nothing was dropped, not that two methods confirm each other.
//
// Three more things, added 2026-11-13 after the review:
//   - On by default in the development build, off in the release: live test sessions are what this is for, and
//     every web dump (Diagnostics/Dumps.cs) now carries a memory.json taken by Snapshot() at the moment of the dump, whether
//     the ledger is on or not.
//   - "Census collects garbage first" (off): the managed heap grew about 1.5 GB per hop on 11-13 and the first question is
//     whether that is live. GC.GetTotalMemory(true) answers it but is a full collection - hundreds of milliseconds with a
//     heap that size - so it is a switch for test runs, never on in someone's play. Manual web dumps do it once.
//   - "Unload unused assets now" (off): the experiment that splits "nothing references it, nobody unloaded it" from "still
//     referenced somewhere". On the switch going on: the figures, Resources.UnloadUnusedAssets, a full collection, the
//     figures again, into the log and the CSV. What comes back was unreferenced; what stays is held by something. A test
//     switch: the unload is a stall of its own.
//
// Cost: nothing while off (no callback registered, no walk). While on, one dictionary write per camera per frame, and the
// walk runs inside the census frame (about 20 - 40 ms with nineteen characters), which the probe leaves out of the frame
// times.

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class RenderTextureLedger
    {
        /// <summary>A camera counts as drawing while it rendered within this many frames (about two seconds at 60 fps).</summary>
        private const int IdleFrames = 120;

        // what still holds a texture, strongest first (a texture takes the strongest it has)
        private const int Used = 0, IdleUser = 1, NoUser = 2, NotCreated = 3;
        private static readonly string[] ClassNames = { "used", "idle-user", "no-user-found", "not-created" };

        /// <summary>No user found at this many censuses running: a texture between two uses does not last that long, a leak does.</summary>
        private const int SettledCensuses = 3;

        private static Dictionary<int, int> OrphanSince = new Dictionary<int, int>();
        private static int _census;

        private static ConfigEntry<bool> _on, _collect, _unload, _holders, _textureHolders, _cameras;
        private static ManualLogSource _log;
        private static StreamWriter _file;
        private static bool _failed;
        private static readonly Dictionary<int, int> LastRender = new Dictionary<int, int>();
        private static bool _watching;
        private static string _context = "";

        internal static bool Active => _on != null && _on.Value;

        internal static void Install(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            _on = config.Bind("Performance", "Render texture ledger", !RtBridgePlugin.IsReleaseBuild,
                "2026-11-13 (VRAM line): with the texture census, write every render texture Unity holds - whatever its size, with no " +
                "top-N cut - into BepInEx\\KKS_RTBridge_perf\\rtledger_<start>.csv, grouped by maker, size and format, and split by what " +
                "still draws from it (a material on an enabled renderer, a camera that rendered recently, or nothing found), with what " +
                "the bridge's own material dictionaries hold and the process's memory beside it. On in the development build.");
            _collect = config.Bind("Performance", "Census collects garbage first", false,
                "2026-11-13 (VRAM line): before each census, a full garbage collection, so the managed heap's live size is recorded. A " +
                "stall of hundreds of milliseconds with a large heap: for test runs.");
            _unload = config.Bind("Performance", "Unload unused assets now", false,
                "2026-11-13 (VRAM line): turning this on runs one test - the memory figures, Unity's unload of unused assets, a full " +
                "collection, the figures again - into the log and the ledger. What comes back was referenced by nothing; what stays is " +
                "still held. A stall of its own: for test runs.");
            _holders = config.Bind("Performance", "Find holders of destroyed characters", false,
                "2026-11-13 (VRAM line): turning this on runs one scan (Perf/CharacterHolders.cs) - every static field and every live " +
                "component's field that can hold a character - and lists which ones still hold characters that are gone, into the log " +
                "and the ledger. A stall of its own: for test runs.");
            _cameras = config.Bind("Performance", "List cameras and their targets now", false,
                "2026-12-11 (VRAM line): turning this on lists, once, every camera (any state) with its HDR / MSAA settings and size, " +
                "the render texture each one actually rendered into during one frame (Camera.activeTexture, internal targets " +
                "included), and every render texture with MSAA - into the log. For test runs.");
            _textureHolders = config.Bind("Performance", "Find holders of idle render textures", false,
                "2026-11-13 (VRAM line): turning this on runs one scan (Perf/TextureHolders.cs) of who still reaches the render textures " +
                "that only materials off any drawing renderer reference - renderers of every state, then static fields and live components' " +
                "fields - into the log and the ledger. Seconds of stall: for test runs.");
            // 2026-11-13: composites the game's Initialize replaces without releasing (CompositeOrphans). Installed whenever the
            // ledger is on - at start or switched on later: a config file written while the ledger's default was off keeps it
            // off at start (BepInEx keeps the file's value), and a test switching it on must still get the measurement
            _on.SettingChanged += (s, e) =>
            {
                Watch(_on.Value);
                if (_on.Value)
                    CompositeOrphans.Install(log);
            };
            Watch(_on.Value);
            if (_on.Value)
                CompositeOrphans.Install(log);
            var host = new GameObject("KKS RT Bridge: memory tests");
            UnityEngine.Object.DontDestroyOnLoad(host);
            host.hideFlags = HideFlags.HideAndDontSave;
            host.AddComponent<UnloadTest>();
        }

        private static void Watch(bool on)
        {
            if (on == _watching)
                return;
            _watching = on;
            if (on)
                Camera.onPreRender += Rendered;
            else
            {
                Camera.onPreRender -= Rendered;
                LastRender.Clear();
                OrphanSince.Clear();
                _census = 0;
            }
        }

        private static void Rendered(Camera camera)
        {
            if (camera != null)
                LastRender[camera.GetInstanceID()] = Time.frameCount;
        }

        // ---- the walk

        private sealed class Group
        {
            internal string Maker, Size, Kind, Hold;
            internal long Bytes;
            internal int Count;
        }

        private sealed class CameraRow
        {
            internal string Maker, Size, Kind, Path;
            internal double Mb;
            internal bool Drawing, Enabled, Active;
            internal int Mask, Since; // Since < 0: never seen drawing (or not tracked)
        }

        // one moment's picture of the whole population
        private sealed class Moment
        {
            internal readonly Dictionary<string, Group> Groups = new Dictionary<string, Group>();
            internal readonly long[] Totals = new long[ClassNames.Length];
            internal readonly int[] Counts = new int[ClassNames.Length];
            internal List<CameraRow> Cameras;
            internal Dictionary<int, int> Holders;
            internal long Total, SettledBytes;
            internal int SettledCount;
        }

        private static void Add(Dictionary<string, Group> table, string maker, string size, string kind, string hold, long bytes)
        {
            string key = maker + "|" + size + "|" + kind + "|" + hold;
            if (!table.TryGetValue(key, out Group g))
                table[key] = g = new Group { Maker = maker, Size = size, Kind = kind, Hold = hold };
            g.Bytes += bytes;
            g.Count++;
        }

        /// <summary>Every render texture, classed. track: keep the running count of censuses a texture has gone with nothing
        /// found (only the census does; a dump's snapshot must not move it).</summary>
        private static Moment Walk(bool track)
        {
            var m = new Moment();
            Dictionary<int, int> holders = Holders(out m.Cameras);
            m.Holders = holders;
            var orphanNow = track ? new Dictionary<int, int>() : null;
            if (track)
                _census++;
            foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
            {
                if (rt == null)
                    continue;
                int id = rt.GetInstanceID();
                int hold = !rt.IsCreated() ? NotCreated : holders.TryGetValue(id, out int h) ? h : NoUser;
                long bytes = hold == NotCreated ? 0 : MemoryLedger.Bytes(rt);
                string maker = MemoryLedger.IsShared(rt) ? "KKS_RTBridge (external)"
                             : TextureOrigins.Of(rt) ?? ((long)rt.width * rt.height >= (1L << 20) ? "(earlier / native / asset)" : "(not traced)");
                string kind = rt.format + (rt.antiAliasing > 1 ? " MSAA" + rt.antiAliasing : "") + (rt.depth > 0 ? " D" + rt.depth : "") +
                              (rt.useMipMap ? " mips" : "") + (rt.dimension != UnityEngine.Rendering.TextureDimension.Tex2D ? " " + rt.dimension : "");
                string label = ClassNames[hold];
                if (hold == NoUser && track)
                {
                    int since = OrphanSince.TryGetValue(id, out int first) ? first : _census;
                    orphanNow[id] = since;
                    if (_census - since + 1 >= SettledCensuses)
                    {
                        label = "no-user-settled";
                        m.SettledBytes += bytes;
                        m.SettledCount++;
                    }
                }
                Add(m.Groups, maker, rt.width + "x" + rt.height, kind, label, bytes);
                m.Total += bytes;
                m.Totals[hold] += bytes;
                m.Counts[hold]++;
            }
            if (track)
                OrphanSince = orphanNow;
            return m;
        }

        // texture instance id -> the strongest hold found. Materials first (an enabled renderer on an active object makes one
        // live), then cameras (one that rendered within IdleFrames makes its target live). Without the per-camera tracking
        // (the ledger off) a camera's target counts as used: there is nothing to say otherwise.
        private static Dictionary<int, int> Holders(out List<CameraRow> cameras)
        {
            var holders = new Dictionary<int, int>();
            cameras = new List<CameraRow>();
            var live = new HashSet<int>();
            var propertyIds = new List<int>();
            foreach (Renderer renderer in Resources.FindObjectsOfTypeAll<Renderer>())
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                    continue;
                foreach (Material material in renderer.sharedMaterials)
                    if (material != null)
                        live.Add(material.GetInstanceID());
            }
            foreach (Material material in Resources.FindObjectsOfTypeAll<Material>())
            {
                if (material == null)
                    continue;
                int hold = live.Contains(material.GetInstanceID()) ? Used : IdleUser;
                material.GetTexturePropertyNameIDs(propertyIds);
                foreach (int id in propertyIds)
                {
                    Texture texture = material.GetTexture(id);
                    if (texture == null)
                        continue;
                    int key = texture.GetInstanceID();
                    if (!holders.TryGetValue(key, out int had) || hold < had)
                        holders[key] = hold;
                }
            }
            int frame = Time.frameCount;
            foreach (Camera camera in Resources.FindObjectsOfTypeAll<Camera>())
            {
                if (camera == null || camera.targetTexture == null)
                    continue;
                RenderTexture target = camera.targetTexture;
                int since = -1;
                if (_watching && LastRender.TryGetValue(camera.GetInstanceID(), out int last) && last > 0)
                    since = frame - last;
                bool drawing = !_watching || (since >= 0 && since <= IdleFrames);
                int hold = drawing ? Used : IdleUser;
                int key = target.GetInstanceID();
                if (!holders.TryGetValue(key, out int had) || hold < had)
                    holders[key] = hold;
                cameras.Add(new CameraRow
                {
                    Maker = TextureOrigins.Of(target) ?? "(earlier / native / asset)", Size = target.width + "x" + target.height,
                    Kind = target.format + (target.depth > 0 ? " D" + target.depth : ""), Mb = MemoryLedger.Bytes(target) / 1048576.0,
                    Drawing = drawing, Enabled = camera.enabled, Active = camera.gameObject.activeInHierarchy, Mask = camera.cullingMask,
                    Since = since, Path = PathOf(camera.transform),
                });
            }
            return holders;
        }

        private static string PathOf(Transform t)
        {
            var path = new StringBuilder(t.name);
            for (Transform p = t.parent; p != null && path.Length < 200; p = p.parent)
                path.Insert(0, p.name + "/");
            return path.ToString();
        }

        // ---- the process's memory, read here so a dump needs nothing else (the same calls as ProbeV3.SampleMemory)

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryStatusEx
        {
            public uint Length, MemoryLoad;
            public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCounters
        {
            public uint Cb, PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage, QuotaPeakNonPagedPoolUsage,
                           QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
        private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCounters counters, uint size);

        /// <summary>Load %, available MB, private MB, working set MB; null if Windows would not say.</summary>
        /// <summary>The process's and the machine's memory now (load %, available MB, private MB, working set MB).</summary>
        internal static float[] ProcessMemoryNow() => ProcessMemory();

        private static float[] ProcessMemory()
        {
            try
            {
                var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf(typeof(MemoryStatusEx)) };
                var counters = new ProcessMemoryCounters { Cb = (uint)Marshal.SizeOf(typeof(ProcessMemoryCounters)) };
                if (!GlobalMemoryStatusEx(ref status) || !GetProcessMemoryInfo(GetCurrentProcess(), ref counters, counters.Cb))
                    return null;
                return new[]
                {
                    (float)status.MemoryLoad, (float)(status.AvailPhys / 1048576.0), (float)(counters.PrivateUsage.ToUInt64() / 1048576.0),
                    (float)(counters.WorkingSetSize.ToUInt64() / 1048576.0)
                };
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>This process on the card: used, budget, non-local used, non-local budget (MB); null without the bridge.</summary>
        private static double[] CardMemory()
        {
            try
            {
                var mb = new double[4];
                return Native.RTB_GetMemoryStats(mb, new int[3]) == 0 ? mb : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---- the census (a CSV row set every census while the ledger is on)

        /// <summary>Called from the census, on the main thread. Writes this moment's ledger; returns what nothing draws from, in MB.
        /// <paramref name="memoryMb"/> is DXGI's figures through the bridge's adapter object (RTB_GetMemoryStats: video memory in
        /// use, its budget, system memory in use, its budget) - not the whole process's, see the PerformanceProbe.cs header - or
        /// null when the bridge cannot give them. <paramref name="systemMb"/> is
        /// the machine's memory and this process's (ProbeV3.SystemMemory: load %, available MB, private MB, working set MB), or
        /// null. Both belong here: on 11-13 the per-load leak cost far more commit and working set than card memory.</summary>
        internal static double Census(string folder, string stamp, string context, double[] memoryMb, float[] systemMb)
        {
            _context = context ?? "";
            _folder = folder;
            _stamp = stamp;
            if (!Active || _failed)
                return 0;
            var started = System.Diagnostics.Stopwatch.StartNew();
            double orphanMb = 0;
            try
            {
                Moment m = Walk(true);
                orphanMb = m.Totals[NoUser] / 1048576.0;
                if (!Open(folder, stamp))
                    return orphanMb;
                string head = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "," + Csv(context) + ",";
                foreach (Group g in m.Groups.Values)
                    _file.WriteLine(head + "rt," + Csv(g.Maker) + "," + g.Size + "," + Csv(g.Kind) + "," + Mb(g.Bytes, "0.00") + "," + g.Count + "," + g.Hold + ",");
                foreach (CameraRow c in m.Cameras)
                    _file.WriteLine(head + "camera," + Csv(c.Maker) + "," + c.Size + "," + Csv(c.Kind) + "," + c.Mb.ToString("0.00", CultureInfo.InvariantCulture) +
                                    ",1," + (c.Drawing ? "used" : "idle-user") + "," + Csv(CameraDetail(c)));
                if (memoryMb != null && memoryMb.Length >= 4)
                    _file.WriteLine(head + "vram,\"process (QueryVideoMemoryInfo)\",,\"\"," + memoryMb[0].ToString("0", CultureInfo.InvariantCulture) + ",1,used," +
                                    Csv("budget " + F0(memoryMb[1]) + " MB, margin " + F0(memoryMb[1] - memoryMb[0]) + " MB, system " + F0(memoryMb[2]) +
                                        " of " + F0(memoryMb[3]) + " MB"));
                // what the bridge's own Material-keyed dictionaries keep alive, and every off-renderer material for scale. In its
                // own try: a reflection miss must not cost the rest of the ledger.
                List<MaterialHolds.Result> holds = null;
                try
                {
                    holds = MaterialHolds.Measure();
                    foreach (MaterialHolds.Result h in holds)
                        _file.WriteLine(head + "holds," + Csv(h.Name) + ",,\"\"," + Mb(h.OffRendererBytes, "0.00") + "," + h.OffRenderer +
                                        ",off-renderer," + Csv(h.Found ? h.Entries + " entries, " + h.Destroyed + " destroyed" : "not found"));
                }
                catch (Exception e)
                {
                    _log.LogWarning("RT ledger: material dictionaries not measured (" + e.GetType().Name + ": " + e.Message + ")");
                }
                // the managed heap: as it stands, and - only when asked, it is a full collection - what of it is live
                double managedBefore = GC.GetTotalMemory(false) / 1048576.0;
                double managedLive = _collect.Value ? GC.GetTotalMemory(true) / 1048576.0 : -1.0;
                _file.WriteLine(head + "managed,\"GC.GetTotalMemory\",,\"\"," + (managedLive >= 0 ? F0(managedLive) : F0(managedBefore)) + ",1," +
                                (managedLive >= 0 ? "live-after-collect" : "not-collected") + "," + Csv("before any collection " + F0(managedBefore) + " MB"));
                if (systemMb != null && systemMb.Length >= 4)
                    _file.WriteLine(head + "ram,\"this process (GetProcessMemoryInfo)\",,\"\"," + F0(systemMb[3]) + ",1,working-set," +
                                    Csv("private " + F0(systemMb[2]) + " MB, machine load " + F0(systemMb[0]) + " %, available " + F0(systemMb[1]) + " MB"));
                // composites a later Initialize replaced without releasing (CompositeOrphans): how many still exist
                CompositeOrphans.Report orphans = null;
                try
                {
                    orphans = CompositeOrphans.Measure(m.Holders);
                    _file.WriteLine(head + "orphans,\"composites replaced by Initialize, still alive\",,\"\"," + Mb(orphans.AliveBytes, "0.00") + "," +
                                    orphans.Alive + (CompositeOrphans.Installed ? ",alive," : ",not-watched,") +
                                    Csv(orphans.Replaced + " replaced since the start (" + Mb(orphans.ReplacedBytes, "0") + " MB) of " +
                                        orphans.Initialised + " Initialize calls"));
                    foreach (KeyValuePair<string, long> c in orphans.AliveByCaller)
                        _file.WriteLine(head + "orphans," + Csv(c.Key) + ",,\"\"," + Mb(c.Value, "0.00") + ",,alive-by-caller,");
                    for (int i = 0; i < 3; i++)
                        _file.WriteLine(head + "orphans,\"alive, held by\",,\"\"," + Mb(orphans.AliveBytesByHold[i], "0.00") + "," + orphans.AliveByHold[i] +
                                        ",alive-" + ClassNames[i] + ",");
                }
                catch (Exception e)
                {
                    _log.LogWarning("RT ledger: composite orphans not measured (" + e.GetType().Name + ": " + e.Message + ")");
                }
                for (int i = 0; i < ClassNames.Length; i++)
                    _file.WriteLine(head + "total,\"\",,\"\"," + Mb(m.Totals[i], "0.00") + "," + m.Counts[i] + "," + ClassNames[i] + ",");
                _file.WriteLine(head + "total,\"\",,\"\"," + Mb(m.SettledBytes, "0.00") + "," + m.SettledCount + ",no-user-settled,\"of the no-user-found above, " +
                                SettledCensuses + " censuses or more\"");
                _file.Flush();
                started.Stop();
                _log.LogInfo("RT ledger (" + started.ElapsedMilliseconds + " ms): " + Mb(m.Total, "0") + " MB of render textures in " + m.Groups.Count +
                             " groups; used " + Mb(m.Totals[Used], "0") + " MB, idle user " + Mb(m.Totals[IdleUser], "0") + " MB (" + m.Counts[IdleUser] +
                             "), no user found " + orphanMb.ToString("0") + " MB (" + m.Counts[NoUser] + ", of it settled " + Mb(m.SettledBytes, "0") +
                             " MB in " + m.SettledCount + "), not created " + m.Counts[NotCreated] + "; managed heap " + F0(managedBefore) + " MB" +
                             (managedLive >= 0 ? " (" + F0(managedLive) + " live)" : "") +
                             (memoryMb != null && memoryMb.Length >= 4 ? "; card " + F0(memoryMb[0]) + " of " + F0(memoryMb[1]) + " MB" : "") +
                             (systemMb != null && systemMb.Length >= 4 ? "; private " + F0(systemMb[2]) + " MB, working set " + F0(systemMb[3]) + " MB, load " +
                                                                         F0(systemMb[0]) + " %" : ""));
                if (holds != null)
                    _log.LogInfo(MaterialHolds.Describe(holds));
                if (orphans != null && orphans.Replaced > 0)
                    _log.LogInfo("Composite orphans: " + orphans.Alive + " composites a later Initialize replaced are still alive, " +
                                 Mb(orphans.AliveBytes, "0") + " MB (" + orphans.Replaced + " replaced since the start, " + Mb(orphans.ReplacedBytes, "0") +
                                 " MB, of " + orphans.Initialised + " Initialize calls; " + CompositeOrphans.Cost() + "); on a live renderer " +
                                 Mb(orphans.AliveBytesByHold[0], "0") + " MB (" + orphans.AliveByHold[0] + "), only on other materials " +
                                 Mb(orphans.AliveBytesByHold[1], "0") + " MB (" + orphans.AliveByHold[1] + "), on nothing " +
                                 Mb(orphans.AliveBytesByHold[2], "0") + " MB (" + orphans.AliveByHold[2] + "); by who replaced them: " +
                                 string.Join("; ", orphans.AliveByCaller.ConvertAll(c => c.Key + " " + Mb(c.Value, "0") + " MB").GetRange(0, Math.Min(6, orphans.AliveByCaller.Count)).ToArray()));
            }
            catch (Exception e)
            {
                _failed = true;
                _log.LogWarning("RT ledger: stopped (" + e.GetType().Name + ": " + e.Message + ")");
            }
            return orphanMb;
        }

        private static string CameraDetail(CameraRow c) =>
            c.Path + " | enabled " + (c.Enabled ? "1" : "0") + " active " + (c.Active ? "1" : "0") + " mask " + c.Mask + " frames since drawn " +
            (!_watching ? "not tracked" : c.Since < 0 ? "never" : c.Since.ToString(CultureInfo.InvariantCulture));

        // ---- a snapshot for the web dumps (Diagnostics/Dumps.cs): taken whether the ledger is on or not

        /// <summary>The whole picture at this moment, as data for a dump's memory.json. collect: a full garbage collection first
        /// (manual dumps only - it is a stall). Main thread.</summary>
        internal static Dictionary<string, object> Snapshot(bool collect)
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var d = new Dictionary<string, object>
            {
                { "time", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                { "scene", _context },
                { "note", "render texture sizes are counted from format x size x mips x samples, not read from the driver; the hold " +
                          "classes rank where to look and are never grounds for releasing anything (RenderTextureLedger.cs header)" },
                { "cameraTracking", _watching },
            };
            double managedBefore = GC.GetTotalMemory(false) / 1048576.0;
            d["managedMb"] = Math.Round(managedBefore, 1);
            if (collect)
                d["managedLiveAfterCollectMb"] = Math.Round(GC.GetTotalMemory(true) / 1048576.0, 1);
            double[] card = CardMemory();
            if (card != null)
                d["card"] = new Dictionary<string, object>
                {
                    { "usedMb", Math.Round(card[0], 1) }, { "budgetMb", Math.Round(card[1], 1) }, { "marginMb", Math.Round(card[1] - card[0], 1) },
                    { "nonLocalUsedMb", Math.Round(card[2], 1) }, { "nonLocalBudgetMb", Math.Round(card[3], 1) },
                };
            float[] process = ProcessMemory();
            if (process != null)
                d["process"] = new Dictionary<string, object>
                {
                    { "privateMb", Math.Round(process[2], 1) }, { "workingSetMb", Math.Round(process[3], 1) },
                    { "machineLoadPct", process[0] }, { "machineAvailableMb", Math.Round(process[1], 1) },
                };
            Moment m = Walk(false);
            var totals = new Dictionary<string, object> { { "allMb", Math.Round(m.Total / 1048576.0, 1) } };
            for (int i = 0; i < ClassNames.Length; i++)
                totals[ClassNames[i]] = new Dictionary<string, object> { { "mb", Math.Round(m.Totals[i] / 1048576.0, 1) }, { "count", m.Counts[i] } };
            d["renderTextures"] = totals;
            var groups = new List<Group>(m.Groups.Values);
            groups.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
            var rows = new List<object>();
            foreach (Group g in groups)
                rows.Add(new Dictionary<string, object>
                {
                    { "maker", g.Maker }, { "size", g.Size }, { "kind", g.Kind }, { "hold", g.Hold },
                    { "mb", Math.Round(g.Bytes / 1048576.0, 2) }, { "count", g.Count },
                });
            d["renderTextureGroups"] = rows;
            var cameras = new List<object>();
            foreach (CameraRow c in m.Cameras)
                cameras.Add(new Dictionary<string, object>
                {
                    { "path", c.Path }, { "target", c.Size + " " + c.Kind }, { "mb", Math.Round(c.Mb, 2) }, { "maker", c.Maker },
                    { "enabled", c.Enabled }, { "active", c.Active }, { "cullingMask", c.Mask },
                    { "framesSinceDrawn", _watching ? (object)c.Since : "not tracked" },
                });
            d["cameraTargets"] = cameras;
            try
            {
                var holds = new List<object>();
                foreach (MaterialHolds.Result h in MaterialHolds.Measure())
                    holds.Add(new Dictionary<string, object>
                    {
                        { "name", h.Name }, { "found", h.Found }, { "entries", h.Entries }, { "destroyed", h.Destroyed },
                        { "onNoRenderer", h.OffRenderer }, { "renderTexturesReachedMb", Math.Round(h.OffRendererBytes / 1048576.0, 1) },
                    });
                d["materialDictionaries"] = holds;
            }
            catch (Exception e)
            {
                d["materialDictionaries"] = "not measured: " + e.Message;
            }
            try
            {
                CompositeOrphans.Report o = CompositeOrphans.Measure(m.Holders);
                var callers = new List<object>();
                foreach (KeyValuePair<string, long> c in o.AliveByCaller)
                    callers.Add(new Dictionary<string, object> { { "replacedBy", c.Key }, { "aliveMb", Math.Round(c.Value / 1048576.0, 1) } });
                d["compositeOrphans"] = new Dictionary<string, object>
                {
                    { "watched", CompositeOrphans.Installed }, // false: the counts below mean nothing was measured
                    { "initializeCalls", o.Initialised }, { "replaced", o.Replaced }, { "replacedMb", Math.Round(o.ReplacedBytes / 1048576.0, 1) },
                    { "stillAlive", o.Alive }, { "stillAliveMb", Math.Round(o.AliveBytes / 1048576.0, 1) }, { "aliveByWhoReplaced", callers },
                    { "aliveOnLiveRendererMb", Math.Round(o.AliveBytesByHold[0] / 1048576.0, 1) },
                    { "aliveOnlyOnOtherMaterialsMb", Math.Round(o.AliveBytesByHold[1] / 1048576.0, 1) },
                    { "aliveOnNothingMb", Math.Round(o.AliveBytesByHold[2] / 1048576.0, 1) },
                };
            }
            catch (Exception e)
            {
                d["compositeOrphans"] = "not measured: " + e.Message;
            }
            d["snapshotMs"] = started.ElapsedMilliseconds;
            return d;
        }

        // ---- the unload test: what comes back when Unity unloads what nothing references

        private sealed class UnloadTest : MonoBehaviour
        {
            private bool _was, _running, _holdersWas, _textureHoldersWas, _camerasWas, _camerasListening;
            private readonly Dictionary<int, string> _cameraTargets = new Dictionary<int, string>();
            private int _cameraFrames;

            private void Update()
            {
                bool now = _unload != null && _unload.Value;
                if (now && !_was && !_running)
                    StartCoroutine(Run());
                _was = now;
                bool holders = _holders != null && _holders.Value;
                if (holders && !_holdersWas)
                    FindHolders();
                _holdersWas = holders;
                bool textureHolders = _textureHolders != null && _textureHolders.Value;
                if (textureHolders && !_textureHoldersWas)
                    FindTextureHolders();
                _textureHoldersWas = textureHolders;
                bool cameras = _cameras != null && _cameras.Value;
                if (cameras && !_camerasWas && !_camerasListening)
                {
                    // 2026-12-11: what each camera renders into is only known while it renders: listen for a few frames
                    _cameraTargets.Clear();
                    _cameraFrames = 0;
                    _camerasListening = true;
                    Camera.onPostRender += NoteCameraTarget;
                }
                _camerasWas = cameras;
                if (_camerasListening && ++_cameraFrames >= 5)
                {
                    Camera.onPostRender -= NoteCameraTarget;
                    _camerasListening = false;
                    ListCameras(_cameraTargets);
                }
            }

            private void NoteCameraTarget(Camera camera)
            {
                try
                {
                    RenderTexture t = camera.activeTexture;
                    _cameraTargets[camera.GetInstanceID()] = t == null ? "the screen" :
                        t.width + "x" + t.height + " " + t.format + (t.antiAliasing > 1 ? " MSAA" + t.antiAliasing : "") + (t.depth > 0 ? " D" + t.depth : "") +
                        " id " + t.GetInstanceID() + " '" + t.name + "'";
                }
                catch (Exception)
                {
                }
            }

            private static void ListCameras(Dictionary<int, string> targets)
            {
                try
                {
                    _log.LogInfo("Cameras (" + _context + "): QualitySettings.antiAliasing " + QualitySettings.antiAliasing + ", screen " + Screen.width + "x" + Screen.height);
                    foreach (Camera c in Resources.FindObjectsOfTypeAll<Camera>())
                    {
                        if (c == null || !c.gameObject.scene.IsValid())
                            continue;
                        targets.TryGetValue(c.GetInstanceID(), out string into);
                        _log.LogInfo("Cameras:   '" + PathOf(c.transform) + "' " + (c.enabled ? "enabled" : "disabled") + (c.gameObject.activeInHierarchy ? "" : " inactive") +
                                     ", HDR " + c.allowHDR + ", MSAA " + c.allowMSAA + ", depth " + c.depth + ", mask 0x" + c.cullingMask.ToString("X") +
                                     ", " + c.pixelWidth + "x" + c.pixelHeight + (c.targetTexture != null ? ", targetTexture " + c.targetTexture.width + "x" + c.targetTexture.height : "") +
                                     ", rendered into: " + (into ?? "not this frame"));
                    }
                    foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                        if (rt != null && rt.antiAliasing > 1 && rt.IsCreated())
                            _log.LogInfo("Cameras:   MSAA render texture id " + rt.GetInstanceID() + " '" + rt.name + "' " + rt.width + "x" + rt.height + " " + rt.format +
                                         " MSAA" + rt.antiAliasing + (rt.depth > 0 ? " D" + rt.depth : "") + ", " + (MemoryLedger.Bytes(rt) / 1048576.0).ToString("0") +
                                         " MB, made by " + (TextureOrigins.Of(rt) ?? "(not traced)"));
                }
                catch (Exception e)
                {
                    _log.LogWarning("Cameras: listing failed (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }

            private static void FindTextureHolders()
            {
                try
                {
                    Dictionary<int, int> holders = Holders(out List<CameraRow> _);
                    TextureHolders.Result r = TextureHolders.Scan(holders, IdleUser);
                    _log.LogInfo("Texture holders (" + r.Ms + " ms, " + r.ObjectsWalked + " managed objects walked" + (r.WalkTimedOut ? " (STOPPED at the time cap: what it did not reach is not \"not found\")" : "") + ", in " + _context + "): " + r.Targets +
                                 " idle-user render textures, " + Mb(r.TargetBytes, "0") + " MB; held by renderers of any state " + Mb(r.ByRenderersBytes, "0") +
                                 " MB (" + r.ByRenderers + "), found from fields " + Mb(r.ByFieldsBytes, "0") + " MB (" + r.ByFields + "), not found " +
                                 Mb(r.UnfoundBytes, "0") + " MB (" + r.Unfound + ")");
                    for (int i = 0; i < Math.Min(25, r.Renderers.Count); i++)
                        _log.LogInfo("Texture holders:   renderer " + Mb(r.Renderers[i].Bytes, "0") + " MB (" + r.Renderers[i].Textures + ")  " + r.Renderers[i].Where);
                    for (int i = 0; i < Math.Min(40, r.Fields.Count); i++)
                        _log.LogInfo("Texture holders:   field " + Mb(r.Fields[i].Bytes, "0") + " MB (" + r.Fields[i].Textures + ")  " + r.Fields[i].Where);
                    if (Open(_folder, _stamp))
                    {
                        string head = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "," + Csv(_context) + ",";
                        foreach (TextureHolders.Group g in r.Renderers)
                            _file.WriteLine(head + "texholders," + Csv(g.Where) + ",,\"\"," + Mb(g.Bytes, "0.00") + "," + g.Textures + ",renderer,");
                        foreach (TextureHolders.Group g in r.Fields)
                            _file.WriteLine(head + "texholders," + Csv(g.Where) + ",,\"\"," + Mb(g.Bytes, "0.00") + "," + g.Textures + ",field,");
                        _file.WriteLine(head + "texholders,\"not found\",,\"\"," + Mb(r.UnfoundBytes, "0.00") + "," + r.Unfound + ",unfound,");
                        _file.Flush();
                    }
                }
                catch (Exception e)
                {
                    _log.LogWarning("Texture holders: scan failed (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }

            private static void FindHolders()
            {
                try
                {
                    List<CharacterHolders.Holder> found = CharacterHolders.Scan(out int distinct, out int fields, out long ms);
                    int destroyedTotal = 0;
                    foreach (CharacterHolders.Holder h in found)
                        destroyedTotal += h.Destroyed;
                    _log.LogInfo("Character holders (" + ms + " ms, " + fields + " fields read, in " + _context + "): " + distinct +
                                 " destroyed characters still held, in " + found.Count + " fields holding characters");
                    int n = 0;
                    foreach (CharacterHolders.Holder h in found)
                    {
                        if (n++ >= 40)
                            break;
                        _log.LogInfo("Character holders:   " + h.Destroyed + " destroyed, " + h.Live + " live  " + h.Where);
                    }
                    if (Open(_folder, _stamp))
                    {
                        string head = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "," + Csv(_context) + ",";
                        foreach (CharacterHolders.Holder h in found)
                            _file.WriteLine(head + "holders," + Csv(h.Where) + ",,\"\"," + h.Destroyed + "," + h.Live + ",destroyed-live," +
                                            Csv(distinct + " distinct destroyed characters held"));
                        _file.Flush();
                    }
                }
                catch (Exception e)
                {
                    _log.LogWarning("Character holders: scan failed (" + e.GetType().Name + ": " + e.Message + ")");
                }
            }

            private IEnumerator Run()
            {
                _running = true;
                try
                {
                    double[] card0 = CardMemory();
                    float[] proc0 = ProcessMemory();
                    double managed0 = GC.GetTotalMemory(false) / 1048576.0;
                    long rt0 = 0;
                    int rtCount0 = 0;
                    foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                        if (rt != null && rt.IsCreated()) { rt0 += MemoryLedger.Bytes(rt); rtCount0++; }
                    long tex0 = TextureBytes(out int texCount0);
                    var started = System.Diagnostics.Stopwatch.StartNew();
                    AsyncOperation op = Resources.UnloadUnusedAssets();
                    while (!op.isDone)
                        yield return null;
                    double managedLive = GC.GetTotalMemory(true) / 1048576.0;
                    yield return null;
                    yield return null; // two frames for what was freed to leave the process's counts
                    long unloadMs = started.ElapsedMilliseconds;
                    double[] card1 = CardMemory();
                    float[] proc1 = ProcessMemory();
                    long rt1 = 0;
                    int rtCount1 = 0;
                    foreach (RenderTexture rt in Resources.FindObjectsOfTypeAll<RenderTexture>())
                        if (rt != null && rt.IsCreated()) { rt1 += MemoryLedger.Bytes(rt); rtCount1++; }
                    long tex1 = TextureBytes(out int texCount1);
                    string line = "Unload test (" + unloadMs + " ms, in " + _context + "): render textures " + Mb(rt0, "0") + " -> " + Mb(rt1, "0") + " MB (" +
                                  rtCount0 + " -> " + rtCount1 + "), other textures " + Mb(tex0, "0") + " -> " + Mb(tex1, "0") + " MB (" + texCount0 + " -> " +
                                  texCount1 + "), managed heap " + F0(managed0) + " -> " + F0(managedLive) + " MB live" +
                                  (card0 != null && card1 != null ? ", card " + F0(card0[0]) + " -> " + F0(card1[0]) + " MB" : "") +
                                  (proc0 != null && proc1 != null ? ", private " + F0(proc0[2]) + " -> " + F0(proc1[2]) + " MB, working set " + F0(proc0[3]) +
                                                                    " -> " + F0(proc1[3]) + " MB" : "");
                    _log.LogInfo(line);
                    if (Open(_folder, _stamp))
                    {
                        string head = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) + "," + Csv(_context) + ",";
                        _file.WriteLine(head + "unload,\"render textures\",,\"\"," + Mb(rt1, "0.00") + "," + rtCount1 + ",after," + Csv("before " + Mb(rt0, "0.00") + " MB in " + rtCount0));
                        _file.WriteLine(head + "unload,\"other textures\",,\"\"," + Mb(tex1, "0.00") + "," + texCount1 + ",after," + Csv("before " + Mb(tex0, "0.00") + " MB in " + texCount0));
                        _file.WriteLine(head + "unload,\"managed heap\",,\"\"," + F0(managedLive) + ",1,after-collect," + Csv("before " + F0(managed0) + " MB"));
                        if (proc0 != null && proc1 != null)
                            _file.WriteLine(head + "unload,\"private bytes\",,\"\"," + F0(proc1[2]) + ",1,after," + Csv("before " + F0(proc0[2]) + " MB; working set " +
                                                                                                                 F0(proc0[3]) + " -> " + F0(proc1[3]) + " MB"));
                        if (card0 != null && card1 != null)
                            _file.WriteLine(head + "unload,\"card used\",,\"\"," + F0(card1[0]) + ",1,after," + Csv("before " + F0(card0[0]) + " MB"));
                        _file.Flush();
                    }
                }
                finally
                {
                    _running = false;
                }
            }

            // Texture2D and Cubemap, as the census counts them: what an unload can take besides render textures
            private static long TextureBytes(out int count)
            {
                long bytes = 0;
                count = 0;
                foreach (Texture2D t in Resources.FindObjectsOfTypeAll<Texture2D>())
                {
                    if (t == null || MemoryLedger.IsShared(t))
                        continue;
                    long b = (long)t.width * t.height * 4;
                    if (t.format == TextureFormat.DXT1 || t.format == TextureFormat.BC4) b /= 8;
                    else if (t.format == TextureFormat.DXT5 || t.format == TextureFormat.BC5 || t.format == TextureFormat.BC7) b /= 4;
                    bytes += t.mipmapCount > 1 ? b * 4 / 3 : b;
                    count++;
                }
                return bytes;
            }
        }

        // ---- the file

        private static string _folder, _stamp;

        private static bool Open(string folder, string stamp)
        {
            if (_file != null)
                return true;
            if (folder == null || stamp == null)
                return false;
            _file = new StreamWriter(System.IO.Path.Combine(folder, "rtledger_" + stamp + ".csv"), false, new UTF8Encoding(true));
            _file.WriteLine("time,scene,section,maker,size,kind,mb,count,hold,detail");
            return true;
        }

        internal static void Flush()
        {
            try
            {
                _file?.Flush();
            }
            catch (Exception)
            {
            }
        }

        private static string Mb(long bytes, string format) => (bytes / 1048576.0).ToString(format, CultureInfo.InvariantCulture);

        private static string F0(double v) => v.ToString("0", CultureInfo.InvariantCulture);

        private static string Csv(string s) => "\"" + (s ?? "").Replace("\"", "'") + "\"";
    }
}
