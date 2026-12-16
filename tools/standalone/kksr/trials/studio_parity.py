"""One Studio scene loaded and shot (2026-11-18, the reload leak fix's third parity group: the 33-person scene shares the most
materials, where letting go too early would show). Run it from each checkout for an A/B (old / new build, alternating).

    python tools/standalone/kksr/trials/studio_parity.py [scene]     # default Official/koikatu_cs0006226.png (33 people)

A fresh Studio instance (heavy tier); the scene loaded through the bot, settled; the default picture (its own camera) and a
light probe dump (L1). Prints the folder; saved: <session>/studio_parity.json {picture, dump, seconds}.
"""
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
from reference import request  # noqa: E402

scene = sys.argv[1] if len(sys.argv) > 1 else 'Official/koikatu_cs0006226.png'
SECTIONS = ['cameras', 'lights', 'environment', 'globals']  # light: a full dump of 33 characters froze a studio window (11-17)
s = Session(load='heavy', idle=600, fast=True, studio=True).start()
folder = s.folder
with HBot(session=s, caps=['config'], name='studio_parity') as h:
    t = time.time()
    h.studio_scene(scene, settle=10)
    secs = round(time.time() - t, 1)
    time.sleep(4)
    r = h.shots('sp', shots='none')
    pic = [os.path.join(folder, p) for p in r.get('pictures', []) if p.endswith('.png') and '_dbg_' not in p][-1]
    dump = os.path.join(folder, 'dump')
    request(folder, 'request', {'id': 'dump', 'out': dump, 'thumb': 64, 'maxSeconds': 300, 'sections': SECTIONS}, timeout=1200)
s.close()
with open(os.path.join(folder, 'studio_parity.json'), 'w', encoding='utf-8') as f:
    json.dump({'scene': scene, 'seconds': secs, 'picture': pic, 'dump': dump}, f, ensure_ascii=False, indent=1)
print('folder', folder, 'seconds', secs, 'picture', pic)
