"""宿主调库（KKSR_LIB=1）下，自由 H 和捏人界面这两条仍走标题的路，对原来的流程（12-13 恢复默认开的条件 b）。

    python tools/standalone/kksr/trials/lib_check_h.py [rounds]

每局一个新实例：主游戏民宿外白天 → 自由 H（自室，白天，服装 1，液体不开）→ 捏人界面 → 回主游戏民宿外夜里；每一步定格后拍图、L1 转储。
局的顺序：关、开、开、关……；报告每一步的用时、画面差（开对关 / 同组之间）、只在开对关里出现的 L1 键（名单外的人物另计）。
"""
import itertools
import json
import os
import re
import sys
import time
import collections

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
import parity  # noqa: E402
import reference  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from reference import request, CARD  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 2
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
PEOPLE = reference._members(2)
STEPS = ['主日', '自由H', '捏人', '主夜']


def capture(h, s, n, shots):
    if n != 'maker':
        request(s.folder, 'stage', HOLD)
        time.sleep(3)
    shot = h.shots(n, **shots)
    dump = os.path.join(s.folder, 'dump_' + n)
    request(s.folder, 'request', {'id': 'd' + n, 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
    if n != 'maker':
        request(s.folder, 'stage', {'id': 'letgo', 'hold': False})
    return {'dump': dump, 'pictures': {p[len(n) + 1:]: os.path.join(s.folder, p) for p in shot.get('pictures', []) if p.endswith('.png')}}


def one(arm):
    os.environ['KKSR_LIB'] = '1' if arm == '开' else '0'
    s = Session(load='light', idle=300, fast=True).start()
    out = {'arm': arm, 'folder': s.folder, 'steps': {}, 'seconds': {}}
    with HBot(session=s, caps=['config'], name='lib_check_h') as h:
        t = time.time()
        h.scene('a_day', member=PEOPLE, settle=12, staybefore=4, **reference.MINSHUKU)
        out['seconds']['主日'] = round(time.time() - t, 1)
        out['steps']['主日'] = capture(h, s, 'a_day', dict(shots='group', groupviews='', portraits='', pershot=0))
        t = time.time()
        h.hscene('b_h', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=12)
        out['seconds']['自由H'] = round(time.time() - t, 1)
        out['steps']['自由H'] = capture(h, s, 'b_h', dict(shots='default', pershot=0))
        t = time.time()
        r = h.call('maker', settle=15)
        out['seconds']['捏人'] = round(time.time() - t, 1)
        out['maker'] = r
        out['steps']['捏人'] = capture(h, s, 'maker', dict(shots='default', pershot=0))
        t = time.time()
        h.scene('d_night', member=PEOPLE, settle=12, staybefore=4, **dict(reference.MINSHUKU, cycle='Night'))
        out['seconds']['主夜'] = round(time.time() - t, 1)
        out['steps']['主夜'] = capture(h, s, 'd_night', dict(shots='group', groupviews='', portraits='', pershot=0))
    s.close()
    log = open(os.path.join(s.folder, 'game.log'), encoding='utf-8', errors='replace').read()
    out['plugins'] = log.count('Loading [')
    out['gp'] = 'Graphics Port (KKS)' in log
    out['host'] = [l.split('KKSR Host: ')[-1][:120] for l in log.splitlines() if 'KKSR Host: map ' in l or 'open as a library' in l]
    print('%s：%s；插件 %d，GP %s' % (arm, '，'.join('%s %.1f s' % kv for kv in out['seconds'].items()), out['plugins'], out['gp']), flush=True)
    for l in out['host']:
        print('    ' + l, flush=True)
    return out


runs = []
for r in range(rounds):
    for arm in (('关', '开') if r % 2 == 0 else ('开', '关')):
        runs.append(one(arm))
        with open(os.path.join(runs[0]['folder'], 'lib_check_h.json'), 'w', encoding='utf-8') as f:
            json.dump(runs, f, ensure_ascii=False, indent=1)
runs = [x for x in runs if x['gp']] or runs
off, on = [x for x in runs if x['arm'] == '关'], [x for x in runs if x['arm'] == '开']
allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
kind = lambda k: re.sub(r'\.vectors?\[.*|\[\d+\]$', '', k)  # noqa: E731
named = ('Vulpisfoglia', 'Alvarna', os.path.splitext(os.path.basename(CARD))[0])
for step in STEPS:
    d = {x['folder']: parity.load_dump(x['steps'][step]['dump']) for x in runs}
    keys = lambda a, b: {i['key']: (str(i['a'])[:50], str(i['b'])[:50]) for i in parity.compare_dumps(d[a['folder']], d[b['folder']], allow)['items']}  # noqa: E731
    floor = set()
    for grp in (off, on):
        for a, b in itertools.combinations(grp, 2):
            floor |= {kind(k) for k in keys(a, b)}
    extra, who = {}, collections.Counter()
    for a in off:
        for b in on:
            for k, v in keys(a, b).items():
                if kind(k) in floor:
                    continue
                m = re.search(r'chara:([^\]/]+)', k)
                if m and not any(n in m.group(1) for n in named):
                    who[m.group(1)] += 1
                    continue
                extra[kind(k)] = v
    print('\n%s：用时 关 %s，开 %s；名单外人物 %s；其余只在开对关里的 %d 类' % (
        step, [x['seconds'][step] for x in off], [x['seconds'][step] for x in on], dict(who), len(extra)))
    for k, v in list(extra.items())[:16]:
        print('    %s：%s | %s' % (k[:120], v[0], v[1]))
    for view in sorted(set.intersection(*[set(x['steps'][step]['pictures']) for x in runs])):
        m = lambda a, b: parity.picture_diff(a['steps'][step]['pictures'][view], b['steps'][step]['pictures'][view])['mean']  # noqa: E731
        same = [m(a, b) for grp in (off, on) for a, b in itertools.combinations(grp, 2)]
        print('    画面 %s：开对关最差 %.2f，同组之间最差 %s' % (view, max(m(a, b) for a in off for b in on), '%.2f' % max(same) if same else '-'))
print('\n会话', runs[0]['folder'])
