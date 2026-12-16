"""Stage 0 of the HDR plan (docs/hdr): SDR / HDR pairs of real frames, made offline, nothing of the mod changed. A frame's inputs
to the film curve (scene light, glare, air, marks, the settings) and its finished SDR picture come from one and the same frame;
CameraTonemap.shader's pass 0 done again here must give that SDR picture (the check), then the same with a longer shoulder gives
the HDR one, and their ratio (the gain map, the plan's way B) lifts the finished SDR picture's highlights.

    python tools/hdr/stage0.py [--in renders/hdr_stage0] [--out renders/hdr_review] [--white 296] [--peaks 455,1200] [--only street_pho]
"""
import argparse
import glob
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from hdr_files import ROOT, srgb_encode, write_jxr, write_png  # noqa: E402

LUMA = np.array([0.2126, 0.7152, 0.0722], np.float32)
KNEE = 0.76      # where the HDR shoulder leaves the SDR curve (display linear): PBR Neutral's own start of compression
OFFSET = 1 / 64  # the gain map's: black stays black, no ratio of two zeros


def load(path):
    with open(path, 'rb') as f:
        w, h = np.fromfile(f, np.int32, 2)
        return np.fromfile(f, np.float16).reshape(h, w, 4).astype(np.float32)


def settings(path):
    out = {}
    for line in open(path, encoding='utf-8-sig'):
        k, v = line.strip().split('=', 1)
        if k.startswith('_KKSU_'):
            v = [float(x) for x in v.split(',')]
            out[k[6:]] = v[0] if len(v) == 1 else v
    return out


def resize(a, h, w):
    """bilinear, texel centres, clamped: the shader's sampling of its half-size inputs"""
    def axis(n, size):
        p = np.clip((np.arange(n, dtype=np.float32) + 0.5) / n * size - 0.5, 0, size - 1)
        i = np.minimum(p.astype(np.int32), size - 1)
        return i, np.minimum(i + 1, size - 1), p - i
    y0, y1, fy = axis(h, a.shape[0])
    x0, x1, fx = axis(w, a.shape[1])
    fy, fx = fy[:, None, None], fx[None, :, None]
    top = a[y0][:, x0] * (1 - fx) + a[y0][:, x1] * fx
    return top * (1 - fy) + (a[y1][:, x0] * (1 - fx) + a[y1][:, x1] * fx) * fy


def tent(a):
    """the glare's last 3 x 3 filter: its taps stand one of its texels apart"""
    p = np.pad(a, ((1, 1), (1, 1), (0, 0)), 'edge')
    rows = p[:-2] + 2 * p[1:-1] + p[2:]
    return (rows[:, :-2] + 2 * rows[:, 1:-1] + rows[:, 2:]) / 16


def exposed(scene, glare, mask, fog, g):
    """pass 0 up to the film curve"""
    h, w = scene.shape[:2]
    c = scene[..., :3].copy()
    if g['RTFogSize'][2] > 0.5 and g['StillCount'] < 0.5:
        air = resize(fog, h, w)
        drawn = np.clip(resize(mask[..., 3:], h, w), 0, 1) if g['GlareMaskOn'] > 0.5 else 1.0
        c += (c * np.clip(air[..., 3:], 0, 1) + np.maximum(air[..., :3], 0) - c) * drawn
    e = g['CameraExposure'] if g['CameraExposure'] > 0 else 1.0
    if g['BloomParams'][2] > 0.5:
        share = min(max(g['BloomParams'][0], 0), 1)
        c = np.maximum(c, 0) * (1 - share) + resize(tent(glare[..., :3]), h, w) * (g['BloomParams'][1] / e * share)
    white = np.array(g['CameraWhite'][:3], np.float32) if g['CameraWhite'][3] > 0.5 else 1.0
    x = np.maximum(c, 0) * e * white
    if g['FilmCurve'] > 3.5 and g['PhotoLens'][2] > 0.5:
        t, aspect = g['PhotoLens'][:2]
        px = ((np.arange(w, dtype=np.float32) + 0.5) / w * 2 - 1) * aspect * t
        py = ((np.arange(h, dtype=np.float32) + 0.5) / h * 2 - 1) * t
        x *= (1 / (1 + px[None, :] ** 2 + py[:, None] ** 2) ** 2)[..., None]
    if 1.5 < g['FilmCurve'] < 2.5 and g['FilmLook'][3] > 0.5:
        x = 0.18 * (np.maximum(x * g['FilmLook'][0], 1e-7) / 0.18) ** g['FilmLook'][1]
    return x


