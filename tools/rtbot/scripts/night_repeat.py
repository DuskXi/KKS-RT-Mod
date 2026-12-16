"""The same night scene twice in one game: the second must come out as the first (TODO "夜景串场", 2026-11-04: the second's
paving lit flat pink, all else black, the exposure 3 stops down). Each shot with the bridge's debug views 1 (indirect), 3 and 17 (the visibility of lights 1 and 1 - 3),
4 (reflection), 18 (lights 4 - 15 and glowing pieces): where the difference is.

    python tools/rtbot/scripts/night_repeat.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.checks import Checks  # noqa: E402
from kksbot.sheets import compare  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    session = Session(idle=300, install='--install' in sys.argv).start()
    shots = {}
    try:
        with Bot(session=session, name='night_repeat') as bot:
            for n in ('first', 'second'):
                bot.scene('nr_' + n, map=4, mapmatch='Beach', door='', cycle='Night', member=[(CARD, 1)], settle=6, staybefore=4)
                shots[n] = bot.shots('nr_' + n, shots='group', groupviews='front', portraits='', steady=20, debugshot='*',
                                     debugviews=os.environ.get('NR_VIEWS', '1,3,4,17,18'))['pictures']
            bot.leave()
    finally:
        session.close()
    first, second = (os.path.join(session.folder, 'nr_%s_front.png' % n) for n in ('first', 'second'))
    compare(first, second, os.path.join(session.folder, '_first_vs_second.png'), gain=8.0)
    from kksbot.sheets import lighting_apart
    for name, (x, y) in lighting_apart(first, second).items():
        print('lit apart: %-40s %s | %s' % (name, str(x)[:70], str(y)[:70]))
    ck = Checks(session.folder)
    ck.same(first, second, mean=2.0)
    ck.stat(second, 'exposure', least=0.8 * _exposure(first), most=1.25 * _exposure(first))
    return ck.exit_code()


def _exposure(picture):
    from kksbot.sheets import record
    return record(picture).get('exposure', 0.0)


if __name__ == '__main__':
    sys.exit(main())
