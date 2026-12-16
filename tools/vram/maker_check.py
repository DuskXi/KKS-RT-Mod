"""VRAM line, 2026-11-14: fix B's last checks ([Performance] Release dropped clothes composites, Perf/DroppedComposites.cs),
one game session:
  1. the character maker: rounds of coordinate switching through the game's own call (bot makeroutfit), first with B off (the
     noise floor of the before/after picture), then with B on; the maker camera's picture before and after each phase;
  2. the main game: 17 characters, two rounds of outfit changes the way the main game re-dresses NPCs, B on - its rounds'
     frame cost (the renderer list's one native call reported apart from the sliced walk).
Printed: B's log lines, errors naming us, the picture differences (new white / new black against the noise floor).

    python tools/vram/maker_check.py --install [--rounds 3]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from composite_fix_check import difference  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
RELEASE = ('Performance', 'Release composites the game drops')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def maker_rounds(bot, rounds):
    for _ in range(rounds):
        for o in (1, 2, 3, 0):
            try:
                bot.call('makeroutfit', outfit=o)
            except Exception as e:
                print('makeroutfit %d: %s' % (o, str(e)[:160]))
            bot.wait(3)


def main():
    rounds = int(arg('--rounds', '3'))
    session = Session(idle=1800, install='--install' in sys.argv, native=True).start()
    pictures = {}
    try:
        with Bot(session=session, name='maker_check', caps=['config']) as bot:
            bot.set(*RELEASE, 'false')
            print('maker: %s' % bot.call('maker', settle=20))
            for phase, on in (('off', False), ('on', True)):
                bot.set(*RELEASE, 'true' if on else 'false')
                pictures[phase + '_before'] = bot.shots('maker_%s_before' % phase, shots='default', steady=4)['pictures']
                maker_rounds(bot, rounds)
                bot.wait(25)  # B's delay (10 s) and a round
                pictures[phase + '_after'] = bot.shots('maker_%s_after' % phase, shots='default', steady=4)['pictures']
            # the main game, B on: its rounds' frame cost where it matters
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(17)]
            bot.scene('maker_check_game', member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(20)
            for _ in range(2):
                for o in (0, 1, 2, 4):
                    try:
                        bot.call('outfit', outfit=o, who=-1, gameway=1)
                    except Exception as e:
                        print('outfit %d: %s' % (o, str(e)[:120]))
                    bot.wait(8)
            bot.wait(40)
            bot.restore()
    finally:
        session.close()
    folder = session.folder
    print(folder)
    with open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        lines = [l.rstrip() for l in f]
    for l in lines:
        if 'Dropped composites' in l or 'makeroutfit' in l and 'Exception' in l:
            print(l[:420])
    errors = [l for l in lines if re.search(r'Exception|\[Error', l)]
    ours = [l for l in errors if re.search(r'KKS RT Bridge|DroppedComposites|Graphics Port', l)]
    print('errors and exceptions: %d (naming us: %d%s)' % (len(errors), len(ours), (' - ' + ours[0][:300]) if ours else ''))
    for phase in ('off', 'on'):
        for a, b in zip(pictures.get(phase + '_before', []), pictures.get(phase + '_after', [])):
            pa, pb = os.path.join(folder, a), os.path.join(folder, b)
            print('  maker, B %-3s %-30s %s' % (phase, os.path.basename(b)[:30], difference(pa, pb)))
            sheet([pa, pb], os.path.join(folder, 'sheet_maker_%s.png' % phase), columns=2, width=960)


if __name__ == '__main__':
    main()
