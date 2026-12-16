"""keepmap 转默认的条件（12-11）：三类场景各自"保留地图换人"对"新载入"，图（底噪 × 1.5）加 L1。

    python tools/standalone/kksr/trials/keepmap_scenes.py room|night|big [rounds]

  room  室内白天：民宿自室（地图 18），4 人
  night 夜晚：民宿外，Night，4 人
  big   大场景：民宿外白天，17 人（Y 组卡不够 17 张不同的时用同一批卡换一套衣服）
每轮：回标题，新载入 X；保留地图换成 Y（图 + L1 转储）；回标题，新载入 Y（图 + L1 转储）。
比较：换人对新载入（同轮和跨轮）、新载入对新载入（跨轮，底噪）。L1：换人对新载入里出现、而新载入之间从不出现的键，逐条列出。
结果：<会话>/keepmap_<类>.json，打印中文报告。
"""
import glob
import itertools
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request, CARD  # noqa: E402
import parity  # noqa: E402

KIND = sys.argv[1]
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 2
others = [c for c in sorted(glob.glob(os.path.join(os.path.dirname(CARD), '**', '*.png'), recursive=True)) if os.path.normcase(c) != os.path.normcase(CARD)
          and 'alpha fox' not in os.path.basename(c).lower()]  # 这两张的服装 1 不是泳装，对照图不用
if KIND == 'big':
    X = [(CARD, 1)] + [(c, 1) for c in others[:16]]
    Y = [(c, 1) for c in others[16:33]] if len(others) >= 33 else [(c, 0) for c, _ in X]
    PLACE = dict(reference.MINSHUKU)
    load = 'heavy'
else:
    X = [(CARD, 1)] + [(c, 1) for c in others[:3]]
    Y = [(c, 1) for c in others[3:7]]
    PLACE = dict(map=18, mapmatch='MinsyukuMyroom', door='', cycle='Daytime') if KIND == 'room' else dict(reference.MINSHUKU, cycle='Night')
    load = 'light'
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
s = Session(load=load, idle=300, fast=True).start()
folder = s.folder
runs = []


def capture(b, name):
    request(folder, 'stage', HOLD)
    shot = b.shots(name, shots='group', groupviews='', portraits='', pershot=0)
    dump = os.path.join(folder, 'dump_' + name)
    request(folder, 'request', {'id': 'dump' + name, 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    pics = {p[len(name) + 1:]: os.path.join(folder, p) for p in shot.get('pictures', []) if p.endswith('.png')}
    return pics, dump


with Bot(session=s, caps=['config', 'keep', 'keepmap'], name='keepmap_' + KIND) as b:
    for r in range(rounds):
        b.title()
        t = time.time()
        b.scene('X%d' % r, member=X, settle=12, staybefore=4, **PLACE)
        load_x = round(time.time() - t, 1)
        t = time.time()
        res = b.scene('S%d' % r, member=Y, settle=12, staybefore=4, **PLACE)
        swap = round(time.time() - t, 1)
        ps, ds = capture(b, 'S%d' % r)
        b.title()
        t = time.time()
        b.scene('Y%d' % r, member=Y, settle=12, staybefore=4, **PLACE)
        load_y = round(time.time() - t, 1)
        py, dy = capture(b, 'Y%d' % r)
        runs.append({'load X s': load_x, 'swap s': swap, 'kept map': bool(res.get('keptMap')), 'refused': res.get('keptMapRefused') or res.get('keptMapFailed'),
                     'load Y s': load_y, 'swap': ps, 'Y': py, 'dump swap': ds, 'dump Y': dy})
        print('第 %d 轮：新载入 X %.1f s；换人 %.1f s（%s）；新载入 Y %.1f s' % (r + 1, load_x, swap, '保留地图' if res.get('keptMap') else '没走换人：%s' % runs[-1]['refused'], load_y), flush=True)
s.close()

report = {'kind': KIND, 'times': [{k: v for k, v in x.items() if k.endswith(' s') or k == 'kept map'} for x in runs], 'views': {}, 'l1': {}}
views = sorted(set.intersection(*[set(x['Y']) & set(x['swap']) for x in runs]))
worst = 0.0
for v in views:
    yy = [parity.picture_diff(a['Y'][v], c['Y'][v])['mean'] for a, c in itertools.combinations(runs, 2)]
    sy = [parity.picture_diff(a['Y'][v], c['swap'][v])['mean'] for a in runs for c in runs]
    floor = max(yy) if yy else None
    report['views'][v] = {'新载入对新载入': [round(x, 2) for x in yy], '换人对新载入': [round(x, 2) for x in sy]}
    if floor:
        worst = max(worst, max(sy) / floor)
report['最差比（换人 / 底噪）'] = round(worst, 2)
dumps_y = [parity.load_dump(x['dump Y']) for x in runs]
dumps_s = [parity.load_dump(x['dump swap']) for x in runs]
floor_keys = set()
for a, c in itertools.combinations(dumps_y, 2):
    floor_keys |= {d['key'] for d in parity.compare_dumps(a, c, [])['items']}
extra = {}
for a in dumps_y:
    for c in dumps_s:
        for d in parity.compare_dumps(a, c, [])['items']:
            if d['key'] not in floor_keys:
                extra.setdefault(d['key'], (str(d['a'])[:80], str(d['b'])[:80]))
report['l1'] = {'新载入之间出现过的键': len(floor_keys), '只在换人对新载入里出现的键': len(extra), '这些键': {k: v for k, v in list(extra.items())[:40]}}
with open(os.path.join(folder, 'keepmap_%s.json' % KIND), 'w', encoding='utf-8') as f:
    json.dump(dict(report, runs=runs), f, ensure_ascii=False, indent=1)
print('类别 %s，用时：%s' % (KIND, json.dumps(report['times'], ensure_ascii=False)))
for v, d in report['views'].items():
    print('  %-12s %s' % (v, json.dumps(d, ensure_ascii=False)))
print('最差比（换人 / 底噪）：%s' % report['最差比（换人 / 底噪）'])
print('L1：新载入之间不同的键 %d 个；只在换人对新载入里不同的键 %d 个' % (len(floor_keys), len(extra)))
for k, v in list(extra.items())[:25]:
    print('   %s: %s | %s' % (k[:110], v[0], v[1]))
print('会话目录', folder)
