"""WP9 9E: asset repeats answered from the first call (host Loader/AssetRepeat.cs, 2026-11-18).

    python tools/standalone/kksr/trials/asset_repeat_check.py verify          # one session, KKSR_VERIFY=1: every repeat compared
    python tools/standalone/kksr/trials/asset_repeat_check.py ab [rounds]     # sessions off / on in turns (default 3 each)

Each session: a fresh instance, minshuku outside with 4 characters, held, the fixed view, a light probe dump (L1), the load's
timers (AssetBundle.LoadAsset and the rest). ab: the scene's seconds and LoadAsset's side by side; L1 and pictures off/off
(the floor) against on/off. Results: <first session>/asset_repeat_<mode>.json and printed.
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
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402
import parity  # noqa: E402

mode = sys.argv[1] if len(sys.argv) > 1 else 'verify'
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 3
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}


def one(arm, verify=False):
    os.environ['KKSR_ASSET_REPEAT'] = '1' if arm == 'on' else '0'
    if verify:
        os.environ['KKSR_VERIFY'] = '1'
    else:
        os.environ.pop('KKSR_VERIFY', None)
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    with Bot(session=s, caps=['config'], name='assetrepeat') as b:
        request(folder, 'request', {'id': 'reset', 'out': os.path.join(folder, 'probe_reset'), 'sections': ['timing'], 'reset': True})
        t = time.time()
        b.scene('ar', member=reference._members(4), settle=12, staybefore=4, **reference.MINSHUKU)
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
    la = sum(m['ms'] for m in tm['methods'] if m['method'].startswith('UnityEngine.AssetBundle::LoadAsset('))
    calls = sum(m['calls'] for m in tm['methods'] if m['method'].startswith('UnityEngine.AssetBundle::LoadAsset('))
    log = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read()
    lines = [l for l in log.splitlines() if 'asset repeat' in l]
    return {'arm': arm, 'folder': folder, 'seconds': secs, 'loadAssetMs': round(la), 'loadAssetCalls': calls,
            'picture': os.path.join(folder, pic), 'dump': dump, 'log': lines[-3:]}


runs = []
if mode == 'verify':
    runs.append(one('on', verify=True))
    print(json.dumps(runs[-1], ensure_ascii=False, indent=1))
else:
    for r in range(rounds):
        for arm in (('off', 'on') if r % 2 == 0 else ('on', 'off')):
            runs.append(one(arm))
            x = runs[-1]
            print(arm, 'scene %.1f s, LoadAsset %d ms in %d calls' % (x['seconds'], x['loadAssetMs'], x['loadAssetCalls']), x['log'][-1:] if x['log'] else '', flush=True)
    OFF = [x for x in runs if x['arm'] == 'off']
    ON = [x for x in runs if x['arm'] == 'on']
    allow = parity.load_allow(os.path.join(KKSR, 'parity_allow.json'))
    dumps = {x['folder']: parity.load_dump(x['dump']) for x in runs}
    ff = [parity.compare_dumps(dumps[a['folder']], dumps[b['folder']], allow) for a, b in itertools.combinations(OFF, 2)]
    nf = [parity.compare_dumps(dumps[a['folder']], dumps[b['folder']], allow) for a in OFF for b in ON]
    floor = set(k['key'] for r in ff for k in r['items'])
    only = sorted(set(k['key'] for r in nf for k in r['items']) - floor)
    out = {'seconds': {a: [x['seconds'] for x in runs if x['arm'] == a] for a in ('off', 'on')},
           'LoadAsset ms': {a: [x['loadAssetMs'] for x in runs if x['arm'] == a] for a in ('off', 'on')},
           'L1 off/off': [r['differences'] for r in ff], 'L1 on/off': [r['differences'] for r in nf], 'L1 only on/off': only[:60],
           'pictures off/off': [round(parity.picture_diff(a['picture'], b['picture'])['mean'], 2) for a, b in itertools.combinations(OFF, 2)],
           'pictures on/off': [round(parity.picture_diff(a['picture'], b['picture'])['mean'], 2) for a in OFF for b in ON]}
    for k, v in out.items():
        print(k, json.dumps(v, ensure_ascii=False)[:1200])
with open(os.path.join(runs[0]['folder'], 'asset_repeat_%s.json' % mode), 'w', encoding='utf-8') as f:
    json.dump({'runs': runs}, f, ensure_ascii=False, indent=1)
