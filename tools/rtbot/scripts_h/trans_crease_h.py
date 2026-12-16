"""The light through thin skin where the far side lies in one of the body's creases (the skin line, 2026-11-12; the intimate line's
finding: the labia minora glowed in the light around, and a grainy white band along the thigh's outline by the groin). The H room
by day, lying on her back, nude (the bikini covers what is looked at), the same cameras with [Skin] Light through thin skin off
and on: the vulva near, the groin and the inner thigh's outline, the armpit. RtShaders.hlsl SkinTransmissionRayGen: an exit's
openness (8 rays) and the thinnest slab (two layers of skin).

    python tools/rtbot/scripts_h/trans_crease_h.py [--tag x] [--zone 1]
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

LYING = 'aibu/1/kha_f_01'
VIEWS = {
    'vulva_near': 'cf_j_kokan@0.18@-20@70',    # the labia (the intimate line's camera)
    'groin': 'cf_j_thigh00_L@0.35@-60@40',     # the groin and the inner thigh's outline
    'armpit': 'cf_j_arm00_L@0.35@-70@20',      # the armpit
}
SWEEP = 'Skin|Light through thin skin|false|true'


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--zone', type=int, default=1, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='t1')
    p.add_argument('--views', nargs='+', choices=list(VIEWS), default=list(VIEWS))
    p.add_argument('--sweep', default=SWEEP, help="the setting swept at each camera (default: the light through thin skin off / on), e.g. 'Skin|Debug view|0|4|22|23'")
    a = p.parse_args()

    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_trans_crease_' + a.tag)
    session = Session(folder=folder, idle=300, install=True)
    print('transmission in creases ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='trans_crease') as h:
            job = 'trans_%s' % a.tag
            h.hscene(job, heroine=heroine, timezone=a.zone, pose=LYING, outfit=1, nude=True, settle=8)
            info = h.pose(LYING)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state))
            views = '|'.join(VIEWS[v] for v in a.views)
            print(job, h.shots(job, shots='bodyonly', bodyviews=views, holdeye=True, pershot=2, steady=8, sweep=a.sweep)['pictures'])
            h.set('Skin', 'Light through thin skin', 'true')
            h.set('Skin', 'Debug view', '0')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
