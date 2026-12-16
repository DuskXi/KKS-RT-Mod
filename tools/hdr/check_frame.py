"""The game's HDR picture against the offline mapping, on one and the same frame: what the output layer presented (read back) and
what tools/hdr/mapping.py makes of that frame's inputs. The main game's interface (the minimap, the
clock, the key hints) is shown as the SDR picture has it: its corners are left out.

    python tools/hdr/check_frame.py [--in renders/hdr_stage2] [--white 296] [--peak 1200] [--mid 1.7 --dark 0 --depth 3]
"""
import argparse
import glob
import os
import sys

import numpy as np

from check_layer import read
from hdr_files import REC709_TO_2020, ROOT, pq_decode, pq_encode
from mapping import STRONG, mapped
from stage0 import LUMA, exposed, film, grade, load, match, settings

ap = argparse.ArgumentParser()
ap.add_argument('--in', dest='src', default=os.path.join(ROOT, 'renders', 'hdr_stage2'))
ap.add_argument('--white', type=float, default=296)
ap.add_argument('--peak', type=float, default=1200)
ap.add_argument('--mid', type=float, default=1.7)
ap.add_argument('--dark', type=float, default=0.0)
ap.add_argument('--depth', type=float, default=3.0)
ap.add_argument('--plain', action='store_true', help='the contrast the same everywhere ([HDR] Midtone contrast by region in the shade off)')
ap.add_argument('--allow', type=float, default=3.0, help='10-bit code values, the mean')
a = ap.parse_args()
good = True
for path in sorted(glob.glob(os.path.join(a.src, '*.layer'))):
    name = os.path.basename(path)[:-6]
    g = settings(os.path.join(a.src, name + '.txt'))
    part = {k: load(os.path.join(a.src, name + '.' + k)) for k in ('scene', 'glare', 'mask', 'fog', 'curve', 'final')}
    sdr = part['sdr'] = grade(film(exposed(part['scene'], part['glare'], part['mask'], part['fog'], g), g, 1.0), g, 1.0)
    base = match(part['curve'], sdr)[2].mean()
    flip = match(part['final'], sdr)[1]
    nits = mapped(part, g, dict(STRONG, white=a.white, mid=a.mid, dark=a.dark, depth=a.depth, region=not a.plain), a.peak)
    if flip:
        nits = nits[::-1]
    want = pq_encode(np.maximum(nits @ REC709_TO_2020.T, 0)) * 1023
    codes = read(path)
    d = np.abs(codes - want).max(-1)
    turned = np.abs(codes[::-1] - want).max(-1).mean()
    l0 = nits @ LUMA
    h, w = d.shape
    scene = np.ones((h, w), bool)
    scene[int(h * 0.66):, :int(w * 0.19)] = scene[int(h * 0.78):, int(w * 0.74):] = scene[:int(h * 0.13), int(w * 0.9):] = False
    d, l0, codes = d[scene], l0[scene], codes[scene]
    shown = pq_decode(codes / 1023.0) @ np.array([0.2627, 0.6780, 0.0593])
    print('%-12s SDR 核对差 %.2f 码值 | HDR 呈现与离线相差（10 位码值）平均 %.2f，99%% %.1f（颠倒时 %.0f）%s' % (
        name, base, d.mean(), np.percentile(d, 99), turned, '' if d.mean() <= a.allow else '  <-- 不对'))
    print('             亮度分位 5/50/95/99.9%%（尼特）：呈现 %s，离线 %s' % (np.percentile(shown, [5, 50, 95, 99.9]).round(2), np.percentile(l0, [5, 50, 95, 99.9]).round(2)))
    for lo, hi in ((0, 1), (1, 10), (10, 100), (100, 400), (400, 10000)):
        m = (l0 >= lo) & (l0 < hi)
        if m.sum() > 1000:
            print('             %5d–%d 尼特：占 %.1f%%，平均差 %.2f 码值，亮度比 %.3f' % (lo, hi, 100 * m.mean(), d[m].mean(), np.median(shown[m] / np.maximum(l0[m], 1e-3))))
    good &= d.mean() <= a.allow
sys.exit(0 if good else 1)
