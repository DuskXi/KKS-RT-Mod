"""Our render of a card next to its author's own pictures (2026-11-12: the same card must look better with the RT mod
than in its author's renders - not a different style, plainly better). The cards in turn in one kept main-game scene by day
outside (the minshuku's street: sun and greenery behind), each a face close-up and a half-body view, the current defaults
(depth of field and the grade on). both in their school outfits (slot 4: their authors' outfits).

    python tools/rtbot/scripts/look_cards.py [--install] [--vanilla] [--cycle Daytime] [--variants "as_is;..."] [--mouth 0.35]
        [--views "cf_J_Nose_tip@0.32@0@5|..."] [--build <checkout>] [--cards vulpis,shu] [--pin <settings.json>]
        (variants as studio_variants.py: name:Section|Key|Value,...; split by ";"; views as the shots' bodyviews)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from studio_variants import parse_variants  # noqa: E402

ROOT = kks_paths.card(r'2026-10新增')
# both in the school slot (the game's slot 4, 校内): the authors' outfits are there - 黍's hair and horns are that
# outfit's accessories (in outfit 0 she stood bald in a plain dress), Vulpisfoglia's outfit too
CARDS = [('vulpis', os.path.join(ROOT, 'Vulpisfoglia.png'), 4), ('shu', os.path.join(ROOT, '黍', '黍_G整合包.png'), 4)]
VIEWS = 'cf_J_Nose_tip@0.45@-20@5|cf_j_spine03@1.7@-30@8'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    variants = parse_variants(arg('--variants', 'as_is'))
    vanilla = '--vanilla' in sys.argv  # the game without the bridge: is a fault ours or the card's?
    build = arg('--build', '')  # 2026-11-13: whose bin is installed (a tools-only worktree has none of its own)
    session = Session(idle=900, install='--install' in sys.argv, fast=True, vanilla=vanilla,
                      checkout=os.path.abspath(build) if build else None).start()
    pictures = []
    try:
        with Bot(session=session, name='look_cards', caps=[] if vanilla else ['config'],
                 dirty='stop' if vanilla else 'clean') as bot:  # 2026-11-13 (review): clean first, then the pins
            cards = [c for c in CARDS if c[0] in arg('--cards', ','.join(c[0] for c in CARDS)).split(',')]  # 2026-11-13: --cards vulpis
            first = cards[0]
            extra = {'mouth': arg('--mouth', '')} if '--mouth' in sys.argv else {}  # the mouths held open (the teeth; a scene key)
            bot.scene('cards', member=[(first[1], first[2])], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27',
                      door='19|18', cycle=arg('--cycle', 'Daytime'), **extra)
            for i, (tag, card, outfit) in enumerate(cards):
                if i > 0:
                    bot.member(0, card, outfit=outfit)
                    bot.wait(seconds=3)
                # 2026-11-13: --pin <json> ({"Section|Key": value}) held under every variant, set again after each restore
                pins = {}
                if arg('--pin', ''):
                    with open(arg('--pin', ''), encoding='utf-8') as f:
                        pins = json.load(f)
                for name, settings in (variants if not vanilla else [('vanilla', [])]):
                    if not vanilla:
                        bot.restore()
                        for k, v in pins.items():
                            section, key = k.split('|', 1)
                            bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                    for section, key, value in settings:
                        bot.set(section, key, value)
                    pictures += bot.shots('%s_%s' % (tag, name), shots='bodyonly', bodyviews=arg('--views', VIEWS), portraits='', holdeye=0,
                                          steady=10)['pictures']
            if not vanilla:
                bot.restore()
    finally:
        session.close()
    paths = [os.path.join(session.folder, p) for p in pictures if p.endswith('.png')]
    if paths:
        sheet(paths, os.path.join(session.folder, '_cards.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
