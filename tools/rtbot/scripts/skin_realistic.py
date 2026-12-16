"""The realistic style's skin against a reference picture (kp/reports/skin_look_refs/realistic_ref.webp, 2026-11-11; the realistic
skin's texture follows it): soft light, a pink beige skin that keeps its colour into the shade, a broad faint sheen with a
fine scatter of tiny bright points, no glaze. The same body views in two lights - the beach in the sun (look 1's camera) and the
minshuku room by day (a window's soft light, the nearest the main game has to the reference's) - for each candidate: a list of
settings set in turn at the same camera. A sheet per place with the reference first and each picture's skin colour (CIELAB
median of a box), and the numbers printed.

    python tools/rtbot/scripts/skin_realistic.py <candidates.json> [--places beach room] [--tag x] [--install]

candidates.json: {"common": [["Section", "Key", "value"], ...], "name": [["Section", "Key", "value"], ...], ...}; put the anime
candidate (with Style|Rendering style|Anime and Skin|Debug view|0) last, so the test copy is left as it was.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from skin_match_day import skin_numbers  # noqa: E402

CARD = kks_paths.user_game(r'UserData\chara\female\2026-10新增\Vulpisfoglia.png')
REF = kks_paths.notes(r'reports\skin_look_refs\realistic_ref.webp')
REF_BOX = (0.25, 0.25, 0.42, 0.55)  # the lit buttock of the reference
# place: the scene keys, the views (body bone @ distance @ yaw @ pitch), the skin sample box (fractions of the frame)
PLACES = {
    'beach': dict(scene=dict(map=4, mapmatch='Beach', door='', cycle='Daytime', facelight=0),
                  views='cf_j_spine02@0.9@0@0|cf_j_waist02@0.4@-35@-5|cf_j_thigh00_R@0.55@200@8', sample=(0.45, 0.6, 0.55, 0.72)),
    'room': dict(scene=dict(map=18, mapmatch='', door='0', cycle='Daytime'),
                 views='cf_j_spine02@0.9@0@0|cf_j_waist02@0.4@-35@-5|cf_j_thigh00_R@0.55@200@8', sample=(0.45, 0.6, 0.55, 0.72)),
}


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('candidates')
    p.add_argument('--places', nargs='+', default=['beach', 'room'])
    p.add_argument('--tag', default='test')
    p.add_argument('--install', action='store_true')
    a = p.parse_args()
    cands = json.load(open(a.candidates, encoding='utf-8'))
    common = cands.pop('common', [])
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_skin_realistic_' + a.tag)
    session = Session(folder=folder, idle=300, install=a.install).start()
    made = {}
    try:
        with Bot(session=session, caps=['config'], name='skin_realistic') as bot:
            for place in a.places:
                P = PLACES[place]
                bot.scene('sr_%s_%s' % (a.tag, place), member=[(CARD, 1)], settle=8, staybefore=4, **P['scene'])
                for name, settings in cands.items():
                    for section, key, value in common + settings:
                        bot.set(section, key, str(value))
                    pics = bot.shots('sr_%s_%s_%s' % (a.tag, place, name), shots='bodyonly', bodyviews=P['views'], holdeye=True,
                                     pershot=1)['pictures']
                    pics = [x for x in pics if '_body_' in x]
                    for k, x in enumerate(pics):
                        made.setdefault((place, k), []).append((name, os.path.join(folder, x)))
                bot.leave()
    finally:
        session.close()
    for (place, k), pics in sorted(made.items()):
        sheet(place, pics, os.path.join(folder, '_skin_%s_v%d.jpg' % (place, k)))
    print(folder)


def sheet(place, pics, out):
    from PIL import Image, ImageDraw
    height = 540
    tiles = []
    for name, path in [('reference', REF)] + pics:
        if not os.path.exists(path):
            continue
        im = Image.open(path).convert('RGB')
        nums = skin_numbers(im, REF_BOX if name == 'reference' else PLACES[place]['sample'])
        print(place, name, nums)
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
