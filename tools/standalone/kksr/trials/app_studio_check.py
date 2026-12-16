"""WP9 第二步：我们自己的程序跑 Studio（KKSRStudio.exe，KKSR_APP=1）对原来的 CharaStudio.exe（KKSR_APP=0）。

    python tools/standalone/kksr/trials/app_studio_check.py [轮数] [场景]   # 默认 2 轮，Official/koikatu_cs0005956.png

每轮关、开各一局（顺序交替），每局一个新的 Studio 实例（fastest 档）：载入场景、等稳定、拍场景自带的机位、轻量数据导出。
报告：插件数（BepInEx 的 Loading [..]）、报错数、启动到可用和载入场景的用时、画面差（开对关 / 同组之间）、
只在开对关里出现的数据差异类。结果：<第一局的会话>/app_studio_check.json。
"""
import itertools
import json
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
sys.stdout.reconfigure(encoding='utf-8')
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from reference import request  # noqa: E402
import parity  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 2
scene = sys.argv[2] if len(sys.argv) > 2 else 'Official/koikatu_cs0005956.png'
SECTIONS = ['cameras', 'lights', 'environment', 'globals']


def one(arm):
    os.environ['KKSR_APP'] = '1' if arm == '开' else '0'
    t0 = time.time()
    s = Session(load='light', idle=600, fast=True, studio=True, tier='fastest').start()
    up = round(time.time() - t0, 1)
    folder = s.folder
    with HBot(session=s, caps=['config'], name='app_studio') as h:
        t = time.time()
        h.studio_scene(scene, settle=10)
        secs = round(time.time() - t, 1)
        time.sleep(4)
        r = h.shots('as', shots='none')
        pic = [os.path.join(folder, p) for p in r.get('pictures', []) if p.endswith('.png') and '_dbg_' not in p][-1]
        dump = os.path.join(folder, 'dump')
        request(folder, 'request', {'id': 'dump', 'out': dump, 'thumb': 64, 'maxSeconds': 300, 'sections': SECTIONS}, timeout=1200)
    s.close()
    log = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read()
    plugins = len(re.findall(r'^\[Info\s*:\s*BepInEx\] Loading \[', log, re.M))
    errors = [l for l in log.splitlines() if l.startswith('[Error')]
    app = [l for l in log.splitlines() if 'KKSR App' in l]
    x = {'arm': arm, 'folder': folder, 'startup': up, 'scene': secs, 'plugins': plugins, 'errors': len(errors),
         'errorLines': errors[:5], 'app': app[:2], 'picture': pic, 'dump': dump}
    print('%s：启动 %.1f 秒，载入场景 %.1f 秒，插件 %d 个，报错 %d 条 %s' % (arm, up, secs, plugins, len(errors), app[:1]), flush=True)
    return x


runs = []
for r in range(rounds):
    for arm in (('关', '开') if r % 2 == 0 else ('开', '关')):
        runs.append(one(arm))
        with open(os.path.join(runs[0]['folder'], 'app_studio_check.json'), 'w', encoding='utf-8') as f:
            json.dump(runs, f, ensure_ascii=False, indent=1)
off, on = [x for x in runs if x['arm'] == '关'], [x for x in runs if x['arm'] == '开']
pd = lambda a, b: round(parity.picture_diff(a['picture'], b['picture'])['mean'], 2)  # noqa: E731
same = [pd(a, b) for g in (off, on) for a, b in itertools.combinations(g, 2)]
cross = [pd(a, b) for a in off for b in on]
allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
dumps = {x['folder']: parity.load_dump(x['dump']) for x in runs}
keys = lambda a, b: set(i['key'] for i in parity.compare_dumps(dumps[a['folder']], dumps[b['folder']], allow)['items'])  # noqa: E731
floor = set().union(*[keys(a, b) for g in (off, on) for a, b in itertools.combinations(g, 2)])
only = sorted(set().union(*[keys(a, b) for a in off for b in on]) - floor)
print('\n场景', scene)
print('启动到可用（秒）：关 %s，开 %s' % ([x['startup'] for x in off], [x['startup'] for x in on]))
print('载入场景（秒）：关 %s，开 %s' % ([x['scene'] for x in off], [x['scene'] for x in on]))
print('插件数：关 %s，开 %s；报错数：关 %s，开 %s' % ([x['plugins'] for x in off], [x['plugins'] for x in on],
                                       [x['errors'] for x in off], [x['errors'] for x in on]))
print('画面差：开对关 %s，同组之间 %s' % (cross, same))
print('只在开对关里出现的数据差异 %d 条：%s' % (len(only), only[:12]))
print('会话', runs[0]['folder'])
