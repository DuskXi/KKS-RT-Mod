"""The look comparison in an H scene (2026-11-12, the look line; docs/release/观感对比_壁纸视频.md): one Free H scene, the game's
H camera, pictured under the [Look (trial)] switches in turn - as it is; glare and grade; the near key light; depth of field;
all of them - and last the depth of field's blur shown (is the sharp band on the face?). H keys only through HBot
(docs/bot_h); the bikini by default.

    python tools/rtbot/scripts_h/look_compare_h.py [--install] [--pose aibu/1/kha_f_01] [--card N] [--timezone 0]
        [--view cf_j_spine03@1.6@-35@45] [--variants "as_is;..."]   (as studio_variants.py: name:Section|Key|Value,...)
The camera by a body view (the game's H camera looked at a wall: no character in the picture, no key light to add)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'scripts'))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from studio_variants import parse_variants  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
GLARE = 'Glare|Share scattered|0.12'
GRADE = 'Look|Grade|true'
KEY = 'Look (trial)|Near key light|true'
DOF = 'Look|Depth of field|true'
# the blur view last: the eye adapts to what is shown, and the picture after it came out a stop dark
VARIANTS = ';'.join([
    'as_is',
    'glare_grade:%s,%s' % (GLARE, GRADE),
    'near_key:%s' % KEY,
    'dof:%s' % DOF,
    'all:%s,%s,%s,%s' % (GLARE, GRADE, KEY, DOF),
    'dof_show:%s,Look|Depth of field: show the blur|true' % DOF,
])


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    pose = arg('--pose', 'aibu/1/kha_f_01')
    view = arg('--view', 'cf_j_spine03@1.6@-35@45')
    card = CARDS[int(arg('--card', '1'))]
    variants = parse_variants(arg('--variants', VARIANTS))
    keys = dict(heroine=card, outfit=1, pose=pose, settle=10)
    if '--timezone' in sys.argv:
        keys['timezone'] = int(arg('--timezone', '0'))
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='look_compare_h', caps=['config']) as h:
            h.hscene('look', **keys)
            h.shots('look_place', shots='bodyonly', bodyviews=view, portraits='', steady=8)  # the scene settles there
            for name, settings in variants:
                h.restore()
                for section, key, value in settings:
                    h.set(section, key, value)
                pictures += h.shots(name, shots='bodyonly', bodyviews=view, portraits='', holdeye=0, steady=10)['pictures']
            h.restore()
            h.leave()
    finally:
        session.close()
    main_pictures = [os.path.join(session.folder, p) for p in pictures if p.endswith('.png')]
    if main_pictures:
        sheet(main_pictures, os.path.join(session.folder, '_look_h.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
