"""The realistic style's skin colour since v1 (2026-11-13: the thighs a* +2 - 3.5 over realistic v1, not in the skin
code): one card (霍尔海雅), the open-legged position held still, the vulva's front along her body's axis (as vulva_ab.py), the
eye held; [Look] Grade off / on (the look line's grade after the film curve - saturation, warm light and cool shade - on by
default since baf5a52, after v1). Measured: the thigh and the belly in CIE L*a*b* against v1's frame of the same view.

    python tools/rtbot/scripts_h/grade_check.py [--install] [--style Realistic] [--measure <folder>]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--install', action='store_true')
p.add_argument('--style', default='Realistic')
p.add_argument('--measure', default='')
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')
CARD = kks_paths.card(r'download\107537880_p7.png')
OPEN = 'sonyu/1'
V1 = os.path.join(OUT, '20261112_153251_vulva_ab_realistic', 'vab_p107537880_style_view_front_swRenderRealistic.png')


def front_view(h, dist=0.35, rise=40):
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_waist01'])['bones']
    k, w = b['cf_j_kokan'], b['cf_j_waist01']
    d = [k[0] - w[0], k[2] - w[2]]
    n = math.hypot(d[0], d[1]) or 1.0
    up = math.radians(rise)
    f = (k[0] + d[0] / n * math.cos(up) * dist, k[1] + math.sin(up) * dist, k[2] + d[1] / n * math.cos(up) * dist)
    return 'front:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (f + tuple(k))


def render():
    from kksbot import Session
    from kksbot.h import HBot
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_grade_check')
    session = Session(folder=folder, idle=300, install=a.install)
    print('grade check ->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='grade_check') as h:
            h.set('Style', 'Rendering style', a.style)
            h.hscene('gc', heroine=CARD, outfit=0, timezone=1, pose=OPEN, settle=20, ready=1)
            h.nude(True)
            info = h.pose(OPEN)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state), flush=True)
            h.nude(True)
            h.wait(2)
            print(h.shots('gc', shots='bodyonly', bodyviews='', views=front_view(h), pershot=1, steady=12, holdeye=True,
                          sweep='Look|Grade|false|true')['pictures'], flush=True)
            h.leave()
    finally:
        session.close()
    return folder


def measure(folder):
    import numpy as np
    from PIL import Image

    def lab(arr):
        x = arr.astype(np.float64) / 255.0
        lin = np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4)
        m = np.array([[0.4124, 0.3576, 0.1805], [0.2126, 0.7152, 0.0722], [0.0193, 0.1192, 0.9505]])
        xyz = lin @ m.T / np.array([0.9505, 1.0, 1.089])
        f = np.where(xyz > 0.008856, np.cbrt(xyz), 7.787 * xyz + 16 / 116)
        return np.stack([116 * f[..., 1] - 16, 500 * (f[..., 0] - f[..., 1]), 200 * (f[..., 1] - f[..., 2])], -1)

    shots = [('v1', V1)] + [(n, os.path.join(folder, n)) for n in sorted(os.listdir(folder)) if n.startswith('gc_view_front') and n.endswith('.png')]
    for tag, path in shots:
        im = np.asarray(Image.open(path).convert('RGB'))
        h, w, _ = im.shape
        thigh = lab(im[int(h * 0.55):int(h * 0.65), int(w * 0.68):int(w * 0.78)]).reshape(-1, 3).mean(0)
        belly = lab(im[int(h * 0.18):int(h * 0.24), int(w * 0.52):int(w * 0.58)]).reshape(-1, 3).mean(0)
        print('%-44s thigh L* %5.1f a* %5.1f b* %5.1f | belly L* %5.1f a* %5.1f b* %5.1f' % (tag, *thigh, *belly))


if __name__ == '__main__':
    measure(a.measure or render())
