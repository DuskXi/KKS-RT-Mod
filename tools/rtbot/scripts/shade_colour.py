"""Coloured shade (TODO 阶段 2: 柔和明暗交界、带颜色的阴影 - set by the sky's and the bounce's colour): the bot's chart (an 18 %
grey ball, a ColorChecker, a chrome ball beside the group) on the beach by day and in the evening. The grey ball's lit side
and its shade side measured in the picture: by day the shade is lit by the blue sky (bluer than the sunlit side), in the
evening by the sky opposite the low sun.

    python tools/rtbot/scripts/shade_colour.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='shade_colour') as bot:
            bot.scene('sc', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)], settle=6, staybefore=4, facelight=90)
            pictures += bot.shots('sc_day', shots='group', groupviews='front', portraits='', chart=1, steady=12)['pictures']
            bot.cycle('Evening')
            pictures += bot.shots('sc_evening', shots='group', groupviews='front', portraits='', chart=1, steady=12)['pictures']
            bot.leave()
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_charts.png'), columns=2, width=960)
    print(session.folder, pictures)


if __name__ == '__main__':
    main()
