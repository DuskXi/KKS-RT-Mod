"""The reload leak fix's third acceptance (2026-11-18): a character crossing maps alive keeps Graphics Port's
changes. One session: minshuku outside with 4 characters, the first one's face shot from a fixed camera; through a door to the
lobby (gomap, the group comes along as the game does), the face shot again. Run once with the fixed Graphics Port
(KKSR_GP_BIN=<its bin>) and once with the test copy's; the face after the map change compared between the two, and the log's
Graphics Port let-go lines during the map change printed (a living character's materials must not be among them).

    python tools/standalone/kksr/trials/gp_cross_map.py [gp_bin]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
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
os.environ['KKSR_RESIDENT'] = '0'
os.environ['KKSR_ASSET_REPEAT'] = '0'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402

HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}


def one(gp):
    if gp:
        os.environ['KKSR_GP_BIN'] = gp
    else:
        os.environ.pop('KKSR_GP_BIN', None)
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    log = os.path.join(s.instance, 'output_log.txt')
    pics = {}
    with Bot(session=s, caps=['config'], name='gp_cross_map') as b:
        b.scene('gx', member=reference._members(4), settle=8, **reference.MINSHUKU)
        for label in ('before', 'after'):
            if label == 'after':
                mark = sum(1 for _ in open(log, encoding='utf-8', errors='replace'))
                b.gomap(mapmatch='MinsyukuLobby', settle=8)
            request(folder, 'stage', dict(HOLD, id='hold_' + label))
            time.sleep(3)
            loc = b.locate(0)
            face = Bot.view('fixedface', loc['eyes'], loc['front'], 0.45, -20, 0.03)
            r = b.shots('gx_' + label, shots='none', views=face)
            pics[label] = [os.path.join(folder, p) for p in r.get('pictures', []) if p.endswith('.png') and 'fixedface' in p][-1]
            request(folder, 'stage', {'id': 'letgo_' + label, 'hold': False})
        lines = open(log, encoding='utf-8', errors='replace').read().splitlines()[mark:]
        b.title()
    s.close()
    letgo = [l for l in lines if 'Let go:' in l]
    return {'gp': gp, 'folder': folder, 'pictures': pics, 'letGoDuringMapChange': letgo}


def diff(x, y):
    import numpy as np
    from PIL import Image
    A = np.asarray(Image.open(x).convert('RGB')).astype(np.float32)
    B = np.asarray(Image.open(y).convert('RGB')).astype(np.float32)
    d = np.abs(A - B).max(axis=2)
    return round(float(d.mean()), 2), float(np.percentile(d, 99))


gp = sys.argv[1] if len(sys.argv) > 1 else kks_paths.notes(r'KKS_GraphicsPort\bin')
fixed = one(gp)
old = one(None)
fixed2 = one(gp)
out = {'fixed': fixed, 'old': old, 'fixed2': fixed2,
       'after: fixed vs old': diff(fixed['pictures']['after'], old['pictures']['after']),
       'after: fixed vs fixed (floor)': diff(fixed['pictures']['after'], fixed2['pictures']['after']),
       'before: fixed vs old': diff(fixed['pictures']['before'], old['pictures']['before'])}
for k in ('after: fixed vs old', 'after: fixed vs fixed (floor)', 'before: fixed vs old'):
    print(k, out[k])
print('let-go lines during the map change (fixed):', fixed['letGoDuringMapChange'][:5])
with open(os.path.join(fixed['folder'], 'gp_cross_map.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
