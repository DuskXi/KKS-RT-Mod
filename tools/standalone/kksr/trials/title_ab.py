"""WP9 9C: back to the title between scenes, the instances' fast way against the old one (2026-12-11).

    python tools/standalone/kksr/trials/title_ab.py [sessions] [loads]

Sessions in turns KKSBOT_FAST_TITLE=1 (new: no fade, waits on conditions) / =0 (old: fade, 1 s + 0.5 s); in each, <loads> times
(default 3): title (timed), scene X (timed: the scene command does its own leave + title too), the group's views held.
Pictures of new against old next to old against old and new against new (the floor). Results: <first>/title_ab.json, 中文报告.
"""
import itertools
import json
import os
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, KKSR)
import parity  # noqa: E402

sessions = int(sys.argv[1]) if len(sys.argv) > 1 else 4
loads = int(sys.argv[2]) if len(sys.argv) > 2 else 3

if os.environ.get('TITLE_AB_CHILD') != '1':
    runs = []
    for i in range(sessions):
        arm = '1' if i % 2 == 0 else '0'
        env = dict(os.environ, KKSBOT_FAST_TITLE=arm, TITLE_AB_CHILD='1')
        out = subprocess.run([sys.executable, os.path.abspath(__file__), '1', str(loads)], env=env, capture_output=True, text=True,
                             encoding='utf-8', errors='replace')
        line = [l for l in out.stdout.splitlines() if l.startswith('RESULT ')]
        if not line:
            print('第 %d 局失败：\n%s\n%s' % (i + 1, out.stdout[-2000:], out.stderr[-2000:]), flush=True)
            continue
        r = json.loads(line[-1][7:])
        r['arm'] = 'new' if arm == '1' else 'old'
        runs.append(r)
        print('第 %d 局（%s）：回标题 %s s；载入 %s s' % (i + 1, '新' if arm == '1' else '旧', r['title'], r['scene']), flush=True)
    pics = {a: [p for r in runs if r['arm'] == a for p in r['pictures'][1:]] for a in ('new', 'old')}  # the first load of each left out
    views = sorted(set.intersection(*[set(p) for p in pics['new'] + pics['old']])) if pics['new'] and pics['old'] else []
    report = {'runs': [{k: r[k] for k in ('arm', 'title', 'scene')} for r in runs], 'views': {}}
    for v in views:
        nn = [parity.picture_diff(a[v], b[v])['mean'] for a, b in itertools.combinations(pics['new'], 2)]
        oo = [parity.picture_diff(a[v], b[v])['mean'] for a, b in itertools.combinations(pics['old'], 2)]
        no = [parity.picture_diff(a[v], b[v])['mean'] for a in pics['new'] for b in pics['old']]
        report['views'][v] = {'新对新': [round(x, 2) for x in nn], '旧对旧': [round(x, 2) for x in oo], '新对旧': [round(x, 2) for x in no]}
    with open(os.path.join(runs[0]['folder'], 'title_ab.json'), 'w', encoding='utf-8') as f:
        json.dump(dict(report, raw=runs), f, ensure_ascii=False, indent=1)
    for a in ('new', 'old'):
        t = [x for r in runs if r['arm'] == a for x in r['title'][1:]]
        s = [x for r in runs if r['arm'] == a for x in r['scene'][1:]]
        print('%s：回标题 %s s，载入 %s s（各局第 1 次除外）' % ('新' if a == 'new' else '旧', t, s))
    for v, d in report['views'].items():
        print('  %-12s %s' % (v, json.dumps(d, ensure_ascii=False)))
    sys.exit(0)

# one session (child)
import time  # noqa: E402
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request, CARD  # noqa: E402
import glob  # noqa: E402

others = [c for c in sorted(glob.glob(os.path.join(os.path.dirname(CARD), '**', '*.png'), recursive=True)) if os.path.normcase(c) != os.path.normcase(CARD)]
X = [(CARD, 1)] + [(c, 1) for c in others[:3]]
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
res = {'folder': folder, 'title': [], 'scene': [], 'pictures': []}
with Bot(session=s, caps=['config'], name='title_ab') as b:
    for i in range(loads):
        t = time.time()
        b.title()
        res['title'].append(round(time.time() - t, 2))
        t = time.time()
        b.scene('T%d' % i, member=X, settle=12, staybefore=4, **reference.MINSHUKU)
        res['scene'].append(round(time.time() - t, 2))
        request(folder, 'stage', HOLD)
        shot = b.shots('T%d' % i, shots='group', groupviews='', portraits='', pershot=0)
        request(folder, 'stage', {'id': 'letgo', 'hold': False})
        res['pictures'].append({p[len('T%d' % i) + 1:]: os.path.join(folder, p) for p in shot.get('pictures', []) if p.endswith('.png')})
s.close()
print('RESULT ' + json.dumps(res, ensure_ascii=False))
