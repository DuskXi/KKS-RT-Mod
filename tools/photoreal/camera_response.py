"""Real cameras' JPEG response measured from the Middlebury registered ColorChecker RAW / JPEG pairs (vision.middlebury.edu/color/data,
checker24s-RAW-JPG; "We grant permission to use and publish all images on this website" - cite A. Chakrabarti, D. Scharstein,
T. Zickler, "An empirical camera model for Internet color vision", BMVC 2009). For the photoreal style's camera
(docs/release/拟真风格.md P1.4).

Per camera, from the registered 6 x 4 chart (65 px a patch; the middle half of each sampled):
  tone curve  - the neutral row (white ... black, patches 19 - 24) at the four exposures (-2 .. +1 stops), under tungsten light
                with the tungsten white balance (neutral in the JPEG): JPEG L* against the stops of the RAW (linear) green
                relative to the 18 % patch at the nominal exposure (e3)
  mid grey    - the 18 % patch's JPEG value and L* at e3
  headroom    - the stops above that 18 % patch where the JPEG clips (the curve reaches 250 / 255)
  saturation  - the colour patches' JPEG chroma against the reference sRGB values' (e3; patches with no channel clipped)
  auto WB     - (cameras with wb2) the neutral patches' a*, b* under tungsten light with the camera's auto white balance:
                how much warmth a camera leaves

    python -I tools/photoreal/camera_response.py <checker24s folder> <out folder>
"""
import json
import math
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

# X-Rite ColorChecker 24 (classic) published sRGB values (row by row; 19 - 24 the neutral row)
CHECKER = [
    (115, 82, 68), (194, 150, 130), (98, 122, 157), (87, 108, 67), (133, 128, 177), (103, 189, 170),
    (214, 126, 44), (80, 91, 166), (193, 90, 99), (94, 60, 108), (157, 188, 64), (224, 163, 46),
    (56, 61, 150), (70, 148, 73), (175, 54, 60), (231, 199, 31), (187, 86, 149), (8, 133, 161),
    (243, 243, 242), (200, 200, 200), (160, 160, 160), (122, 122, 121), (85, 85, 85), (52, 52, 52),
]
CELL = 65
STOPS = {'e1': -2, 'e2': -1, 'e3': 0, 'e4': 1}


def srgb_to_lin(v):
    v = np.asarray(v, np.float64) / 255.0
    return np.where(v <= 0.04045, v / 12.92, ((v + 0.055) / 1.055) ** 2.4)


def lab(rgb8):
    r, g, b = srgb_to_lin(rgb8)
    x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.9505
    y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.089
    f = [t ** (1 / 3) if t > 0.008856 else 7.787 * t + 16 / 116 for t in (x, y, z)]
    return 116 * f[1] - 16, 500 * (f[0] - f[1]), 200 * (f[1] - f[2])


