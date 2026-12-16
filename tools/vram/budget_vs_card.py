"""显存线 2026-12-12：整卡专用显存到多少时，系统开始压各进程的 DXGI 预算（docs/vram/显存预算与实例名额_20261212.md 第 3 节）。
把 gpu_by_process.ps1 的整卡读数和各实例性能记录（vram_budget_mb / vram_used_mb）按秒对齐。

    python tools/vram/budget_vs_card.py <采样表.csv> [更多采样表...] [--from 14:00] [--to 23:59] [--day 20261212]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import collections
import csv
import glob
import os
import sys


def sec(t):
    h, m, s = t.split(':')
    return int(h) * 3600 + int(m) * 60 + int(float(s))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    lo, hi, day = sec(arg('--from', '00:00') + ':00'), sec(arg('--to', '23:59') + ':59'), arg('--day', '20261212')
    card = {}
    for path in [a for a in sys.argv[1:] if a.lower().endswith('.csv')]:
        for r in list(csv.reader(open(path, encoding='utf-8-sig')))[1:]:
            if len(r) > 4 and r[2].startswith('ADAPTER') and lo <= sec(r[0]) <= hi:
                card[sec(r[0])] = max(card.get(sec(r[0]), 0.0), float(r[3]))  # 两个适配器（独显、核显）取大的
    proc = collections.defaultdict(dict)
    for path in glob.glob(kks_paths.state(r'kksr_instances\*\BepInEx\KKS_RTBridge_perf\perf_%s_*.csv') % day):
        name = path.split(os.sep)[2].replace('line_kks_bridge_', '')
        for r in csv.DictReader(open(path, encoding='utf-8-sig')):
            try:
                proc[sec(r['time'])][name] = (float(r['vram_used_mb']), float(r['vram_budget_mb']))
            except (ValueError, KeyError, TypeError):
                pass
    bins = collections.defaultdict(lambda: [0, 0, 0])
    low = []
    for t, mb in card.items():
        near = [k for k in (t, t - 1, t + 1) if k in proc]
        if not near:
            continue
        v = proc[near[0]]
        b = bins[int(mb // 1000)]
        cut = min(x[1] for x in v.values()) < 23000
        b[0] += 1
        b[1] += cut
        b[2] += any(u > q for u, q in v.values())
        if cut and mb < 19000:
            low.append((t, mb, v))
    print('整卡专用（GB） | 时刻数 | 预算被压 | 有进程超预算')
    for k in sorted(bins):
        n, c, o = bins[k]
        print('  %2d–%-2d | %5d | %4d（%5.1f %%） | %d' % (k, k + 1, n, c, 100.0 * c / n, o))
    print('整卡不到 19 GB 却被压的时刻：%d 个' % len(low))
    for t, mb, v in low[:15]:
        print('  %02d:%02d:%02d 整卡 %.0f MB；' % (t // 3600, t // 60 % 60, t % 60, mb) +
              '，'.join('%s 已用 %.0f / 预算 %.0f' % (n, u, q) for n, (u, q) in v.items()))


if __name__ == '__main__':
    main()
