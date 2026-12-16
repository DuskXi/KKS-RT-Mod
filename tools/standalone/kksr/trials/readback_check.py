"""The bridge's asynchronous read-backs (2026-11-18, WP9 9E item 2: a room material's texture mean, the skin colour).

    python tools/standalone/kksr/trials/readback_check.py verify [members]        # KKSR_VERIFY=1: both reads, compared (BotStats
                                                                                  # readbacksVerified / readbacksDiffer)
    python tools/standalone/kksr/trials/readback_check.py ab [members] [rounds]   # off = KKSR_SYNC_READBACK=1 (the old waiting
                                                                                  # read), on = asynchronous

Each session: a fresh instance, minshuku outside with <members> characters (4), held, the fixed view, a light probe dump (L1),
the load's timers (ReadPixels). ab: the scene's seconds and ReadPixels' side by side; L1 and pictures off/off (the floor)
against on/off. Results printed and in <first session>/readback_check_<mode>.json.
"""
import itertools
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
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402
import parity  # noqa: E402

mode = sys.argv[1] if len(sys.argv) > 1 else 'verify'
members = int(sys.argv[2]) if len(sys.argv) > 2 else 4
rounds = int(sys.argv[3]) if len(sys.argv) > 3 else 2
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
TIMED = ('UnityEngine.Texture2D::ReadPixels', 'IsUncompressedNormalMap')


def one(arm, verify=False):
    if arm == 'on':
        os.environ.pop('KKSR_SYNC_READBACK', None)
    else:
        os.environ['KKSR_SYNC_READBACK'] = '1'
    if verify:
        os.environ['KKSR_VERIFY'] = '1'
    else:
        os.environ.pop('KKSR_VERIFY', None)
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    with Bot(session=s, caps=['config'], name='readback_check') as b:
        request(folder, 'request', {'id': 'reset', 'out': os.path.join(folder, 'probe_reset'), 'sections': ['timing'], 'reset': True})
        t = time.time()
        b.scene('ar', member=reference._members(members), settle=12, staybefore=4, **reference.MINSHUKU)
        secs = round(time.time() - t, 1)
        request(folder, 'request', {'id': 'timing', 'out': os.path.join(folder, 'probe_timing'), 'sections': ['timing']})
        request(folder, 'stage', HOLD)
        time.sleep(4)
        loc = b.locate(0)
        view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)
        shot = b.shots('ar', shots='none', views=view)
        pic = [p for p in shot.get('pictures', []) if p.endswith('.png') and 'fixed' in p][-1]
        dump = os.path.join(folder, 'dump')
        request(folder, 'request', {'id': 'dump', 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
        request(folder, 'stage', {'id': 'letgo', 'hold': False})
        b.title()
    s.close()
    with open(os.path.join(folder, 'probe_timing', 'timing.json'), encoding='utf-8') as f:
        tm = json.load(f)
    tm = tm.get('timing', tm)
    timed = {}
    for key in TIMED:
        ms = sum(m['ms'] for m in tm['methods'] if key in m['method'])
        calls = sum(m['calls'] for m in tm['methods'] if key in m['method'])
        timed[key.split('::')[-1]] = [round(ms), calls]
    counts = None
    picture = os.path.join(folder, pic)
    for p in (picture + '.json', os.path.splitext(picture)[0] + '.json'):
        if os.path.exists(p):
            with open(p, encoding='utf-8') as f:
                rec = json.load(f)
            st = (rec.get('stats') or {}).get('KKS_RTBridge') or {}
            counts = {k: st.get(k) for k in ('readbacksPending', 'readbacksVerified', 'readbacksDiffer')}
            break
    log = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read()
    bad = [l for l in log.splitlines() if 'VERIFY the mean' in l or 'not read back' in l or 'not asked' in l or 'VERIFY skin' in l]
    return {'arm': arm, 'verify': verify, 'folder': folder, 'seconds': secs, 'timed': timed, 'readbacks': counts, 'problems': bad[:20],
            'picture': picture, 'dump': dump}


runs = []
if mode == 'verify':
    runs.append(one('on', verify=True))
    print(json.dumps(runs[-1], ensure_ascii=False, indent=1))
else:
    for r in range(rounds):
        for arm in (('off', 'on') if r % 2 == 0 else ('on', 'off')):
            runs.append(one(arm))
            x = runs[-1]
            print(arm, 'scene %.1f s' % x['seconds'], json.dumps(x['timed']), json.dumps(x['readbacks']), x['problems'][:3], flush=True)
    OFF = [x for x in runs if x['arm'] == 'off']
    ON = [x for x in runs if x['arm'] == 'on']
    allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
    dumps = {x['folder']: parity.load_dump(x['dump']) for x in runs}
    ff = [parity.compare_dumps(dumps[a['folder']], dumps[b['folder']], allow) for a, b in itertools.combinations(OFF, 2)]
    nf = [parity.compare_dumps(dumps[a['folder']], dumps[b['folder']], allow) for a in OFF for b in ON]
    floor = set(k['key'] for r in ff for k in r['items'])
    only = sorted(set(k['key'] for r in nf for k in r['items']) - floor)
    out = {'seconds': {a: [x['seconds'] for x in runs if x['arm'] == a] for a in ('off', 'on')},
           'ReadPixels ms': {a: [x['timed']['ReadPixels'][0] for x in runs if x['arm'] == a] for a in ('off', 'on')},
           'L1 off/off': [r['differences'] for r in ff], 'L1 on/off': [r['differences'] for r in nf], 'L1 only on/off': only[:60],
           'pictures off/off': [round(parity.picture_diff(a['picture'], b['picture'])['mean'], 2) for a, b in itertools.combinations(OFF, 2)],
           'pictures on/off': [round(parity.picture_diff(a['picture'], b['picture'])['mean'], 2) for a in OFF for b in ON]}
    for k, v in out.items():
        print(k, json.dumps(v, ensure_ascii=False)[:1200])
    runs.append({'summary': out})
with open(os.path.join(runs[0]['folder'], 'readback_check_%s.json' % mode), 'w', encoding='utf-8') as f:
    json.dump({'runs': runs}, f, ensure_ascii=False, indent=1)
