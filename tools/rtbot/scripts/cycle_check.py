"""The kept scene's time of day changed in place (bot.cycle) against the same place loaded at that time.

Two games, each with its scene first (2026-11-04: a night scene that is not a session's first came out wrong - its paving lit
flat pink, all else black, the exposure 3 stops down - whatever came before it; see TODO "夜景串场"): the referee, the
beach loaded at night; then the beach by day, at night by bot.cycle, by day again.

    python tools/rtbot/scripts/cycle_check.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.checks import Checks  # noqa: E402
from kksbot.sheets import compare, record  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
SCENE = dict(map=4, mapmatch='Beach', door='', member=[(CARD, 1)], settle=6, staybefore=4)
SHOT = dict(shots='group', groupviews='front', portraits='', steady=20)


def one_game(install, work):
    session = Session(idle=300, install=install).start()
    try:
        with Bot(session=session, name='cycle_check') as bot:
            pictures = work(bot)
            bot.leave()
    finally:
        session.close()
    return [os.path.join(session.folder, p) for p in pictures]


def referee(bot):
    bot.scene('ref', cycle='Night', **SCENE)
    return bot.shots('ref_night', **SHOT)['pictures'][:1]


def cycled(bot):
    bot.scene('cyc', cycle='Daytime', **SCENE)
    pictures = bot.shots('cyc_day', **SHOT)['pictures'][:1]
    for cycle in ('Night', 'Daytime'):
        print('cycle', bot.cycle(cycle))
        pictures += bot.shots('cyc_' + cycle.lower(), **SHOT)['pictures'][:1]
    return pictures


def main():
    ref = one_game('--install' in sys.argv, referee)[0]
    day, night, day_again = one_game(False, cycled)
    folder = os.path.dirname(night)
    for p in (ref, day, night, day_again):
        print(os.path.basename(p), 'exposure', record(p).get('exposure'))
    compare(ref, night, os.path.join(folder, '_night_ref_vs_cycle.png'), gain=8.0)
    # the night by bot.cycle as the night loaded fresh (she sways: 3 - 9 between shots; nights are dim, so less), its eye
    # the same; the day after the night as the day before
    ck = Checks(folder)
    ck.same(ref, night, mean=2.0)
    e = record(ref).get('exposure', 0.0)
    ck.stat(night, 'exposure', least=e * 0.8, most=e * 1.25)
    ck.same(day, day_again, mean=9.0)
    return ck.exit_code()


if __name__ == '__main__':
    sys.exit(main())
