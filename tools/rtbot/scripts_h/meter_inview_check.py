"""The photoreal incident meter reading subjects in view only (2026-11-17): in the main game, with characters in view, the exposure
must not change - [Photoreal] Meter subjects in view only true / false in the same session at each camera: the FreeH full body
and face (Vulpisfoglia, the open-legged position) and the beach with 17 characters (the game's camera). The exposure is read off
each shot's log line. Heavy (17 characters).

    python tools/rtbot/scripts_h/meter_inview_check.py [--install]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import math
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

FEMALE = kks_paths.card()
CARDS = sorted(glob.glob(FEMALE + r'\2026-10新增\*.png'))
HEROINE = FEMALE + r'\2026-10新增\Vulpisfoglia.png'
SWEEP = 'Photoreal|Meter subjects in view only|true|false'


def views(h, dist=1.45, rise=40, face=0.5):
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_neck', 'cf_j_head'])['bones']
    k, n, hd = b['cf_j_kokan'], b['cf_j_neck'], b['cf_j_head']
    d = [k[0] - n[0], k[2] - n[2]]
    ln = math.hypot(d[0], d[1]) or 1.0
    m = [(k[i] + n[i]) / 2 for i in range(3)]
    up = math.radians(rise)
    c = (m[0] + d[0] / ln * math.cos(up) * dist, m[1] + math.sin(up) * dist, m[2] + d[1] / ln * math.cos(up) * dist)
    f = (hd[0] + d[0] / ln * face * 0.35, hd[1] + face, hd[2] + d[1] / ln * face * 0.35)
    return 'body:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f|face:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (c + tuple(m) + f + tuple(hd))


def main():
    session = Session(idle=900, install='--install' in sys.argv).start()
    try:
        with HBot(session=session, caps=['config'], name='meter_inview_check', dirty='clean') as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            h.hscene('mi_freeh', heroine=HEROINE, outfit=0, timezone=1, pose='sonyu/1', settle=15, ready=1)
            h.nude(True)
            h.wait(3)
            print(h.shots('mi_freeh', shots='bodyonly', bodyviews='', views=views(h), pershot=5, steady=12, sweep=SWEEP)['pictures'], flush=True)
            h.leave()
            many = [(CARDS[i % len(CARDS)], 1) for i in range(17)]
            h.scene('mi_beach17', map=4, mapmatch='Beach', door='', cycle='Daytime', member=many, settle=15, staybefore=4)
            print(h.shots('mi_beach17', shots='default', portraits='', pershot=5, steady=12, sweep=SWEEP)['pictures'], flush=True)
            h.leave()
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    print(session.folder)
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                m = re.search(r'shot (\S+) -> \S+ .*?mean ([0-9.]+).*?exposure x([0-9.]+)', line)
                if m and '_sw' in m.group(1):
                    print('%-40s mean %6s exposure x%s' % m.groups())


if __name__ == '__main__':
    main()
