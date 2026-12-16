"""The photoreal (拟真) vulva before / after a skin change (2026-11-13: the photoreal look is frozen as
the base - a skin change that touches the shared skin code shows the photoreal vulva unchanged, front and fitted view, the eye
held, cards 祀 and 霍尔海雅). The same position, cameras and cards as vulva_ab.py; the style Photoreal, depth of field off, no sweep.

    python tools/rtbot/scripts_h/skin_vulva_photoreal.py --tag before --install
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--tag', default='a')
p.add_argument('--install', action='store_true')
p.add_argument('--cards', nargs='+', default=['matsuri', 'p107537880'])
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # tools/rtbot
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')
FEMALE = kks_paths.card()
CARDS = {
    'matsuri': FEMALE + r'\2026-10新增\[carrotgeball] 祀 v1.2.png',  # SAC.kupaa
    'p107537880': FEMALE + r'\download\107537880_p7.png',  # 霍尔海雅, SAC.kupaa
}
OPEN = 'sonyu/1'
FIT = 'cf_j_kokan@fit0.5@-40@40'


def front_view(h, dist=0.35, rise=40):
    """views= entry at the vulva's front: along her body's axis (the waist to the vulva's bone, level) past it, raised (vulva_ab.py)."""
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_waist01'])['bones']
    k, w = b['cf_j_kokan'], b['cf_j_waist01']
    d = [k[0] - w[0], k[2] - w[2]]
    n = math.hypot(d[0], d[1]) or 1.0
    up = math.radians(rise)
    f = (k[0] + d[0] / n * math.cos(up) * dist, k[1] + math.sin(up) * dist, k[2] + d[1] / n * math.cos(up) * dist)
    return 'front:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (f + tuple(k))


def main():
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_skin_vulva_photoreal_' + a.tag)
    session = Session(folder=folder, idle=300, install=a.install)
    print('photoreal vulva', a.tag, '->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='skin_vulva_photoreal') as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            h.set('Look', 'Depth of field', 'false')
            for tag in a.cards:
                try:
                    h.hscene('svp_%s' % tag, heroine=CARDS[tag], outfit=0, timezone=1, pose=OPEN, settle=20, ready=1)
                    h.nude(True)
                    info = h.pose(OPEN)
                    state = info.get('state') if isinstance(info, dict) else None
                    if state:
                        print('held', h.motion('%s@0' % state), flush=True)
                    h.nude(True)
                    h.wait(2)
                    view = front_view(h)
                    print(tag, h.shots('svp_%s_%s' % (a.tag, tag), shots='bodyonly', bodyviews=FIT, views=view, pershot=2, steady=12,
                                       holdeye=True)['pictures'], flush=True)
                except Exception as ex:
                    print('card', tag, 'failed:', ex, flush=True)
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
