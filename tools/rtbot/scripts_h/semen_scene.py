"""H: semen in a real H scene, cumulative (the skin line, 2026-11-04). In the ordinary open-legged position, several
ejaculations in one scene that is never reloaded, the game's amount or more from in front of the vagina, then onto the nipples
with some spread so it lands wider; look at how it clings to the skin and soaks into the clothes, and tune the semen's parameters
from it - in the end the semen has to look like it is in the same physical world as the clothes and the skin.

One kept Free H scene (kksbot.h.HBot.hscene): open-legged missionary (sonyu/1), the male as the game's see-through silhouette
(the game's emitters hang on him), night lamp, the card's own clothes (outfit 0: a swimsuit hardly soaks and hides the vulva),
half off (--clothes half: top, bottom and shorts half, the bra off; h.clothes, bot 0.7.0).
  1. --finishes times the game's own outside finish (Skin|H liquids test finish: M_OUT_Start, the emitter fires at 0.8 of
     it; the volume per finish: [Skin] Semen volume (millilitres), 0 the game's amount), each shot as a burst from the moment
     it is set, from a view of the whole torso; between them the body moves (WLoop).
  2. the test jet onto the left and the right nipple in turn (2 mL each by default, --spread degrees wide).
  3. after --wait seconds, the steady state from close views: vulva, belly, chest, and the whole torso.
Pictures, their records (with the plugins' statistics) and a contact sheet in renders/<time>_semen_scene_<tag>.

    python tools/rtbot/scripts_h/semen_scene.py
    python tools/rtbot/scripts_h/semen_scene.py --finishes 4 --volume 10 --spread 20 --tag more
"""
import argparse
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from semen_test import default_heroine, game_folder  # noqa: E402

TORSO = 'cf_j_spine01@fit0.35@-55@35'          # the whole torso, the finishes' bursts
STEADY = {
    'vulva': 'cf_j_kokan@fit0.5@-40@40',
    'belly': 'cf_j_spine01@fit0.6@-45@40',
    'chest': 'cf_s_bust02_L@fit0.6@-30@25',
    'torso': TORSO,
}
NIPPLES = ('cf_j_bnip02_L', 'cf_j_bnip02_R')


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--heroine', default='')
    p.add_argument('--outfit', type=int, default=0,
                   help='the card\'s outfit (0 its own clothes: they soak; the swimsuit hardly does and hides the vulva)')
    p.add_argument('--clothes', default='half', choices=['half', 'on'],
                   help='half: top, bottom and shorts half off (h.clothes, bot 0.7.0), the bra off (Vulpisfoglia wears two crossed '
                        'patches, no half state); on: as the outfit has them')
    p.add_argument('--pose', default='sonyu/1', help='open-legged missionary')
    p.add_argument('--finishes', type=int, default=3)
    p.add_argument('--volume', type=float, default=0, help='[Skin] Semen volume (millilitres) per finish; 0 the game\'s amount')
    p.add_argument('--motion', default='WLoop@0.5', help='the motion held between finishes')
    p.add_argument('--times', default='0.2-2/0.2,2.5,3,4,5,6,8', help='each finish\'s burst moments (s)')
    p.add_argument('--nipple-ml', type=float, default=2.0, help='test jet onto each nipple (mL; 0: none)')
    p.add_argument('--spread', type=float, default=15.0, help='the nipple jets\' spread (degrees)')
    p.add_argument('--wait', type=float, default=20.0, help='seconds before the steady shots')
    p.add_argument('--liquid', default='semen')
    p.add_argument('--tag', default='test')
    p.add_argument('--foreground', action='store_true')
    p.add_argument('--install', action='store_true')
    a = p.parse_args()

    heroine = a.heroine or default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_semen_scene_' + a.tag)
    session = Session(folder=folder, foreground=a.foreground, install=a.install, idle=300)
    print('semen scene:', a.finishes, 'finishes, then the nipples ->', folder)
    session.start()
    keyframes = []
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='semen_scene') as h:
            name = 'semen_scene_' + a.tag
            h.hscene(name, heroine=heroine, outfit=a.outfit, timezone=3, pose=a.pose, malesilhouette=0.69, settle=8)
            if a.clothes == 'half':
                r = h.clothes(top=HBot.HALF, bottom=HBot.HALF, shorts=HBot.HALF, bra=HBot.OFF)
                print('clothes:', r.get('states'), 'refused:', r.get('refused'))
            h.set('Skin', 'Debug view', '0')
            h.set('Liquid', 'Statistics every (s)', '0.5')
            h.set_fluid('Skin', 'Semen volume (millilitres)', a.volume)
            if a.motion:
                h.motion(a.motion)
                h.wait(3)
            # 1. the game's own finishes, cumulative
            for k in range(a.finishes):
                r = h.shots('%s_finish%d' % (name, k + 1), shots='bodyonly', bodyviews=TORSO, holdeye=True, pershot=1,
                            sweepburst=True, burstonly=True, burstsize='1920x1080', bursttimes=a.times,
                            sweep='Skin|H liquids test finish|true')
                frames = sorted(x for x in r['pictures'] if x.endswith('.png'))
                print('finish', k + 1, len(frames), 'frames')
                keyframes += frames[::max(1, len(frames) // 4)][:4]
                if a.motion:
                    h.motion(a.motion)
                h.wait(4)
            # 2. the nipples: the test jet from 12 cm above each, spread wider
            if a.nipple_ml > 0:
                if a.motion:
                    h.motion('')
                for bone in NIPPLES:
                    for key, value in (('Test emitter', 'false'), ('Test emitter bone', bone), ('Test emitter space', 'WorldAxes'),
                                       ('Test emitter offset', '0 0.12 0'), ('Test emitter direction', '0 -1 0'),
                                       ('Test emitter rate (litres per second)', '%g' % (a.nipple_ml / 1000.0 / 0.5)),
                                       ('Test emitter speed (m per s)', '1.5'), ('Test emitter spread (degrees)', '%g' % a.spread),
                                       ('Test emitter liquid', a.liquid), ('Test emitter duration (s)', '0.5')):
                        h.set_fluid('Liquid', key, value)
                    r = h.shots('%s_%s' % (name, 'nippleL' if bone.endswith('_L') else 'nippleR'), shots='bodyonly',
                                bodyviews=STEADY['chest'], holdeye=True, pershot=1, sweepburst=True, burstonly=True,
                                burstsize='1920x1080', bursttimes='0.2-1/0.2,1.5,2,3,5', sweep='Liquid|Test emitter|true')
                    frames = sorted(x for x in r['pictures'] if x.endswith('.png'))
                    keyframes += frames[::max(1, len(frames) // 3)][:3]
            # 3. the steady state
            h.wait(a.wait)
            for label, view in STEADY.items():
                r = h.shots('%s_steady_%s' % (name, label), shots='bodyonly', bodyviews=view, holdeye=True, pershot=1)
                keyframes += [x for x in r['pictures'] if x.endswith('.png')]
            h.restore()
    finally:
        session.close()
    pictures = [os.path.join(folder, x) if not os.path.isabs(x) else x for x in keyframes]
    pictures = [x for x in pictures if os.path.exists(x)]
    if pictures:
        out = os.path.join(folder, 'semen_scene_sheet.jpg')
        sheet(pictures, out, columns=4, width=480, labels=[os.path.basename(x)[len('semen_scene_'):][:40] for x in pictures])
        print('sheet:', out)
    return 0


if __name__ == '__main__':
    sys.exit(main())
