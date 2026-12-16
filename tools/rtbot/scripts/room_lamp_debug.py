"""The H room's ceiling lamp as the rays see it (2026-12-12: the blocks in the sweaty skin's mirror of the lamp,
sw2 - sw4; not reproduced from the H scene's poses, rf1 - rf3). The main game's H room at night, one character standing,
the camera at head height looking straight up and up 60 degrees four ways (cameraviews, in her root's space), each picture
followed by the bridge's debug views 4 (what surfaces mirror), 14 and 15 (the colour the rays see, as copied / as drawn).

    python tools/rtbot/scripts/room_lamp_debug.py [--tag l1] [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

NEW = kks_paths.card(r'2026-10新增') + chr(92)
CARD = NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png'
# label@x,y,z@qx,qy,qz,qw@fov: straight up (90 degrees about x) from four points 0.7 m to her sides, 1 m up - clear of her head
# and hair (l1: 1.5 m up was inside them)
VIEWS = '|'.join([
    'up%s@%s,1.0,%s@-0.7071,0,0,0.7071@100' % (n, x, z)
    for n, x, z in (('a', '0.7', '0.7'), ('b', '-0.7', '0.7'), ('c', '0.7', '-0.7'), ('d', '-0.7', '-0.7'))
])


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    tag = arg('--tag', 'l1')
    session = Session(idle=900, install='--install' in sys.argv, load='light', any_copy=True).start()
    try:
        with Bot(session=session, name='room_lamp_debug', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')  # 2026-12-11: the MPM stays off in every test
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            if '--shoulder' in sys.argv:
                # 2026-12-12: the blocks in a sweaty skin's mirror of the lamp, from a still pose - her shoulder
                # and upper chest (facing up) seen steeply from above four ways, the game's sweat at 1 (its gloss full), each
                # followed by the debug views 9 (what the mirror rays met), 11 (their light raw), 12 (past no history or filter)
                # and 15
                bot.scene('lamp_' + tag, member=[(CARD, 1)], settle=8, map=18, mapmatch='', door='0', cycle='Night', sweat=1)
                # s1: her hair and head pieces covered the shoulders and chest from above - hidden here (s2)
                bot.set('Debug', 'Hide parts (name part)', 'hair;ca_slot')
                views = '|'.join(['%s@0.45@%d@70' % (bone, y) for bone in ('cf_j_shoulder_L', 'cf_j_shoulder_R', 'cf_j_spine03')
                                  for y in (0, 90, 180, 270)])
                shot = bot.shots('lamp_%s' % tag, shots='bodyonly', portraits='', bodyviews=views, holdeye=1, steady=8,
                                 debugshot='*', debugviews='9,11,12,15')
                bot.set('Debug', 'Hide parts (name part)', 'zz_none')
            else:
                bot.scene('lamp_' + tag, member=[(CARD, 1)], settle=8, map=18, mapmatch='', door='0', cycle='Night')
                shot = bot.shots('lamp_%s' % tag, shots='bodyonly', portraits='', cameraviews=VIEWS, holdeye=1, steady=8,
                                 debugshot='*', debugviews='4,14,15')
            print('lamp', shot['pictures'], flush=True)
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder, flush=True)


if __name__ == '__main__':
    main()
