"""The bridge's eye set at once during the host's settle (_KKSU_EyeSnap, 2026-11-18): do reloads of one scene come out at the
same exposure with it, and how far apart without?

    python tools/standalone/kksr/trials/eye_snap_check.py [rounds]

One session, minshuku outside with 4 characters; per round (default 4) one load for each arm, in turns (on off, off on, ...):
  scene(settle=0) -> host settle(eyeSnap=1 or 0) -> hold -> host settle(same) -> the fixed view (pershot=0)
The exposure the bridge shows at the picture (BotStats eyeEv, eyeTargetEv; the picture's record) and the pictures: within each
arm, every pair. Results: <session>/eye_snap.json and printed.
"""
import itertools
import json
import os
import statistics
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402
from assemble import host  # noqa: E402
import parity  # noqa: E402

rounds = int(sys.argv[1]) if len(sys.argv) > 1 else 4
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
runs, view = [], None
with Bot(session=s, caps=['config'], name='eyesnap') as b:
    for r in range(rounds):
        for arm in (('on', 'off') if r % 2 == 0 else ('off', 'on')):
            name = '%s%d' % (arm, r + 1)
            b.scene(name, member=reference._members(4), settle=0, staybefore=4, **reference.MINSHUKU)
            snap = 1 if arm == 'on' else 0
            first = host(folder, 'settle', eyeSnap=snap)
            request(folder, 'stage', HOLD)
            second = host(folder, 'settle', eyeSnap=snap)
            if view is None:
                loc = b.locate(0)
                view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
            shot = b.shots(name, shots='none', views=view, groupviews='', portraits='', pershot=0)
            pic = [p for p in shot.get('pictures', []) if p.endswith('.png') and 'fixed' in p][-1]
            with open(os.path.join(folder, os.path.splitext(pic)[0] + '.json'), encoding='utf-8') as f:
                rec = json.load(f)
            eye = {k: v for k, v in (rec.get('stats', {}).get('KKS_RTBridge', {}) or {}).items() if k.startswith('eye')}
            runs.append({'name': name, 'arm': arm, 'picture': os.path.join(folder, pic), 'exposure': rec.get('exposure'), 'eye': eye,
                         'settleSeconds': [first['seconds'], second['seconds']]})
            print(name, 'settle %.1f + %.1f s' % (first['seconds'], second['seconds']), 'exposure', rec.get('exposure'), eye, flush=True)
            request(folder, 'stage', {'id': 'letgo', 'hold': False})
            b.title()
s.close()
out = {'runs': runs}
for arm in ('on', 'off'):
    xs = [x for x in runs if x['arm'] == arm]
    pairs = [parity.picture_diff(a['picture'], b['picture']) for a, b in itertools.combinations(xs, 2)]
    out[arm] = {'stops between pictures [median, max]': [round(statistics.median(abs(d.get('exposure_stops') or 0) for d in pairs), 3),
                                                          round(max(abs(d.get('exposure_stops') or 0) for d in pairs), 3)],
                'mean difference [median, max]': [round(statistics.median(d['mean'] for d in pairs), 2), round(max(d['mean'] for d in pairs), 2)],
                'settle seconds median': round(statistics.median(sum(x['settleSeconds']) for x in xs), 1)}
with open(os.path.join(folder, 'eye_snap.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for arm in ('on', 'off'):
    print(arm, json.dumps(out[arm], ensure_ascii=False))
print('folder', folder)
