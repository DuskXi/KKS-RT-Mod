"""Ray tracing kept across scene changes, the H half (2026-11-13; tools/rtbot/scripts/scene_keep_check.py has the main game and
the studio). [General] Fresh bridge per scene came in with 0.9.3: entering a second H scene in one session hung the GPU. Here
Free H is entered three times in one session (other rooms) with the restart off (--fresh: on), a picture in each, and the
game's log scanned for a lost or hung device, fence timeouts, restarts and stops.

    python tools/rtbot/scripts_h/scene_keep_h.py --install [--fresh]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

CARD = kks_paths.card(r'download\107537880_p7.png')
ROOMS = [-1, 18, -1]  # FreeHDefaults' room, the minshuku room, the default again
BAD = re.compile(r'DEVICE_HUNG|DEVICE_REMOVED|0x887A000|device removed|bridge stopped|did not reach fence|fence timed out|'
                 r'starts afresh|starting again|Stop\(|ERROR in |FAILED|hung', re.I)


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--fresh', action='store_true')
    a = p.parse_args()
    tag = 'fresh' if a.fresh else 'kept'
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_scene_keep_h_' + tag)
    session = Session(folder=folder, idle=600, install=a.install).start()
    report = []
    try:
        with HBot(session=session, caps=['config'], name='scene_keep_h') as h:
            h.set('General', 'Fresh bridge per scene', 'true' if a.fresh else 'false')
            for i, room in enumerate(ROOMS):
                t0 = time.time()
                try:
                    h.hscene('skh_%d' % i, heroine=CARD, outfit=1, map=room, timezone=0, settle=12, ready=1)
                    pics = h.shots('skh_%s_%d' % (tag, i), shots='default', steady=4)['pictures']
                    report.append('H %d room %s: %.1f s, %s' % (i, room, time.time() - t0, pics))
                except Exception as e:
                    report.append('H %d room %s: FAILED %s' % (i, room, e))
            h.leave()
    finally:
        session.close()
    log = os.path.join(folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            lines = f.read().splitlines()
        bad = [l for l in lines if BAD.search(l)]
        report.append('%d scene loads, %d problem lines' % (len([l for l in lines if re.search(r'Scene \w+ \(\w+\) loaded at', l)]), len(bad)))
        report += ['  ' + l[:220] for l in bad[:20]]
    for line in report:
        print(line, flush=True)
    print(folder)


if __name__ == '__main__':
    main()