def camera_grey(v):
    s = np.log2(np.maximum(v, 1e-10) / 0.18)
    poly = lambda t: (((-0.0568398 * t - 0.493951) * t + 0.88925) * t + 19.4416) * t + 49.9962  # noqa: E731
    to_y = lambda L: np.where(L > 8, (np.maximum(L, 0) + 16) ** 3 / 116 ** 3, L / 903.3)  # noqa: E731
    L = np.where(s > 2.5, 93.8 + 6.2 * np.clip((s - 2.5) / 0.7, 0, 1), poly(np.clip(s, -4, 2.5)))
    return np.clip(np.where(s < -4, to_y(poly(-4.0)) * np.exp2(np.minimum(s, -4) + 4), to_y(L)), 0, 1)


def agx_grey(v):
    lo, hi = -12.47393, 4.026069
    t = (np.clip(np.log2(np.maximum(v, 1e-10)), lo, hi) - lo) / (hi - lo)
    t2 = t * t
    t4 = t2 * t2
    y = 15.5 * t4 * t2 - 40.14 * t4 * t + 31.96 * t4 - 6.868 * t2 * t + 0.4298 * t2 + 0.1191 * t - 0.00232
    return np.clip(np.maximum(y, 0) ** 2.2, 0, 1)


def aces(x):
    return np.clip(x * (2.51 * x + 0.03) / (x * (2.43 * x + 0.59) + 0.14), 0, 1)


def agx(x):
    """AgX per channel, as the shader's Agx (its mul(v, m): v as a row)"""
    inset = np.array([[0.842479062253094, 0.0423282422610123, 0.0423756549057051], [0.0784335999999992, 0.878468636469772, 0.0784336],
                      [0.0792237451477643, 0.0791661274605434, 0.879142973793104]])
    outset = np.array([[1.19687900512017, -0.0528968517574562, -0.0529716355144438], [-0.0980208811401368, 1.15190312990417, -0.0980434501171241],
                       [-0.0990297440797205, -0.0989611768448433, 1.15107367264116]])
    lo, hi = -12.47393, 4.026069
    t = (np.clip(np.log2(np.maximum(np.maximum(x, 1e-10) @ inset, 1e-10)), lo, hi) - lo) / (hi - lo)
    t2 = t * t
    t4 = t2 * t2
    y = (15.5 * t4 * t2 - 40.14 * t4 * t + 31.96 * t4 - 6.868 * t2 * t + 0.4298 * t2 + 0.1191 * t - 0.00232) @ outset
    return np.clip(np.maximum(y, 0) ** 2.2, 0, 1)


def per_channel(x, g):
    """curves 0 (ACES, with the colour it takes given back) and 1 (AgX)"""
    if g['FilmCurve'] > 0.5:
        return agx(x).astype(np.float32)
    y = aces(x)
    l0 = (y @ LUMA)[..., None]
    ch = y - l0
    room = np.where(ch > 1e-4, (1 - l0) / np.maximum(ch, 1e-4), np.where(ch < -1e-4, l0 / np.maximum(-ch, 1e-4), 1e4))
    t = np.clip((l0 - 0.3) / 0.55, 0, 1)
    return (l0 + ch * np.maximum(np.minimum(1 + max(g['FilmColour'], 0) * t * t * (3 - 2 * t), room.min(-1, keepdims=True)), 1)).astype(np.float32)


