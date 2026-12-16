"""名额规则的实测（2026-12-12：整卡 ≤ 19 GB、一次只让一个实例载入）：两个保真档实例先后启动，每秒记整卡专用显存。

    python tools/standalone/kksr/trials/two_starts.py [相隔秒数，默认 5] [B 的档：faithful（默认）或 fast]

A 先启动，B 晚几秒。按规则 B 要等 A 的场景载入并稳定（A 没稳定时按峰值 9 GB 预留）。各自：启动 → 民宿外白天 4 人 → 停 20 s →
再换一次场景（民宿自室）→ 结束。输出：<目录>/card.csv（秒、整卡 MB、谁在载入），和每个实例的起止，中文汇总。
"""
import csv
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'

if len(sys.argv) > 2 and sys.argv[1] == 'one':
    from kksbot import Session, Bot  # noqa: E402
    import reference  # noqa: E402
    name, log, tier = sys.argv[2:5]

    def mark(text):
        with open(log, 'a', encoding='utf-8') as f:
            f.write('%.1f\t%s\t%s\n' % (time.time(), name, text))
        print(name, text, flush=True)

    mark('排队')
    s = Session(load='light', idle=600, tier=tier).start()
    mark('就绪（档 %s，等名额 %.0f s）' % (s.tier, s.times.get('slot_wait', 0)))
    with Bot(session=s, name='two_starts') as b:
        b.scene('street', member=reference._members(4), settle=8, **reference.MINSHUKU)
        mark('场景 1 稳定')
        for _ in range(4):
            b.wait(5)
        b.scene('room', member=reference._members(4), settle=8, map=18, mapmatch='MinsyukuMyroom', door='', cycle='Daytime')
        mark('场景 2 稳定')
        b.wait(5)
    s.close()
    mark('结束；等载入 %s；超预算 %s' % (s.times.get('loading_waits') or '没有', s.times.get('vram_over_budget') or '没有'))
    sys.exit()

import gpumem  # noqa: E402
import launch  # noqa: E402

gap = float(sys.argv[1]) if len(sys.argv) > 1 else 5
out = os.path.join(ROOT, 'renders', 'kksr', time.strftime('%Y%m%d_%H%M%S') + '_two_starts')
os.makedirs(out)
log = os.path.join(out, 'marks.txt')
start = time.time()
runs = [subprocess.Popen([sys.executable, __file__, 'one', 'A', log, 'faithful'])]
second, rows = None, []
with open(os.path.join(out, 'card.csv'), 'w', newline='', encoding='utf-8') as f:
    w = csv.writer(f)
    w.writerow(['秒', '整卡MB', '载入中', '名额数'])
    while any(r.poll() is None for r in runs) or second is None:
        if second is None and time.time() - start > gap:
            second = subprocess.Popen([sys.executable, __file__, 'one', 'B', log, sys.argv[2] if len(sys.argv) > 2 else 'faithful'])
            runs.append(second)
        token = launch._loading()
        rows.append((time.time() - start, gpumem.card_dedicated_mb(), '%s %s' % (os.path.basename(token['instance']), token['what']) if token else '', len(launch._slots())))
        w.writerow(['%.0f' % rows[-1][0]] + list(rows[-1][1:]))
        f.flush()
        if time.time() - start > 3600:
            break
        time.sleep(1)
print('\n时间线（从开始算的秒）：')
for line in open(log, encoding='utf-8'):
    at, name, text = line.rstrip('\n').split('\t')
    print('  %5.0f  %s  %s' % (float(at) - start, name, text))
print('整卡专用显存：开始 %d MB，最高 %d MB（上限 %d）；同时有两个名额时最高 %d MB' % (
    rows[0][1], max(r[1] for r in rows), launch.CARD_LIMIT_MB, max([r[1] for r in rows if r[3] >= 2] or [0])))
print('记录', out)
