"""The photoreal style's camera checked against the realistic one (docs/release/拟真风格.md P1): the same scenes and cameras,
each style metering for itself (no held eye), the render bot's lighting reference in view (chart=1: in the main game an X-Rite
ColorChecker, an 18 % grey ball and a chrome ball; in Free H the balls alone). Measured on the pictures:
  the neutral patches 19 - 24 (white, greys, black): a*, b* - the white balance
  patch 22 (18 % grey) and the grey ball's front: L* - the exposure (a camera's JPEG of a well exposed 18 % card: about L* 50)
Scenes: the beach by day (main game), the H room by day and by night (Free H, standing, the bikini).
The photoreal rows also give the grey ball's front in stops from mid grey through the measured camera curve, without the
lens's vignetting at the ball (the referee is a card in the middle of the picture). The beach's balls copy the sand's material
and with it its measured albedo range (map-optics.yaml map.sand 0.23 - 0.45): under the realistic and photoreal styles that
ball is 0.23, +0.35 stop over an 18 % card, until the bot's ChartMaterial clears _KKSU_Measured.
From the game's log, the readings last logged before each shot: the photoreal meter (incident light at the subject in lux,
the exposure, the EV100 needed), its white balance (the light's colour temperature, where it came from, the share taken away)
and the main line's incident reading at the first probe (its white balance line).

    python tools/rtbot/scripts_h/photoreal_camera_check.py [--install] [--measure <folder>]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
STYLES = ['Realistic', 'Photoreal']
STANDING = 'aibu/0/kha_f_00'


def render(install):
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_photoreal_camera')
    session = Session(folder=folder, idle=300, install=install, load='light')  # one card: light (docs/bot/双实例.md)
    print('photoreal camera check ->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='photoreal_camera_check', dirty='clean') as h:
            h.scene('pc_beach', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)], settle=20, facelight=0)
            for style in STYLES:
                h.set('Style', 'Rendering style', style)
                print(style, h.shots('pc_beach_%s' % style, shots='group', groupviews='front', chart=1, steady=12)['pictures'], flush=True)
            h.leave()
            for zone in (1, 3):
                h.set('Style', 'Rendering style', 'Realistic')
                h.hscene('pc_h%d' % zone, heroine=CARD, timezone=zone, pose=STANDING, outfit=1, settle=20, ready=1)
                # the measured shots first, both styles from the game's own camera (shots=default does not move it; 2026-11-12
                # the photoreal shot after the body views was taken from the last body view's camera), the body views after
                for style in STYLES:
                    h.set('Style', 'Rendering style', style)
                    print(style, h.shots('pc_h%d_%s' % (zone, style), shots='default', chart=1, steady=12)['pictures'], flush=True)
                for style in STYLES:
                    h.set('Style', 'Rendering style', style)
                    print(style, h.shots('pc_h%db_%s' % (zone, style), shots='bodyonly', bodyviews='cf_j_spine01@1.2@-20@5', chart=1,
                                         steady=12)['pictures'], flush=True)
            h.leave()
    finally:
        session.close()
    return folder


def lab(rgb):
    def lin(v):
        v = v / 255.0
        return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4
    r, g, b = (lin(c) for c in rgb)
    x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.9505
    y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.089
    f = [t ** (1 / 3) if t > 0.008856 else 7.787 * t + 16 / 116 for t in (x, y, z)]
    return 116 * f[1] - 16, 500 * (f[0] - f[1]), 200 * (f[1] - f[2])


def camera_L(stops):
    """curve 4 (CameraTonemap CameraGrey): stops from 18 % grey -> L*"""
    def poly(t):
        return (((-0.0568398 * t - 0.493951) * t + 0.88925) * t + 19.4416) * t + 49.9962
    if stops < -4.0:
        L4 = poly(-4.0)
        y = (L4 / 903.3 if L4 <= 8.0 else ((L4 + 16.0) / 116.0) ** 3) * 2.0 ** (stops + 4.0)
        return 903.3 * y if y <= 0.008856 else 116.0 * y ** (1.0 / 3.0) - 16.0
    if stops > 2.5:
        return 93.8 + (100.0 - 93.8) * min(max((stops - 2.5) / 0.7, 0.0), 1.0)
    return poly(stops)


def camera_stops(L):
    """the inverse of camera_L: the stops from 18 % grey a grey of L* came from (bisection)"""
    lo, hi = -12.0, 3.2
    for _ in range(60):
        mid = 0.5 * (lo + hi)
        if camera_L(mid) < L:
            lo = mid
        else:
            hi = mid
    return 0.5 * (lo + hi)


def vignetting_stops(x, y, w, h, fov):
    """the photoreal lens's natural vignetting (CameraTonemap: cos^4 of the angle off the axis) at a pixel, in stops"""
    import math
    t = math.tan(math.radians(fov) * 0.5)
    px = (x / w * 2.0 - 1.0) * (w / float(h)) * t
    py = (y / h * 2.0 - 1.0) * t
    c2 = 1.0 / (1.0 + px * px + py * py)
    return math.log(c2 * c2, 2)


