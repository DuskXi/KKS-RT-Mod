"""Each camera's tone curve judged on its own (camera_response.py's cameras.json): aligned as ISO 12232's standard output
sensitivity places an 18 % grey (L* 50: sRGB 118), its shape measured - the slope at mid grey (L* per stop), the stops from
mid grey up to L* 90 (highlight room) and down to L* 10 (shadow reach) - and compared with the median of the others; one small
plot per camera (6 x 4 sheet) and a verdict per camera (kept / left out, why).

    python -I tools/photoreal/camera_judge.py <analysis folder>
"""
import json
import os
import sys

import numpy as np
from PIL import Image, ImageDraw


def interp_stop(curve, L):
    """the stops where the (sorted, smoothed) curve reaches L*; None outside it"""
    for (s0, L0), (s1, L1) in zip(curve, curve[1:]):
        if (L0 - L) * (L1 - L) <= 0 and L1 != L0:
            return s0 + (L - L0) * (s1 - s0) / (L1 - L0)
    return None


def smooth(points):
    """a monotone curve through the points: sorted by stops, the L* made non-decreasing (pool adjacent violators)"""
    pts = sorted((s, L) for s, L in points)
    blocks = [[s, L, 1] for s, L in pts]
    i = 0
    while i < len(blocks) - 1:
        if blocks[i][1] > blocks[i + 1][1]:
            s = (blocks[i][0] * blocks[i][2] + blocks[i + 1][0] * blocks[i + 1][2]) / (blocks[i][2] + blocks[i + 1][2])
            L = (blocks[i][1] * blocks[i][2] + blocks[i + 1][1] * blocks[i + 1][2]) / (blocks[i][2] + blocks[i + 1][2])
            blocks[i:i + 2] = [[s, L, blocks[i][2] + blocks[i + 1][2]]]
            i = max(i - 1, 0)
        else:
            i += 1
    return [(s, L) for s, L, n in blocks]


