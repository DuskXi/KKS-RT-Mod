# 显存线 2026-12-12：进程外看私有内存由哪些区域组成（VirtualQueryEx，只读查询，不碰进程）。
# 按类型（私有 / 映射文件 / 映像）和保护合计已提交的字节，私有区按"一次分配"（AllocationBase）归并后按大小分档，
# 列出最大的 20 次分配。用来解释"进程内记账没对上的那部分"（驱动、D3D11 暂存、原生插件、线程栈）。
#   powershell -File tools\vram\regions.ps1 -ProcessId <pid>
param([Parameter(Mandatory = $true)] [int]$ProcessId)
Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public static class Regions
{
    [StructLayout(LayoutKind.Sequential)]
    struct MBI { public IntPtr Base; public IntPtr AllocBase; public uint AllocProtect; public ushort Partition; public ushort Pad; public IntPtr Size; public uint State, Protect, Type; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr addr, out MBI mbi, IntPtr len);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern uint K32GetMappedFileNameW(IntPtr h, IntPtr addr, System.Text.StringBuilder name, uint size);
    [StructLayout(LayoutKind.Sequential)] struct WsEx { public IntPtr Address; public UIntPtr Attributes; }
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool K32QueryWorkingSetEx(IntPtr h, [In, Out] WsEx[] pages, uint size);
    public static Dictionary<string, double> Resident = new Dictionary<string, double>(); // 类型 -> 实际在内存里的 MB
    // 这一段里实际在内存里的 MB（QueryWorkingSetEx，每 4 KB 一页；读不到权限时返回 -1）
    static double ResidentMb(IntPtr h, long start, long size)
    {
        long pages = size / 4096, valid = 0;
        const int Chunk = 262144;
        for (long at = 0; at < pages; at += Chunk)
        {
            int n = (int)Math.Min(Chunk, pages - at);
            var q = new WsEx[n];
            for (int i = 0; i < n; i++) q[i].Address = (IntPtr)(start + (at + i) * 4096);
            if (!K32QueryWorkingSetEx(h, q, (uint)(n * Marshal.SizeOf(typeof(WsEx))))) return -1;
            for (int i = 0; i < n; i++) if (((ulong)q[i].Attributes & 1) != 0) valid++;
        }
        return valid * 4096 / 1048576.0;
    }
    public static Dictionary<string, double> Files = new Dictionary<string, double>(); // 映射文件名 -> 已提交 MB（没有名字的是页文件支持的共享段）
    public static Dictionary<string, double> Types = new Dictionary<string, double>();
    public static Dictionary<long, double[]> Allocs = new Dictionary<long, double[]>(); // 分配基址 -> MB, 区域数, 保护
    public static bool Scan(int pid)
    {
        IntPtr h = OpenProcess(0x0410, false, pid); // 查询 + 读（取映射文件名要读权限），不写
        if (h == IntPtr.Zero) h = OpenProcess(0x0400, false, pid);
        if (h == IntPtr.Zero) return false;
        long addr = 0;
        MBI m;
        IntPtr len = (IntPtr)Marshal.SizeOf(typeof(MBI));
        while (VirtualQueryEx(h, (IntPtr)addr, out m, len) != IntPtr.Zero)
        {
            long size = (long)m.Size;
            if (m.State == 0x1000) // 已提交
            {
                string type = m.Type == 0x20000 ? "private" : m.Type == 0x40000 ? "mapped" : "image";
                string key = type + " protect 0x" + m.Protect.ToString("X");
                double mb = size / 1048576.0, had;
                Types.TryGetValue(key, out had); Types[key] = had + mb;
                double res = ResidentMb(h, (long)m.Base, size), rhad;
                if (res >= 0) { Resident.TryGetValue(type, out rhad); Resident[type] = rhad + res; }
                if (type == "mapped")
                {
                    var sb = new System.Text.StringBuilder(1024);
                    string file = K32GetMappedFileNameW(h, m.Base, sb, 1024) > 0 ? sb.ToString() : "(没有文件名：页文件支持的共享段)";
                    double f;
                    Files.TryGetValue(file, out f); Files[file] = f + mb;
                    if (mb >= 64 && res >= 0) Files[file + "（其中在内存里 " + res.ToString("F0") + " MB）"] = 0;
                }
                if (type == "private")
                {
                    long b = (long)m.AllocBase; double[] a;
                    if (!Allocs.TryGetValue(b, out a)) Allocs[b] = a = new double[4];
                    a[0] += mb; a[1] += 1; a[2] = m.AllocProtect; a[3] += Math.Max(0, res);
                }
            }
            long next = (long)m.Base + size;
            if (next <= addr) break;
            addr = next;
        }
        CloseHandle(h);
        return true;
    }
}
"@
if (-not [Regions]::Scan($ProcessId)) { "打不开进程 $ProcessId"; exit 1 }
"已提交内存按类型和保护（MB）："
[Regions]::Types.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 12 | ForEach-Object { "  {0,9:F0}  {1}" -f $_.Value, $_.Key }
"实际在内存里（MB）："
[Regions]::Resident.GetEnumerator() | Sort-Object Value -Descending | ForEach-Object { "  {0,9:F0}  {1}" -f $_.Value, $_.Key }
"映射文件（按已提交 MB，前 12）："
[Regions]::Files.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 12 | ForEach-Object { "  {0,9:F0}  {1}" -f $_.Value, $_.Key }
$allocs = @([Regions]::Allocs.GetEnumerator() | ForEach-Object { [pscustomobject]@{ Base = $_.Key; MB = $_.Value[0]; Regions = $_.Value[1]; Protect = $_.Value[2]; Resident = $_.Value[3] } })
"私有：共 {0} 次分配，{1:F0} MB" -f $allocs.Count, ($allocs | Measure-Object MB -Sum).Sum
"按一次分配的大小分档："
foreach ($b in @(@(0, 0.0625, '<64 KB'), @(0.0625, 1, '64 KB–1 MB'), @(1, 4, '1–4 MB'), @(4, 16, '4–16 MB'), @(16, 64, '16–64 MB'), @(64, 256, '64–256 MB'), @(256, 1e9, '≥256 MB'))) {
    $in = @($allocs | Where-Object { $_.MB -ge $b[0] -and $_.MB -lt $b[1] })
    "  {0,-12} {1,7} 次  {2,9:F0} MB（在内存里 {3:F0} MB）" -f $b[2], $in.Count, ($in | Measure-Object MB -Sum).Sum, ($in | Measure-Object Resident -Sum).Sum
}
"最大的 20 次分配："
$allocs | Sort-Object MB -Descending | Select-Object -First 20 | ForEach-Object { "  0x{0:X}  {1,8:F1} MB（在内存里 {4:F0}）  {2} 个区域  保护 0x{3:X}" -f $_.Base, $_.MB, $_.Regions, [int]$_.Protect, $_.Resident }
