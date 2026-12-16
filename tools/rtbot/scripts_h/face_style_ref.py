"""The face in both styles for the skin line (2026-11-12: the skin line asked the realistic line for a target - the
anime-plus face reads as a plastic shell, hollow inside, without flesh; the realistic set's faces and vulvae read as flesh): one build (this checkout's),
Free H on map 18 by night, the bikini, lying on her back (aibu/1/kha_f_01, held still), the skin line's three face cameras
(face_look_h.py), the style Anime / Realistic at each with the eye held.

    python tools/rtbot/scripts_h/face_style_ref.py [--install] [--heroine "2026-10新增/Koikatu_F_20260222124051149_安洁莉娜.png"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

FEMALE = kks_paths.card()
LYING = 'aibu/1/kha_f_01'
VIEWS = 'cf_J_Nose_tip@0.55@0@70|cf_J_Nose_tip@0.32@1@70|cf_J_Nose_tip@0.40@40@45'


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--heroine', default='2026-10新增/Koikatu_F_20260222124051149_安洁莉娜.png')
    p.add_argument('--map', type=int, default=18)
    p.add_argument('--zone', type=int, default=3)
    p.add_argument('--styles', default='Anime|Realistic', help="the styles swept, '|' between (Photoreal: the third shader)")
    a = p.parse_args()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_face_style_ref')
    session = Session(folder=folder, idle=300, install=a.install)
    print('face style reference ->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='face_style_ref') as h:
            h.set('Style', 'Rendering style', 'Anime')
            h.hscene('fsr', heroine=os.path.join(FEMALE, a.heroine), map=a.map, timezone=a.zone, pose=LYING, outfit=1, nude=False,
                     settle=20, ready=1)
            info = h.pose(LYING)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state), flush=True)
            print(h.shots('fsr_style', shots='bodyonly', bodyviews=VIEWS, holdeye=True, pershot=2, steady=12,
                          sweep='Style|Rendering style|' + a.styles)['pictures'], flush=True)
            h.leave()
    finally:
        session.close()
    print(folder, flush=True)


if __name__ == '__main__':
    main()
