"""WP9 trial T7 (docs/standalone/控制反转规划.md 8.2): textures made on worker threads with Unity's D3D11 device.

    python tools/standalone/kksr/trials/t7_texworker.py [characters] [threads]

Minshuku outside with N characters (default 4), held; then the host's texWorker: the scene's readable RGBA32 textures (few:
the bridge compresses the cards' to BC7), and 100 made-up ones (512 RGBA32, 1024 BC7, full mips), 3 rounds: Unity's path against standalone\\loader's, timed and compared per pixel.
Needs obj\\loader\\release\\kksr_loader.dll (cargo build --release --target-dir obj\\loader in standalone\\loader, with no
game running). Results: <session>/t7.json and printed.
"""
import json
import os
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

count = int(sys.argv[1]) if len(sys.argv) > 1 else 4
threads = int(sys.argv[2]) if len(sys.argv) > 2 else 8
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
out = {}
with Bot(session=s, caps=['config'], name='t7') as b:
    b.scene('t7', member=reference._members(count), settle=12, staybefore=4, **reference.MINSHUKU)
    request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False})
    out['scene'] = host(folder, 'texWorker', count=100, threads=threads, rounds=1, timeout=600)
    out['rgba512'] = host(folder, 'texWorker', count=100, threads=threads, rounds=3, synthetic=512, format='RGBA32', timeout=600)
    out['bc7_1024'] = host(folder, 'texWorker', count=100, threads=threads, rounds=3, synthetic=1024, format='BC7', timeout=600)
    out['bc7_1024_1thread'] = host(folder, 'texWorker', count=100, threads=1, rounds=2, synthetic=1024, format='BC7', timeout=600)
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    b.title()
s.close()
log = os.path.join(folder, 'game.log')
text = open(log, encoding='utf-8', errors='replace').read() if os.path.exists(log) else ''
out['deviceLines'] = [line for line in text.split('\n') if 'D3D11' in line or 'device removed' in line.lower() or 'DXGI_ERROR' in line][:20]
with open(os.path.join(folder, 't7.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for k in ('scene', 'rgba512', 'bc7_1024', 'bc7_1024_1thread'):
    r = out[k]
    print(k, {x: r.get(x) for x in ('graphics', 'textures', 'format', 'MB', 'mipped', 'creationFlags', 'verdict')})
    for i, rj in enumerate(r.get('rounds', [])):
        print('  round %d: %s' % (i + 1, json.dumps(rj, ensure_ascii=False)))
print('device lines:', out['deviceLines'])
print('folder', folder)
