"""Synthetic checks of look_noise.py's maths (2026-11-13): each check can fail. No game; run after changing a formula there.

    python tools/rtbot/scripts/look_noise_selftest.py
"""
import json
import os
import sys
import tempfile

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import look_noise as ln  # noqa: E402

rng = np.random.default_rng(7)
H, W = 256, 384
# a truth with all four bands: a horizontal ramp of brightness 0.005 .. 0.9 (linear)
x = np.linspace(0, 1, W)[None, :].repeat(H, 0)
truth = 0.005 + 0.895 * x ** 2
fails = []


def check(name, ok, detail):
    print(('PASS ' if ok else 'FAIL ') + name + ': ' + detail)
    if not ok:
        fails.append(name)


# 1. pure grain: noise at 1x near sigma/level, falling with scale (about 1/s for iid), bias near 0
sigma = 0.02
frames = [truth * (1 + sigma * rng.standard_normal(truth.shape)) for _ in range(8)]
r = ln.noise_and_bias(truth, frames)
mid = [b for b in r['bands'] if b['band'].startswith('中')][0]
n1, n8 = mid['noise']['1'], mid['noise']['8']
check('grain level', 0.6 * sigma < n1 < 1.2 * sigma, '1x %.4f (sigma %.3f; frames around their mean: x sqrt(7/8))' % (n1, sigma))
check('grain falls with scale', n8 < n1 / 4, '8x %.4f vs 1x %.4f' % (n8, n1))
check('grain no bias', all(abs(b['bias']) < 0.01 for b in r['bands']), str(['%+.4f' % b['bias'] for b in r['bands']]))

