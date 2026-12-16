"""The reload leak fix, a review case (2026-11-18): a renderer that stays while its material instance is replaced
(an outfit change) must not keep the old material "owned". Minshuku outside with 4 characters; the group's outfits changed
back and forth (bot.outfit: 1, 0, 1, 0, 1, 0) with a few seconds after each; after each change the tracked tables (host
holders: Graphics Port's _tweaks / _owners, the bridge's Leftovers / room tables) and the live textures (host objects); then the
title, and the same again. Flat after the first changes = no holding by stale owners.

    python tools/standalone/kksr/trials/outfit_cycle.py [gp_bin]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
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
os.environ['KKSR_RESIDENT'] = '0'
os.environ['KKSR_ASSET_REPEAT'] = '0'
os.environ['KKSR_GP_BIN'] = sys.argv[1] if len(sys.argv) > 1 else kks_paths.notes(r'KKS_GraphicsPort\bin')
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
import assemble  # noqa: E402
import launch  # noqa: E402

WATCH = ('KKSCharaLighting._tweaks', 'KKSCharaLighting._owners', 'KKSCharaLighting._unseenSince', 'Leftovers.Materials',
         'Leftovers.Owners', '_roomMaterialObjects', '_roomMaterialOwners')


def snap(folder, pid, label):
    h = assemble.host(folder, 'holders', timeout=300, top=400)
    o = assemble.host(folder, 'objects', timeout=120, top=10)
    fields = {f[0].split(':', 1)[1].split('.', 1)[1] if '.' in f[0] else f[0]: f[1] for f in h['fields']}
    row = {'label': label, 'textures': o['textureCount'], 'materials': o['materialCount'],
           'textureMB': round(sum(x[2] for x in o['textures']), 1), 'memory': launch.process_memory(pid),
           'watched': {k: v for k, v in fields.items() if any(w in k for w in WATCH)}}
    print(label, row['textures'], 'textures', row['materials'], 'materials', json.dumps(row['watched']), row['memory'].get('gpu_dedicated_mb'), flush=True)
    return row


s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
rows = []
with Bot(session=s, caps=['config'], name='outfit_cycle') as b:
    b.scene('oc', member=reference._members(4), settle=8, **reference.MINSHUKU)
    time.sleep(3)
    rows.append(snap(folder, s.pid, 'loaded'))
    for i, outfit in enumerate((1, 0, 1, 0, 1, 0)):
        try:
            b.outfit(outfit)
        except Exception as e:
            print('outfit', outfit, e)
        time.sleep(4)  # Graphics Port's check runs every second, the bridge's in its room scan
        rows.append(snap(folder, s.pid, 'outfit %d (%d)' % (outfit, i + 1)))
    b.title()
    time.sleep(4)
    rows.append(snap(folder, s.pid, 'title'))
s.close()
with open(os.path.join(folder, 'outfit_cycle.json'), 'w', encoding='utf-8') as f:
    json.dump(rows, f, ensure_ascii=False, indent=1)
