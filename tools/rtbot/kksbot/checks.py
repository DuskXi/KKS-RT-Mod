"""Automatic pass / fail for a script's pictures (no game needed): each check measures, compares with a limit and is kept;
report() prints the table, writes checks.json beside the pictures and says whether everything passed.

    from kksbot.checks import Checks
    ck = Checks(bot.folder)
    ck.picture(p)                                   # healthy: not black / blown, no missing-shader magenta, no fireflies, record
    ck.same(a, b, mean=3)                           # a setting that must not show: the two pictures alike
    ck.differs(a, b, mean=0.5)                      # a change that must show
    ck.not_noisier(a, b, by=1.25)                   # b's grain on flat surfaces not above a's by more than 25 %
    ck.stat(p, 'KKS_RTBridge.unifiedLive', equal=True)
    ok = ck.report()                                # or sys.exit(ck.exit_code())

The default limits come from measured bot pictures (2026-11-04, 36 pictures of 12 jobs, day and night, rooms and outside):
mean luminance 41 - 123 (0 - 255; a moonlit night, as 0.10.83 draws it: 2.7 - 3.1, three quarters of it below 4), the share
below 4 up to 0.35 in the others (the minshuku at night), above 251 up to 0.016, magenta (the
error shader's 255, 0, 255) none, fireflies 0 - 6.6 per megapixel (85 on the beach by day: the sky through the leaves, single
bright pixels among dark ones - a broken ray tracer's sparkles run to thousands), the flat-surface grain (10th percentile of
32 x 32 blocks) 0.05 - 0.63. Each limit sits well outside what was seen, so a check fails on a broken picture, not on a dark scene.
"""
import json
import os

import numpy as np
from PIL import Image

from .sheets import compare, record

_LUMA = np.array([0.2126, 0.7152, 0.0722], np.float32)
# Immerkaer 1996 (fast noise variance estimation): the difference of two Laplacians, blind to edges and slopes of the first order
_NOISE_KERNEL = ((0, 0, 1), (0, 1, -2), (0, 2, 1), (1, 0, -2), (1, 1, 4), (1, 2, -2), (2, 0, 1), (2, 1, -2), (2, 2, 1))


def _luminance(picture):
    return np.asarray(Image.open(picture).convert('RGB'), np.float32) @ _LUMA


def grain(picture, block=32, percentile=10):
    """The grain on the picture's flattest surfaces (0 - 255 of luminance): Immerkaer's estimate of the noise's sigma in each
    block x block block, the given percentile of the blocks (low: the flat ones, where grain shows; edges and texture raise
    the others)."""
    lum = _luminance(picture)
    h, w = lum.shape
    lap = np.zeros((h - 2, w - 2), np.float32)
    for dy, dx, k in _NOISE_KERNEL:
        lap += k * lum[dy:dy + h - 2, dx:dx + w - 2]
    lap = np.abs(lap)
    bh, bw = lap.shape[0] // block, lap.shape[1] // block
    blocks = lap[:bh * block, :bw * block].reshape(bh, block, bw, block).mean(axis=(1, 3)) * np.sqrt(np.pi / 2) / 6
    return float(np.percentile(blocks, percentile))


def health(picture):
    """A picture's health measures: mean luminance, the shares black (< 4) and blown (> 251), the share of the error
    shader's magenta, fireflies (pixels 60 above all 8 neighbours) per megapixel, the flat-surface grain."""
    rgb = np.asarray(Image.open(picture).convert('RGB'), np.float32)
    lum = rgb @ _LUMA
    h, w = lum.shape
    centre = lum[1:-1, 1:-1]
    around = np.full_like(centre, -1.0)
    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            if dy or dx:
                around = np.maximum(around, lum[1 + dy:h - 1 + dy, 1 + dx:w - 1 + dx])
    r, g, b = rgb[..., 0], rgb[..., 1], rgb[..., 2]
    return {'mean': float(lum.mean()), 'black': float((lum < 4).mean()), 'blown': float((lum > 251).mean()),
            'magenta': float(((r > 200) & (g < 50) & (b > 200)).mean()),
            'fireflies': float((centre - around > 60).sum() / (h * w / 1e6)), 'grain': grain(picture)}


def _dig(data, path):
    for part in path.split('.'):
        if not isinstance(data, dict) or part not in data:
            return None
        data = data[part]
    return data


