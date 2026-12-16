"""The second shader (docs/release/发布计划.md §6): the same character, place and camera with the physical anime style and with
[Unified lighting] Realistic characters, side by side (face, body, group views), to see what the realistic style still lacks.

    python tools/rtbot/scripts/realistic_compare.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def main():
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='realistic_compare', caps=['config']) as bot:
            bot.scene('rc', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARDS[0], 1)], settle=8, staybefore=4, facelight=45)
            for realistic in ('false', 'true'):
                bot.set('Unified lighting', 'Realistic characters', realistic)
                tag = 'real' if realistic == 'true' else 'anime'
                pictures += bot.shots('rc_' + tag, shots='group', groupviews='front', portraits='face', steady=10)['pictures']
            bot.set('Unified lighting', 'Realistic characters', 'false')
            bot.leave()
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_compare.png'), columns=2, width=960)
    print(session.folder)
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
