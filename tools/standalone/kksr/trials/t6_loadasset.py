"""WP9 trial T6 (docs/standalone/控制反转规划.md 8.2): what is slow inside AssetBundle.LoadAsset - texture data, mesh data, the
object graph.

    python tools/standalone/kksr/trials/t6_loadasset.py [characters] [--bundles a,b,c]

Part 1 (one instance session): minshuku outside with N characters (default 4); the probe's ledger of every LoadAsset call
(bundle, asset, kind, ms, first time or again, textures and their bytes, meshes and their vertices, materials, transforms,
components); a least-squares fit of each first call's time on those; the slowest character bundles.
Part 2 (a fresh process, at the title): the host's bundleSplit on the three slowest (or --bundles): each opened through the
game's AssetBundleManager and read one kind at a time (textures, meshes, materials, prefabs, all), two rounds.
Results: <session>/t6.json and printed.
"""
import argparse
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
from assemble import host  # noqa: E402

import numpy as np  # noqa: E402

ap = argparse.ArgumentParser()
ap.add_argument('count', nargs='?', type=int, default=4)
ap.add_argument('--bundles', default='', help='skip part 1: these bundles (comma separated) to split')
ap.add_argument('--from', dest='source', default='', help="part 1's session folder: its ledger read again, no scene loaded")
args = ap.parse_args()

out = {}
bundles = [b for b in args.bundles.split(',') if b]
if not bundles and args.source:
    folder = args.source
elif not bundles:
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    with Bot(session=s, caps=['config'], name='t6') as b:
        request(folder, 'request', {'id': 'reset', 'out': os.path.join(folder, 'probe_reset'), 'sections': ['texload', 'timing'], 'reset': True})
        t = time.time()
        b.scene('t6', member=reference._members(args.count), settle=12, staybefore=4, **reference.MINSHUKU)
        out['sceneSeconds'] = round(time.time() - t, 1)
        # with the load's timers (T3 reads ActionScene.Start's parts from them)
        request(folder, 'request', {'id': 'texload', 'out': os.path.join(folder, 'probe_texload'), 'sections': ['texload', 'timing']})
        b.title()
    s.close()
if not bundles:
    with open(os.path.join(folder, 'probe_texload', 'texload.json'), encoding='utf-8') as f:
        tl = json.load(f)
    tl = tl.get('texload', tl)
    bl = tl['bundleLoads']
    fields = bl['callFields'].split('|')
    rows = [dict(zip(fields, line.split('|'))) for line in bl['eachCall']]
    for r in rows:
        for k in fields[3:]:
            r[k] = float(r[k])
    first = [r for r in rows if r['first'] == 1]
    again = [r for r in rows if r['first'] == 0]
    out['calls'] = {'all': len(rows), 'first': len(first), 'again': len(again), 'msAll': round(sum(r['ms'] for r in rows), 1),
                    'msFirst': round(sum(r['ms'] for r in first), 1), 'msAgain': round(sum(r['ms'] for r in again), 1)}
    by_kind = {}
    for r in first:
        k = by_kind.setdefault(r['kind'], {'calls': 0, 'ms': 0.0, 'textureMB': 0.0, 'vertices': 0})
        k['calls'] += 1
        k['ms'] += r['ms']
        k['textureMB'] += r['textureBytes'] / 1048576
        k['vertices'] += r['vertices']
    out['firstByKind'] = {k: {x: round(y, 1) for x, y in v.items()} for k, v in sorted(by_kind.items(), key=lambda kv: -kv[1]['ms'])}
    # ms = a + b * MB of textures + c * k vertices + d * k components  (first calls only)
    X = np.array([[1.0, r['textureBytes'] / 1048576, r['vertices'] / 1000, r['components'] / 1000] for r in first])
    y = np.array([r['ms'] for r in first])
    coef, res, rank, _ = np.linalg.lstsq(X, y, rcond=None)
    pred = X @ coef
    r2 = 1 - ((y - pred) ** 2).sum() / max(((y - y.mean()) ** 2).sum(), 1e-9)
    share = {name: round(float((X[:, i] * coef[i]).sum()), 1) for i, name in enumerate(['per call', 'textures', 'vertices', 'components'])}
    out['fit'] = {'msPerCall': round(coef[0], 3), 'msPerTextureMB': round(coef[1], 3), 'msPer1000Vertices': round(coef[2], 3),
                  'msPer1000Components': round(coef[3], 3), 'r2': round(float(r2), 3), 'msExplainedBy': share,
                  'totals': {'textureMB': round(float(X[:, 1].sum()), 1), 'kVertices': round(float(X[:, 2].sum()), 1),
                             'kComponents': round(float(X[:, 3].sum()), 1)}}
    per_bundle = {}
    for r in first:
        per_bundle.setdefault(r['bundle'], 0.0)
        per_bundle[r['bundle']] += r['ms']
    chara = sorted(((ms, bn) for bn, ms in per_bundle.items() if bn.startswith('chara/')), reverse=True)
    out['slowestCharacterBundles'] = [(bn, round(ms, 1)) for ms, bn in chara[:10]]
    out['slowestCalls'] = [{k: r[k] for k in fields} for r in sorted(first, key=lambda r: -r['ms'])[:15]]
    bundles = [bn for _, bn in chara[:3]]
    out['part1Folder'] = folder

s = Session(load='light', idle=300, fast=True).start()
folder2 = s.folder
with Bot(session=s, caps=['config'], name='t6split'):
    out['split'] = host(folder2, 'bundleSplit', bundles=bundles, rounds=2, timeout=600)
s.close()
out['part2Folder'] = folder2
target = out.get('part1Folder', folder2)
with open(os.path.join(target, 't6.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for k in ('sceneSeconds', 'calls', 'firstByKind', 'fit', 'slowestCharacterBundles'):
    print(k, json.dumps(out.get(k), ensure_ascii=False)[:1500], flush=True)
for bj in out['split'].get('bundles', []):
    print(bj.get('bundle'), bj.get('skipped', ''))
    for i, rj in enumerate(bj.get('rounds', [])):
        print('  round %d: %s' % (i + 1, '; '.join('%s open %.1f read %.1f close %.1f (%s objects)' % (
            k, v.get('openMs', 0), v.get('readMs', 0), v.get('closeMs', 0), v.get('objects')) for k, v in rj.items())))
print('saved', os.path.join(target, 't6.json'))