def longer(curve, peak):
    """a curve that ends at 1, going on from KNEE (its value and slope there) towards peak"""
    if peak <= 1:
        return curve
    lo, hi = 1e-3, 64.0
    for _ in range(60):
        mid = (lo * hi) ** 0.5
        lo, hi = (mid, hi) if float(curve(np.float64(mid))) < KNEE else (lo, mid)
    k = float(curve(np.float64(lo * 1.001)) - curve(np.float64(lo * 0.999))) / (lo * 0.002)

    def f(v):
        u = k * np.maximum(v - lo, 0)
        return np.where(v <= lo, curve(v), KNEE + u / (1 + u / (peak - KNEE)))
    return f


def film(x, g, peak):
    curve = g['FilmCurve']
    if curve > 2.5:
        if curve > 3.5:
            grey = longer(camera_grey, peak)
            m = x.max(-1, keepdims=True)
            mc = m
        else:
            grey = longer(agx_grey, peak)
            x = x * g['FilmLook'][0]
            m = x.max(-1, keepdims=True)
            mc = 0.18 * (np.maximum(m, 1e-10) / 0.18) ** g['FilmLook'][1]
        f = grey(mc).astype(np.float32)
        y = x * (f / np.maximum(m, 1e-10))
        t = 1 - 1 / (0.15 * np.maximum(mc - f, 0) + 1)
        return np.clip(y + (f - y) * t, 0, peak)
    if curve < 1.5:
        if peak > 1:
            raise SystemExit('ACES and AgX only as the SDR picture has them here')
        return per_channel(x, g)
    y = (x @ LUMA)[..., None]
    c = x * np.where(y > 1e-6, np.maximum(y - np.where(y < 0.08, y - 6.25 * y * y, 0.04), 0) / np.maximum(y, 1e-6), 0)
    m = c.max(-1, keepdims=True)
    d = peak - KNEE
    new = np.where(m < KNEE, m, peak - d * d / np.maximum(m + d - KNEE, 1e-6))
    c = c * (new / np.maximum(m, 1e-10))
    t = 1 - 1 / (0.15 * (m - new) + 1)
    return np.clip(c + (new - c) * t, 0, peak)


def grade(y, g, peak):
    """night vision, the look's grade, the display scale with the black level"""
    if g['NightVision'] > 0:
        l0 = (y @ LUMA)[..., None]
        t = np.clip((l0 - 0.03) / 0.27, 0, 1)
        rods = np.concatenate([l0 * 0.88, l0 * 0.98, np.minimum(l0 * 1.18, 1)], -1)
        y = y + (rods - y) * (min(g['NightVision'], 1) * (1 - t * t * (3 - 2 * t)))
    sat, split, on, black = g['LookGrade']
    if on > 0.5:
        l0 = (y @ LUMA)[..., None]
        ch = y - l0
        room = np.where(ch > 1e-4, (peak - l0) / np.maximum(ch, 1e-4), np.where(ch < -1e-4, l0 / np.maximum(-ch, 1e-4), 1e4))
        y = l0 + ch * np.minimum(max(sat, 0), room.min(-1, keepdims=True))
        t = np.clip((l0 - 0.08) / 0.47, 0, 1)
        t = t * t * (3 - 2 * t)
        tint = np.array([0.94, 0.99, 1.10], np.float32) * (1 - t) + np.array([1.07, 1.0, 0.90], np.float32) * t
        tint /= (tint @ LUMA)[..., None]
        y = np.clip(y * (1 + (tint - 1) * min(max(split, 0), 1)), 0, peak)
    # UnityCG's LinearToGammaSpace and GammaToLinearSpace, approximations that part from sRGB by some code values near black:
    # as the shader has them up to 1, sRGB's own curve past it (they meet at 1)
    s = np.maximum(1.055 * np.maximum(y, 0) ** 0.416666667 - 0.055, 0)
    if on > 0.5 and black > 0:
        s = s * (1 - black) + black
    return np.where(s <= 1, s * (s * (s * 0.305306011 + 0.682171111) + 0.012522878), ((s + 0.055) / 1.055) ** 2.4).astype(np.float32)


