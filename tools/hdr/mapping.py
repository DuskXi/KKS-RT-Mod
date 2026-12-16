"""HDR pictures mapped from the scene's light itself, not from the SDR picture (docs/hdr, the second round: the first lacked the
punch HDR video has over SDR). Frames as tools/hdr/stage0.py reads them. In order: the scene light after the exposure and the white
balance (the glare the curve adds scaled: a display that really gets bright makes it in the eye) -> the style's own film curve up
to a quarter of white, its dark end and its contrast as the style has them -> above that no shoulder: light goes on with one slope
(log against log) as the scene has it, where the SDR curve bends over -> the style's saturation and tint, no black lift -> nits ->
the display's peak by ITU-R BT.2390's EETF (Hermite spline in PQ) on the brightest channel, colour scaled with it, not bleached.

A first try mapped scene 1.0 to diffuse white with BT.2100's end-to-end gamma, as television does: flat and dim here (the eye's
meter puts a sunlit floor at 0.4 - 0.6, and the styles' dark end lies in their curves).

    python tools/hdr/mapping.py --set beach_ani_2=10_name ... [--in renders/hdr_stage0] [--out DIR] [--peak 1200]
"""
import argparse
import os

import numpy as np

from hdr_files import P3_TO_REC709, ROOT, pq_decode, pq_encode, srgb_encode, write_jxr, write_png
from stage0 import LUMA, OFFSET, aces, agx_grey, camera_grey, exposed, film, grade, load, match, per_channel, resize, settings

# white: nits of the styles' display white (1.0); slope: above PIVOT, log light out against log light in (the styles' own at mid
# grey: 1.25 - 1.28); glare: the share of the SDR's glare kept; wide: how far saturated colours go from Rec.709's primaries
# towards Display P3's (0 as they are)
PIVOT = 0.25
# mid: contrast about mid grey (the third round: the midtones' contrast was still too weak, the highlights' contrast was kept and stays): see midtones
STRONG = dict(white=296, slope=1.35, glare=0.33, wide=0.5)
ROUNDS = {
    2: {'标准': dict(white=203, slope=1.2, glare=0.5, wide=0.0), '强': STRONG},
    3: {'第二轮强': STRONG, '对比1': dict(STRONG, mid=1.2), '对比2': dict(STRONG, mid=1.4), '对比3': dict(STRONG, mid=1.7)},
    # the third round judged by eye: 2 and 3 good, 3 stronger, but much goes black; no lifting of the least value (the SDR picture's haze
    # came from that). dark: how much of what the style's curve takes from the shade is given back - a factor, black stays 0
    4: {'对比2': dict(STRONG, mid=1.4), '对比3': dict(STRONG, mid=1.7), '对比3_暗部还原一半': dict(STRONG, mid=1.7, dark=0.5, depth=2.0),
        '对比3_暗部还原全部': dict(STRONG, mid=1.7, dark=1.0, depth=1.5)},
    # the fourth round: giving the shade back breaks the contrast, so it is not used: the curve of contrast 3 left alone, the light moved along it instead.
    # key: the share of the way the scene's middle is brought to mid grey, upwards only (see key_stops); local: by region, the
    # bright ones left as they are
    5: {'对比3': dict(STRONG, mid=1.7), '曝光半量': dict(STRONG, mid=1.7, key=0.5), '曝光全量': dict(STRONG, mid=1.7, key=1.0),
        '分区补光': dict(STRONG, mid=1.7, key=0.7, local=True)},
    # the shade of contrast 3 is black as mush: C, by region (2026-12-13)
    6: {'对比3': dict(STRONG, mid=1.7), '暗部C局部': dict(STRONG, mid=1.7, region=True)},
}
GREY = 0.18  # the pivot, display linear: 53 nits under a white of 296
SOURCE_PEAK = 10000.0
TABLE = []


