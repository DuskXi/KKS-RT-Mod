"""WP9 trials T1 (frames without rendering) and T2 (what the clocks read under a fixed step), docs/standalone/控制反转规划.md 8.2.

    python tools/standalone/kksr/trials/t1_t2_loop.py [characters]

In this line's instance (fast tier): minshuku outside with N characters (default 4, as reference.py places them), held; then
  1. the main loop listed;
  2. a picture A; noRender (FinishFrameRendering out) for 120 frames with a 120-frame baseline; a picture B;
     B against A (and A against a second picture A2 taken before: the floor);
  3. the same with more of PostLateUpdate's rendering out (wider set), picture C;
  4. clock at capture rates 0 and 60.
Results: <session>/t1_t2.json and printed.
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
from assemble import host  # noqa: E402

import numpy as np  # noqa: E402
from PIL import Image  # noqa: E402

count = int(sys.argv[1]) if len(sys.argv) > 1 else 4
WIDER = ['FinishFrameRendering', 'UpdateAllRenderers', 'UpdateAllSkinnedMeshes', 'PlayerEmitCanvasGeometry', 'PlayerUpdateCanvases',
         'UpdateRectTransform', 'UpdateCanvasRectTransform', 'UpdateVideoTextures', 'UpdateVideo', 'DirectorRenderImage']


def diff(a, b):
    A = np.asarray(Image.open(a).convert('RGB')).astype(np.float32)
    B = np.asarray(Image.open(b).convert('RGB')).astype(np.float32)
    d = np.abs(A - B).max(axis=2)
    return round(float(d.mean()), 3), float(np.percentile(d, 99))


s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
out = {}
with Bot(session=s, caps=['config'], name='t1_t2') as b:
    t = time.time()
    b.scene('t1', member=reference._members(count), settle=12, staybefore=4, **reference.MINSHUKU)
    out['sceneSeconds'] = round(time.time() - t, 1)
    request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False})
    time.sleep(3)
    loc = b.locate(0)
    view = Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2)

    def shot(name):
        r = b.shots(name, shots='group', views=view, groupviews='', portraits='', steady=4)
        pics = [p for p in r.get('pictures', []) if p.endswith('.png') and 'fixed' in p]
        return os.path.join(folder, pics[-1])

    out['loop'] = host(folder, 'playerLoop')
    a = shot('A')
    a2 = shot('A2')
    out['noRender'] = host(folder, 'noRender', frames=120)
    bpic = shot('B')
    out['noRenderWide'] = host(folder, 'noRender', frames=120, remove=WIDER, baseline=False)
    c = shot('C')
    out['clock0'] = host(folder, 'clock', frames=300, captureFramerate=0)
    out['clock60'] = host(folder, 'clock', frames=300, captureFramerate=60)
    out['pictures'] = {'floor A/A2': diff(a, a2), 'A/B (after noRender)': diff(a, bpic), 'A/C (after the wide set)': diff(a, c)}
    request(folder, 'stage', {'id': 'letgo', 'hold': False})
    b.title()
s.close()
log = os.path.join(folder, 'game.log')
text = open(log, encoding='utf-8', errors='replace').read() if os.path.exists(log) else ''
out['exceptionsInLog'] = sum(1 for line in text.split('\n') if 'Exception' in line)
with open(os.path.join(folder, 't1_t2.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
for k in ('sceneSeconds', 'noRender', 'noRenderWide', 'clock0', 'clock60', 'pictures', 'exceptionsInLog'):
    print(k, json.dumps(out.get(k), ensure_ascii=False)[:900], flush=True)
print('loop phases:', [(p['phase'], len(p['systems'])) for p in out['loop'].get('phases', [])])
print('folder', folder)
