"""GPU blend shapes ([Characters] GPU blend shapes, 2026-11-11) against the CPU bake they replace: the same face close-ups with
the mouth open, each way, with the debug views whose values come from the rays' geometry (2 occlusion, 3 the key light's
visibility, 13 the hits' normals). The baked side is the reference (Unity's BakeMesh): where the GPU's blend shapes were wrong
the rays would see another face than the one drawn (dark rims in the occlusion, shadows off the lips and eyelids).

    python tools/rtbot/scripts/morph_check.py [--install] [--place room|beach] [--views "cf_J_Nose_tip@0.35@-20@5|cf_J_Nose_tip@0.45@-70@10"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
PLACES = {
    'beach': dict(map=4, mapmatch='Beach', door='', cycle='Daytime'),
    'room': dict(map=18, mapmatch='', door='', cycle='Night'),
}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    place = arg('--place', 'beach')
    views = arg('--views', 'cf_J_Nose_tip@0.35@-20@5|cf_J_Nose_tip@0.45@-70@10')
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='morph_check', caps=['config']) as bot:
            bot.scene('mc', member=[(CARDS[1], 1)], settle=10, staybefore=4, mouth=1, **PLACES[place])
            keys = dict(shots='bodyonly', bodyviews=views, portraits='', holdeye=1, steady=10, debugshot='*', debugviews='2,3,13')
            for value in ('false', 'true', 'false'):
                bot.set('Characters', 'GPU blend shapes', value)
                got = bot.shots('mc_gpu' + value, **keys)
                pictures += got['pictures']
            bot.set('Characters', 'GPU blend shapes', 'true')
            bot.leave()
    finally:
        session.close()
    print(session.folder)
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
