"""The skin against the card authors' own pictures (2026-11-12: with the same card our render must be plainly better
than its author's - not a different style; and every change looked at for plastic, cheap, no flesh). The look line's scene
(its look_cards.py): the main game's minshuku street by day, both cards in their school outfits (slot 4: their authors'
outfits, 黍's hair and horns are that outfit's accessories), a face close-up and a half-body view; then each setting swept in
turn at the same cameras. Author pictures: Downloads/pixiv/148896914_p*.png (黍), 147037264_p*.png (Vulpisfoglia).

    python tools/rtbot/scripts/skin_author_cards.py [--tag a1] [--install] [--cards vulpis shu]
        [--sweeps 'Skin|Skin colour as real skin|true|false' ...]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

GAME = kks_paths.user_game()
CARDS = {'vulpis': (os.path.join('2026-10新增', 'Vulpisfoglia.png'), 4),
         'shu': (os.path.join('2026-10新增', '黍', '黍_G整合包.png'), 4)}
VIEWS = 'cf_J_Nose_tip@0.45@-20@5|cf_j_spine03@1.7@-30@8'  # the look line's: the face near, the half body


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='a1')
    p.add_argument('--install', action='store_true')
    p.add_argument('--cards', nargs='+', choices=list(CARDS), default=list(CARDS))
    p.add_argument('--cycle', default='Daytime')
    p.add_argument('--mouth', type=float, default=-1.0, help='the mouth held that far open (0..1: the teeth, the tongue), -1 as the game has it')
    p.add_argument('--sweeps', nargs='*', default=[],
                   help="settings swept one after another, each 'Section|Key|value|value...' (the first value is what it is put back to)")
    a = p.parse_args()

    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_author_cards_' + a.tag)
    session = Session(folder=folder, idle=900, install=a.install).start()
    try:
        with Bot(session=session, name='author_cards', caps=['config']) as bot:
            female = os.path.join(GAME, 'UserData', 'chara', 'female')
            first = CARDS[a.cards[0]]
            extra = {'mouth': a.mouth} if a.mouth >= 0 else {}
            bot.scene('cards', member=[(os.path.join(female, first[0]), first[1])], settle=8, map=1, mapmatch='MinsyukuOutside',
                      spawn='1.61,0,-62.27', door='19|18', cycle=a.cycle, **extra)
            for i, tag in enumerate(a.cards):
                card, outfit = CARDS[tag]
                if i > 0:
                    bot.member(0, os.path.join(female, card), outfit=outfit)
                    bot.wait(seconds=3)
                print(bot.shots('%s_%s_base' % (a.tag, tag), shots='bodyonly', bodyviews=VIEWS, portraits='', holdeye=0, steady=10)['pictures'])
                for k, sweep in enumerate(a.sweeps):
                    parts = sweep.split('|')
                    key = ''.join(c for c in parts[1].title() if c.isalnum())[:14]
                    print(bot.shots('%s_%s_s%d%s' % (a.tag, tag, k, key), shots='bodyonly', bodyviews=VIEWS, portraits='', holdeye=0,
                                    steady=10, sweep=sweep)['pictures'])
                    bot.set(parts[0], parts[1], parts[2])
            bot.restore()
    finally:
        session.close()
    print(folder)


if __name__ == '__main__':
    main()
