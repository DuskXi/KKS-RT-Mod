"""M1 (docs/release/性能优化方案.md, step 2): [Performance] Ray tracing resolution - the same place and camera at each size
(Half / Third / Quarter): the frame times, and a picture each (the character close and the scene) to see what it costs in
looks (halos at silhouettes, softer contact shadows, the indirect light's grain).

    python tools/rtbot/scripts/rt_resolution.py [--install] [--count 1] [--place beach|room]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
SIZES = ('Half', 'Third', 'Quarter')
PLACES = {
    'beach': dict(map=4, mapmatch='Beach', door='', cycle='Daytime'),
    'room': dict(map=18, mapmatch='', door='', cycle='Night'),
}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    count = int(arg('--count', '1'))
    place = arg('--place', 'beach')
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='rt_resolution', caps=['config']) as bot:
            members = [(CARDS[(1 + i) % len(CARDS)], 1) for i in range(count)]
            bot.scene('rr', member=members, settle=10, staybefore=4, **PLACES[place])
            # frametimes= runs where the camera stands when the call starts: the first call only places it (the group's front
            # view), each size's call then measures there and leaves it there for the next
            bot.shots('rr_place', shots='group', groupviews='front', portraits='', steady=8)
            for size in SIZES:
                bot.set('Performance', 'Ray tracing resolution', size)
                got = bot.shots('rr_' + size, shots='group', groupviews='front', portraits='', steady=12, frametimes=10)
                pictures += got['pictures']
            bot.set('Performance', 'Ray tracing resolution', 'Auto')
            bot.leave()
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_compare.png'), columns=2, width=960)
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                m = re.search(r'frametimes \[.*', line)
                if m:
                    print(m.group(0)[:260])
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
