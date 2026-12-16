"""Ray-traced noise and bias, measured against a converged still (2026-11-13, a live test: heavy noise indoors, none outdoors;
docs/release/室内光照与噪点.md). Rewritten after a review (<notes>/reports/复查_20261113.md §④).

What it separates, per scene and arm:
  - **noise**  = each live frame minus the mean of the live frames: what changes from frame to frame (grain, boiling).
  - **bias**   = the mean of the live frames minus the converged still: what the live picture gets wrong on average
                 (an estimator's bias, a temporal clamp's, stable blotches).
The first version took "live minus still" as the noise. That mixed both, and the still differed from a live frame by more
than noise: its sub-pixel shifts (anti-aliased edges), its lens-sampled depth of field, time held. For comparability the
depth of field and the still's sub-pixel shifts are off here, both for the still and the live frames.

Also:
  - every number by brightness band (the dark is where it shows, and a whole-frame mean is blind there: the first bias test
    read a dark region 15 % too bright as 1.03x),
  - the noise at scales 1, 2, 4, 8 (box downsample: a low-pass, so grain falls away with scale and blotches stay),
  - convergence shown per arm and per band (half the frames against all of them),
  - a standing bias assertion between arms that should share an answer (`--same-answer`), per band, against each arm's own
    convergence noise in that band, and only when the arms' exposures match,
  - the chain's prediction: if the indoor noise is indirect, it is far smaller with the indirect light off. That is UNVERIFIED
    (the lamps are area lights with two random rays a pixel a frame; glowing surfaces go through ReSTIR DI). The direct A/B:
        --variants "gi_on;gi_off:Indirect light|Ray-traced indirect light|false"
    and read the noise table (do not pass both to --same-answer: they are meant to differ).

    python tools/rtbot/scripts/look_noise.py [--install] [--build <checkout>] [--frames 8] [--still 256]
        [--scenes indoor_room,outdoor_school] [--variants "a;b:Section|Key|Value"] [--same-answer a,b] [--tolerance 3]

Every synthetic check of the maths is in the commit that introduced it; re-run them after changing a formula here.
"""
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402
from studio_variants import parse_variants  # noqa: E402

SCENES = {
    'indoor_room': ('Official/koikatu_cs0005956.png', '室内台灯三人'),
    'indoor_porch': ('Official/koikatu_cs0000916.png', '门廊坐姿（半室内）'),
    'outdoor_school': ('Official/koikatu_cs0001376.png', '校门（室外白天）'),
}
PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
# held for comparability between the still and the live frames (the review: they differed by more than noise)
COMPARABLE = [('Look', 'Depth of field', 'false'), ('Look', 'Converged still: sub-pixel shifts', 'false')]
SCALES = (1, 2, 4, 8)
BANDS = [('暗部 0-5%', 0.0, 0.05), ('低中 5-15%', 0.05, 0.15), ('中 15-40%', 0.15, 0.40), ('亮 40-100%', 0.40, 1.01)]
CONVERGED_BAND = 0.01   # half the frames against all: within 1 % of the band's level (or the PNGs' quantisation floor)


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def _lin(path):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64) / 255.0
    a = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    return 0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]


