"""Anime-plus skin looks matched to reference pictures, by day in the sun (2026-11-11: three anime skin renders, effects
1 - 3; tune three sets of settings until the renders look like them, by eye and by numbers). The beach by day, the character
turned to the sun (facelight) so the skin is in the sun's near-neutral light (in the H room the skylit shade and the lamp's
yellow, with the camera's white balance as it is, hid what the skin settings do). In the bikini (no H here). Each look: the
scene once, every candidate of the look's list set in turn at the same camera; a sheet per look: the reference beside the
candidates, with each picture's skin colour (CIELAB median of a box).

    python tools/rtbot/scripts/skin_match_day.py <candidates.json> [--looks 1 2 3] [--tag x]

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
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

CARD = kks_paths.user_game(r'UserData\chara\female\2026-10新增\Vulpisfoglia.png')
# look: the reference, the turn to the sun (degrees), the camera, the skin sample box (fractions of the frame)
LOOKS = {
    '1': dict(ref='1.webp', facelight=0, view='cf_j_spine02@0.9@0@0', sample=(0.35, 0.45, 0.65, 0.75)),
    '2': dict(ref='2.webp', facelight=90, view='cf_j_spine01@0.85@-45@5', sample=(0.35, 0.3, 0.65, 0.7)),
    '3': dict(ref='3.webp', facelight=35, view='cf_j_waist02@0.8@-35@-5', sample=(0.3, 0.45, 0.7, 0.8), scene=dict(sweat=1)),
    # 2026-11-11 the oil and sweat films apart (oily sheen for references 1 and 3): look 1 with the game's sweat,
    # look 3 without it (sweat is a scene key: the water film covers the skin's oily film where it lies)
    '1w': dict(ref='1.webp', facelight=0, view='cf_j_spine02@0.9@0@0', sample=(0.35, 0.45, 0.65, 0.75), scene=dict(sweat=1)),
    '3d': dict(ref='3.webp', facelight=35, view='cf_j_waist02@0.8@-35@-5', sample=(0.3, 0.45, 0.7, 0.8)),
    # 2026-11-11 the buttocks from behind (the fourth reference: oily and fleshy, not a glaze), the back to the sun
    # (2026-11-12: straight from behind the long hair hid all of it on this card - from 120 degrees, the side and back)
    'b': dict(ref='', facelight=180, view='cf_j_hips@0.9@120@5', sample=(0.3, 0.3, 0.7, 0.7)),
    # 2026-11-11 the lamp-lit room at night (the minshuku's, map 18: to test the oil and the colour under a room's
    # lamps, as the references are lit): the chest from the front and the waist and hips
    'i1': dict(ref='1.webp', facelight=0, view='cf_j_spine02@0.9@0@0', sample=(0.35, 0.45, 0.65, 0.75),
               scene=dict(map=18, mapmatch='', cycle='Night')),
    'i3': dict(ref='3.webp', facelight=0, view='cf_j_waist02@0.8@-35@-5', sample=(0.3, 0.45, 0.7, 0.8),
               scene=dict(map=18, mapmatch='', cycle='Night')),
    # 2026-11-12 the same room with the game's sweat (skinTuyaRate 1: the sweat's beads on the oily film, KKPNormals.cginc
    # KKSU_SweatBeads), and the chest close enough to see them
    'i1w': dict(ref='1.webp', facelight=0, view='cf_j_spine02@0.9@0@0', sample=(0.35, 0.45, 0.65, 0.75),
                scene=dict(map=18, mapmatch='', cycle='Night', sweat=1)),
    'i3w': dict(ref='3.webp', facelight=0, view='cf_j_waist02@0.8@-35@-5', sample=(0.3, 0.45, 0.7, 0.8),
                scene=dict(map=18, mapmatch='', cycle='Night', sweat=1)),
    'cw': dict(ref='', facelight=0, view='cf_j_spine02@0.45@0@0', sample=(0.3, 0.3, 0.7, 0.7),
               scene=dict(map=18, mapmatch='', cycle='Night', sweat=1)),
    # the chest near on the beach with sweat (the minshuku's room lost the device on its second load on this branch, 2026-11-12:
    # the main line's fix is on its own branch)
    'c1w': dict(ref='', facelight=0, view='cf_j_spine02@0.45@0@0', sample=(0.3, 0.3, 0.7, 0.7), scene=dict(sweat=1)),
    # the hand (fingers like a cheap modelled cylinder, the worst of the hollow-shell look): front-lit, then back-lit
    '4': dict(ref='', facelight=0, view='cf_j_hand_L@0.3@-30@5', sample=(0.3, 0.3, 0.7, 0.7)),
    '5': dict(ref='', facelight=180, view='cf_j_hand_L@0.3@-30@5', sample=(0.3, 0.3, 0.7, 0.7)),
}
REFS = kks_paths.notes(r'reports\skin_look_refs')


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('candidates')
    p.add_argument('--looks', nargs='+', default=['1', '2', '3'])
    p.add_argument('--tag', default='test')
    p.add_argument('--debugviews', default='', help="the bridge's debug views after each picture, e.g. '4,6,7' (RtBot.cs)")
    p.add_argument('--install', action='store_true', help='install the built plugin of this checkout once the render lock is held (no other line slips in)')
    a = p.parse_args()
    cands = json.load(open(a.candidates, encoding='utf-8'))
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_skin_match_' + a.tag)
    session = Session(folder=folder, idle=300, install=a.install).start()
    print('skin match (day):', a.looks, '->', folder)
    made = {}
    try:
        with Bot(session=session, caps=['config'], name='skin_match_day') as bot:
            for look in a.looks:
                L = LOOKS[look]
                job = 'match_%s_l%s' % (a.tag, look)
                keys = dict(map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)], settle=6, staybefore=4,
                            facelight=L['facelight'])
                keys.update(L.get('scene', {}))  # a look's own place and time (the lamp-lit room) over the beach by day
                bot.scene(job, **keys)
                made[look] = []
                for name, settings in cands.get(look, {}).items():
                    for section, key, value in cands.get('common', []) + settings:
                        bot.set(section, key, str(value))
                    debug = dict(debugshot='*', debugviews=a.debugviews) if a.debugviews else {}
                    pics = bot.shots('%s_%s' % (job, name), shots='bodyonly', bodyviews=L['view'], holdeye=True, pershot=1, **debug)['pictures']
                    pics = [x for x in pics if '_body_' in x]
                    made[look] += [(name, os.path.join(folder, x)) for x in pics[:1]]
                    print(look, name, pics)
                bot.leave()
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
    w, h = im.size
    crop = im.crop((int(box[0] * w), int(box[1] * h), int(box[2] * w), int(box[3] * h))).resize((64, 64))
    vals = [lab(c) for c in crop.getdata()]
    vals = [v for v in vals if 15 < v[0] < 97 and -10 < v[2] < 100]  # skin-like hues only (not the bikini's gold or the sky)
    if not vals:
        return 'no skin'
    vals.sort()
    L, C, H = vals[len(vals) // 2]
    return 'L* %.0f C* %.1f h %.0f' % (L, C, H)


def sheet(look, pics, out):
    from PIL import Image, ImageDraw
    L = LOOKS[look]
    height = 540
    items = ([('reference', os.path.join(REFS, L['ref']))] if L['ref'] else []) + pics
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
