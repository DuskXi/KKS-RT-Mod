"""Card textures compressed to BC7 (2026-11-12, managed/Perf/CardTextureCompression.cs): the same cards in two game sessions,
[Performance] Compress card textures off in the first and on in the second (one session cannot do both: Material Editor keeps
a card's textures by their bytes and hands the same ones out when the card loads again - 11-13 the "on" half reused the "off"
half's render textures). In each: face and body shots of each card in one kept main-game scene, the texture census after
each load. Prints the census lines and the compression's own; a sheet off | on of every view.

    python tools/rtbot/scripts/card_textures_check.py [--install] [--cards "明日方舟 令.png|阮·梅.png"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

ROOT = kks_paths.card()
# half body and full body from the front (bone@distance@yaw@pitch, as look_cards.py)
BODY = 'cf_j_spine03@1.0@0@5|cf_j_spine03@1.9@0@5'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def run(cards, compress, install):
    """One session with the compression on or off from the start: (folder, [[pictures of card 0], [card 1], ...])."""
    session = Session(idle=600, install=install, fast=True).start()
    per_card = []
    try:
        with Bot(session=session, name='card_textures', caps=['config']) as bot:
            bot.set('Performance', 'Texture census interval (s)', '10')
            bot.set('Performance', 'Compress card textures', 'true' if compress else 'false')
            tag = 'on' if compress else 'off'
            bot.scene('cards', member=[(cards[0], 1)], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27',
                      door='19|18', cycle='Daytime')
            for i, card in enumerate(cards):
                if i > 0:
                    bot.member(0, card, outfit=1)
                bot.wait(14)  # two censuses
                pictures = bot.shots('%s_c%d' % (tag, i), shots='', faceviews='front', facedist='0.45', portraits='',
                                     steady=6)['pictures']
                pictures += bot.shots('%s_b%d' % (tag, i), shots='bodyonly', bodyviews=BODY, portraits='', steady=4)['pictures']
                per_card.append(pictures)
    finally:
        session.close()
    folder = session.folder
    log = os.path.join(folder, 'game.log')
    print('== compression', 'on' if compress else 'off', folder)
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            lines = [l.rstrip() for l in f]
        census = [l for l in lines if 'texture census' in l]
        for l in census[-2:]:
            print(l[:900])
        for l in lines:
            if re.search(r'Card textures|texture compression|unreadable|\[native\].*(failed|exception)', l):
                print(l[:700])
    return folder, per_card


def main():
    cards = [c if os.path.isabs(c) else os.path.join(ROOT, c) for c in arg('--cards', '明日方舟 令.png|阮·梅.png').split('|') if c]
    install = '--install' in sys.argv
    off_folder, off = run(cards, False, install)
    on_folder, on = run(cards, True, install)
    for i in range(min(len(off), len(on))):
        pairs = [p for pair in zip([os.path.join(off_folder, x) for x in off[i]], [os.path.join(on_folder, x) for x in on[i]]) for p in pair]
        if pairs:
            out = os.path.join(on_folder, 'sheet_card%d_off_on.png' % i)
            sheet(pairs, out, columns=2)
            print('sheet', out)


if __name__ == '__main__':
    main()
