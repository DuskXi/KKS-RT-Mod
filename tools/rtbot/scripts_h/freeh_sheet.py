"""freeh_ab.py's pictures measured and put side by side (2026-11-14).
Runs: a folder, or <folder>@<sweep tag> (e.g. head@_swNearkefalse) for one value of a --sweep run; the first is the reference.
Per view: skin-like pixels (CIE L* 25 - 95, a* 4 - 40, b* 4 - 45, hue 20 - 85 deg) - their mean L* a* b*, chroma C*, the
spread of L* (shading range) and the fine detail (the mean |L* - its 5 px blur| on skin: the texture and the sharpening).
Sheet: per view one row of the whole pictures, one of 1:1 crops round the middle, one of those crops brought to the first
run's median luminance (exposure taken out, colour and detail left).

    python tools/rtbot/scripts_h/freeh_sheet.py <run> <run@tag> ... [--labels ...] [--views default view_body face_front]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('runs', nargs='+')
p.add_argument('--labels', nargs='+', default=None)
p.add_argument('--views', nargs='+', default=['view_body', 'view_face'])
p.add_argument('--out', default='')
p.add_argument('--tile', type=int, default=760)
a = p.parse_args()

runs = [(r.split('@', 1) + [''])[:2] for r in a.runs]
labels = a.labels or [os.path.basename(r[0].rstrip('/\\'))[-12:] + r[1] for r in runs]


def lin(x):
    x = x.astype(np.float64) / 255.0
    return np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4)


def enc(x):
    x = np.clip(x, 0.0, 1.0)
    return Image.fromarray((np.where(x <= 0.0031308, 12.92 * x, 1.055 * x ** (1 / 2.4) - 0.055) * 255.0 + 0.5).astype(np.uint8))


def lab(arr):
    l = lin(arr)
    m = np.array([[0.4124, 0.3576, 0.1805], [0.2126, 0.7152, 0.0722], [0.0193, 0.1192, 0.9505]])
    xyz = l @ m.T / np.array([0.9505, 1.0, 1.089])
    f = np.where(xyz > 0.008856, np.cbrt(xyz), 7.787 * xyz + 16 / 116)
    return np.stack([116 * f[..., 1] - 16, 500 * (f[..., 0] - f[..., 1]), 200 * (f[..., 1] - f[..., 2])], -1)


def stats(im):
    arr = np.asarray(im)
    L = lab(arr)
    hue = np.degrees(np.arctan2(L[..., 2], L[..., 1]))
    skin = (L[..., 0] > 25) & (L[..., 0] < 95) & (L[..., 1] > 4) & (L[..., 1] < 40) & (L[..., 2] > 4) & (L[..., 2] < 45) & (hue > 20) & (hue < 85)
    if skin.sum() < 500:
        return None
    blur = lab(np.asarray(im.filter(ImageFilter.GaussianBlur(5))))
    v = L[skin]
    return dict(share=skin.mean(), L=v[:, 0].mean(), a=v[:, 1].mean(), b=v[:, 2].mean(), C=np.hypot(v[:, 1], v[:, 2]).mean(),
                Lsd=v[:, 0].std(), detail=np.abs(L[..., 0] - blur[..., 0])[skin].mean())


def find(run, card, view):
    name = 'fh_%s_%s%s.png' % (card, view, run[1])
    path = os.path.join(run[0], name)
    return path if os.path.exists(path) else None


cards = sorted({n[3:].split('_', 1)[0] for n in os.listdir(runs[0][0]) if n.startswith('fh_') and n.endswith('.png')})
font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 22)
rows = []
print('%-28s %-26s %5s %5s %5s %5s %5s %5s %6s' % ('card / view', 'run', 'skin', 'L*', 'a*', 'b*', 'C*', 'L*sd', 'detail'))
for card in cards:
    for view in a.views:
        paths = [find(r, card, view) for r in runs]
        if not all(paths):
            continue
        ims = [Image.open(x).convert('RGB') for x in paths]
        for lab_, im in zip(labels, ims):
            s = stats(im)
            if s:
                print('%-28s %-26s %4.0f%% %5.1f %5.1f %5.1f %5.1f %5.1f %6.2f' % (
                    card + ' ' + view, lab_[:26], 100 * s['share'], s['L'], s['a'], s['b'], s['C'], s['Lsd'], s['detail']))
        w, h = ims[0].size
        t = a.tile
        whole = [im.resize((t, int(h * t / w)), Image.LANCZOS) for im in ims]
        cw, ch = t, int(t * 0.75)
        crops = [im.crop((w // 2 - cw // 2, h // 2 - ch // 2, w // 2 + cw // 2, h // 2 + ch // 2)) for im in ims]
        ls = [lin(np.asarray(c)) for c in crops]
        meds = [float(np.median(x @ np.array([0.2126, 0.7152, 0.0722]))) for x in ls]
        norm = [enc(x * (meds[0] / max(m, 1e-6))) for x, m in zip(ls, meds)]
        for kind, tiles in (('全图', whole), ('1:1', crops), ('1:1 亮度归一', norm)):
            row = Image.new('RGB', (t * len(tiles), tiles[0].size[1]))
            for k, im in enumerate(tiles):
                row.paste(im, (t * k, 0))
                ImageDraw.Draw(row).text((t * k + 8, 4), '%s · %s %s · %s' % (labels[k], card, view, kind), fill=(255, 255, 255),
                                         font=font, stroke_width=3, stroke_fill=(0, 0, 0))
            rows.append(row)
if rows:
    out = a.out or os.path.join(runs[-1][0], '_freeh_ab.jpg')
    total = Image.new('RGB', (max(r.size[0] for r in rows), sum(r.size[1] for r in rows)))
    y = 0
    for r in rows:
        total.paste(r, (0, y))
        y += r.size[1]
    total.save(out, quality=88)
    print(out)
