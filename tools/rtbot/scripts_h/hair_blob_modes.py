"""2026-11-17 (user_4: a dark blob on Vulpisfoglia's hair, under her stacked hair caps; FreeH houshi/15). The GI spatial reuse with hidden neighbours, four ways ([Debug] Indirect reuse: hidden neighbours 0 - 3) against the reuse
off (the candidates' plain mean: the same rays without reuse, what the reuse must converge to). Same scene as hair_blob.py.
Two rounds of [off, 0, 1, 2, 3], each shot with view 1 (indirect) and the picture. Per shot: the darkest smooth spot over
the hair's level (the blob), the level itself (the middle's median: open hair and skin), and the room's (a top band)."""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import sys
import time

from PIL import Image, ImageFilter

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

GAME = kks_paths.game()
HEROINE = glob.glob(os.path.join(GAME, 'UserData', 'chara', 'female', '**', 'Vulpisfoglia.png'), recursive=True)[0]
VIEW = 'cf_j_head@0.4@0@40'
folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_hair_blob_modes')


def measure(path):
    im = Image.open(path).convert('L').resize((480, 270))
    sm = im.filter(ImageFilter.GaussianBlur(4))
    mid = sorted(sm.crop((60, 30, 420, 260)).getdata())
    level = mid[len(mid) // 2]
    best, at = 255, (0, 0)
    for y in range(30, 260, 2):
        for x in range(60, 420, 2):
            v = sm.getpixel((x, y))
            if v < best:
                best, at = v, (x, y)
    return {'x': at[0] / 480.0, 'y': at[1] / 270.0, 'depth': best / max(level, 1), 'level': level}


session = Session(folder=folder, game=GAME, idle=600, install=True, load='light').start()
rows = []
try:
    with HBot(session=session, caps=['config', 'fluids'], name='hair_blob_modes') as h:
        h.set('Style', 'Rendering style', 'Photoreal')
        h.hscene('hm', heroine=HEROINE, outfit=1, timezone=3, pose='houshi/15', settle=8, malesilhouette=0.69)
        for rnd in range(2):
            for mode in ('off', '0', '1', '2', '3'):
                h.set('Indirect light', 'Reuse samples (ReSTIR GI)', 'false' if mode == 'off' else 'true')
                if mode != 'off':
                    h.set('Debug', 'Indirect reuse: hidden neighbours', mode)
                h.wait(4)
                name = 'hm_r%d_%s' % (rnd, mode)
                h.shots(name, shots='bodyonly', bodyviews=VIEW, holdeye=True, pershot=1, debugshot='*', debugviews='1')
                hits = sorted(glob.glob(os.path.join(folder, name + '_body_cf_j_head*_dbg_indirect.png')))
                row = {'shot': name, 'mode': mode}
                if hits:
                    row.update(measure(hits[0]))
                rows.append(row)
                print(json.dumps(row))
        h.set('Indirect light', 'Reuse samples (ReSTIR GI)', 'true')
        h.set('Debug', 'Indirect reuse: hidden neighbours', '0')
        h.leave()
finally:
    session.close()
    with open(os.path.join(folder, 'modes.json'), 'w', encoding='utf-8') as f:
        json.dump(rows, f, indent=1)
    print(folder)
