"""The face as the look line saw it read as a plastic shell (2026-11-12: a plastic shell, cheap, no flesh - every adjustment is looked at):
the H room by day, lying on her back in the bikini on the tatami (Vulpisfoglia, aibu/1/kha_f_01), the face near and from the
side, the ear; with the light through thin skin off / on, then skin debug views (default 1 the scattered light alone, 4 the
light through thin skin, 5 the peach fuzz, 10 smoothness, 11 the lights' highlight, 13 the colour unlit, 14 what it mirrors).

    python tools/rtbot/scripts_h/face_look_h.py [--tag f1] [--zone 1] [--no-install]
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
    # bone@distance@azimuth@elevation; the pictures are named by the azimuth (0 / 1 / 40 keep them apart)
    'face': 'cf_J_Nose_tip@0.55@0@70',   # the face from above her as she lies (the look line's camera, 2026-11-12)
    'near': 'cf_J_Nose_tip@0.32@1@70',   # the cheeks and the nose near
    'side': 'cf_J_Nose_tip@0.40@40@45',  # the cheek, the ear, the terminator
}


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--zone', type=int, default=3, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='f1')
    p.add_argument('--no-install', action='store_true')
    p.add_argument('--heroine', help="a card under UserData/chara/female (default Vulpisfoglia; the look line's: "
                   "'2026-10新增/Koikatu_F_20260222124051149_安洁莉娜.png')")
    p.add_argument('--debug', default='1|4|5|10|11|13|14', help="the skin debug views swept (1 the scattered light alone, 5 the peach fuzz alone); '' none")
    p.add_argument('--views', nargs='+', choices=list(VIEWS), default=list(VIEWS))
    p.add_argument('--set', nargs='*', default=[], help="settings put first, each 'Section|Key|value' (put back to the config at the end)")
    p.add_argument('--mouth', type=float, default=-1.0, help='the mouth held that far open (0..1; the teeth and the tongue), -1 as the game has it')
    p.add_argument('--sweeps', nargs='*', default=['Skin|Light through thin skin|false|true'],
                   help="settings swept one after another, each 'Section|Key|value|value...' (the first value is what it is put back to)")
    a = p.parse_args()

    heroine = os.path.join(game_folder(), 'UserData', 'chara', 'female', a.heroine) if a.heroine else default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_face_look_' + a.tag)
    session = Session(folder=folder, idle=300, install=not a.no_install)
    print('the face, plastic or flesh ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='face_look') as h:
            job = 'face_%s' % a.tag
            extra = {'mouth': a.mouth} if a.mouth >= 0 else {}  # a scene key: held while the scene is kept
            h.hscene(job, heroine=heroine, timezone=a.zone, pose=LYING, outfit=1, nude=False, settle=8, **extra)
            info = h.pose(LYING)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state))
            for item in a.set:
                section, key, value = item.split('|')
                h.set(section, key, value)
            views = '|'.join(VIEWS[v] for v in a.views)
            for k, sweep in enumerate(a.sweeps):
                parts = sweep.split('|')
                tag = ''.join(c for c in parts[1].title() if c.isalnum())[:12]
                print(h.shots('%s_s%d%s' % (job, k, tag), shots='bodyonly', bodyviews=views, holdeye=True, pershot=2, steady=8,
                              sweep=sweep)['pictures'])
                h.set(parts[0], parts[1], parts[2])
            if a.debug:
                print(h.shots(job + '_debug', shots='bodyonly', bodyviews=views, holdeye=True, pershot=1, steady=8,
                              sweep='Skin|Debug view|' + a.debug)['pictures'])
                h.set('Skin', 'Debug view', '0')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