def mean_rgb(im, cx, cy, r):
    px = im.load()
    w, h = im.size
    acc, n = [0.0, 0.0, 0.0], 0
    for yy in range(int(cy - r), int(cy + r) + 1):
        for xx in range(int(cx - r), int(cx + r) + 1):
            if 0 <= xx < w and 0 <= yy < h and (xx - cx) ** 2 + (yy - cy) ** 2 <= r * r:
                p = px[xx, yy]
                for k in range(3):
                    acc[k] += p[k]
                n += 1
    return [a / max(n, 1) for a in acc]


def log_readings(path):
    """per shot (job_label): the meter and white balance lines last logged before it"""
    meter = re.compile(r"Photoreal camera: (incident meter at the subject \S+ \(daylight units; (\d+) lx(?:; ([^)]*))?\)|no character: reflected mean \S+)"
                       r".*?exposure (\S+) stops(?: \(highlights held (\S+) of it\))?, needs EV100 (\S+)")
    white = re.compile(r"Photoreal camera: the light on the (?:subject|characters) (\d+) K(?: \(([^)]*)\))?, the camera takes away (\d+) %")
    probe = re.compile(r"incident at the first probe facing the camera (\(.*?\)) \((\S+) lx\)|no incident reading yet")
    shot = re.compile(r"render bot: (\S+): shot (\S+) -> ")
    last, out = {}, {}
    if not os.path.exists(path):
        return out
    with open(path, encoding='utf-8', errors='replace') as f:
        for line in f:
            m = meter.search(line)
            if m:
                where = ('incident %s lx%s' % (m.group(2), ' (' + m.group(3) + ')' if m.group(3) else '')) if m.group(2) else 'no character (reflected mean)'
                held = ', highlights held %s' % m.group(5) if m.group(5) else ''
                last['meter'] = 'photoreal meter: %s, exposure %s stops%s, needs EV100 %s' % (where, m.group(4), held, m.group(6))
            m = white.search(line)
            if m:
                last['white'] = 'photoreal white: %s K%s, takes away %s %%' % (m.group(1), ' from ' + m.group(2) if m.group(2) else '', m.group(3))
            m = probe.search(line)
            if m:
                last['probe'] = ('main line probe 0 facing the camera: %s, %s lx' % (m.group(1), m.group(2)) if m.group(1)
                                 else 'main line probe 0: no reading yet')
            m = shot.search(line)
            if m:
                out[m.group(1) + "_" + m.group(2)] = dict(last)
                last = {}  # each shot: what was logged since the one before
    return out


