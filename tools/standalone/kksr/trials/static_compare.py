"""A pershot_check run's pictures compared on what does not move (2026-11-18): an unheld scene's characters go on moving (idle
motion, breathing, the hair's and the clothes' physics), so a picture taken at another moment differs there by motion, not by
quality. The static part of a view: the pixels where every A/A pair differs by at most 12 (of 255) after a 9 x 9 dilation of the
moving ones. There A/A and B/A are compared again (mean, p99, exposure from the static part's means).

    python tools/standalone/kksr/trials/static_compare.py <session folder with pershot_<kind>.json>
"""
import glob
import itertools
import json
import os
import statistics
import sys

import numpy as np
from PIL import Image

folder = sys.argv[1]
src = glob.glob(os.path.join(folder, 'pershot_*.json'))[0]
with open(src, encoding='utf-8') as f:
    run = json.load(f)['runs']
A = [r for r in run if r['arm'] == 'A']
B = [r for r in run if r['arm'] == 'B']
views = sorted(set.intersection(*[set(r['pictures']) for r in run]))


def load(p):
    return np.asarray(Image.open(p).convert('RGB')).astype(np.float32)


out = {}
for v in views:
    a = [load(r['pictures'][v]) for r in A]
    b = [load(r['pictures'][v]) for r in B]
    moving = np.zeros(a[0].shape[:2], bool)
    for x, y in itertools.chain(itertools.combinations(a, 2), itertools.combinations(b, 2)):  # moving in either arm
        moving |= np.abs(x - y).max(2) > 12
    # dilate the moving pixels (9 x 9) by shifting
    grown = moving.copy()
    for dy in range(-4, 5):
        for dx in range(-4, 5):
            grown |= np.roll(np.roll(moving, dy, 0), dx, 1)
    still = ~grown

    def stats(x, y):
        d = np.abs(x - y).max(2)[still]
        mx, my = x[still].mean(), y[still].mean()
        return float(d.mean()), float(np.percentile(d, 99)), float(abs(np.log2(max(my, 1e-3) / max(mx, 1e-3))))
    aa = [stats(x, y) for x, y in itertools.combinations(a, 2)]
    ba = [stats(y, x) for x in b for y in a]
    out[v] = {'static share': round(float(still.mean()), 3),
              'A/A mean median, max': [round(statistics.median(s[0] for s in aa), 2), round(max(s[0] for s in aa), 2)],
              'B/A mean median, max': [round(statistics.median(s[0] for s in ba), 2), round(max(s[0] for s in ba), 2)],
              'A/A p99 max': float(max(s[1] for s in aa)), 'B/A p99 max': float(max(s[1] for s in ba)),
              'A/A stops max': round(max(s[2] for s in aa), 3), 'B/A stops max': round(max(s[2] for s in ba), 3)}
    print('%-16s static %.0f %%  mean A/A %s B/A %s  p99 %s/%s  stops %s/%s' % (
        v[-16:], 100 * out[v]['static share'], out[v]['A/A mean median, max'], out[v]['B/A mean median, max'],
        out[v]['A/A p99 max'], out[v]['B/A p99 max'], out[v]['A/A stops max'], out[v]['B/A stops max']))
with open(os.path.join(folder, 'static_compare.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