def main():
    folder = sys.argv[1]
    data = json.load(open(os.path.join(folder, 'cameras.json'), encoding='utf-8'))
    shapes = {}
    for name, pts in data['curves'].items():
        c = smooth([(p[0], p[1]) for p in pts])
        s50 = interp_stop(c, 50.0)
        if s50 is None:
            shapes[name] = None
            continue
        al = [(s - s50, L) for s, L in c]
        up, lo = interp_stop(al, 90.0), interp_stop(al, 10.0)
        a40, a60 = interp_stop(al, 40.0), interp_stop(al, 60.0)
        slope = 20.0 / (a60 - a40) if a40 is not None and a60 is not None and a60 > a40 else None
        shapes[name] = dict(curve=al, up90=up, down10=lo, slope=slope, s50=s50)
    good = [v for v in shapes.values() if v and v['slope']]
    med = {k: float(np.median([v[k] for v in good if v[k] is not None])) for k in ('up90', 'down10', 'slope')}
    grid = np.linspace(-6, 3.5, 39)
    def at(curve, s):
        for (s0, L0), (s1, L1) in zip(curve, curve[1:]):
            if s0 <= s <= s1 and s1 > s0:
                return L0 + (s - s0) * (L1 - L0) / (s1 - s0)
        return None
    # the median curve over the cameras that reach each grid point
    median_curve = []
    for s in grid:
        vals = [at(v['curve'], s) for v in good]
        vals = [x for x in vals if x is not None]
        if len(vals) >= 5:
            median_curve.append((float(s), float(np.median(vals)), len(vals)))
    verdicts = {}
    lines = ['%-24s %6s %6s %6s %6s  %s' % ('camera', 'slope', 'up90', 'down10', 'rmsL*', 'verdict')]
    for name, v in shapes.items():
        if v is None or v['slope'] is None:
            verdicts[name] = ('left out', 'its curve never crosses L* 50 (or too few points)')
            lines.append('%-24s %6s %6s %6s %6s  %s' % (name, '-', '-', '-', '-', 'left out: ' + verdicts[name][1]))
            continue
        diffs = []
        for s, Lm, n in median_curve:
            x = at(v['curve'], s)
            if x is not None:
                diffs.append(x - Lm)
        rms = float(np.sqrt(np.mean(np.square(diffs)))) if diffs else 99.0
        why = []
        if rms > 8:
            why.append('far from the others (rms %.1f L*)' % rms)
        if v['slope'] < 0.6 * med['slope'] or v['slope'] > 1.6 * med['slope']:
            why.append('slope %.1f against %.1f' % (v['slope'], med['slope']))
        verdicts[name] = ('left out' if why else 'kept', '; '.join(why))
        lines.append('%-24s %6.1f %6s %6s %6.1f  %s' % (name, v['slope'], '%.2f' % v['up90'] if v['up90'] is not None else '-',
                                                       '%.2f' % v['down10'] if v['down10'] is not None else '-', rms,
                                                       verdicts[name][0] + (': ' + verdicts[name][1] if why else '')))
    kept = [v for n, v in shapes.items() if verdicts[n][0] == 'kept']
    final = []
    for s in grid:
        vals = [at(v['curve'], s) for v in kept]
        vals = [x for x in vals if x is not None]
        if len(vals) >= 5:
            final.append((float(s), float(np.median(vals)), float(np.percentile(vals, 25)), float(np.percentile(vals, 75)), len(vals)))
    lines.append('')
    lines.append('median of the kept cameras (%d): stops from 18 %% grey -> L* (25th - 75th percentile, cameras)' % len(kept))
    for s, L, q1, q3, n in final:
        lines.append('  %+5.2f  L* %5.1f  (%5.1f - %5.1f, %2d)' % (s, L, q1, q3, n))
    up = [v['up90'] for v in kept if v['up90'] is not None]
    lo = [v['down10'] for v in kept if v['down10'] is not None]
    sl = [v['slope'] for v in kept]
    lines.append('kept cameras: slope at mid grey %.1f L*/stop (%.1f - %.1f), L* 90 at %+.2f stops (%+.2f - %+.2f), L* 10 at %+.2f (%+.2f - %+.2f)' % (
        np.median(sl), np.percentile(sl, 25), np.percentile(sl, 75), np.median(up), np.percentile(up, 25), np.percentile(up, 75),
        np.median(lo), np.percentile(lo, 25), np.percentile(lo, 75)))
    text = '\n'.join(lines)
    print(text)
    open(os.path.join(folder, 'judgement.txt'), 'w', encoding='utf-8').write(text + '\n')
    json.dump({'kept': [n for n in shapes if verdicts[n][0] == 'kept'], 'verdicts': verdicts, 'median': final},
              open(os.path.join(folder, 'judgement.json'), 'w', encoding='utf-8'), indent=1)
    # one plot per camera: its aligned points (dark) over the kept median (grey)
    W, H = 300, 210
    sheet = Image.new('RGB', (W * 6, H * 4), (255, 255, 255))
    for k, name in enumerate(sorted(shapes)):
        tile = Image.new('RGB', (W, H), (255, 255, 255))
        d = ImageDraw.Draw(tile)
        def px(s, L):
            return 10 + (s + 6) / 9.5 * (W - 20), H - 20 - L / 100 * (H - 40)
        d.line([px(0, 0), px(0, 100)], fill=(220, 220, 220))
        d.line([px(-6, 50), px(3.5, 50)], fill=(220, 220, 220))
        for (s0, L0, *_), (s1, L1, *_) in zip(final, final[1:]):
            d.line([px(s0, L0), px(s1, L1)], fill=(170, 170, 170), width=3)
        v = shapes[name]
        col = (0, 120, 0) if verdicts[name][0] == 'kept' else (200, 0, 0)
        if v:
            for s, L in v['curve']:
                x, y = px(s, L)
                d.ellipse([x - 2, y - 2, x + 2, y + 2], fill=col)
        d.text((8, 4), name + '  ' + verdicts[name][0], fill=col)
        sheet.paste(tile, ((k % 6) * W, (k // 6) * H))
    sheet.save(os.path.join(folder, 'judgement_sheet.png'))
    print(os.path.join(folder, 'judgement_sheet.png'))


if __name__ == '__main__':
    main()