def measure(folder):
    from PIL import Image
    pattern = re.compile(r"\] (\S+): chart (\S+): (\d+)x(\d+) \| (.*)$")
    camera = re.compile(r"\] (\S+): shot (\S+): camera at .*?, fov ([\d.]+)")
    shots, fovs = [], {}
    with open(os.path.join(folder, 'run.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            m = pattern.search(line.strip())
            if m:
                shots.append(m.groups())
            m = camera.search(line)
            if m:
                fovs[m.group(1) + '_' + m.group(2)] = float(m.group(3))
    readings = log_readings(os.path.join(folder, 'game.log'))
    # [Unified lighting] Exposure, which every style's picture is shown at (the photoreal one too since 2026-11-13): the ball's
    # expected place is mid grey that many stops down. Read from the test copy's settings as they are now
    shown = 1.0
    try:
        import math
        with open(kks_paths.game(r'BepInEx\config\kks.rtbridge.cfg'), encoding='utf-8', errors='replace') as f:
            for line in f:
                if line.startswith('Exposure = '):
                    shown = float(line.split('=')[1])
        # 2026-11-14 (d42790c): the photoreal style shows its meter's exposure (x1) while the setting equals its default (0.6)
        if abs(shown - 0.6) < 1e-4:
            shown = 1.0
            print('[Unified lighting] Exposure at its default 0.6: the photoreal style left at its meter (x1)')
        print('[Unified lighting] Exposure %.2f: the ball expected at %+.2f stops' % (shown, math.log(shown, 2)))
    except (OSError, ValueError):
        pass
    rows = []
    for job, label, w0, h0, rest in shots:
        path = os.path.join(folder, job + '_' + label + '.png')
        if not os.path.exists(path):
            continue
        im = Image.open(path).convert('RGB')
        sx, sy = im.size[0] / float(w0), im.size[1] / float(h0)
        pts = []
        for p in [q.strip() for q in rest.split(';')]:
            if p == '-':
                pts.append(None)
            else:
                v = [float(t) for t in p.split(',')]
                pts.append((v[0] * sx, v[1] * sy, v[2] * sx if len(v) > 2 else 0.0))
        line = '%-28s' % (job + '_' + label)
        if all(pts[i] is not None for i in range(18, 24)):
            # a patch's sample: a small disc at its centre (the patches' spacing from neighbours: a third of it)
            spacing = abs(pts[19][0] - pts[18][0]) or 10.0
            neutral = [lab(mean_rgb(im, pts[i][0], pts[i][1], spacing / 6)) for i in range(18, 24)]
            a_mean = sum(v[1] for v in neutral) / 6
            b_mean = sum(v[2] for v in neutral) / 6
            line += '  neutral patches a* %+.1f b* %+.1f | 18%% patch L* %.1f | white L* %.1f black L* %.1f' % (
                a_mean, b_mean, neutral[3][0], neutral[0][0], neutral[5][0])
        if len(pts) > 24 and pts[24] is not None:
            gx, gy, gr = pts[24]
            L, a, b = lab(mean_rgb(im, gx, gy, max(gr * 0.35, 2)))
            line += '  | grey ball front L* %.1f a* %+.1f b* %+.1f' % (L, a, b)
            # the photoreal camera: the ball's front in stops from mid grey through the measured curve, and without the lens's
            # vignetting where the ball is (the referee - an 18 % card at the subject on mid grey - is a card in the middle)
            if 'Photoreal' in job and (job + '_' + label) in fovs:
                st = camera_stops(L)
                vig = vignetting_stops(gx, gy, im.size[0], im.size[1], fovs[job + '_' + label])
                import math
                line += ' = %+.2f stops (vignetting there %+.2f, Exposure x%.2f: %+.2f stops off the meter without them)' % (
                    st, vig, shown, st - vig - math.log(shown, 2))
        rows.append(line)
        for k in ('meter', 'white', 'probe'):
            if readings.get(job + '_' + label, {}).get(k):
                rows.append('    ' + readings[job + '_' + label][k])
    out = os.path.join(folder, '_camera_check.txt')
    with open(out, 'w', encoding='utf-8') as f:
        f.write('\n'.join(rows) + '\n')
    print('\n'.join(rows))
    print(out)


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--measure', default='')
    a = p.parse_args()
    measure(a.measure or render(a.install))


if __name__ == '__main__':
    main()
