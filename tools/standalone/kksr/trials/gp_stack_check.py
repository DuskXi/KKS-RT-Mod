"""GP 每个新相机装全套（gp-camera-stack）的验证（12-11 的清单）。用 KKSR_GP_BIN 指向要测的 GP 构建。

    python tools/standalone/kksr/trials/gp_stack_check.py [标题停留秒数]

一个会话：标题停留 → 新载入主游戏 A0、A1、A2（中间回标题；4 人，各拍组图并转储相机）→ keepmap 换成另 4 人 S（转储）→
回标题进自由 H（转储）。报告：每台主相机的组件清单和顺序是否一致；A1、A2 对 A0 的图差（A1 对 A2 是后续载入之间的底噪）。
"""
import itertools
import glob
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
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
import reference  # noqa: E402
from reference import request, CARD  # noqa: E402
import parity  # noqa: E402

stay = float(sys.argv[1]) if len(sys.argv) > 1 else 12
others = [c for c in sorted(glob.glob(os.path.join(os.path.dirname(CARD), '**', '*.png'), recursive=True)) if os.path.normcase(c) != os.path.normcase(CARD)]
X = [(CARD, 1)] + [(c, 1) for c in others[:3]]
Y = [(c, 1) for c in others[3:7]]
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
print('GP 构建：', os.environ.get('KKSR_GP_BIN') or '测试副本自带', flush=True)
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
dumps, pics = [], {}


def cams(name):
    out = os.path.join(folder, 'cam_' + name)
    request(folder, 'request', {'id': 'cam' + name, 'out': out, 'thumb': 0, 'maxSeconds': 60, 'sections': ['cameras']}, timeout=300)
    dumps.append((name, out))


def shots(b, name):
    request(folder, 'stage', HOLD)
    r = b.shots(name, shots='group', groupviews='', portraits='', pershot=0)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    pics[name] = {p[len(name) + 1:]: os.path.join(folder, p) for p in r.get('pictures', []) if p.endswith('.png')}


with HBot(session=s, caps=['config', 'keep', 'keepmap'], name='gp_stack_check') as h:
    time.sleep(stay)
    for i in range(3):
        h.title()
        h.scene('A%d' % i, member=X, settle=12, staybefore=4, **reference.MINSHUKU)
        shots(h, 'A%d' % i)
        cams('A%d' % i)
    r = h.scene('S', member=Y, settle=12, staybefore=4, **reference.MINSHUKU)
    print('换人走了保留地图：', bool(r.get('keptMap')), flush=True)
    cams('S')
    h.title()
    h.hscene('H', heroine=CARD, outfit=1, timezone=1, settle=12, ready=1)
    cams('H')
s.close()


def stack(out):
    flat = parity.flatten(parity.load_dump(out))
    by_cam = {}
    for k, v in flat.items():
        if '.components[' in k and k.endswith('].type'):
            cam = k.split('.components[')[0]
            by_cam.setdefault(cam, {})[int(k.split('.components[')[1].split(']')[0])] = v
    main = max(by_cam.items(), key=lambda kv: len(kv[1]))  # the camera with the most components: the main one
    return main[0], [main[1][i] for i in sorted(main[1])]


stacks = {name: stack(out) for name, out in dumps}
ref = stacks['A0'][1]
print('主相机组件（以 A0 为准，%d 个）：' % len(ref))
for name, (cam, order) in stacks.items():
    same = order == ref
    extra = [c for c in order if c not in ref]
    missing = [c for c in ref if c not in order]
    print('  %-3s %-45s %d 个，与 A0 %s%s%s' % (name, cam[-45:], len(order), '完全一致' if same else '不一致',
                                             '；多 %s' % [e.split('.')[-1] for e in extra] if extra else '',
                                             '；少 %s' % [m.split('.')[-1] for m in missing] if missing else ''))
    if not same and not extra and not missing:
        print('      顺序不同：', [c.split('.')[-1] for c in order])
print('主相机逐字段（L1，位置朝向不比）对 A0：')
base = parity.load_dump(dict(dumps)['A0'])
for name, out in dumps[1:]:
    if name == 'H':
        continue
    d = parity.compare_dumps(base, parity.load_dump(out), [])
    keys = [x for x in d['items'] if 'ActionCamera' in x['key'] and '.components[0]' not in x['key'] and 'position' not in x['key']
            and 'rotation' not in x['key'] and 'localToWorld' not in x['key'] and 'worldToCamera' not in x['key']]
    print('  %-3s 不同 %d 项' % (name, len(keys)))
    for x in keys[:8]:
        print('      %s: %s | %s' % (x['key'][-90:], str(x['a'])[:40], str(x['b'])[:40]))
views = sorted(set(pics['A0']) & set(pics['A1']) & set(pics['A2']))
print('图（平均差）：A0 是第一次载入；A1、A2 是后续载入，A1 对 A2 是底噪')
for v in views:
    d = {k: round(parity.picture_diff(pics[a][v], pics[b][v])['mean'], 2) for k, (a, b) in
         {'A0-A1': ('A0', 'A1'), 'A0-A2': ('A0', 'A2'), 'A1-A2': ('A1', 'A2')}.items()}
    print('  %-12s %s' % (v, json.dumps(d)))
with open(os.path.join(folder, 'gp_stack_check.json'), 'w', encoding='utf-8') as f:
    json.dump({'stacks': stacks, 'pictures': pics}, f, ensure_ascii=False, indent=1)
print('会话目录', folder)
