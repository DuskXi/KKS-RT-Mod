"""The perf probe's per-second GPU and CPU times over each frametimes= window of a bot session: the run log gives each
measurement's end time and length, the probe's CSV (the test copy's BepInEx/KKS_RTBridge_perf, the file the session wrote)
the steps. For A/B runs (setting_ab.py, perf_h.py --key): what each value did to every step.

    python tools/rtbot/scripts/perf_windows.py <session folder> [--columns gpu_indirect_ms,gpu_unity_resolve-post_ms]
        [--perf "<test copy>\\BepInEx\\KKS_RTBridge_perf"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv
import datetime
import glob
import os
import re
import sys

DEFAULT = ('frame_ms,rt_gpu_ms,gpu_shadows_ms,gpu_occlusion_ms,gpu_indirect_ms,gpu_reflections_ms,gpu_filter_ms,'
           'gpu_unity_camera_ms,gpu_unity_opaque_ms,gpu_unity_transparent_ms,gpu_unity_resolve-post_ms')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def seconds(hms):
    h, m, s = (int(x) for x in hms.split(':'))
    return h * 3600 + m * 60 + s


def main():
    folder = sys.argv[1]
    columns = arg('--columns', DEFAULT).split(',')
    perf = arg('--perf', kks_paths.game(r'BepInEx\KKS_RTBridge_perf'))
    windows = []
    with open(os.path.join(folder, 'run.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            m = re.match(r'\[(\d\d:\d\d:\d\d) [\d.]+ s\] (\S+): frametimes \[[^\]]*\]: \d+ frames in (\d+) s, mean ([\d.]+) ms', line)
            if m:
                end = seconds(m.group(1))
                windows.append((m.group(2), end - int(m.group(3)), end, float(m.group(4))))
    if not windows:
        print('no frametimes windows in', folder)
        return
    # the probe's file of this session: the newest one started before the first window
    first = windows[0][1]
    day = os.path.basename(os.path.normpath(folder))[:8]
    files = sorted(glob.glob(os.path.join(perf, 'perf_%s_*.csv' % day)))
    files = [p for p in files if seconds('%s:%s:%s' % tuple(re.search(r'_(\d\d)(\d\d)(\d\d)\.csv$', p).groups())) <= first]
    if not files:
        print('no probe CSV for', folder)
        return
    rows = []
    with open(files[-1], encoding='utf-8-sig', errors='replace') as f:
        for r in csv.DictReader(f):
            try:
                r['_t'] = seconds(r['time'])
            except (KeyError, ValueError):
                continue
            rows.append(r)
    print(os.path.basename(files[-1]))
    print('%-34s %8s ' % ('window', 'bot ms') + ' '.join('%9s' % c.replace('gpu_unity_', 'u_').replace('gpu_', '').replace('_ms', '')[:9]
                                                        for c in columns))
    for name, start, end, mean in windows:
        inside = [r for r in rows if start + 1 <= r['_t'] <= end]
        values = []
        for c in columns:
            v = [float(r[c]) for r in inside if r.get(c) not in (None, '') and float(r[c]) >= 0]
            values.append(sum(v) / len(v) if v else float('nan'))
        print('%-34s %8.2f ' % (name[:34], mean) + ' '.join('%9.2f' % v for v in values))


if __name__ == '__main__':
    main()
