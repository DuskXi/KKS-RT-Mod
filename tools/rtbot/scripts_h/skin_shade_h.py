"""Skin in the shade (2026-11-11: the body in shadow looks a little odd, coffee-brown to dead grey, not real): the H
room by day and by night, lying and standing, in the bikini, with the chart (the ColorChecker's light and dark skin patches and
the 18 % grey ball give the light's own colour there), then the shading taken apart at the same camera:
  room debug views 1 the light around, 2 the occlusion, 4 what is mirrored, 14 the diffuse colour, 15 drawn shadow / lines / AO
  skin debug views 1 the scattered light (as on white skin), 5 the peach fuzz, 13 the colour it shades with, 14 what it mirrors

    python tools/rtbot/scripts_h/skin_shade_h.py [--tag x] [--set "Section|Key|value ; ..."] [--zones 1 3]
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

LYING, STANDING = 'aibu/1/kha_f_01', 'aibu/0/kha_f_00'
POSES = {
    'lying': dict(pose=LYING, views='cf_j_spine01@0.9@-30@45|cf_j_spine03@0.6@-60@30'),
    'standing': dict(pose=STANDING, views='cf_j_spine01@1.2@-20@5|cf_j_spine03@0.7@-90@0'),
}


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--poses', nargs='+', choices=list(POSES), default=list(POSES))
    p.add_argument('--zones', nargs='+', type=int, default=[1, 3], help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--set', default='', help='more settings, "Section|Key|value ; ..."')
    p.add_argument('--tag', default='test')
    p.add_argument('--parts', action='store_true', help='also the debug views (the shading taken apart)')
    p.add_argument('--sweep', action='append', default=[], help='"Section|Key|v1|v2..." more pictures at the same camera, one per value')
    p.add_argument('--views', default='', help='bodyviews instead of each pose\'s own (the same for every pose)')
    a = p.parse_args()

    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_skin_shade_' + a.tag)
    session = Session(folder=folder, idle=300)
    print('skin shade:', ' '.join(a.poses), 'zones', a.zones, '->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='skin_shade') as h:
            for zone in a.zones:
                for name in a.poses:
                    s = POSES[name]
                    job = 'shade_%s_%s_z%d' % (a.tag, name, zone)
                    h.hscene(job, heroine=heroine, timezone=zone, pose=s['pose'], outfit=1, settle=8)
                    for one in [x.strip() for x in a.set.split(';') if x.strip()]:
                        section, key, value = [x.strip() for x in one.split('|')]
                        h.set(section, key, value)
                    views = a.views or s['views']
                    print(job, h.shots(job, shots='bodyonly', bodyviews=views, holdeye=True, pershot=1, chart=1)['pictures'])
                    for k, sweep in enumerate(a.sweep):
                        print(job, h.shots('%s_sw%d' % (job, k + 1), shots='bodyonly', bodyviews=views, holdeye=True, pershot=1,
                                           sweep=sweep)['pictures'])
                    if a.parts:
                        h.shots(job + '_room', shots='bodyonly', bodyviews=s['views'], holdeye=True, pershot=1,
                                debugshot='*', debugviews='1,2,4,14,15')
                        h.shots(job + '_skin', shots='bodyonly', bodyviews=s['views'], holdeye=True, pershot=1,
                                sweep='Skin|Debug view|1|5|13|14')
                        h.set('Skin', 'Debug view', '0')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
