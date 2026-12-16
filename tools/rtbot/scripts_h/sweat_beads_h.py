"""The sweat's beads under a room's lamps (the skin line, 2026-11-12: KKPNormals.cginc KKSU_SweatBeads; on the beach under an
overcast sky they showed only as faint dark specks - nothing bright to glint in). The H room at night (its lamps), lying on her
back in the bikini, the game's sweat held at 1 (sweat=), the chest near and mid, the skin's highlight alone beside it (skin debug
view 11).

    python tools/rtbot/scripts_h/sweat_beads_h.py [--tag x] [--zone 3]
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
    'near': 'cf_j_spine02@0.35@-20@50',    # the chest between the breasts, near
    'mid': 'cf_j_spine01@0.8@-20@50',      # the chest and belly (another bone: the pictures are named by bone and turn)
    'face': 'cf_J_Nose_tip@0.45@-20@5',    # 2026-12-12: the face (11-13: an even layer of fine bright points, chest and face)
}


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--zone', type=int, default=3, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='s1')
    p.add_argument('--debugviews', default='', help="the bridge's debug views after each picture (e.g. 10,11,12: the reflection's gate, "
                   "its rays' light, past the filter); with it no skin debug sweep")
    p.add_argument('--only', default='', help='views to shoot (near, mid, face; default all)')
    p.add_argument('--skin-views', default='0|11|1', help="the skin debug views swept (12 the highlight normal's tilt, 10 the "
                   "highlight's smoothness)")
    p.add_argument('--ab', default='', help="after the pictures, in the same H scene, the near view with this 'Section|Key' swept "
                   "true / false, in skin views 0 and 11")
    p.add_argument('--then-debug', default='', help="after the pictures, in the same H scene, the near view again with these debug "
                   "views (e.g. 9,11,12: the reflection blocks of sw2 - sw4 caught where they show)")
    a = p.parse_args()

    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_sweat_beads_' + a.tag)
    session = Session(folder=folder, idle=300, install=True, load='light', any_copy=True)
    print('sweat beads ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='sweat_beads') as h:
            h.set('Liquid', 'Liquid simulation', 'false')  # 2026-12-11: the MPM stays off in every test
            h.set('Look', 'Depth of field', 'false')  # the beads themselves, unblurred
            # 2026-12-12: the anime style set (the copies' configs stand at Photoreal, which has no beads: sw1 / sw2 showed none)
            h.set('Style', 'Rendering style', 'Anime')
            job = 'sweat_%s' % a.tag
            h.hscene(job, heroine=heroine, timezone=a.zone, pose=LYING, outfit=1, sweat=1, settle=8)
            info = h.pose(LYING)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state))
            views = '|'.join(v for k, v in VIEWS.items() if not a.only or k in a.only.split(','))
            extra = dict(debugshot='*', debugviews=a.debugviews) if a.debugviews else dict(sweep='Skin|Debug view|' + a.skin_views)
            print(job, h.shots(job, shots='bodyonly', bodyviews=views, holdeye=True, pershot=1, steady=8, **extra)['pictures'])
            if a.ab:  # 2026-12-12: a switch on / off on the same pose
                for view in ('0', '11'):
                    h.set('Skin', 'Debug view', view)
                    name = '%s_ab_v%s' % (job, view)
                    print(name, h.shots(name, shots='bodyonly', bodyviews=VIEWS['near'], holdeye=True, pershot=1, steady=8,
                                        sweep=a.ab + '|true|false')['pictures'])
                h.set('Skin', 'Debug view', '0')
            if a.then_debug:
                print(job + '_dbg', h.shots(job + '_dbg', shots='bodyonly', bodyviews=VIEWS['near'], holdeye=True, pershot=1, steady=8,
                                            debugshot='*', debugviews=a.then_debug)['pictures'])
            h.set('Skin', 'Debug view', '0')
            h.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
