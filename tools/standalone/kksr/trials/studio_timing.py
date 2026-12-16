"""WP9 9F: where a Studio scene's load goes (2026-11-18): the probe's timers over one studio_scene.

    python tools/standalone/kksr/trials/studio_timing.py [scene]     # default Official/koikatu_cs0006226.png (33 people)

A fresh Studio instance (heavy tier), the timers reset, the scene loaded through the bot, the timers read. Printed: the load's
seconds and every timed method over 300 ms (first and last time it ran, from the reset). Saved: <session>/studio_timing.json.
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
TREE_OFF = len(sys.argv) > 2 and sys.argv[2] == 'treeoff'  # the workspace tree's root inactive during the load (host studioTree)
s = Session(load='heavy', idle=600, fast=True, studio=True).start()
folder = s.folder
with HBot(session=s, caps=['config'], name='studio_timing') as h:
    request(folder, 'request', {'id': 'reset', 'out': os.path.join(folder, 'probe_reset'), 'sections': ['timing'], 'reset': True})
    from assemble import host
    t = time.time()
    if TREE_OFF:
        host(folder, 'studioTree', active=0)
    h.studio_scene(scene, settle=10)
    if TREE_OFF:
        back = host(folder, 'studioTree', active=1)
        print('tree back on in %.3f s (%d nodes)' % (back['seconds'], back['children']), flush=True)
    secs = round(time.time() - t, 1)
    request(folder, 'request', {'id': 'timing', 'out': os.path.join(folder, 'probe_timing'), 'sections': ['timing']}, timeout=600)
s.close()
with open(os.path.join(folder, 'probe_timing', 'timing.json'), encoding='utf-8') as f:
    tm = json.load(f)
tm = tm.get('timing', tm)
rows = sorted([m for m in tm['methods'] if m['ms'] > 300], key=lambda m: -m['ms'])
print('scene %s: %.1f s' % (scene, secs))
for m in rows:
    print('%8.0f ms %6d  %6.1f-%6.1f s  %s' % (m['ms'], m['calls'], m.get('firstS', 0), m.get('lastS', 0), m['method'][:100]))
print('missing', tm.get('missing'))
with open(os.path.join(folder, 'studio_timing.json'), 'w', encoding='utf-8') as f:
    json.dump({'scene': scene, 'seconds': secs, 'methods': rows}, f, ensure_ascii=False, indent=1)
print('folder', folder)
