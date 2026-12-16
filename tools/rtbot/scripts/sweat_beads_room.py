"""The sweat's beads (KKPNormals.cginc KKSU_SweatBeads) without an H scene (2026-12-12: in the standalone renderer's instance
the H scene stops at HandCtrl.LoadItemObject - an asset the instance's bundle manifest lacks - so scripts_h/sweat_beads_h.py
cannot run there). The main game's H room at night (its lamps) and the minshuku street by day, one character in her outfit 1
with the game's sweat held at 1 (sweat=), the face, the neck and upper chest, the back and a thigh near, each also with the
skin's highlight alone (skin debug view 11). One shots() call a scene: the views and the debug view at the same held exposure.

    python tools/rtbot/scripts/sweat_beads_room.py [--tag sb1] [--install] [--places nig,out]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

NEW = kks_paths.card(r'2026-10新增') + chr(92)
CARD = ('angelina', NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png', 1)
PLACES = [('nig', dict(map=18, mapmatch='', door='0', cycle='Night')),
          ('out', dict(mapmatch='MinsyukuOutside', cycle='Daytime'))]
VIEWS = '|'.join([
    'cf_J_Nose_tip@0.35@-10@25',   # the face (the forehead, the T-zone: the sweat's densest)
    'cf_j_spine03@0.45@-10@10',    # the neck and the upper chest above the outfit
    'cf_j_spine02@0.55@-10@180',   # the back
    'cf_j_thigh00_L@0.5@-10@30',   # a thigh (a limb: the sparsest)
])


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    tag = arg('--tag', 'sb1')
    session = Session(idle=900, install='--install' in sys.argv, load='light', any_copy=True).start()
    try:
        with Bot(session=session, name='sweat_beads_room', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')  # 2026-12-11: the MPM stays off in every test
            bot.set('Look', 'Depth of field', 'false')       # the beads themselves, unblurred
            bot.set('Style', 'Rendering style', 'Anime')
            who, card, outfit = CARD
            for place, scene in [p for p in PLACES if p[0] in arg('--places', 'nig,out').split(',')]:
                # 2026-12-12: --sweat (the game's sweat, 1 by default; 0 the gloss cards are drawn with) and --ab 'Section|Key' (that
                # switch swept true / false instead of the highlight view)
                bot.scene('sb_%s_%s' % (who, place), member=[(card, outfit)], settle=8, sweat=float(arg('--sweat', '1')), **scene)
                sweep = arg('--ab', '') + '|true|false' if '--ab' in sys.argv else 'Skin|Debug view|0|11'
                shot = bot.shots('%s_%s_%s' % (tag, who, place), shots='bodyonly', portraits='', bodyviews=VIEWS,
                                 holdeye=1, steady=10, sweep=sweep)['pictures']
                print(who, place, shot, flush=True)
            bot.set('Skin', 'Debug view', '0')
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder, flush=True)


if __name__ == '__main__':
    main()