def patches(path):
    a = np.asarray(Image.open(path).convert('RGB'), np.float64)
    out = []
    for row in range(4):
        for col in range(6):
            y0, x0 = row * CELL + CELL // 4, col * CELL + CELL // 4
            out.append(a[y0:y0 + CELL // 2, x0:x0 + CELL // 2].reshape(-1, 3).mean(0))
    return out


def camera(folder):
    files = set(os.listdir(folder))
    res = {'name': os.path.basename(folder)}
    pts = []  # (stops, jpeg L*, jpeg 0-255 mean, raw green)
    base = None
    for e, st in STOPS.items():
        j, r = 'wb1i1%s-jpg.png' % e, 'wb1i1%s-raw.png' % e
        if j not in files or r not in files:
            continue
        jp, rp = patches(os.path.join(folder, j)), patches(os.path.join(folder, r))
        if e == 'e3':
            base = rp[21][1]
            res['mid_grey_jpeg'] = float(np.mean(jp[21]))
            res['mid_grey_L'] = lab(jp[21])[0]
            # saturation: the colour patches (1 - 18) whose JPEG has no channel at 0 / 255
            ratios = []
            for k in range(18):
                if jp[k].max() >= 250 or jp[k].min() <= 5:
                    continue
                L1, a1, b1 = lab(jp[k])
                L0, a0, b0 = lab(CHECKER[k])
                ratios.append(math.hypot(a1, b1) / max(math.hypot(a0, b0), 1e-6))
            res['chroma_ratio'] = float(np.median(ratios)) if ratios else None
            res['neutral_ab_tungsten_fixed'] = [float(np.mean([lab(jp[k])[i] for k in range(18, 24)])) for i in (1, 2)]
        for k in range(18, 24):
            pts.append((k, st, rp[k][1], lab(jp[k])[0], float(np.mean(jp[k])), float(jp[k].max()), float(rp[k].max())))
    if base is None or base <= 0:
        res['error'] = 'no e3 pair'
        return res, []
    curve = []
    for k, st, rg, L, jm, jmax, rmax in pts:
        if rg < 1.5 or rmax >= 254:  # the RAW too dark to read (8 bits) or clipped
            continue
        curve.append((math.log2(rg / base), L, jm, jmax))
    curve.sort()
    res['points'] = len(curve)
    clip = [s for s, L, jm, jmax in curve if jmax >= 250]
    res['clip_stops'] = min(clip) if clip else None
    # auto white balance under tungsten (wb2i1e3), when the camera has it
    if 'wb2i1e3-jpg.png' in files:
        jp = patches(os.path.join(folder, 'wb2i1e3-jpg.png'))
        res['neutral_ab_tungsten_auto'] = [float(np.mean([lab(jp[k])[i] for k in range(19, 23)])) for i in (1, 2)]
    if 'wb2i2e3-jpg.png' in files:
        jp = patches(os.path.join(folder, 'wb2i2e3-jpg.png'))
        res['neutral_ab_daylight_auto'] = [float(np.mean([lab(jp[k])[i] for k in range(19, 23)])) for i in (1, 2)]
    return res, curve


def plot(curves, out):
    W, H = 900, 600
    im = Image.new('RGB', (W, H), (255, 255, 255))
    d = ImageDraw.Draw(im)
    def px(s, L):
        return 60 + (s + 7) / 10 * (W - 80), H - 40 - L / 100 * (H - 60)
    for s in range(-7, 4):
        x, _ = px(s, 0)
        d.line([(x, 20), (x, H - 40)], fill=(225, 225, 225))
        d.text((x - 6, H - 34), '%+d' % s, fill=(0, 0, 0))
    for L in range(0, 101, 10):
        _, y = px(-7, L)
        d.line([(60, y), (W - 20, y)], fill=(225, 225, 225))
        d.text((30, y - 6), str(L), fill=(0, 0, 0))
    for name, c in curves.items():
        col = tuple(int(v) for v in (np.array([hash(name) % 200, hash(name * 2) % 200, hash(name * 3) % 200])))
        for s, L, jm, jmax in c:
            x, y = px(s, L)
            d.ellipse([x - 2, y - 2, x + 2, y + 2], fill=col)
    d.text((70, 24), 'JPEG L* against the stops from the 18 % patch at the nominal exposure (RAW green), tungsten light + tungsten WB', fill=(0, 0, 0))
    im.save(out)


def main():
    src, out = sys.argv[1], sys.argv[2]
    os.makedirs(out, exist_ok=True)
    results, curves = [], {}
    for name in sorted(os.listdir(src)):
        folder = os.path.join(src, name)
        if not os.path.isdir(folder):
            continue
        res, curve = camera(folder)
        results.append(res)
        curves[name] = curve
        print('%-24s mid grey %5s (L* %4s)  clip at %5s stops  chroma x%4s  points %3s  tungsten fixed a*b* %s  auto %s / daylight auto %s' % (
            name, '%.0f' % res['mid_grey_jpeg'] if 'mid_grey_jpeg' in res else '-',
            '%.1f' % res['mid_grey_L'] if 'mid_grey_L' in res else '-',
            '%+.2f' % res['clip_stops'] if res.get('clip_stops') is not None else '-',
            '%.2f' % res['chroma_ratio'] if res.get('chroma_ratio') else '-', res.get('points', 0),
            '%+.1f %+.1f' % tuple(res['neutral_ab_tungsten_fixed']) if 'neutral_ab_tungsten_fixed' in res else '-',
            '%+.1f %+.1f' % tuple(res['neutral_ab_tungsten_auto']) if 'neutral_ab_tungsten_auto' in res else '-',
            '%+.1f %+.1f' % tuple(res['neutral_ab_daylight_auto']) if 'neutral_ab_daylight_auto' in res else '-'))
    with open(os.path.join(out, 'cameras.json'), 'w', encoding='utf-8') as f:
        json.dump({'cameras': results, 'curves': {k: v for k, v in curves.items()}}, f, indent=1)
    plot(curves, os.path.join(out, 'tone_curves.png'))
    print(out)


if __name__ == '__main__':
    main()
