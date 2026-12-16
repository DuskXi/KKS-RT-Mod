// KKS RT Bridge, VRAM line (2026-12-12: an instance at the title held 12-14 GB of working set with 0.7-2.9 GB of
// private memory). Giving the display driver's mapped shader cache back to the system.
//
// What it was (tools/vram/regions.ps1, an instance at the title): one 16384 MB read-write file mapping, NVIDIA's shader disk cache
// file for this exe (...\NVIDIA\DXCache\<hash>.nvph), nearly all of it in the working set from the start on. The pages are backed by
// that file, so the system can take them without a page-file write - but while they sit in the working set they count as used, and
// the rule that decides whether another instance may start looks at free memory.
//
// Here: every large file mapping of this process (committed, read-write, backed by a named file, not an image, at least MinMb) is
// handed VirtualUnlock - documented to take pages that are not locked out of the working set. Nothing is unmapped or deleted; the
// driver reads a page back (from memory while it is still there, else from the file) when it needs it. Judged by what the mapping
// is, never by the driver's file name.
//
// When (changed the same evening: 2.8 GB free at 22:33 with an instance still loading at 14-16 GB of working set): it
// ran from a coroutine 20 s after the start, put off by another 20 s at every scene load - so not once in the minutes of starting
// and loading, when the other instances and the builds need that memory most. Now a thread of its own looks once a second, from the
// plugin's start on and whatever the main thread does: it asks for a sample of each mapping's pages whether they are in the working
// set, and takes a mapping out once about ResidentMb of it is. In pieces, so that no single call keeps this process's memory
// manager - and a page fault of the main thread with it - busy for the second the whole 16 GB took.
//
// Only in the standalone renderer's instances (KKSR_TRIM_MAPPED=1, set by their launcher): a driver lookup right after a trim can
// cost a page fault, which in play could be a hitch; in an instance it costs at most load time.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using UnityEngine;

namespace KKSRTBridge.Perf
{
    internal static class MappedCacheTrim
    {
        private const long MinBytes = 256L << 20;
        private const long ResidentBytes = 512L << 20;
        private const long PieceBytes = 64L << 20;
        private const int LookMs = 1000, Samples = 1024;
        private static ManualLogSource _log;

        [StructLayout(LayoutKind.Sequential)]
        private struct MemoryBasicInformation
        {
            internal IntPtr BaseAddress, AllocationBase;
            internal uint AllocationProtect;
            internal ushort PartitionId, Reserved;
            internal IntPtr RegionSize;
            internal uint State, Protect, Type;
        }

        [DllImport("kernel32.dll")]
        private static extern IntPtr VirtualQuery(IntPtr address, out MemoryBasicInformation info, IntPtr length);

        [StructLayout(LayoutKind.Sequential)]
        private struct WorkingSetPage
        {
            internal IntPtr Address;
            internal UIntPtr Attributes; // bit 0: in the working set
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool K32QueryWorkingSetEx(IntPtr process, [In, Out] WorkingSetPage[] pages, uint bytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool VirtualUnlock(IntPtr address, IntPtr size);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint K32GetMappedFileNameW(IntPtr process, IntPtr address, StringBuilder name, uint size);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        internal static void Install(ManualLogSource log, MonoBehaviour host)
        {
            if (Environment.GetEnvironmentVariable("KKSR_TRIM_MAPPED") != "1")
                return;
            _log = log;
            new Thread(Watch) { IsBackground = true, Name = "KKS RT Bridge: mapped caches", Priority = System.Threading.ThreadPriority.BelowNormal }.Start();
        }

        private static void Watch()
        {
            int failed = 0;
            while (failed < 3)
            {
                try { Trim(); }
                catch (Exception e)
                {
                    failed++;
                    _log.LogWarning("Mapped caches: " + e.GetType().Name + ": " + e.Message + (failed == 3 ? " - given up" : ""));
                }
                Thread.Sleep(LookMs);
            }
        }

        // how much of a mapping is in the working set, from Samples pages spread evenly over it
        private static long Resident(MemoryBasicInformation region)
        {
            long step = Math.Max(4096L, (long)region.RegionSize / Samples & ~4095L);
            var pages = new WorkingSetPage[(int)Math.Min(Samples, (long)region.RegionSize / step)];
            for (int i = 0; i < pages.Length; i++)
                pages[i].Address = (IntPtr)((long)region.BaseAddress + i * step);
            if (!K32QueryWorkingSetEx(GetCurrentProcess(), pages, (uint)(pages.Length * Marshal.SizeOf(typeof(WorkingSetPage)))))
                return 0;
            int here = 0;
            foreach (WorkingSetPage p in pages)
                if (((ulong)p.Attributes & 1UL) != 0)
                    here++;
            return (long)region.RegionSize / pages.Length * here;
        }

        private static void Trim()
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var regions = new List<KeyValuePair<MemoryBasicInformation, string>>();
            IntPtr address = IntPtr.Zero;
            var size = (IntPtr)Marshal.SizeOf(typeof(MemoryBasicInformation));
            while (VirtualQuery(address, out MemoryBasicInformation m, size) != IntPtr.Zero)
            {
                // committed (0x1000), mapped view (0x40000), read-write (0x04)
                if (m.State == 0x1000 && m.Type == 0x40000 && m.Protect == 0x04 && (long)m.RegionSize >= MinBytes)
                {
                    var name = new StringBuilder(1024);
                    if (K32GetMappedFileNameW(GetCurrentProcess(), m.BaseAddress, name, 1024) > 0 && Resident(m) >= ResidentBytes)
                        regions.Add(new KeyValuePair<MemoryBasicInformation, string>(m, name.ToString()));
                }
                long next = (long)m.BaseAddress + (long)m.RegionSize;
                if (next <= (long)address)
                    break;
                address = (IntPtr)next;
            }
            if (regions.Count == 0)
                return;
            float[] before = RenderTextureLedger.ProcessMemoryNow();
            var names = new List<string>();
            foreach (KeyValuePair<MemoryBasicInformation, string> r in regions)
            {
                // fails with "not locked" (158) when no page was locked - and still takes them out of the working set
                long size64 = (long)r.Key.RegionSize;
                for (long done = 0; done < size64; done += PieceBytes)
                    VirtualUnlock((IntPtr)((long)r.Key.BaseAddress + done), (IntPtr)Math.Min(PieceBytes, size64 - done));
                names.Add(((long)r.Key.RegionSize >> 20) + " MB " + System.IO.Path.GetFileName(r.Value));
            }
            float[] after = RenderTextureLedger.ProcessMemoryNow();
            double ws0 = before != null ? before[3] : 0, ws1 = after != null ? after[3] : 0;
            if (ws0 - ws1 >= 64)
                _log.LogInfo("Mapped caches: " + string.Join(", ", names.ToArray()) + " out of the working set: " +
                             ws0.ToString("0", CultureInfo.InvariantCulture) + " -> " + ws1.ToString("0", CultureInfo.InvariantCulture) +
                             " MB in " + watch.ElapsedMilliseconds + " ms (worker thread)");
        }
    }
}
