"""An instance environment switch off against on (2026-11-18, WP9 9E: KKSR_ASSET_REPEAT, KKSR_QUIET_AUDIO ...).

    python tools/standalone/kksr/trials/env_ab.py <VARIABLE> [rounds] [unset-on]   # VARIABLE: one, or A,B switched together; sessions <VARIABLE>=0 / =1 (or unset) in turns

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

VAR = sys.argv[1]
mode = 'ab'
rounds = int(sys.argv[2]) if len(sys.argv) > 2 else 3
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}


def one(arm, verify=False):
    if len(sys.argv) > 3 and sys.argv[3] == 'unset-on':  # the on arm: the variable not set (a default that is on)
        if arm == 'on':
            for v in VAR.split(','):
                os.environ.pop(v, None)
        else:
            for v in VAR.split(','):
                os.environ[v] = '0'
    else:
        for v in VAR.split(','):
            os.environ[v] = '1' if arm == 'on' else '0'
    if verify:
        os.environ['KKSR_VERIFY'] = '1'
    else:
        os.environ.pop('KKSR_VERIFY', None)
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    with Bot(session=s, caps=['config'], name='env_ab') as b:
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
    lines = [l for l in log.splitlines() if 'KKSR Host: ' in l and ('repeat' in l or 'quiet' in l or 'answered' in l)]
    # 2026-12-12: the load itself by the bot's own log - from the save to the people standing, without the wait for others' loads
    # and the settle
    run = open(os.path.join(folder, 'run.log'), encoding='utf-8', errors='replace').read()
    at = [re.search(r'\[\S+ ([\d.]+) s\] ar: ' + what, run) for what in ('loading save', 'settling ')]
    secs = round(float(at[1].group(1)) - float(at[0].group(1)), 1) if all(at) else secs
    # its parts: the map, the characters loaded, dressed and placed, then until ready for pictures
    marks = [re.search(r'\[\S+ ([\d.]+) s\] ar: ' + what, run) for what in ('loading save', 'main game: map', 'group: ', 'settling ', 'ready after')]
    marks = [float(m.group(1)) for m in marks] if all(marks) else []
    parts = [round(b - a, 1) for a, b in zip(marks, marks[1:])]
    return {'arm': arm, 'folder': folder, 'seconds': secs, 'parts': parts, 'loadAssetMs': round(la), 'loadAssetCalls': calls,
            'picture': os.path.join(folder, pic), 'dump': dump, 'log': lines[-3:]}


runs = []
if mode == 'verify':
    runs.append(one('on', verify=True))
    print(json.dumps(runs[-1], ensure_ascii=False, indent=1))
else:
    if 'warm' in sys.argv[3:]:  # one verified session first: the lists and caches written, each replaced step checked against the original
        x = one('on', verify=True)
        print('verified', x['parts'], x['log'][-1:], flush=True)
    for r in range(rounds):
        for arm in (('off', 'on') if r % 2 == 0 else ('on', 'off')):
            runs.append(one(arm))
            x = runs[-1]
            print(arm, 'scene %.1f s (map, load, dress, ready: %s), LoadAsset %d ms in %d calls' % (x['seconds'], x['parts'], x['loadAssetMs'], x['loadAssetCalls']), x['log'][-1:] if x['log'] else '', flush=True)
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
with open(os.path.join(runs[0]['folder'], 'env_ab_%s.json' % VAR), 'w', encoding='utf-8') as f:
    json.dump({'runs': runs}, f, ensure_ascii=False, indent=1)