# 2. blotches: a per-frame field smooth over 32 px - stays at 8x
def blotch():
    small = rng.standard_normal((H // 32 + 1, W // 32 + 1))
    big = np.kron(small, np.ones((32, 32)))[:H, :W]
    return big
frames = [truth * (1 + sigma * blotch()) for _ in range(8)]
r = ln.noise_and_bias(truth, frames)
mid = [b for b in r['bands'] if b['band'].startswith('中')][0]
check('blotches stay at 8x', mid['noise']['8'] > 0.7 * mid['noise']['1'], '1x %.4f 8x %.4f' % (mid['noise']['1'], mid['noise']['8']))

# 3. a bias only in the dark band: +15 %, little noise; whole-frame mean would hide it
frames = []
for _ in range(8):
    f = truth * (1 + 0.002 * rng.standard_normal(truth.shape))
    f = np.where(truth < 0.05, f * 1.15, f)
    frames.append(f)
r = ln.noise_and_bias(truth, frames)
dark = [b for b in r['bands'] if b['band'].startswith('暗')][0]
bright = [b for b in r['bands'] if b['band'].startswith('亮')][0]
whole = float(np.mean(np.mean(frames, 0))) / float(truth.mean())
check('dark bias found', 0.13 < dark['bias'] < 0.17, 'dark %+.3f, bright %+.4f, whole-frame ratio %.3f' % (dark['bias'], bright['bias'], whole))
check('bias is not noise', dark['noise']['1'] < 0.01, 'dark noise %.4f' % dark['noise']['1'])

# 4. by light, at shared brightness: unlit (left half rows) noisier than lit
lit_mask = np.zeros_like(truth, bool)
lit_mask[: H // 2] = True
direct = np.where(lit_mask, truth, truth * 0.01)
def frames_by(s_unlit, s_lit):
    return [truth * (1 + np.where(lit_mask, s_lit, s_unlit) * rng.standard_normal(truth.shape)) for _ in range(8)]
b = ln.noise_by_light(truth, direct, frames_by(0.06, 0.02))
check('by light: indirect noisier', b['verdict'] == 'as predicted' and 2.5 < b['ratio'] < 3.5, 'ratio %.2f %s' % (b['ratio'], b['verdict']))
b = ln.noise_by_light(truth, direct, frames_by(0.02, 0.02))
check('by light: equal reads equal', b['verdict'] == 'CHAIN IN DOUBT' and 0.85 < b['ratio'] < 1.15, 'ratio %.2f %s' % (b['ratio'], b['verdict']))
# confound: lit = the bright half of the picture, unlit = the dark half, same ABSOLUTE noise -> relative noise higher in the dark;
# banding must not read that as "indirect noisier"
lit2 = truth >= np.median(truth)
direct2 = np.where(lit2, truth, truth * 0.01)
fr = [truth + 0.003 * rng.standard_normal(truth.shape) for _ in range(8)]
b = ln.noise_by_light(truth, direct2, fr)
check('by light: brightness confound not read as indirect', b.get('verdict') != 'as predicted',
      'shared bands %d, %s' % (b['shared_bands'], b.get('verdict')))

# the same confound with overlap: lit mostly where bright, but both sides present in the middle bands
lit3 = (truth + 0.3 * rng.random(truth.shape)) >= np.median(truth) + 0.15
direct3 = np.where(lit3, truth, truth * 0.01)
b = ln.noise_by_light(truth, direct3, fr)
check('by light: overlapping confound reads near 1', b.get('shared_bands', 0) >= 2 and b.get('verdict') == 'CHAIN IN DOUBT',
      'shared bands %d, ratio %s, %s' % (b['shared_bands'], '%.2f' % b['ratio'] if 'ratio' in b else '-', b.get('verdict')))
whole_ratio = (np.mean([np.sqrt(((f - np.mean(fr, 0))[~lit3] ** 2).mean()) for f in fr]) / truth[~lit3].mean()) / \
              (np.mean([np.sqrt(((f - np.mean(fr, 0))[lit3] ** 2).mean()) for f in fr]) / truth[lit3].mean())
print('     (unbanded, the first version would have read %.2fx)' % whole_ratio)

# 6. motion (an animated character): a bright square that moves between frames, over grain; left out, the grain reads true
def moving_frames(sig, shift):
    out = []
    for i in range(8):
        f = truth * (1 + sig * rng.standard_normal(truth.shape))
        y0, x0 = 60 + (i % 4) * shift, 150 + (i % 3) * shift
        f[y0:y0 + 64, x0:x0 + 48] = 0.6
        out.append(f)
    return out
fr = moving_frames(0.02, 6)
mask = ln.static_mask(fr)
moved = np.zeros(truth.shape, bool)
moved[60:60 + 64 + 18, 150:150 + 48 + 12] = True
check('motion: the moving square is left out', not (mask & moved).any() and mask.mean() > 0.8,
      'static %.0f %%, overlap with the square %d px' % (100 * mask.mean(), int((mask & moved).sum())))
mid_m = [b for b in ln.noise_and_bias(truth, fr, mask)['bands'] if b['band'].startswith('中')][0]['noise']['1']
mid_all = [b for b in ln.noise_and_bias(truth, fr)['bands'] if b['band'].startswith('中')][0]['noise']['1']
check('motion: masked noise reads the grain', 0.6 * sigma < mid_m < 1.2 * sigma and mid_all > 1.5 * mid_m,
      'masked %.4f, unmasked %.4f (grain %.3f)' % (mid_m, mid_all, sigma))
fr_still = [truth * (1 + 0.02 * rng.standard_normal(truth.shape)) for _ in range(8)]
check('motion: grain alone is not motion', ln.static_mask(fr_still).mean() > 0.97, 'static %.1f %%' % (100 * ln.static_mask(fr_still).mean()))

# 7. arm comparison on the same pixels, absolute: half the noise reads 0.5; a darker arm with the same absolute noise reads 1
full_mask = np.ones(truth.shape, bool)
base = [truth + 0.004 * rng.standard_normal(truth.shape) for _ in range(8)]
half = [truth + 0.002 * rng.standard_normal(truth.shape) for _ in range(8)]
dark = [truth * 0.5 + 0.004 * rng.standard_normal(truth.shape) for _ in range(8)]
r_half = ln.arm_comparison(base, half, full_mask)['ratio']
r_dark = ln.arm_comparison(base, dark, full_mask)['ratio']
check('arms: half the noise reads 0.5', 0.45 < r_half < 0.55, '%.2f' % r_half)
check('arms: darker, same absolute noise reads 1', 0.9 < r_dark < 1.1, '%.2f' % r_dark)

# 8. convergence against the PNGs' quantisation floor: two quantisations of one picture are converged, a 5 % change is not
def q(lin):
    s = np.where(lin <= 0.0031308, lin * 12.92, 1.055 * np.clip(lin, 0, 1) ** (1 / 2.4) - 0.055)
    c = np.round(np.clip(s, 0, 1) * 255) / 255
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)
a1 = q(truth * (1 + 0.003 * rng.standard_normal(truth.shape)))
a2 = q(truth * (1 + 0.003 * rng.standard_normal(truth.shape)))
pb, fl = ln.band_difference(a1, a2, a2)
check('convergence: quantisation alone counts as converged', ln.converged_in(pb, fl),
      ' '.join('%s %.3f/%.3f' % (k[:2], pb[k], fl[k]) for k in pb))
pb2, fl2 = ln.band_difference(a1, q(truth * 1.05), a2)
check('convergence: a 5 % change does not', not ln.converged_in(pb2, fl2), ' '.join('%s %.3f' % (k[:2], v) for k, v in pb2.items()))

# 5. the report's bias assertion, through PNGs
folder = tempfile.mkdtemp(prefix='look_noise_test_')
def save(name, lin, exposure):
    s = np.where(lin <= 0.0031308, lin * 12.92, 1.055 * np.clip(lin, 0, 1) ** (1 / 2.4) - 0.055)
    Image.fromarray((np.clip(s, 0, 1) * 255 + 0.5).astype(np.uint8)).convert('RGB').save(os.path.join(folder, name + '.png'))
    with open(os.path.join(folder, name + '.json'), 'w') as f:
        json.dump({'exposure': exposure}, f)
    return name + '.png'
results = []
conv = {'whole': 0.002, 'bands': {'暗部 0-5%': 0.004, '低中 5-15%': 0.004, '中 15-40%': 0.004, '亮 40-100%': 0.004}}
for v, pic, exp in (('a', truth, 1.0), ('b', truth, 1.0), ('c', np.where(truth < 0.05, truth * 1.12, truth), 1.0),
                    ('d', truth, 1.5)):
    results.append({'scene': 's', 'name': 'S', 'variant': v, 'still': save('still_' + v, pic, exp), 'converged': True,
                    'convergence': conv, 'exposure': exp, 'still_frames_used': 256, 'bands': []})
ln.write_report(folder, results, ['a', 'b', 'c', 'd'], 3.0, {})
md = open(os.path.join(folder, 'noise.md'), encoding='utf-8').read()
rows = [l for l in md.splitlines() if l.startswith('| s |')]
def row(a, b_):
    return [l for l in rows if l.startswith('| s | %s | %s |' % (a, b_))][0]
check('same answer: ok', '| ok |' in row('a', 'b'), row('a', 'b'))
check('dark-band bias caught', 'BIAS' in row('a', 'c') and '暗部' in row('a', 'c'), row('a', 'c'))
check('different exposure untrusted', '两侧曝光不同' in row('a', 'd'), row('a', 'd'))
check('exposure note', '曝光不同' in md and '变体之间的数字不可比' in md, 'note present')
print(folder)
print('ALL PASS' if not fails else 'FAILED: ' + ', '.join(fails))
