"""What the skin's crease series costs in the photoreal style (2026-11-17: the crease enclosure rays are traced per
character): the bridge's GPU time where the camera stands, [Skin] Skin inter-reflection in creases on / off / on in the same
session (frametimes after each switch, 4 s to settle; the scene kept), in a FreeH room (one card, nude, the open-legged
position) and on the beach with 17 characters. Heavy (timing). The lines are printed at the end from the run's game.log.

    python tools/rtbot/scripts_h/crease_perf.py [--install] [--seconds 15]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

FEMALE = kks_paths.card()
CARDS = sorted(glob.glob(FEMALE + r'\2026-10新增\*.png'))
HEROINE = FEMALE + r'\2026-10新增\Vulpisfoglia.png'
STATES = (True, False, True)


def main():
    seconds = int(sys.argv[sys.argv.index('--seconds') + 1]) if '--seconds' in sys.argv else 15
    # native, explicitly (docs/bot/超分默认.md: timings are native)
    session = Session(idle=900, install='--install' in sys.argv, native=True).start()
    try:
        with HBot(session=session, caps=['config'], name='crease_perf', dirty='clean') as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            # every frame's time (frametimes: whole frames, the bridge's and the game's) with the switch on / off / on, the scene
            # kept (timingsweep runs in main-game jobs only)
            def sequence(tag):
                for k, on in enumerate(STATES):
                    h.set('Skin', 'Skin inter-reflection in creases', on)
                    h.wait(4)
                    h.shots('%s_%d_%s' % (tag, k, 'on' if on else 'off'), shots='', portraits='', frametimes=seconds)
            h.hscene('cp_freeh', heroine=HEROINE, outfit=0, timezone=1, pose='sonyu/1', settle=15, ready=1)
            h.nude(True)
            h.wait(3)
            sequence('cp_freeh')
            h.leave()
            many = [(CARDS[i % len(CARDS)], 1) for i in range(17)]
            h.scene('cp_beach17', map=4, mapmatch='Beach', door='', cycle='Daytime', member=many, settle=15, staybefore=4)
            sequence('cp_beach17')
            h.leave()
            h.set('Skin', 'Skin inter-reflection in creases', True)
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    print(session.folder)
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'frametimes [' in line:
                    print(re.sub(r'^.*?frametimes', 'frametimes', line.strip()))


if __name__ == '__main__':
    main()
