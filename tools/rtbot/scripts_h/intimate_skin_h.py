"""The breasts' and the vulva's skin (docs/skin/私处与乳房.md; 2026-11-12: one render per batch, every shot needed at once):
the H room by day, lying on her back, nude (the bikini covers what is looked at), the same cameras for every state:
  before / after at rest / before at full arousal / after at full arousal
    [Skin] Breast and vulva arousal response false | true (off: as before this batch), [Skin] Arousal override 0 | 1 (the bot
    cannot move the game's gauge); the mucosa's existing flush shows at 1 in both
  and skin debug view 3 (where the mucosa is) at the vulva.

    python tools/rtbot/scripts_h/intimate_skin_h.py [--tag x] [--zone 1]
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
STANDING = 'aibu/0/kha_f_00'
VIEWS = {
    'breast': 'cf_s_bust02_L@fit0.7@-30@40',   # the left breast whole: the areola in its skin, the underside
    'nipple': 'cf_j_bnip02_L@0.20@-30@40',      # the nipple and areola near to (the folds, the colour)
    'vulva': 'cf_j_kokan@0.28@-30@60',          # the vulva (the mucosa's wet edge, its flush)
    'vulva_near': 'cf_j_kokan@0.18@-20@70',     # nearer and from further below (batch 2: the cleft skin)
    # batch 9 (standing): the breast's lower edge against the chest wall, from below and from the side
    'fold': 'cf_s_bust02_L@0.32@-35@-30',
    'fold_side': 'cf_s_bust02_L@0.35@-80@-10',
}
RESPONSE = 'Skin|Breast and vulva arousal response|false|true'


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--zone', type=int, default=1, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='b1')
    p.add_argument('--pose', choices=['lying', 'standing'], default='lying')
    p.add_argument('--views', nargs='+', choices=list(VIEWS), default=['breast', 'nipple', 'vulva'])
    p.add_argument('--no-through', action='store_true', help='[Skin] Light through thin skin off for every shot (batch 7: this '
                   'branch has the old transmission, whose glow on the labia the skin line has fixed on its own)')
    p.add_argument('--extra', action='store_true', help='batch 3: light through thin skin off / on, the labia pigmentation 0 / 0.3 / 0.7')
    a = p.parse_args()

    heroine = default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_intimate_skin_' + a.tag)
    # install: this checkout's built plugin put into the test copy once the run holds the render lock (run_jobs.ps1 -Install)
    session = Session(folder=folder, idle=300, install=True)
    print('intimate skin ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='intimate_skin') as h:
            job = 'intimate_%s' % a.tag
            pose = STANDING if a.pose == 'standing' else LYING
            h.hscene(job, heroine=heroine, timezone=a.zone, pose=pose, outfit=1, nude=True, settle=8)
            # batch 4: the lying position breathes and idles, and the legs moved between the shots of one camera (batch 3: a thigh
            # across the vulva in one of the pigment's three). Its own state held at speed 0
            info = h.pose(pose)
            print('pose', info)
            state = info.get('state') if isinstance(info, dict) else None
            if state:
                print('held', h.motion('%s@0' % state))
            if a.no_through:
                h.set('Skin', 'Light through thin skin', 'false')
            views = '|'.join(VIEWS[v] for v in a.views)
            for arousal in ('0', '1'):
                h.set('Skin', 'Arousal override', arousal)
                print(job, 'arousal', arousal, h.shots('%s_a%s' % (job, arousal), shots='bodyonly', bodyviews=views, holdeye=True,
                                                     pershot=2, steady=8, sweep=RESPONSE)['pictures'])
            h.set('Skin', 'Breast and vulva arousal response', 'true')
            near = VIEWS['vulva_near'] if 'vulva_near' in a.views else VIEWS['vulva']
            if a.extra:
                # batch 3 (2026-11-12): at rest, the light through thin skin off / on (the labia's glow), the labia's pigment
                h.set('Skin', 'Arousal override', '0')
                for k, sweep in enumerate(('Skin|Light through thin skin|false|true', 'Skin|Labia pigmentation|0|0.5|1')):
                    print(job, 'extra', h.shots('%s_x%d' % (job, k + 1), shots='bodyonly', bodyviews=near, holdeye=True, pershot=2,
                                                sweep=sweep)['pictures'])
                h.set('Skin', 'Light through thin skin', 'false' if a.no_through else 'true')
                h.set('Skin', 'Labia pigmentation', '0')
                if 'breast' in a.views:
                    # batch 7: the breast's deep scattering alone (debug view 1: the scattered light as on white skin), before / after
                    h.set('Skin', 'Debug view', '1')
                    print(job, 'breast scatter', h.shots(job + '_scatter', shots='bodyonly', bodyviews=VIEWS['breast'], holdeye=True,
                                                         pershot=2, sweep=RESPONSE)['pictures'])
                    h.set('Skin', 'Debug view', '0')
            # where the mucosa is (magenta), and what the skin mirrors (14), with the response on
            print(job, 'tissue', h.shots(job + '_tissue', shots='bodyonly', bodyviews=near, holdeye=True, pershot=1,
                                         sweep='Skin|Debug view|3|14')['pictures'])
            h.set('Skin', 'Debug view', '0')
            h.set('Skin', 'Arousal override', '-1')
            h.set('Skin', 'Light through thin skin', 'true')
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
