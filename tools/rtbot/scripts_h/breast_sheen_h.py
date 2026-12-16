"""The breasts' sheen standing in the H room by day (the skin line, 2026-11-12; the intimate line saw bluish-white patches of
sheen over the breasts and asked whether they are right): standing, in the bikini (nude only where it would hide what is looked
at: here it does not), the breast from below and the side, the picture and skin debug view 14 (what the skin mirrors of the room)
and 11 (the lights' highlight alone).

    python tools/rtbot/scripts_h/breast_sheen_h.py [--tag x] [--zone 1]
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
from semen_test import default_heroine, game_folder  # noqa: E402

STANDING = 'aibu/0/kha_f_00'
VIEWS = ['cf_s_bust02_L@fit0.8@-35@-25', 'cf_s_bust02_L@fit0.8@-80@-10']


def main():
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument('--zone', type=int, default=1, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='b1')
    a = p.parse_args()

    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_breast_sheen_' + a.tag)
    session = Session(folder=folder, idle=300, install=True)
    print('breast sheen ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='breast_sheen') as h:
            job = 'sheen_%s' % a.tag
            h.hscene(job, heroine=heroine, timezone=a.zone, pose=STANDING, outfit=1, settle=8)
            info = h.pose(STANDING)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state))
            print(job, h.shots(job, shots='bodyonly', bodyviews='|'.join(VIEWS), holdeye=True, pershot=1, steady=8,
                               sweep='Skin|Debug view|0|14|11')['pictures'])
            h.set('Skin', 'Debug view', '0')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