def _down(a, s):
    """Box downsample by s: a low-pass - grain falls away with s, blotches larger than s do not."""
    if s <= 1:
        return a
    h, w = (a.shape[0] // s) * s, (a.shape[1] // s) * s
    return a[:h, :w].reshape(h // s, s, w // s, s).mean(axis=(1, 3))


def _bands(reference, mask=None):
    for name, lo, hi in BANDS:
        m = (reference >= lo) & (reference < hi)
        if mask is not None:
            m &= mask
        if m.sum() >= 200:
            yield name, m


# 2026-11-13, the first run (renders/20261113_152012): the lamp room's three characters are animated, and the frame-to-frame
# "noise" there was mostly their motion (3.7 times the dark band's level at 1x, hardly less at 8x). Blocks that move are left
# out of every number: a block is moving when any frame's mean lies more than a tenth from the frames' mean (with a floor, so
# the black does not count as moving on a speck), plus one block round it. Grain and GI blotches move a block's mean by a few
# per cent at most (the porch's, 2 %); a moving arm or head by tens of per cent
MOTION_BLOCK, MOTION_AT = 16, 0.10


def static_mask(frames):
    """Pixels in blocks that do not move across the frames (see MOTION_AT)."""
    import numpy as np
    B = MOTION_BLOCK
    h, w = (frames[0].shape[0] // B) * B, (frames[0].shape[1] // B) * B
    bm = np.array([f[:h, :w].reshape(h // B, B, w // B, B).mean(axis=(1, 3)) for f in frames])
    mean = bm.mean(axis=0)
    moving = (np.abs(bm - mean).max(axis=0) / np.maximum(mean, 0.01)) > MOTION_AT
    grown = moving.copy()
    grown[1:] |= moving[:-1]
    grown[:-1] |= moving[1:]
    grown[:, 1:] |= moving[:, :-1]
    grown[:, :-1] |= moving[:, 1:]
    out = np.zeros(frames[0].shape, bool)
    out[:h, :w] = np.kron(~grown, np.ones((B, B), bool)).astype(bool)
    return out


def quant_floor(reference, m):
    """The rms difference two independently 8-bit-quantised pictures of `reference` would show on `m`, relative to its level:
    the floor under any difference of two PNGs (in the dark band one sRGB step is about a tenth of the level - the first run
    asked 1 % of the stills there and could never call them converged)."""
    import numpy as np
    v = np.clip(reference[m], 0.0, 1.0)
    s = np.where(v <= 0.0031308, v * 12.92, 1.055 * v ** (1 / 2.4) - 0.055)
    c = np.round(s * 255.0)

    def lin(code):
        x = np.clip(code / 255.0, 0.0, 1.0)
        return np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4)
    step = lin(c + 0.5) - lin(c - 0.5)
    return float(np.sqrt(np.mean(2.0 * step ** 2 / 12.0))) / max(float(v.mean()), 1e-6)


def noise_and_bias(still, frames, mask=None):
    """Per band (static pixels only, when a mask is given): the noise (frames around their own mean) at each scale, and the
    bias (their mean against the still)."""
    import numpy as np
    mean = np.mean(frames, axis=0)
    out = {'bands': []}
    for name, m in _bands(still, mask):
        level = max(float(still[m].mean()), 1e-6)
        row = {'band': name, 'share': float(m.mean()), 'bias': float(mean[m].mean() - still[m].mean()) / level,
               'bias_rms': float(np.sqrt(((mean[m] - still[m]) ** 2).mean())) / level, 'noise': {},
               'floor': quant_floor(still, m) / np.sqrt(2.0)}   # one PNG's quantisation, the floor under the noise
        for s in SCALES:
            ms = _down(m.astype(np.float64), s) > 0.999      # downsampled cells wholly inside the band
            if ms.sum() < max(200 // (s * s), 20):
                continue
            mm = _down(mean, s)
            dev = [float(np.sqrt(((_down(f, s)[ms] - mm[ms]) ** 2).mean())) / level for f in frames]
            row['noise'][str(s)] = sum(dev) / len(dev)
        out['bands'].append(row)
    return out


def band_difference(a, b, reference, mask=None):
    """Per band of `reference`: the rms difference of two pictures relative to the band's level, and the quantisation floor
    under it (two PNGs)."""
    import numpy as np
    out, floors = {}, {}
    for name, m in _bands(reference, mask):
        level = max(float(reference[m].mean()), 1e-6)
        out[name] = float(np.sqrt(((a[m] - b[m]) ** 2).mean())) / level
        floors[name] = quant_floor(reference, m)
    return out, floors


def converged_in(per_band, floors):
    """Half the frames against all of them: converged where the difference is within 1 % of the level or 1.5 times what
    quantisation alone leaves, whichever is larger."""
    return all(v <= max(CONVERGED_BAND, 1.5 * floors.get(k, 0.0)) for k, v in per_band.items())


def arm_comparison(base, other, mask):
    """Two arms' live frames on the same static pixels, in absolute (display-linear) units, bands by the base arm's mean: the
    noise one arm adds or takes away, not judged against its own (darker or brighter) level."""
    import numpy as np
    mb, mo = np.mean(base, axis=0), np.mean(other, axis=0)
    rows = []
    for name, m in _bands(mb, mask):
        row = {'band': name, 'share': float(m.mean()), 'level_base': float(mb[m].mean()), 'level_other': float(mo[m].mean())}
        for s in (1, 4):
            ms = _down(m.astype(np.float64), s) > 0.999
            if ms.sum() < 20:
                continue
            nb = np.mean([np.sqrt(((_down(f, s)[ms] - _down(mb, s)[ms]) ** 2).mean()) for f in base])
            no = np.mean([np.sqrt(((_down(f, s)[ms] - _down(mo, s)[ms]) ** 2).mean()) for f in other])
            row['base_%d' % s], row['other_%d' % s], row['ratio_%d' % s] = float(nb), float(no), float(no / max(nb, 1e-9))
        rows.append(row)
    whole_b = float(np.mean([np.sqrt(((f[mask] - mb[mask]) ** 2).mean()) for f in base]))
    whole_o = float(np.mean([np.sqrt(((f[mask] - mo[mask]) ** 2).mean()) for f in other]))
    return {'bands': rows, 'static': float(mask.mean()), 'level_base': float(mb[mask].mean()),
            'level_other': float(mo[mask].mean()), 'noise_base': whole_b, 'noise_other': whole_o,
            'ratio': whole_o / max(whole_b, 1e-9)}


def whole_difference(a, b):
    import numpy as np
    return float(np.sqrt(((a - b) ** 2).mean())) / max(float(a.mean()), 1e-6)


def noise_by_light(still, direct, frames, mask=None):
    """The noise (frames around their own mean) where the lamps reach against where they do not, at the same brightness:
    relative noise is higher in the dark whatever its source, so the two sides are compared only inside brightness bands
    they share (the first version compared them whole and confirmed the chain whatever the data said).
    `direct` is the same view with the indirect light off; its own median splits lit from unlit."""
    import numpy as np
    mean = np.mean(frames, axis=0)
    keep = mask if mask is not None else np.ones(still.shape, bool)
    lit = direct >= max(float(np.median(direct[keep])), 1e-5)
    edges = np.quantile(still[keep], [0.0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875, 1.0])
    rows, weights, ratios = [], [], []
    for i in range(len(edges) - 1):
        lo, hi = edges[i], edges[i + 1] + (1e-9 if i == len(edges) - 2 else 0.0)
        band = (still >= lo) & (still < hi) & keep
        a, b = band & ~lit, band & lit
        if a.sum() < 300 or b.sum() < 300:
            rows.append({'from': float(lo), 'to': float(hi), 'shared': False})
            continue

        def rel(m):
            level = max(float(still[m].mean()), 1e-6)
            return sum(float(np.sqrt(((f[m] - mean[m]) ** 2).mean())) / level for f in frames) / len(frames)
        ra, rb = rel(a), rel(b)
        rows.append({'from': float(lo), 'to': float(hi), 'shared': True, 'indirect': ra, 'direct': rb, 'ratio': ra / max(rb, 1e-9)})
        weights.append(float(a.sum() + b.sum()))
        ratios.append(ra / max(rb, 1e-9))
    out = {'bands': rows, 'shared_bands': len(ratios)}
    if ratios:
        out['ratio'] = float(np.average(ratios, weights=weights))
        out['indirect'] = float(np.average([r['indirect'] for r in rows if r['shared']], weights=weights))
        out['direct'] = float(np.average([r['direct'] for r in rows if r['shared']], weights=weights))
        out['verdict'] = 'as predicted' if out['ratio'] >= 1.5 else 'CHAIN IN DOUBT'
    else:
        out['verdict'] = 'no shared brightness band'
    return out


def _partner(entry):
    """The still the final one was checked against (half its frames): recorded since 2026-11-13; for the first run's
    noise.json, the one taken just before it (still_half, still, still_x1, still_x2)."""
    if entry.get('still_half'):
        return entry['still_half']
    tag = '%s_%s' % (entry['scene'], entry['variant'])
    order = ['%s_%s_default.png' % (tag, s) for s in ('still_half', 'still', 'still_x1', 'still_x2')]
    full = entry.get('still')
    return order[order.index(full) - 1] if full in order and order.index(full) > 0 else None


def analyse(folder, entry):
    """Everything measured from one arm's pictures (in the run, and again from the files with `report --recompute`): what
    moves, the stills' convergence, the noise and bias, by light, the exposure."""
    def path(p):
        return os.path.join(folder, p)
    full, live = entry.get('still'), entry.get('live') or []
    entry['exposure'] = exposure_of(folder, full) if full else None
    if not full or len(live) < 3:
        return
    truth = _lin(path(full))
    fr = [_lin(path(p)) for p in live]
    mask = static_mask(fr)
    entry['static'] = float(mask.mean())
    half = _partner(entry)
    if half and os.path.exists(path(half)):
        per_band, floors = band_difference(_lin(path(half)), truth, truth, mask)
        entry['convergence'] = {'whole': whole_difference(_lin(path(half))[mask], truth[mask]), 'bands': per_band, 'floors': floors}
        entry['converged'] = converged_in(per_band, floors)
    entry.update(noise_and_bias(truth, fr, mask))
    if entry.get('still_direct') and os.path.exists(path(entry['still_direct'])):
        entry['by_light'] = noise_by_light(truth, _lin(path(entry['still_direct'])), fr, mask)
    exps = [e for e in (exposure_of(folder, p) for p in [full] + live) if e]
    entry.pop('exposure_drift', None)
    if exps and max(exps) / max(min(exps), 1e-9) > 1.02:
        entry['exposure_drift'] = [min(exps), max(exps)]


def exposure_of(folder, picture):
    try:
        with open(os.path.join(folder, os.path.splitext(picture)[0] + '.json'), encoding='utf-8') as f:
            return json.load(f).get('exposure')
    except (OSError, ValueError):
        return None


def main():
    frames = int(arg('--frames', '8'))
    still_frames = int(arg('--still', '256'))
    tolerance = float(arg('--tolerance', '3'))
    only = [s for s in (arg('--scenes') or '').split(',') if s]
    variants = parse_variants(arg('--variants', 'as_is'))
    same = [v for v in (arg('--same-answer') or '').split(',') if v] or [v for v, _ in variants]
    build = arg('--build', '')
    machine_before = load_now()
    session = Session(idle=3600, install='--install' in sys.argv, studio=True, fast=True, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    results = []
    try:
        # 2026-11-13 (review): clean first (the pollution check puts a stray setting back), then the pins on top
        with Bot(session=session, name='look_noise', caps=['config'], dirty='clean') as bot:

            def still(tag, n):
                bot.set('Look', 'Converged still: frames', str(n))
                bot.set('Look', 'Converged still', 'true')
                bot.wait(seconds=max(12.0, n / 12.0))        # the sum needs n frames; Studio runs 10-30 fps
                r = bot.shots(tag, shots='default', portraits='', holdeye=1, steady=2)
                bot.set('Look', 'Converged still', 'false')
                bot.wait(seconds=2)
                pics = [p for p in r.get('pictures', []) if p.endswith('.png')]
                return pics[0] if pics else None

            def path(p):
                return os.path.join(session.folder, p)

            try:
                for key, (scene, name) in SCENES.items():
                    if only and key not in only:
                        continue
                    bot.studio_scene(scene, settle=20)
                    for vname, settings in variants:
                        bot.restore()
                        for k, v in pins.items():
                            section, pkey = k.split('|', 1)
                            bot.set(section, pkey, str(v).lower() if isinstance(v, bool) else str(v))
                        for section, pkey, value in COMPARABLE + list(settings):
                            bot.set(section, pkey, value)
                        bot.set('Look', 'Converged still', 'false')
                        tag = '%s_%s' % (key, vname)
                        entry = {'scene': key, 'name': name, 'variant': vname}
                        # convergence per arm and per band: half the frames against all of them; more frames if not settled
                        n = still_frames
                        half, full = still('%s_still_half' % tag, max(n // 2, 8)), still('%s_still' % tag, n)
                        for tries in range(3):
                            if not (half and full):
                                break
                            f = _lin(path(full))
                            per_band, floors = band_difference(_lin(path(half)), f, f)
                            if converged_in(per_band, floors) or tries == 2:
                                break       # (all pixels here: what moves is only known from the live frames below)
                            n *= 2
                            half, full = full, still('%s_still_x%d' % (tag, tries + 1), n)
                        entry.update(still_frames_used=n, still=full, still_half=half)
                        # the same view with the indirect light off: where it is dark, the lamps do not reach
                        bot.set('Indirect light', 'Ray-traced indirect light', 'false')
                        entry['still_direct'] = still('%s_still_direct' % tag, max(n // 4, 8))
                        bot.set('Indirect light', 'Ray-traced indirect light', 'true')
                        for section, pkey, value in settings:   # an arm that switches the indirect light keeps its own
                            bot.set(section, pkey, value)
                        bot.wait(seconds=2)
                        live = []
                        for i in range(frames):
                            r = bot.shots('%s_live%d' % (tag, i), shots='default', portraits='', holdeye=1, steady=3)
                            live += [p for p in r.get('pictures', []) if p.endswith('.png')]
                        entry['live'] = live
                        analyse(session.folder, entry)
                        results.append(entry)
                        print(tag, 'converged' if entry.get('converged') else 'NOT CONVERGED', flush=True)
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'noise.json'), 'w', encoding='utf-8') as f:
            json.dump(results, f, ensure_ascii=False, indent=1)
    write_report(session.folder, results, same, tolerance, machine_before)


def write_report(folder, results, same, tolerance, machine_before):
    def path(p):
        return os.path.join(folder, p)

    # the standing bias assertion, per band: arms that should share an answer, their stills against each one's own
    # convergence noise in that band - and only when they were taken at one exposure
    frames_cache, masks = {}, {}

    def frames_of(e):
        k = (e['scene'], e['variant'])
        if k not in frames_cache:
            live = [p for p in e.get('live') or [] if os.path.exists(path(p))]
            frames_cache[k] = [_lin(path(p)) for p in live] if len(live) >= 3 else None
        return frames_cache[k]

    def static_of(e):
        k = (e['scene'], e['variant'])
        if k not in masks:
            fr = frames_of(e)
            masks[k] = static_mask(fr) if fr else None
        return masks[k]

    bias = []
    by_scene = {}
    for e in results:
        if e['variant'] in same:
            by_scene.setdefault(e['scene'], []).append(e)
    for key, arms in by_scene.items():
        for i in range(len(arms)):
            for j in range(i + 1, len(arms)):
                a, b = arms[i], arms[j]
                if not (a.get('still') and b.get('still')):
                    continue
                sa, sb = _lin(path(a['still'])), _lin(path(b['still']))
                ma, mb = static_of(a), static_of(b)
                both = ma & mb if ma is not None and mb is not None else None
                diff, floors = band_difference(sa, sb, sa, both)
                ca, cb = a.get('convergence', {}).get('bands', {}), b.get('convergence', {}).get('bands', {})
                worst = None
                for band, d in diff.items():
                    # each side's own convergence noise, and never below what quantising two PNGs leaves
                    own = max(ca.get(band, CONVERGED_BAND), cb.get(band, CONVERGED_BAND), floors.get(band, 0.0), 1e-4)
                    t = d / own
                    if worst is None or t > worst[2]:
                        worst = (band, d, t, own)
                ea, eb = a.get('exposure'), b.get('exposure')
                same_exposure = bool(ea and eb and max(ea, eb) / max(min(ea, eb), 1e-9) <= 1.02)
                if worst:
                    bias.append({'scene': key, 'a': a['variant'], 'b': b['variant'], 'band': worst[0], 'difference': worst[1],
                                 'times': worst[2], 'own': worst[3], 'verdict': 'BIAS' if worst[2] > tolerance else 'ok',
                                 'trusted': bool(a.get('converged') and b.get('converged') and same_exposure),
                                 'why_not': ([] if a.get('converged') and b.get('converged') else ['有一侧未收敛']) +
                                            ([] if same_exposure else ['两侧曝光不同'])})
    # every other arm of a scene against its first, on the pixels static in both, in absolute units
    arms_cmp = []
    scenes = {}
    for e in results:
        scenes.setdefault(e['scene'], []).append(e)
    for key, arms in scenes.items():
        base = arms[0]
        for other in arms[1:]:
            fb, fo, mb, mo = frames_of(base), frames_of(other), static_of(base), static_of(other)
            if fb and fo and mb is not None and mo is not None:
                arms_cmp.append((base, other, arm_comparison(fb, fo, mb & mo)))
    lines = ['# 光追噪点与偏差（对收敛静帧，%s）' % os.path.basename(folder), '', load_line(machine_before, load_now()), '',
             '**噪点** = 各实时帧减去实时帧的均值（帧与帧之间的变化）；**偏差** = 实时帧均值减去收敛静帧（平均下来错在哪）。',
             '景深和静帧的亚像素抖动都关着，让静帧和实时帧可比。全部按亮度段报，暗部才是显眼的地方。',
             '**在动的块（%d×%d 像素块里任一帧偏离均值超过 %d %%）连同周围一圈都不算**：会动的角色的动作不是噪点。' %
             (MOTION_BLOCK, MOTION_BLOCK, int(MOTION_AT * 100)),
             '收敛：半数帧的静帧对全部帧的静帧，每段相差在 1 % 以内、或在两张 8 位 PNG 量化本身留下的 1.5 倍以内。', '']
    if arms_cmp:
        lines += ['## 变体对比（同一批静止像素，绝对单位，按第一个变体的亮度分段）', '',
                  '倍数 = 该变体的帧间噪点 / 第一个变体的。关掉某样东西后倍数远小于 1，噪点才是它带来的。', '',
                  '| 场景 | 对比 | 静止部分 | 亮度（前→后） | 亮度段 | 1× 前 | 1× 后 | 1× 倍数 | 4× 倍数 |', '|---|---|---|---|---|---|---|---|---|']
        for base, other, c in arms_cmp:
            lines.append('| %s | %s → %s | %.0f %% | %.4f → %.4f | **整体** | %.5f | %.5f | **%.2f×** | |' % (
                base['name'], base['variant'], other['variant'], 100 * c['static'], c['level_base'], c['level_other'],
                c['noise_base'], c['noise_other'], c['ratio']))
            for r in c['bands']:
                lines.append('| | | | %.4f → %.4f | %s | %s | %s | %s | %s |' % (
                    r['level_base'], r['level_other'], r['band'],
                    '%.5f' % r['base_1'] if 'base_1' in r else '—', '%.5f' % r['other_1'] if 'other_1' in r else '—',
                    '%.2f×' % r['ratio_1'] if 'ratio_1' in r else '—', '%.2f×' % r['ratio_4'] if 'ratio_4' in r else '—'))
        lines.append('')
    if bias:
        lines += ['## 偏差断言（应当同一答案的变体：样本数只该改方差，不该改期望）', '',
                  '每个亮度段里两侧收敛静帧之差，除以该段两侧各自的收敛噪声，取最差的一段。超过 %g 倍判为偏差。' % tolerance,
                  '', '| 场景 | A | B | 最差的段 | 两者之差 | 收敛噪声 | 倍数 | 判定 |', '|---|---|---|---|---|---|---|---|']
        for x in bias:
            lines.append('| %s | %s | %s | %s | %.4f | %.4f | %.1f× | %s |' % (
                x['scene'], x['a'], x['b'], x['band'], x['difference'], x['own'], x['times'],
                x['verdict'] + ('' if x['trusted'] else '（不可信：%s）' % '、'.join(x['why_not']))))
        lines.append('')
    lines += ['## 噪点（帧间，相对该段亮度；1× 颗粒，8× 大块）', '',
              '**1× 降而 8× 升 = 把噪点搬走了，不是去掉了**。', '',
              '量化底 = 单张 8 位 PNG 的量化在该段留下的 rms：1× 接近它，就是已经量不出更细的颗粒了。', '',
              '| 场景 | 变体 | 静止部分 | 收敛 | 亮度段 | 1× | 2× | 4× | 8× | 量化底 | 偏差（均值） |',
              '|---|---|---|---|---|---|---|---|---|---|---|']
    for e in results:
        for b in e.get('bands', []):
            lines.append('| %s | %s | %s | %s | %s | %s | %s | %+.3f |' % (
                e['name'], e['variant'], '%.0f %%' % (100 * e['static']) if 'static' in e else '—',
                ('是（%d 帧）' % e.get('still_frames_used', 0)) if e.get('converged') else '**否**', b['band'],
                ' | '.join('%.4f' % b['noise'][str(s)] if str(s) in b['noise'] else '—' for s in SCALES),
                '%.4f' % b['floor'] if 'floor' in b else '—', b['bias']))
    by_light = [e for e in results if e.get('by_light', {}).get('ratio')]
    if by_light:
        lines += ['', '## 噪点在哪：直接光照到的面 vs 间接光主导的面（同一亮度段内比较）', '',
                  '**未验证的假设**：室内噪点在间接光上。灯是面光源（每像素每帧 2 条随机光线），发光面走 ReSTIR DI，',
                  '所以直接光并不是"天然干净"。倍数远低于 1.5 就说明这个假设不成立。最直接的验证是 GI 关的 A/B（见文件头）。', '',
                  '| 场景 | 变体 | 间接主导 | 直接照到 | 倍数 | 判定 |', '|---|---|---|---|---|---|']
        for e in by_light:
            b = e['by_light']
            lines.append('| %s | %s | %.4f | %.4f | %.2f× | %s |' % (
                e['name'], e['variant'], b['indirect'], b['direct'], b['ratio'],
                '符合假设' if b['verdict'] == 'as predicted' else '**假设存疑**'))
        lines.append('')
    exps = {}
    for e in results:
        if e.get('exposure'):
            exps.setdefault(e['scene'], []).append((e['variant'], e['exposure']))
    uneven = {k: v for k, v in exps.items() if len(v) > 1 and max(x[1] for x in v) / max(min(x[1] for x in v), 1e-9) > 1.02}
    if uneven:
        lines += ['', '## 注意：同一场景各变体的曝光不同，变体之间的数字不可比', '']
        for k, v in uneven.items():
            lines.append('- %s：%s' % (k, '，'.join('%s %.4g' % x for x in v)))
    drift = [e for e in results if e.get('exposure_drift')]
    if drift:
        lines += ['', '## 注意：同一变体内曝光变了', '']
        for e in drift:
            lines.append('- %s %s：%.4g – %.4g' % (e['name'], e['variant'], *e['exposure_drift']))
    out = os.path.join(folder, 'noise.md')
    with open(out, 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print(out)


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':   # again from noise.json, no game (--recompute: from the pictures)
        folder = os.path.abspath(sys.argv[2])
        with open(os.path.join(folder, 'noise.json'), encoding='utf-8') as fh:
            data = json.load(fh)
        if '--recompute' in sys.argv:
            for entry in data:
                analyse(folder, entry)
            with open(os.path.join(folder, 'noise.json'), 'w', encoding='utf-8') as fh:
                json.dump(data, fh, ensure_ascii=False, indent=1)
        write_report(folder, data, [v for v in (arg('--same-answer') or '').split(',') if v] or sorted({e['variant'] for e in data}),
                     float(arg('--tolerance', '3')), {})
    else:
        main()
