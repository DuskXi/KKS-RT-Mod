"""The realistic style's body skin taken apart (2026-11-12: what the whole body's render can teach): the six-card set
(realistic_body_set.py) showed blue-grey cloudy patches over every breast, a waist that reads as wax at 4K (0.1 mm a pixel, no
relief at all) and a lilac-pink skin under the H room's window light. Same camera, one setting at a time: the visible veins off /
on, the pores 0 / 0.5 / 1, and the anime style, on two cards standing undressed in the H room by day.

    python tools/rtbot/scripts_h/body_skin_diag.py [--install] [--cards 0 1]
"""
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from realistic_body_set import CARDS, STANDING  # noqa: E402

VIEWS = 'cf_s_bust02_L@fit0.55@-25@10|cf_j_waist02@0.4@-35@-5'
SWEEPS = ['Skin|Visible veins|false|true', 'Skin|Pore detail|0|0.5|1', 'Style|Rendering style|Anime|Realistic']


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--cards', nargs='+', type=int, default=[1, 0])
    a = p.parse_args()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_body_skin_diag')
    session = Session(folder=folder, idle=300, install=a.install)
    print('body skin diag ->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='body_skin_diag') as h:
            h.set('Style', 'Rendering style', 'Realistic')
            for i in a.cards:
                tag, card = CARDS[i]
                try:
                    h.hscene('bd_%s' % tag, heroine=card, outfit=0, timezone=1, pose=STANDING, settle=20, ready=1)
                    h.nude(True)
                    print(tag, h.shots('bd_%s' % tag, shots='bodyonly', bodyviews=VIEWS, pershot=1, steady=12, holdeye=True)['pictures'],
                          flush=True)
                    for k, sweep in enumerate(SWEEPS):
                        print(tag, sweep, h.shots('bd_%s_s%d' % (tag, k), shots='bodyonly', bodyviews=VIEWS, pershot=1, steady=8,
                                                  holdeye=True, sweep=sweep)['pictures'], flush=True)
                except Exception as ex:
                    print('card', tag, 'failed:', ex, flush=True)
            h.leave()
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