def match(picture, sdr):
    """the picture in the scene light's row order (blits may turn it), whether it was turned, and its difference in code values"""
    rgb = np.clip(picture[..., :3], 0, 1)
    few = slice(None, None, 8)
    want = srgb_encode(sdr[few, few])
    turned = np.abs(srgb_encode(rgb[::-1][few, few]) - want).mean() < np.abs(srgb_encode(rgb[few, few]) - want).mean()
    rgb = rgb[::-1] if turned else rgb
    return rgb, turned, np.abs(srgb_encode(rgb) - srgb_encode(sdr)) * 255


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--in', dest='src', default=os.path.join(ROOT, 'renders', 'hdr_stage0'))
    ap.add_argument('--out', default=os.path.join(ROOT, 'renders', 'hdr_review'))
    ap.add_argument('--white', type=float, default=296)
    ap.add_argument('--peaks', default='455,1200')
    ap.add_argument('--only', default='')
    ap.add_argument('--allow', type=float, default=1.0, help='the mean difference from the game allowed, code values')
    ap.add_argument('--check', action='store_true', help='compare only, write nothing')
    a = ap.parse_args()
    for path in sorted(glob.glob(os.path.join(a.src, '*.txt'))):
        name = os.path.splitext(os.path.basename(path))[0]
        if name == 'request' or (a.only and name not in a.only.split(',')):
            continue
        g = settings(path)
        part = {k: load(os.path.join(a.src, name + '.' + k)) for k in ('scene', 'glare', 'mask', 'fog', 'curve', 'final')}
        x = exposed(part['scene'], part['glare'], part['mask'], part['fog'], g)
        sdr = grade(film(x, g, 1.0), g, 1.0)
        # the picture right after pass 0 is what this must give (but for its dither, 1 code value at most); the finished one has
        # the camera's later effects in it
        curve, _, d = match(part['curve'], sdr)
        shown, flip, later = match(part['final'], sdr)
        print('%s：曲线 %g，曝光 ×%.3f | 重算与"刚过曲线"相差（8 位码值）平均 %.2f，99%% 分位 %.1f | 与最终画面（含后期）平均 %.2f' %
              (name, g['FilmCurve'], g['CameraExposure'], d.mean(), np.percentile(d, 99), later.mean()), flush=True)
        if d.mean() > a.allow:
            print('   对不上（上限 %.1f）：这一帧不出图' % a.allow, flush=True)
            continue
        if a.check:
            continue
        up = slice(None, None, -1 if flip else 1)  # the finished picture's own rows: top first
        stem = os.path.join(a.out, name)
        os.makedirs(a.out, exist_ok=True)
        write_png(shown[up].astype(np.float64) * a.white, stem + '_SDR.png', a.white)
        for peak in (float(p) for p in a.peaks.split(',')):
            hdr = grade(film(x, g, peak / a.white), g, peak / a.white)
            same = sdr.max(-1) < KNEE * 0.9
            gain = (hdr + OFFSET) / (sdr + OFFSET)
            nits = np.clip((shown + OFFSET) * gain - OFFSET, 0, peak / a.white) * a.white
            top = nits.max(-1)
            write_jxr(nits[up], '%s_HDR_峰值%d.jxr' % (stem, peak))
            print('   峰值 %4d：亮过 SDR 白的面积 %.2f%%，最亮 %.0f，99.9%% 分位 %.0f，全幅平均 %.0f 尼特；中间调增益最大偏离 %.4f' %
                  (peak, 100 * (top > a.white * 1.02).mean(), top.max(), np.percentile(top, 99.9), (nits @ LUMA).mean(), np.abs(gain[same] - 1).max()), flush=True)


if __name__ == '__main__':
    main()
