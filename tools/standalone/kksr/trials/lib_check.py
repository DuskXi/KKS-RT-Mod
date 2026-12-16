"""宿主把主游戏当库调（KKSR_LIB=1，host KksLib/Maps.cs）对原来的流程（每次回标题、读存档、重进关卡）。

    python tools/standalone/kksr/trials/lib_check.py [rounds] [env NAME=VALUE ...]

每局一个新实例，连着进四个场景（不同地图、不同时段，最后回到第一个），每个场景定格后拍图、做 L1 转储。局的顺序：关、开、开、关……
报告：每个场景的用时（bot 日志里从场景命令到人站好）、画面差（开对关 / 关对关）、只在开对关里出现的 L1 键。
结果：<第一局会话>/lib_check.json，并打印。
"""
import itertools
import json
import os
import re
import sys
import time

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
import parity  # noqa: E402
import reference  # noqa: E402
from kksbot import Bot, Session  # noqa: E402
from reference import request  # noqa: E402

smoke = sys.argv[1:2] == ['smoke']  # 只开一局，看走不走得通
rounds = 0 if smoke else int(sys.argv[1]) if len(sys.argv) > 1 else 2
for a in sys.argv[2:]:
    k, v = a.split('=', 1)
    os.environ[k] = v
ROOM = dict(map=18, mapmatch='MinsyukuMyroom', door='')
SCENES = [('街日', dict(reference.MINSHUKU)), ('房夜', dict(ROOM, cycle='Night')), ('街夜', dict(reference.MINSHUKU, cycle='Night')), ('街日再', dict(reference.MINSHUKU))]
NAMES = {'街日': 'a_day', '房夜': 'b_room', '街夜': 'c_night', '街日再': 'd_day'}
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
PEOPLE = reference._members(4)


def one(arm):
    os.environ['KKSR_LIB'] = '1' if arm == '开' else '0'
    s = Session(load='light', idle=300, fast=True).start()
    out = {'arm': arm, 'folder': s.folder, 'scenes': {}}
    with Bot(session=s, caps=['config'], name='lib_check') as b:
        for label, place in SCENES:
            n = NAMES[label]
            b.title()
            t = time.time()
            b.scene(n, member=PEOPLE, settle=12, staybefore=4, **place)
            whole = round(time.time() - t, 1)
            request(s.folder, 'stage', HOLD)
            time.sleep(3)
            shot = b.shots(n, shots='group', groupviews='', portraits='', pershot=0)
            dump = os.path.join(s.folder, 'dump_' + n)
            request(s.folder, 'request', {'id': 'd' + n, 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
            request(s.folder, 'stage', {'id': 'letgo', 'hold': False})
            out['scenes'][label] = {'whole': whole, 'dump': dump,
                                    'pictures': {p[len(n) + 1:]: os.path.join(s.folder, p) for p in shot.get('pictures', []) if p.endswith('.png')}}
    s.close()
    run = open(os.path.join(s.folder, 'run.log'), encoding='utf-8', errors='replace').read()
    title = [m.start() for m in re.finditer(r'command \d+ from \S+: title', run)]
    for label, _ in SCENES:
        n = NAMES[label]
        marks = [re.search(r'\[\S+ ([\d.]+) s\] %s: ' % n + w, run) for w in ('loading save', 'main game: map', 'group: ', 'settling ', 'ready after')]
        if all(marks):
            at = [float(m.group(1)) for m in marks]
            before = [float(m.group(1)) for m in re.finditer(r'\[\S+ ([\d.]+) s\][^\n]*command \d+ from \S+: title', run) if float(m.group(1)) <= at[0]]
            out['scenes'][label]['parts'] = [round(x, 1) for x in ([at[0] - before[-1]] if before else [0.0]) + [b - a for a, b in zip(at, at[1:])]]
    log = open(os.path.join(s.folder, 'game.log'), encoding='utf-8', errors='replace').read()
    out['exceptions'] = len(re.findall(r'^\w*Exception: |^\[Error', log, re.M))
    out['host'] = [l for l in log.splitlines() if 'KKSR Host: map ' in l]
    print('%s：%s' % (arm, '；'.join('%s 标题 %s 地图 %s 载人 %s 换装 %s 就绪 %s' % ((k,) + tuple(v.get('parts') or ['?'] * 5)) for k, v in out['scenes'].items())), '错误', out['exceptions'], flush=True)
    for l in out['host']:
        print('   ', l.split('KKSR Host: ')[-1], flush=True)
    return out


runs = []
if smoke:
    one('开')
    sys.exit(0)
for r in range(rounds):
    for arm in (('关', '开') if r % 2 == 0 else ('开', '关')):
        runs.append(one(arm))
        with open(os.path.join(runs[0]['folder'], 'lib_check.json'), 'w', encoding='utf-8') as f:
            json.dump(runs, f, ensure_ascii=False, indent=1)
off, on = [x for x in runs if x['arm'] == '关'], [x for x in runs if x['arm'] == '开']
allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
for label, _ in SCENES:
    d = {x['folder']: parity.load_dump(x['scenes'][label]['dump']) for x in runs}
    keys = lambda a, b: {i['key']: (str(i['a'])[:60], str(i['b'])[:60]) for i in parity.compare_dumps(d[a['folder']], d[b['folder']], allow)['items']}
    floor = set().union(*[set(keys(a, b)) for a, b in itertools.combinations(off, 2)]) if len(off) > 1 else set()
    extra = {}
    for a in off:
        for b in on:
            extra.update({k: v for k, v in keys(a, b).items() if k not in floor})
    print('\n%s：L1 关对关 %d 个键；只在开对关里的 %d 个' % (label, len(floor), len(extra)))
    short = {}
    for k, v in extra.items():
        short.setdefault(re.sub(r'\.vectors?\[.*|\[\d+\]$', '', k)[:120], v)
    for k, v in list(short.items())[:30]:
        print('    %s：%s | %s' % (k, v[0], v[1]))
    for view in sorted(set.intersection(*[set(x['scenes'][label]['pictures']) for x in runs])):
        m = lambda a, b: round(parity.picture_diff(a['scenes'][label]['pictures'][view], b['scenes'][label]['pictures'][view])['mean'], 2)
        print('    画面 %s：关对关 %s，开对关 %s' % (view, [m(a, b) for a, b in itertools.combinations(off, 2)], [m(a, b) for a in off for b in on]))
print('\n会话', runs[0]['folder'])
