"""(Copied from the realistic line's branch, 2026-11-12, to run the same A/B on this checkout's build: --mode intimate --install.)
Why the realistic set's vulvae stood out (2026-11-12: 祀's and 霍尔海雅's the best seen in the skin, intimate and realistic
lines): a controlled A/B. The same cards, the same open-legged position held still (its own state at speed 0), the same cameras
(the front of the vulva along her body's axis, and the bot's fitted view), one setting at a time with the eye held:
  --mode realistic  (this branch: the old light through thin skin) the style Anime / Realistic, then in Anime the light through
                    thin skin off / on
  --mode intimate   (--root the skin line's checkout, its build installed: the new light through thin skin, creases and flaps)
                    the light through thin skin off / on (the anime style: that branch has no style switch)

    python tools/rtbot/scripts_h/vulva_ab.py --mode realistic --install
    python tools/rtbot/scripts_h/vulva_ab.py --mode intimate --root <checkouts>\\kks_bridge_skin_liquid --install
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--mode', choices=['realistic', 'intimate'], required=True)
p.add_argument('--root', default='', help="the checkout whose kksbot and build are used (default: this one)")
p.add_argument('--install', action='store_true')
p.add_argument('--cards', nargs='+', default=['matsuri', 'p107537880', 'schwarz'])
p.add_argument('--response', action='store_true', help='the intimate line (2026-11-12): in intimate mode, [Skin] Breast and vulva '
               'arousal response off / on at rest (its colours, folds, pigment) instead of the light through thin skin')
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # this checkout's tools/rtbot
sys.path.insert(0, os.path.join(a.root, 'tools', 'rtbot') if a.root else HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')  # this checkout's renders, whichever build is installed
FEMALE = kks_paths.card()
CARDS = {
    'matsuri': FEMALE + r'\2026-10新增\[carrotgeball] 祀 v1.2.png',  # SAC.kupaa
    'p107537880': FEMALE + r'\download\107537880_p7.png',  # 霍尔海雅, SAC.kupaa
    'schwarz': FEMALE + r'\download\Koikatu_F_20220303122358310_Schwarz.png',  # SAC.clit (closed)
}
OPEN = 'sonyu/1'
FIT = 'cf_j_kokan@fit0.5@-40@40'
TRANS = 'Skin|Light through thin skin|false|true'


def front_view(h, dist=0.35, rise=40):
    """views= entry at the vulva's front: along her body's axis (the waist to the vulva's bone, level) past it, raised."""
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_waist01'])['bones']
    k, w = b['cf_j_kokan'], b['cf_j_waist01']
    d = [k[0] - w[0], k[2] - w[2]]
    n = math.hypot(d[0], d[1]) or 1.0
    up = math.radians(rise)
    f = (k[0] + d[0] / n * math.cos(up) * dist, k[1] + math.sin(up) * dist, k[2] + d[1] / n * math.cos(up) * dist)
    return 'front:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (f + tuple(k))


def main():
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_vulva_ab_' + a.mode)
    session = Session(folder=folder, idle=300, install=a.install)
    print('vulva A/B', a.mode, 'build from', a.root or 'this checkout', '->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='vulva_ab') as h:
            for tag in a.cards:
                try:
                    if a.mode == 'realistic':
                        h.set('Style', 'Rendering style', 'Anime')
                    h.hscene('vab_%s' % tag, heroine=CARDS[tag], outfit=0, timezone=1, pose=OPEN, settle=20, ready=1)
                    h.nude(True)
                    info = h.pose(OPEN)
                    state = info.get('state') if isinstance(info, dict) else None
                    if state:
                        print('held', h.motion('%s@0' % state), flush=True)
                    h.nude(True)
                    h.wait(2)
                    view = front_view(h)
                    keys = dict(shots='bodyonly', bodyviews=FIT, views=view, pershot=2, steady=12, holdeye=True)
                    if a.mode == 'realistic':
                        print(tag, 'style', h.shots('vab_%s_style' % tag, sweep='Style|Rendering style|Anime|Realistic', **keys)['pictures'],
                              flush=True)
                        h.set('Style', 'Rendering style', 'Anime')
                    if a.response:
                        h.set('Skin', 'Arousal override', '0')
                        print(tag, 'response', h.shots('vab_%s_resp' % tag, sweep='Skin|Breast and vulva arousal response|false|true',
                                                       **keys)['pictures'], flush=True)
                        h.set('Skin', 'Arousal override', '-1')
                    else:
                        print(tag, 'transmission', h.shots('vab_%s_trans' % tag, sweep=TRANS, **keys)['pictures'], flush=True)
                except Exception as ex:
                    print('card', tag, 'failed:', ex, flush=True)
            h.leave()
    finally:
        session.close()
    print(folder, flush=True)


if __name__ == '__main__':
    main()
