"""WP9 item ③ (instance asset residency), the measurement before any change (2026-11-18): the same scene loaded again in the
same process - what of the load's time is left the second and third time, and whether the game unloads asset bundles in
between (AssetBundleManager's bundles and Unity's loaded bundles counted after each load).

    python tools/standalone/kksr/trials/reload_timing.py [members] [loads]

One session, minshuku outside with <members> characters (4), <loads> times (3), each from the title. Per load: seconds, the
probe's timers of that load (AssetBundle.LoadAsset, AssetBundleManager.LoadAsset / LoadAssetBundle, LoadFromFile, ChaControl
.Load, LoadImage, ReadPixels), the process's memory. Results printed and in <session>/reload_timing.json.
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
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402
import launch  # noqa: E402
import assemble  # noqa: E402

members = int(sys.argv[1]) if len(sys.argv) > 1 else 4
loads = int(sys.argv[2]) if len(sys.argv) > 2 else 3
# 2026-11-18: [env] e.g. KKSR_RESIDENT=1,KKSR_ASSET_REPEAT=1 (the arm); each load then also shoots the fixed view and dumps L1
ENV = dict(kv.split('=', 1) for kv in sys.argv[3].split(',')) if len(sys.argv) > 3 and sys.argv[3] else {}
os.environ.update(ENV)
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
SECTIONS = ['cameras', 'lights', 'environment', 'globals', 'characters', 'game']
TIMED = ('UnityEngine.AssetBundle::LoadAsset(', 'AssetBundleManager::LoadAsset(', 'AssetBundleManager::LoadAssetBundle(',
         'UnityEngine.AssetBundle::LoadFromFile(', 'ChaControl::Load(', 'ImageConversion::LoadImage', 'Texture2D::ReadPixels',
         'Resources::UnloadUnusedAssets')

s = Session(load='heavy' if members > 4 else 'light', idle=300, fast=True).start()
folder = s.folder
rows = []
with Bot(session=s, caps=['config'], name='reload_timing', **({'dirty': 'warn'} if os.environ.get('KKSR_CFG') else {})) as b:
    # 2026-11-18 (the leak's control): KKSR_TRIAL_SET=Section|Key|Value[;...] - bridge settings for this run
    for item in filter(None, os.environ.get('KKSR_TRIAL_SET', '').split(';')):
        sec, key, val = item.split('|')
        b.set(sec, key, val)
    for i in range(loads):
        out = os.path.join(folder, 'probe_%d' % i)
        request(folder, 'request', {'id': 'reset%d' % i, 'out': out + '_reset', 'sections': ['timing'], 'reset': True})
        t = time.time()
        b.scene('rl%d' % i, member=reference._members(members), settle=12, staybefore=4, **reference.MINSHUKU)
        secs = round(time.time() - t, 1)
        request(folder, 'request', {'id': 'timing%d' % i, 'out': out, 'sections': ['timing']})
        with open(os.path.join(out, 'timing.json'), encoding='utf-8') as f:
            tm = json.load(f)
        tm = tm.get('timing', tm)
        timed = {}
        for key in TIMED:
            ms = sum(m['ms'] for m in tm['methods'] if key in m['method'])
            calls = sum(m['calls'] for m in tm['methods'] if key in m['method'])
            timed[key.strip('(').split('::')[-1]] = [round(ms), calls]
        try:
            bundles = assemble.host(folder, 'bundles', timeout=60)
        except Exception as e:
            bundles = {'error': str(e)}
        mem = launch.process_memory(s.pid)
        request(folder, 'stage', dict(HOLD, id='hold%d' % i))
        time.sleep(4)
        loc = b.locate(0)
        shot = b.shots('rl%d' % i, shots='none', views=Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2))
        pic = [os.path.join(folder, p) for p in shot.get('pictures', []) if p.endswith('.png') and 'fixed' in p][-1]
        dump = os.path.join(folder, 'dump_%d' % i)
        request(folder, 'request', {'id': 'dump%d' % i, 'out': dump, 'thumb': 64, 'maxSeconds': 120, 'sections': SECTIONS}, timeout=900)
        request(folder, 'stage', {'id': 'letgo%d' % i, 'hold': False})
        rows.append({'load': i, 'seconds': secs, 'timed': timed, 'memory': mem, 'bundles': bundles, 'picture': pic, 'dump': dump, 'env': ENV})
        print(i, secs, 's', json.dumps(timed), mem, json.dumps(bundles)[:300], flush=True)
        b.title()
        try:
            rows[-1]['bundlesAtTitle'] = assemble.host(folder, 'bundles', timeout=60)
            rows[-1]['objectsAtTitle'] = assemble.host(folder, 'objects', timeout=120, top=5000)
            rows[-1]['holdersAtTitle'] = assemble.host(folder, 'holders', timeout=300, top=150)
            time.sleep(3)  # the bridge's ledger is counted every two seconds
            rows[-1]['ledgerAtTitle'] = assemble.host(folder, 'ledger', timeout=60)
            rows[-1]['memoryAtTitle'] = launch.process_memory(s.pid)
            print('  ledger:', json.dumps(rows[-1]['ledgerAtTitle'])[:600], rows[-1]['memoryAtTitle'], flush=True)
            print('  at the title:', json.dumps(rows[-1]['bundlesAtTitle'])[:300], flush=True)
        except Exception as e:
            print('  at the title:', e)
s.close()
with open(os.path.join(folder, 'reload_timing%s.json' % ('_' + '_'.join(sorted(ENV)) if ENV else '')), 'w', encoding='utf-8') as f:
    json.dump(rows, f, ensure_ascii=False, indent=1)
