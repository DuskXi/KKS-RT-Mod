"""M1 (docs/release/性能优化方案.md, step 5): the GPU hang met in live play with 17 characters outside the minshuku (DEVICE_HUNG in
the frame's first DispatchRays; the bridge started again on a new device). The same place with many characters, the frame
times, then the bridge's lines about the device and its slow frames from the game's log.

    python tools/rtbot/scripts/tdr_repro.py [--install] [--count 15] [--cycle Daytime]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    count = int(arg('--count', '15'))
    cycle = arg('--cycle', 'Daytime')
    session = Session(idle=900, install='--install' in sys.argv).start()
    try:
        with Bot(session=session, name='tdr_repro') as bot:
            many = [(CARDS[i % len(CARDS)], 4) for i in range(count)]
            bot.scene('tdr', map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle=cycle, member=many,
                      settle=15, staybefore=4)
            bot.shots('tdr', shots='group', groupviews='front', portraits='', frametimes=15, steady=10)
            bot.leave()
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    print(session.folder)
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if re.search(r'frametimes \[|device removed|DRED|DEVICE_HUNG|slow frame|Starting the native bridge again|trace failed|Dynamic bones in parallel', line):
                    print(line.rstrip()[:400])


if __name__ == '__main__':
    main()
