"""An instance switch off against on over the four complete cards (2026-11-18; the condition for Material Editor's
one-pixel normal check: parity on 4 complete cards and the 33-person studio scene).

    python tools/standalone/kksr/trials/cards_parity.py <VARIABLE> [rounds]    # sessions <VARIABLE>=0 / =1 in turns (2 rounds:
                                                                                # off, on, on, off)

Each session: a fresh instance on the beach; the look bench's four cards one after another (each in the outfit it is checked
in: Vulpisfoglia swimsuit, 黍 outfit 4, 庄方宜 outfit 4, 安洁莉娜 swimsuit), each held and shot whole (front) and its face
from a fixed camera. Per card and view: off/off (the floor) against on/off, mean of the largest channel difference and P99.
The run's log lines of the switch (KKSR Host: ...) printed. Results in <first session>/cards_parity_<VARIABLE>.json.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import itertools
import json
import os
import sys
import time

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
from reference import request  # noqa: E402

VAR = sys.argv[1]
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 2
CHARA = kks_paths.card()
CARDS = [('Vulpisfoglia', '2026-10新增/Vulpisfoglia.png', 1), ('黍', '2026-10新增/黍/黍_G整合包.png', 4),
         ('庄方宜', '2026-10新增/庄方宜/庄方宜01.png', 4), ('安洁莉娜', '2026-10新增/Koikatu_F_20260222124051149_安洁莉娜.png', 1)]


def one(arm):
    os.environ[VAR] = '1' if arm == 'on' else '0'
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    pictures = {}
    t0 = time.time()
    with Bot(session=s, caps=['config'], name='cards_parity') as b:
        for i, (name, card, outfit) in enumerate(CARDS):
            path = os.path.join(CHARA, card.replace('/', os.sep))
            if i == 0:
                b.scene('cp', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(path, outfit)], settle=6)
            else:
                b.member(0, path, outfit=outfit)
                time.sleep(4)
            request(folder, 'stage', {'id': 'hold_%d' % i, 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False})
            time.sleep(3)
            loc = b.locate(0)
            face = Bot.view('fixedface', loc['eyes'], loc['front'], 0.45, -20, 0.03)
            r = b.shots('cp%d' % i, shots='group', groupviews='front', views=face, portraits='', steady=6)
            pics = [p for p in r.get('pictures', []) if p.endswith('.png') and '_dbg_' not in p and '_again' not in p]
            pictures[name] = {('face' if 'fixedface' in p else 'whole'): os.path.join(folder, p) for p in pics}
            request(folder, 'stage', {'id': 'letgo_%d' % i, 'hold': False})
        b.title()
    s.close()
    log = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read().splitlines()
    host = [l for l in log if 'KKSR Host: ' in l and ('normal check' in l or 'BC7 cache' in l or 'VERIFY' in l)]
    return {'arm': arm, 'folder': folder, 'seconds': round(time.time() - t0, 1), 'pictures': pictures, 'log': host[-4:]}


def diff(x, y):
    A = np.asarray(Image.open(x).convert('RGB')).astype(np.float32)
    B = np.asarray(Image.open(y).convert('RGB')).astype(np.float32)
    d = np.abs(A - B).max(axis=2)
    return round(float(d.mean()), 2), float(np.percentile(d, 99))


runs = []
for r in range(rounds):
    for arm in (('off', 'on') if r % 2 == 0 else ('on', 'off')):
        runs.append(one(arm))
        print(arm, runs[-1]['seconds'], 's', runs[-1]['log'][-2:], flush=True)
OFF = [x for x in runs if x['arm'] == 'off']
ON = [x for x in runs if x['arm'] == 'on']
table = {}
for name, _, _ in CARDS:
    for view in ('whole', 'face'):
        try:
            floor = [diff(a['pictures'][name][view], b['pictures'][name][view]) for a, b in itertools.combinations(OFF, 2)]
            cross = [diff(a['pictures'][name][view], b['pictures'][name][view]) for a in OFF for b in ON]
        except KeyError:
            continue
        table[name + ' ' + view] = {'floor': floor, 'on/off': cross,
                                    'within': max(c[0] for c in cross) <= max(f[0] for f in floor) * 1.25 + 0.3}
        print(name, view, 'floor', floor, 'on/off', cross, flush=True)
with open(os.path.join(runs[0]['folder'], 'cards_parity_%s.json' % VAR), 'w', encoding='utf-8') as f:
    json.dump({'runs': runs, 'table': table}, f, ensure_ascii=False, indent=1)
