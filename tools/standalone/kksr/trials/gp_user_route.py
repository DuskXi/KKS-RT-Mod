"""GP 相机栈：模拟用户路线（12-11）。标题停 12 s → 主游戏 → 标题 → 主游戏 → 自由 H；每台相机的组件清单和顺序，
以及日志里 GP 的 Reordered 出现在哪个场景之后。

    python tools/standalone/kksr/trials/gp_user_route.py [标题停留秒数]
"""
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
from kksbot.h import HBot  # noqa: E402
import reference  # noqa: E402
from reference import request, CARD  # noqa: E402
import parity  # noqa: E402

stay = float(sys.argv[1]) if len(sys.argv) > 1 else 12
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
dumps = []


def cams(name):
    out = os.path.join(folder, 'cam_' + name)
    request(folder, 'request', {'id': 'cam' + name, 'out': out, 'thumb': 0, 'maxSeconds': 60, 'sections': ['cameras']}, timeout=300)
    dumps.append((name, out))


with HBot(session=s, caps=['config'], name='gp_user_route') as h:
    time.sleep(stay)
    cams('title')
    for i in range(2):
        h.scene('A%d' % i, member=reference._members(1), settle=12, staybefore=4, **reference.MINSHUKU)
        cams('action%d' % i)
        h.title()
    h.hscene('H', heroine=CARD, outfit=1, timezone=1, settle=12, ready=1)
    cams('h')
s.close()

print('标题停留 %.0f s' % stay)
for name, out in dumps:
    flat = parity.flatten(parity.load_dump(out))
    by_cam = {}
    for k, v in flat.items():
        if '.components[' in k and k.endswith('].type'):
            cam = k.split('.components[')[0]
            idx = int(k.split('.components[')[1].split(']')[0])
            by_cam.setdefault(cam, {})[idx] = v.split('.')[-1]
    for cam, comps in by_cam.items():
        order = [comps[i] for i in sorted(comps)]
        if len(order) < 8:
            continue
        pp = order.index('PostProcessLayer') if 'PostProcessLayer' in order else -1
        extra = [c for c in ('Fsr3UpscalerImageEffectHelper', 'LuxWater_UnderWaterRendering', 'FilmGrain') if c in order]
        print('  %-8s %-60s 组件 %d 个，PostProcessLayer 在第 %d 位，全套标志 %s' % (name, cam[-60:], len(order), pp, extra))
log = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read().splitlines()
marks = [(i, l) for i, l in enumerate(log) if 'Reordered PostProcessLayer' in l or 'render bot: title reached' in l or '====' in l and 'render bot' in l
         or 'KKS Scene Loaded' in l]
print('日志顺序：')
for i, l in marks:
    print('  %d: %s' % (i + 1, l[:130]))
print('会话目录', folder)
