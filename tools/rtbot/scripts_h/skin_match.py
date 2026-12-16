"""Anime-plus skin looks matched to reference pictures (2026-11-11: three anime skin renders, effects 1 - 3; tune three sets
of settings until the renders look like them, compared by eye and by numbers). Each look: its H scene once (pose, time of day,
nude), then every candidate of the look's list set in turn at the same cameras; a sheet per look: the reference beside the
candidates, with each picture's skin colour (CIELAB of the middle of the frame's skin).

    python tools/rtbot/scripts_h/skin_match.py <candidates.json> [--looks 1 2 3] [--tag x]

candidates.json: {"common": [["Section", "Key", "value"], ...], "1": {"name": [["Section", "Key", "value"], ...], ...}, "2": ...}
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import json
import math
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from semen_test import default_heroine, game_folder  # noqa: E402

LYING, STANDING = 'aibu/1/kha_f_01', 'aibu/0/kha_f_00'
# look: the reference, its scene (pose, timezone), the camera, the skin sample boxes (fractions of the frame) for numbers
LOOKS = {
    '1': dict(ref='1.webp', pose=STANDING, zone=1, view='cf_j_spine02@0.95@0@0', sample=(0.35, 0.35, 0.65, 0.65)),
    '2': dict(ref='2.webp', pose=LYING, zone=3, view='cf_j_spine01@0.85@-90@8', sample=(0.35, 0.35, 0.65, 0.6)),
    '3': dict(ref='3.webp', pose=STANDING, zone=3, view='cf_j_waist02@0.85@180@-5', sample=(0.3, 0.4, 0.7, 0.7)),
}
REFS = os.environ.get('SKIN_REFS', kks_paths.notes(r'reports\skin_look_refs'))


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('candidates')
    p.add_argument('--looks', nargs='+', default=['1', '2', '3'])
    p.add_argument('--tag', default='test')
    a = p.parse_args()
    cands = json.load(open(a.candidates, encoding='utf-8'))
    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_skin_match_' + a.tag)
    session = Session(folder=folder, idle=300)
    print('skin match:', a.looks, '->', folder)
    session.start()
    made = {}
    try:
        with HBot(session=session, caps=['config'], name='skin_match') as h:
            for look in a.looks:
                L = LOOKS[look]
                job = 'match_%s_l%s' % (a.tag, look)
                h.hscene(job, heroine=heroine, timezone=L['zone'], pose=L['pose'], outfit=1, nude=True, settle=8)
                made[look] = []
                for name, settings in cands.get(look, {}).items():
                    for section, key, value in cands.get('common', []) + settings:
                        h.set(section, key, str(value))
                    pics = h.shots('%s_%s' % (job, name), shots='bodyonly', bodyviews=L['view'], holdeye=True, pershot=1)['pictures']
                    pics = [x for x in pics if '_body_' in x]
                    made[look] += [(name, os.path.join(folder, x)) for x in pics[:1]]
                    print(look, name, pics)
    finally:
        session.close()
    for look, pics in made.items():
        sheet(look, pics, os.path.join(folder, '_match_l%s.jpg' % look))
    print(folder)


def lab(c):
    def lin(v):
        v = v / 255.0
        return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4
    r, g, b = [lin(v) for v in c]
    X = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047
    Y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    Z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883

    def f(t):
        return t ** (1 / 3) if t > 0.008856 else 7.787 * t + 16 / 116
    fx, fy, fz = f(X), f(Y), f(Z)
    L, A, B = 116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz)
    return L, math.hypot(A, B), math.degrees(math.atan2(B, A))


def skin_numbers(im, box):
    """the median CIELAB of the box's skin-like pixels (warm, not too dark or bright)"""
    w, h = im.size
    crop = im.crop((int(box[0] * w), int(box[1] * h), int(box[2] * w), int(box[3] * h))).resize((64, 64))
    vals = []
    for c in crop.getdata():
        L, C, H = lab(c)
        if 15 < L < 97:
            vals.append((L, C, H))
    if not vals:
        return 'no skin'
    vals.sort()
    L, C, H = vals[len(vals) // 2]
    return 'L* %.0f C* %.1f h %.0f' % (L, C, H)


def sheet(look, pics, out):
    from PIL import Image, ImageDraw
    L = LOOKS[look]
    height = 540
    items = [('reference', os.path.join(REFS, L['ref']))] + pics
    tiles = []
    for name, path in items:
        if not os.path.exists(path):
            continue
        im = Image.open(path).convert('RGB')
        nums = skin_numbers(im, (0.3, 0.3, 0.7, 0.7) if name == 'reference' else L['sample'])
        im = im.resize((int(im.size[0] * height / im.size[1]), height))
        ImageDraw.Draw(im).text((6, 6), '%s  %s' % (name, nums), fill=(255, 255, 0))
        tiles.append(im)
    if not tiles:
        return
    s = Image.new('RGB', (sum(t.size[0] for t in tiles), height))
    x = 0
    for t in tiles:
        s.paste(t, (x, 0))
        x += t.size[0]
    s.save(out, quality=88)
    print('sheet', out)


if __name__ == '__main__':
    main()
