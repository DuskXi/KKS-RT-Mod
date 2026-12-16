"""The reload leak fix's second parity group (2026-11-18): materials let go too early would show after an outfit
change as missing textures, white materials or the old shader back. Minshuku outside with 4 characters:

    python tools/standalone/kksr/trials/outfit_parity.py

  kept   one session: loaded in outfit 1, then the group's outfits changed 0, 1, 0, 1, 0, 1 (bot.outfit) - after each, held and
         the fixed view shot (the first character's front, 2.4 m)
  fresh  four sessions: loaded straight in outfit 1, outfit 0, outfit 1, outfit 0 - the same view shot
Per change: the kept picture against the fresh ones of that outfit, next to fresh against fresh (the floor). A main-game kept
scene, not an H scene (the bot's H scene would not load on the map this check used in jump_check). Saved: <kept
session>/outfit_parity.json.
"""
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
os.environ.setdefault('KKSR_RESIDENT', '0')
os.environ.setdefault('KKSR_ASSET_REPEAT', '0')
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402

HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}


def members(outfit):
    return [(c, outfit) for c, _ in reference._members(4)]


def shoot(b, folder, name, view=None):
    request(folder, 'stage', dict(HOLD, id='hold_' + name))
    time.sleep(3)
    if view is None:
        loc = b.locate(0)
        view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
    r = b.shots(name, shots='none', views=view)
    request(folder, 'stage', {'id': 'letgo_' + name, 'hold': False})
    return [os.path.join(folder, p) for p in r.get('pictures', []) if p.endswith('.png') and 'fixed' in p][-1], view


def diff(x, y):
    A = np.asarray(Image.open(x).convert('RGB')).astype(np.float32)
    B = np.asarray(Image.open(y).convert('RGB')).astype(np.float32)
    d = np.abs(A - B).max(axis=2)
    return round(float(d.mean()), 2), float(np.percentile(d, 99))


out = {'kept': [], 'fresh': {0: [], 1: []}}
s = Session(load='light', idle=300, fast=True).start()
kept_folder = s.folder
with Bot(session=s, caps=['config'], name='outfit_parity') as b:
    b.scene('op', member=members(1), settle=8, **reference.MINSHUKU)
    pic, view = shoot(b, s.folder, 'op_start')
    out['view'] = view
    out['kept'].append({'outfit': 1, 'change': 0, 'picture': pic})
    for i, outfit in enumerate((0, 1, 0, 1, 0, 1)):
        b.outfit(outfit)
        time.sleep(4)
        pic, _ = shoot(b, s.folder, 'op_c%d' % (i + 1), view)
        out['kept'].append({'outfit': outfit, 'change': i + 1, 'picture': pic})
        print('change', i + 1, 'outfit', outfit, flush=True)
    b.title()
s.close()
for outfit in (1, 0, 1, 0):
    s = Session(load='light', idle=300, fast=True).start()
    with Bot(session=s, caps=['config'], name='outfit_parity_fresh') as b:
        b.scene('of', member=members(outfit), settle=8, **reference.MINSHUKU)
        pic, _ = shoot(b, s.folder, 'of%d' % outfit, out['view'])
        out['fresh'][outfit].append(pic)
        b.title()
    s.close()
    print('fresh outfit', outfit, flush=True)
rows = []
for k in out['kept']:
    fresh = out['fresh'][k['outfit']]
    rows.append({'change': k['change'], 'outfit': k['outfit'], 'kept/fresh': [diff(k['picture'], f) for f in fresh],
                 'floor fresh/fresh': [diff(a, c) for a, c in itertools.combinations(fresh, 2)]})
    print(rows[-1], flush=True)
out['rows'] = rows
with open(os.path.join(kept_folder, 'outfit_parity.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
