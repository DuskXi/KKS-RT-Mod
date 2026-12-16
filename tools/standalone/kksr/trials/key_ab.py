"""A bot scene key off against on (2026-11-18, WP9: worldcache, preload ...): the main game's scene with the key =0 and =1.

    python tools/standalone/kksr/trials/key_ab.py <key> [rounds] [characters]

One session (a first scene to warm up); then rounds (default 3) of each, in turns: <key>=0 (as before) and <key>=1:
minshuku outside with N characters (default 4), held, the fixed view,
a light probe dump (L1: cameras, lights, environment, globals, characters, game). The scene's seconds side by side; L1
file/file (the floor) against cache/file; the pictures likewise. Results: <session>/world_cache.json and printed.
"""
import itertools
import json
import os
import statistics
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
from reference import request  # noqa: E402
import parity  # noqa: E402

KEY = sys.argv[1]
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 3
count = int(sys.argv[3]) if len(sys.argv) > 3 else 4
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs, view = [], None
with Bot(session=s, caps=['config'], name='key_ab_' + KEY) as b:
    b.scene('first', member=reference._members(count), settle=12, staybefore=4, **reference.MINSHUKU)  # warms up
    b.title()
    for r in range(rounds):
        for arm in (('file', 'cache') if r % 2 == 0 else ('cache', 'file')):
            name = '%s%d' % (arm, r + 1)
            t = time.time()
            b.scene(name, member=reference._members(count), settle=12, staybefore=4, **{KEY: 0 if arm == 'file' else 1}, **reference.MINSHUKU)
            secs = round(time.time() - t, 1)
            request(folder, 'stage', HOLD)
            time.sleep(4)
            if view is None:
                loc = b.locate(0)
                view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
            shot = b.shots(name, shots='none', views=view)
            pic = [p for p in shot.get('pictures', []) if p.endswith('.png') and 'fixed' in p][-1]
            dump = os.path.join(folder, 'dump_' + name)
            request(folder, 'request', {'id': 'd' + name, 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
            request(folder, 'stage', {'id': 'letgo', 'hold': False})
            runs.append({'name': name, 'arm': arm, 'seconds': secs, 'picture': os.path.join(folder, pic), 'dump': dump})
            print(name, 'scene %.1f s' % secs, flush=True)
            b.title()
s.close()
F = [x for x in runs if x['arm'] == 'file']
C = [x for x in runs if x['arm'] == 'cache']
allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
dumps = {x['name']: parity.load_dump(x['dump']) for x in runs}
ff = [parity.compare_dumps(dumps[a['name']], dumps[b['name']], allow) for a, b in itertools.combinations(F, 2)]
cf = [parity.compare_dumps(dumps[a['name']], dumps[b['name']], allow) for a in F for b in C]
floor_keys = set(k['key'] for r in ff for k in r['items'])
only = sorted(set(k['key'] for r in cf for k in r['items']) - floor_keys)
pf = [parity.picture_diff(a['picture'], b['picture']) for a, b in itertools.combinations(F, 2)]
pc = [parity.picture_diff(a['picture'], b['picture']) for a in F for b in C]
out = {'scene seconds': {a: [x['seconds'] for x in runs if x['arm'] == a] for a in ('file', 'cache')},
       'L1 file/file differences': [r['differences'] for r in ff], 'L1 cache/file differences': [r['differences'] for r in cf],
       'L1 keys only in cache/file': only[:80], 'pictures file/file mean': [round(d['mean'], 2) for d in pf],
       'pictures cache/file mean': [round(d['mean'], 2) for d in pc]}
with open(os.path.join(folder, 'key_ab_%s.json' % KEY), 'w', encoding='utf-8') as f:
    json.dump(dict(out, runs=runs), f, ensure_ascii=False, indent=1)
for k, v in out.items():
    print(k, json.dumps(v, ensure_ascii=False)[:1500])
print('folder', folder)
