"""python tools/standalone/kksr/unit_cache_check.py [card names] [--debug] [--look] [--source-meshes]

Unit cache way 1 over several cards (the look bench's four, each in the outfit it is checked in): per card the scene, the game's
character shot twice (the floor), captured to G:/kksr_unitcache/<card>, restored from that folder alone with the game's character
turned off, shot again (whole and face), compared; then the restored one removed and the game's back on."""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

import numpy as np
from PIL import Image

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
os.chdir(ROOT)
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'standalone', 'kksr'))
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
from reference import request  # noqa: E402

CHARA = kks_paths.card()
CARDS = [('Vulpisfoglia', '2026-10新增/Vulpisfoglia.png', 1), ('黍', '2026-10新增/黍/黍_G整合包.png', 4),
         ('庄方宜', '2026-10新增/庄方宜/庄方宜01.png', 4), ('安洁莉娜', '2026-10新增/Koikatu_F_20260222124051149_安洁莉娜.png', 1)]
SOURCE_MESHES = '--source-meshes' in sys.argv
only = [x for x in sys.argv[1:] if not x.startswith('--')]  # --look: the characters keep turning to the camera (no look freeze)
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
log = os.path.join(s.instance, 'output_log.txt')


def lines():
    return sum(1 for _ in open(log, encoding='utf-8', errors='replace'))


def shot(b, name, debug=False):
    extra = dict(debugshot='fixedface', debugviews='3,5,13,14,20') if debug and '--debug' in sys.argv else {}
    # 11-18: the face from one fixed camera for all three shots (faceviews places it again for each by the member's eyes,
    # and the member is the game's character, turned off for c1)
    r = b.shots(name, shots='group', groupviews='front', views=FACEVIEW[0], portraits='', steady=6, **extra)
    pics = [p for p in r.get('pictures', []) if p.endswith('.png') and '_dbg_' not in p and '_again' not in p]
    return {('face' if 'fixedface' in p else 'whole'): os.path.join(folder, p) for p in pics}


def diff(x, y):
    A = np.asarray(Image.open(x).convert('RGB')).astype(np.float32)
    B = np.asarray(Image.open(y).convert('RGB')).astype(np.float32)
    d = np.abs(A - B).max(axis=2)
    return round(float(d.mean()), 3), float(np.percentile(d, 99))


results = []
FACEVIEW = ['']
with Bot(session=s, caps=['config'], name='restore_cards') as b:
    first = True
    for name, card, outfit in CARDS:
        if only and name not in only:
            continue
        path = os.path.join(CHARA, card.replace('/', os.sep))
        if first:
            b.scene('rc', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(path, outfit)], settle=6)
            first = False
        else:
            b.member(0, path, outfit=outfit)
            time.sleep(4)
        request(folder, 'stage', {'id': 'hold_' + name, 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': '--look' not in sys.argv})
        time.sleep(3)
        loc = b.locate(0)
        FACEVIEW[0] = Bot.view('fixedface', loc['eyes'], loc['front'], 0.45, -20, 0.03)
        a1 = shot(b, name + '_a1')
        a2 = shot(b, name + '_a2', debug=True)
        print('rt source:', json.dumps(request(folder, 'stage', {'id': 'rts_' + name, 'rtState': 'shown'}).get('result'), ensure_ascii=False)[:3000], flush=True)
        uc = kks_paths.state('kksr_unitcache').replace(chr(92), '/') + '/' + name
        os.makedirs(uc, exist_ok=True)
        cap = request(folder, 'stage', {'id': 'cap_' + name, 'capture': uc, 'card': path}).get('result')
        mark = lines()
        res = request(folder, 'stage', {'id': 'res_' + name, 'restore': uc, 'turnOff': True, 'sourceMeshes': SOURCE_MESHES}).get('result')
        time.sleep(5)
        c1 = shot(b, name + '_c1', debug=True)
        print('rt restored:', json.dumps(request(folder, 'stage', {'id': 'rtr_' + name, 'rtState': 'restored'}).get('result'), ensure_ascii=False)[:3000], flush=True)
        cmp = request(folder, 'stage', {'id': 'cmp_' + name, 'compareRestored': True}).get('result')
        exc = [l for l in open(log, encoding='utf-8', errors='replace').read().split('\n')[mark:] if 'Exception' in l]
        request(folder, 'stage', {'id': 'drop_' + name, 'dropRestored': True})
        request(folder, 'stage', {'id': 'letgo_' + name, 'hold': False})
        time.sleep(2)
        row = dict(card=name, capture=cap, restore=res, compare=[x for x in (cmp or []) if 'differ' in str(x).lower()[:30] or 'chaFields' in str(x)[:20]],
                   exceptions=len(exc), whole_floor=diff(a1['whole'], a2['whole']), whole=diff(a2['whole'], c1['whole']),
                   face_floor=diff(a1['face'], a2['face']) if 'face' in a1 else None, face=diff(a2['face'], c1['face']) if 'face' in c1 else None,
                   pictures=dict(a2=a2, c1=c1))
        results.append(row)
        print(json.dumps({k: row[k] for k in ('card', 'whole_floor', 'whole', 'face_floor', 'face', 'exceptions')}, ensure_ascii=False), flush=True)
    b.title()
s.close()
out = os.path.join(folder, 'unit_cache_check%s.json' % ('_srcmesh' if SOURCE_MESHES else ''))
json.dump(results, open(out, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print('done', out)