def eetf(nits, peak):
    """BT.2390's, black to black (an OLED's black is 0)"""
    top = pq_encode(SOURCE_PEAK)
    e = pq_encode(nits) / top
    end = pq_encode(peak) / top
    knee = 1.5 * end - 0.5
    t = np.clip((e - knee) / (1 - knee), 0, 1)
    spline = (2 * t ** 3 - 3 * t ** 2 + 1) * knee + (t ** 3 - 2 * t ** 2 + t) * (1 - knee) + (-2 * t ** 3 + 3 * t ** 2) * end
    return np.where(e < knee, nits, pq_decode(np.where(e < knee, 0, spline) * top))


def later_effects(final, curve):
    """what the camera's later effects did (the vignette, the game's grading) as a smooth factor of each channel: 8 x 8 means, so
    the SDR picture's 8-bit steps stay out of the HDR one. By channel: the grading warms skin, a factor of the brightness alone
    left it paler; held near the brightness's own where a channel is nearly empty"""
    h, w = curve.shape[0] // 8 * 8, curve.shape[1] // 8 * 8
    mean = lambda a: a[:h, :w].reshape(h // 8, 8, w // 8, 8, 3).mean((1, 3))  # noqa: E731
    f, c = mean(final), mean(curve)
    whole = ((f @ LUMA + 2e-4) / (c @ LUMA + 2e-4))[..., None]
    ratio = np.clip((f + 2e-4) / (c + 2e-4), 0.75 * whole, 1.25 * whole)
    return resize(np.clip(ratio, 0, 1.6).astype(np.float32), *curve.shape[:2])


def open_film(x, g, slope, dark=0.0):
    """the style's curve below PIVOT, a straight line (log, log) above it. dark: below, how far towards the straight line of the
    curve's own slope at mid grey, from its toe (a film's, made for a display that cannot show deep shade)"""
    if g['FilmCurve'] < 1.5:  # ACES, AgX per channel: their own picture, brighter past PIVOT by what the shoulder holds back
        curve = agx_grey if g['FilmCurve'] > 0.5 else aces
        lo, hi = 1e-3, 64.0
        for _ in range(60):
            mid = (lo * hi) ** 0.5
            lo, hi = (mid, hi) if float(curve(np.float64(mid))) < PIVOT else (lo, mid)
        m = np.maximum(x.max(-1, keepdims=True), 1e-10)
        return per_channel(x, g) * np.where(m > lo, PIVOT * (m / lo) ** slope / np.maximum(curve(m), PIVOT), 1).astype(np.float32)
    if g['FilmCurve'] > 2.5:
        if g['FilmCurve'] > 3.5:
            curve, contrast = camera_grey, 1.0
        else:
            curve, contrast = agx_grey, g['FilmLook'][1]
            x = x * g['FilmLook'][0]
        m = np.maximum(x.max(-1, keepdims=True), 1e-10)
        v = 0.18 * (m / 0.18) ** contrast
        lo, hi = 1e-3, 64.0
        for _ in range(60):
            mid = (lo * hi) ** 0.5
            lo, hi = (mid, hi) if float(curve(np.float64(mid))) < PIVOT else (lo, mid)
        e = 0.02  # the curve's slope at mid grey, log against log, against v
        own = float((np.log(curve(np.float64(0.18 * (1 + e)))) - np.log(curve(np.float64(0.18 * (1 - e))))) / (np.log(1 + e) - np.log(1 - e)))
        low = np.maximum(curve(v), 1e-12)
        low = low * np.maximum(PIVOT * (v / lo) ** own / low, 1.0) ** dark
        out = np.where(v < lo, low, PIVOT * (v / lo) ** (slope / contrast))
        return x * (out / m).astype(np.float32)
    y = (x @ LUMA)[..., None]  # PBR Neutral, its contrast already in x (exposed): the toe, then nothing up to its shoulder
    toe = np.where(y > 1e-6, np.maximum(y - np.where(y < 0.08, y - 6.25 * y * y, 0.04), 0) / np.maximum(y, 1e-6), 0)
    meet = PIVOT + 0.04  # the luminance the toe takes to PIVOT: below it the toe given back, meeting the old one there
    toe = np.where(y < meet, np.maximum(toe, 1e-6) ** (1 - dark) * (PIVOT / meet) ** dark, toe)
    c = x * toe
    m = np.maximum(c.max(-1, keepdims=True), 1e-10)
    own = g['FilmLook'][1] if g['FilmLook'][3] > 0.5 else 1.0
    return c * np.where(m < PIVOT, 1, (m / PIVOT) ** (slope / own - 1)).astype(np.float32)


def midtones(y, contrast, depth=3.0):
    """steeper about mid grey, in stops from it. Below: contrast times the stops down to about depth of them, on from there in
    parallel: the shade at most (contrast - 1) x depth stops down, black stays black. Above: up by at most a third of a stop on the way to white and back on the old curve by then
    and a half stops over it - the bright end as it was, no brighter picture as a whole"""
    l0 = np.maximum((y @ LUMA)[..., None], 1e-9)
    e = np.log2(l0 / GREY)
    more = np.where(e < 0, depth * np.tanh(e / depth), e * np.exp(-(e / 1.6) ** 2))
    return y * np.exp2((contrast - 1) * more).astype(np.float32)


def region_line(e):
    """a, b of the line a * e + b from a pixel's stops to its region's: a guided filter (He, Sun and Tang 2010), an eighth of the
    size, its window a twelfth of the height each way"""
    h, w = e.shape
    cells = e[:h // 8 * 8, :w // 8 * 8].reshape(h // 8, 8, w // 8, 8)
    r = max(h // 8 // 12, 2)

    def box(a):
        c = np.pad(np.cumsum(np.cumsum(np.pad(a, r, 'edge').astype(np.float64), 0), 1), ((1, 0), (1, 0)))
        n = 2 * r + 1
        return (c[n:, n:] - c[:-n, n:] - c[n:, :-n] + c[:-n, :-n]) / n ** 2
    mean = box(cells.mean((1, 3)))
    spread = np.maximum(box((cells ** 2).mean((1, 3))) - mean ** 2, 0)
    a = spread / (spread + 0.6)
    return [resize(box(v)[..., None].astype(np.float32), h, w)[..., 0] for v in (a, mean * (1 - a))]


def midtones_by_region(y, contrast, depth=3.0):
    """the sixth round's C (2026-12-13): midtones' contrast, but in the shade the region's own level comes back, deeper
    down, to where the style's curve has it, and the detail within it keeps the full contrast. native/HdrLayer.hlsl, Midtones"""
    step = lambda x, lo, hi: (lambda t: t * t * (3 - 2 * t))(np.clip((x - lo) / (hi - lo), 0, 1))  # noqa: E731
    above = lambda e: np.where(e > 0, (contrast - 1) * e * np.exp(-(e / 1.6) ** 2), 0)  # noqa: E731
    below = lambda e: np.where(e < 0, (contrast - 1) * depth * np.tanh(e / depth), 0)  # noqa: E731
    e = np.maximum(np.log2(np.maximum(y @ LUMA, 1e-9) / GREY), -12.0)
    a, b = region_line(e)
    region = a * e + b
    own = above(region) + below(region) * (1 - step(-region, 2, 7)) + np.where(region < 0, (contrast - 1) * (e - region), 0)
    plain = above(e) + below(e)
    more = np.minimum(plain + (own - plain) * step(-region, 1, 2.5), above(e))
    return y * np.exp2(more)[..., None].astype(np.float32)


def key_stops(light, share, most=1.5):
    """how many stops the exposure goes up so that the scene's middle (the logarithmic mean of the light between its 10th and 90th
    percentile; the key of Reinhard, Stark, Shirley and Ferwerda 2002) comes to mid grey, by this share of the way. Never down:
    a scene bright enough stays. The SDR picture's eye meters the bright part, to keep it off its shoulder: HDR has room there"""
    v = np.log2(np.maximum(light, 1e-6))
    lo, hi = np.percentile(v, [10, 90])
    return float(np.clip(share * (np.log2(0.18) - v[(v >= lo) & (v <= hi)].mean()), 0, most))


def region_stops(light, share, most=1.5):
    """the same by region: the light's large-scale level (a guided filter, He, Sun and Tang 2010: it keeps to edges, no halos)
    brought towards mid grey, upwards only. Within a region every ratio stays"""
    h, w = light.shape
    small = np.log2(np.maximum(light[:h // 8 * 8, :w // 8 * 8].reshape(h // 8, 8, w // 8, 8).mean((1, 3)), 1e-6)).astype(np.float64)
    radius = max(h // 8 // 12, 2)

    def box(a):
        p = np.pad(a, radius, 'edge')
        c = np.pad(np.cumsum(np.cumsum(p, 0), 1), ((1, 0), (1, 0)))
        n = 2 * radius + 1
        return (c[n:, n:] - c[:-n, n:] - c[n:, :-n] + c[:-n, :-n]) / n ** 2
    mean = box(small)
    var = box(small * small) - mean ** 2
    a = var / (var + 1.0)
    base = box(a) * small + box(mean * (1 - a))
    up = share * np.clip(np.log2(0.18) - base, 0, most / share)
    return resize(up[..., None].astype(np.float32), h, w)


def mapped(part, g, look, peak):
    s = dict(g)
    s['BloomParams'] = [g['BloomParams'][0] * look['glare']] + g['BloomParams'][1:]
    x = exposed(part['scene'], part['glare'], part['mask'], part['fog'], s)
    if look.get('key'):
        neutral = 1.5 < g['FilmCurve'] < 2.5 and g['FilmLook'][3] > 0.5  # its contrast is in x already: stops count that much more
        own = g['FilmLook'][1] if neutral else 1.0
        light = 0.18 * (np.maximum(x @ LUMA, 0) / 0.18) ** (1 / own)
        stops = (region_stops if look.get('local') else key_stops)(light, look['key'])
        print('   %s：曝光 %s 档' % ('分区' if look.get('local') else '整幅', '+%.2f' % stops if np.isscalar(stops) else '+%.2f – +%.2f' % (stops.min(), stops.max())))
        x = x * np.exp2(np.float32(own) * stops)
    y = open_film(x, g, look['slope'], look.get('dark', 0.0))
    if g['NightVision'] > 0:
        l0 = (y @ LUMA)[..., None]
        t = np.clip((l0 - 0.03) / 0.27, 0, 1)
        y = y + (l0 * np.array([0.88, 0.98, 1.18], np.float32) - y) * (min(g['NightVision'], 1) * (1 - t * t * (3 - 2 * t)))
    y = grade_linear(y, g, SOURCE_PEAK / look['white'])
    if look.get('mid', 1.0) != 1.0:
        y = (midtones_by_region if look.get('region') else midtones)(y, look['mid'], look.get('depth', 3.0))
    if look['wide'] > 0:
        m = np.maximum(y.max(-1, keepdims=True), 1e-8)
        sat = np.clip((m - y.min(-1, keepdims=True)) / m, 0, 1)
        y = y + (y @ P3_TO_REC709.T.astype(np.float32) - y) * (look['wide'] * sat * sat)
    nits = y * look['white'] * later_effects(match(part['final'], part['sdr'])[0], match(part['curve'], part['sdr'])[0])
    m = np.maximum(nits.max(-1, keepdims=True), 1e-6)
    return nits * (eetf(m, peak) / m).astype(np.float32)


def grade_linear(y, g, top):
    """the style's saturation and its warm light / cool shade, without the display scale's round trip"""
    sat, split, on, _ = g['LookGrade']
    if on <= 0.5:
        return np.clip(y, 0, top)
    l0 = (y @ LUMA)[..., None]
    ch = y - l0
    room = np.where(ch < -1e-6, l0 / np.maximum(-ch, 1e-6), 1e4)
    y = l0 + ch * np.minimum(max(sat, 0), room.min(-1, keepdims=True))
    t = np.clip((l0 - 0.08) / 0.47, 0, 1)
    t = t * t * (3 - 2 * t)
    tint = np.array([0.94, 0.99, 1.10], np.float32) * (1 - t) + np.array([1.07, 1.0, 0.90], np.float32) * t
    tint /= (tint @ LUMA)[..., None]
    return np.clip(y * (1 + (tint - 1) * min(max(split, 0), 1)), 0, top)


def report(name, nits, area_above):
    l0 = nits @ LUMA
    q = np.percentile(l0, [5, 50, 95, 99.9])
    TABLE.append((name, *np.percentile(l0, [5, 25, 50, 75, 95, 99.9]), float(l0.mean())))
    print('   %-4s 最暗5%% %7.3f | 中位 %6.1f | 95%% %6.1f | 99.9%% %6.0f | 最亮通道 %5.0f | 全幅平均 %4.0f 尼特 | 亮过 %d 尼特的面积 %.2f%% | 超出 Rec.709 的面积 %.2f%%' %
          (name, q[0], q[1], q[2], q[3], nits.max(), l0.mean(), area_above, 100 * (nits.max(-1) > area_above).mean(), 100 * (nits.min(-1) < -0.5).mean()), flush=True)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--set', nargs='+', required=True, help='frame=name of the files')
    ap.add_argument('--in', dest='src', default=os.path.join(ROOT, 'renders', 'hdr_stage0'))
    ap.add_argument('--round', type=int, default=5, choices=sorted(ROUNDS))
    ap.add_argument('--out')
    ap.add_argument('--looks', default='', help='only these of the round, with commas')
    ap.add_argument('--peak', type=float, default=1200)
    ap.add_argument('--desk', type=float, default=296, help="Windows' SDR white: how bright the SDR picture is shown")
    a = ap.parse_args()
    a.out = a.out or os.path.join(ROOT, 'renders', 'hdr_review', {2: '第二轮_映射候选', 3: '第三轮_中间调对比', 4: '第四轮_暗部还原', 5: '第五轮_只移曝光'}[a.round])
    looks = {k: v for k, v in ROUNDS[a.round].items() if not a.looks or k in a.looks.split(',')}
    os.makedirs(a.out, exist_ok=True)
    for item in a.set:
        frame, name = item.split('=', 1)
        g = settings(os.path.join(a.src, frame + '.txt'))
        part = {k: load(os.path.join(a.src, frame + '.' + k)) for k in ('scene', 'glare', 'mask', 'fog', 'curve', 'final')}
        x = exposed(part['scene'], part['glare'], part['mask'], part['fog'], g)
        sdr = part['sdr'] = grade(film(x, g, 1.0), g, 1.0)
        off = match(part['curve'], sdr)[2].mean()
        if off > 1.0:
            raise SystemExit('%s：重算和游戏画面差 %.2f 个码值，不出图' % (frame, off))
        shown, flip, _ = match(part['final'], sdr)
        up = slice(None, None, -1 if flip else 1)
        stem = os.path.join(a.out, name)
        print('%s（%s），核对差 %.2f 码值' % (name, frame, off), flush=True)
        write_png(shown[up].astype(np.float64) * a.desk, stem + '_a_SDR.png', a.desk)
        report('SDR', shown * a.desk, 300)
        p = a.peak / a.desk
        gain = (grade(film(x, g, p), g, p) + OFFSET) / (sdr + OFFSET)
        out = {'保守': np.clip((shown + OFFSET) * gain - OFFSET, 0, p) * a.desk} if a.round == 2 else {}
        for look in looks:
            out[look] = mapped(part, g, looks[look], a.peak)
        for letter, (look, nits) in zip('bcdefg', out.items()):
            report(look, nits, 300)
            write_jxr(nits[up], '%s_%s_HDR_%s.jxr' % (stem, letter, look))
            # for a look at the composition only (an automated check sees no HDR): 400 nits as white, clipped
            write_png(np.clip(nits[up][::4, ::4], 0, None), os.path.join(os.environ.get('HDR_PREVIEW', a.out), '%s_%s_预览.png' % (name, look)), 400) if os.environ.get('HDR_PREVIEW') else None
        if os.environ.get('HDR_TABLE'):
            with open(os.path.join(os.environ['HDR_TABLE'], name + '.tsv'), 'w', encoding='utf-8') as f:
                f.writelines('\t'.join([r[0]] + ['%.3f' % v for v in r[1:]]) + '\n' for r in TABLE)
        TABLE.clear()


if __name__ == '__main__':
    main()
