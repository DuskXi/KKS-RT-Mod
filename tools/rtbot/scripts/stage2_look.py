"""Stage 2 against the reference pictures (TODO 阶段 2, the Endfield character screens in <home>\\Pictures\\Screenshots):
祀, 庄方宜 and 安洁莉娜 in their own outfits on the beach, side-lit by the sun (facelight=60) by day and in the evening's low
sun - full figure, half-length portrait, the face from the front and both sides. One game: the cards swapped in place
(bot.member), the time of day too (bot.cycle). Then each picture's health checked and a sheet per time of day.

    python tools/rtbot/scripts/stage2_look.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.checks import Checks  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

FOLDER = kks_paths.card(r'2026-10新增')
CARDS = [('matsuri', os.path.join(FOLDER, '[carrotgeball] 祀 v1.2.png')),
         ('zhuang', os.path.join(FOLDER, '庄方宜', '庄方宜01[F].png')),
         ('angelina', os.path.join(FOLDER, 'Koikatu_F_20260222124051149_安洁莉娜.png'))]
OUTFIT = 4  # their own costumes (MoreOutfits' fifth slot on these cards)
SHOT = dict(shots='group', groupviews='front', portraits='0', faceviews='front|left|right', facedist=0.6, steady=12)


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    taken = {}
    try:
        with Bot(session=session, name='stage2_look') as bot:
            bot.scene('s2', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARDS[0][1], OUTFIT)], settle=6,
                      staybefore=4, facelight=60)
            order = CARDS
            for cycle in ('Daytime', 'Evening'):
                if cycle != 'Daytime':
                    print('cycle', bot.cycle(cycle))
                    order = list(reversed(CARDS))
                for i, (name, card) in enumerate(order):
                    if not (cycle == 'Daytime' and i == 0) and not (cycle != 'Daytime' and i == 0):
                        print('member', name, bot.member(0, card, outfit=OUTFIT))
                    taken[(cycle, name)] = bot.shots('s2_%s_%s' % (cycle.lower(), name), **SHOT)['pictures']
            bot.leave()
    finally:
        session.close()
    ck = Checks(session.folder)
    for pictures in taken.values():
        for p in pictures:
            ck.picture(p)
    for cycle in ('Daytime', 'Evening'):
        rows = []
        for name, _ in CARDS:
            rows += [os.path.join(session.folder, p) for p in taken.get((cycle, name), [])]
        if rows:
            sheet(rows, os.path.join(session.folder, '_s2_%s.png' % cycle.lower()), columns=5, width=420)
    print(session.folder)
    return ck.exit_code()


if __name__ == '__main__':
    sys.exit(main())