class Checks:
    """The checks of one script's run; folder: where checks.json goes (the session folder) and where bare picture names are
    looked for."""

    def __init__(self, folder):
        self.folder = folder
        self.results = []

    def _path(self, picture):
        return picture if os.path.isabs(picture) else os.path.join(self.folder, picture)

    def _keep(self, name, ok, measured, limit, pictures):
        self.results.append({'check': name, 'ok': bool(ok), 'measured': measured, 'limit': limit,
                             'pictures': [os.path.basename(p) for p in pictures]})
        return bool(ok)

    def picture(self, picture, mean=(0.5, 250.0), black=0.95, blown=0.5, magenta=0.0005, fireflies=300.0, grain=1.5,
                live=True):
        """A healthy picture: its mean luminance inside mean, at most black / blown of it black / blown, no more than
        magenta of the error shader's colour, fireflies per megapixel and grain at most these; with live, the record says the
        unified lighting was running. Each measure a check of its own; True when all passed."""
        p = self._path(picture)
        m = health(p)
        ok = self._keep('mean', mean[0] <= m['mean'] <= mean[1], round(m['mean'], 1), list(mean), [p])
        ok &= self._keep('black share', m['black'] <= black, round(m['black'], 4), black, [p])
        ok &= self._keep('blown share', m['blown'] <= blown, round(m['blown'], 4), blown, [p])
        ok &= self._keep('missing-shader magenta', m['magenta'] <= magenta, round(m['magenta'], 5), magenta, [p])
        ok &= self._keep('fireflies / MP', m['fireflies'] <= fireflies, round(m['fireflies'], 1), fireflies, [p])
        ok &= self._keep('grain', m['grain'] <= grain, round(m['grain'], 2), grain, [p])
        if live:
            ok &= self.stat(picture, 'KKS_RTBridge.unifiedLive', equal=True)
        return ok

    def same(self, a, b, mean=3.0, p99=None):
        """Two pictures alike: their mean difference (0 - 255) at most mean (and its 99th percentile at most p99). The bot's
        people breathe and sway between shots: 3 - 9 seen for the same view seconds apart; a held pose is far closer."""
        pa, pb = self._path(a), self._path(b)
        r = compare(pa, pb)
        ok = self._keep('same (mean)', r['mean'] <= mean, round(r['mean'], 2), mean, [pa, pb])
        if p99 is not None:
            ok &= self._keep('same (p99)', r['p99'] <= p99, round(r['p99'], 1), p99, [pa, pb])
        return ok

    def differs(self, a, b, mean=0.5):
        """Two pictures apart: their mean difference at least mean (a change that must show)."""
        pa, pb = self._path(a), self._path(b)
        r = compare(pa, pb)
        return self._keep('differs (mean)', r['mean'] >= mean, round(r['mean'], 2), mean, [pa, pb])

    def not_noisier(self, a, b, by=1.25):
        """b's grain on flat surfaces at most by times a's (grain is worse than mild softness)."""
        pa, pb = self._path(a), self._path(b)
        ga, gb = grain(pa), grain(pb)
        return self._keep('not noisier', gb <= ga * by, round(gb / max(ga, 1e-6), 2), by, [pa, pb])

    def stat(self, picture, path, most=None, least=None, equal=None):
        """A number of the picture's record: 'KKS_RTBridge.rayTracingGpuMs' (a plugin's statistic) or a record field
        ('exposure', 'camera.fov'); at most most, at least least, or equal to equal."""
        p = self._path(picture)
        rec = record(p)
        value = _dig(rec.get('stats', {}), path)
        if value is None:
            value = _dig(rec, path)
        if value is None:
            return self._keep(path, False, None, 'present', [p])
        ok = (most is None or value <= most) and (least is None or value >= least) and (equal is None or value == equal)
        limit = {k: v for k, v in (('most', most), ('least', least), ('equal', equal)) if v is not None}
        return self._keep(path, ok, value, limit, [p])

    @property
    def passed(self):
        return all(r['ok'] for r in self.results)

    def report(self, quiet_passed=False):
        """The table printed (failures first), checks.json written; True when every check passed."""
        failed = [r for r in self.results if not r['ok']]
        for r in failed + ([] if quiet_passed else [r for r in self.results if r['ok']]):
            print('%-4s %-24s %-14s limit %-18s %s' % ('ok' if r['ok'] else 'FAIL', r['check'], r['measured'], r['limit'],
                                                      ' | '.join(r['pictures'])))
        print('checks: %d of %d passed' % (len(self.results) - len(failed), len(self.results)))
        with open(os.path.join(self.folder, 'checks.json'), 'w', encoding='utf-8') as f:
            json.dump({'passed': not failed, 'results': self.results}, f, ensure_ascii=False, indent=1)
        return not failed

    def exit_code(self):
        return 0 if self.report() else 1
