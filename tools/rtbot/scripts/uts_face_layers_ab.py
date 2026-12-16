"""KKUTS layers over the face lit as the face (2026-11-13, [Unified shading] UTS layers over the face lit as the face): the
cards with such layers (Vulpisfoglia: a Material Editor copy of her face on KKUTSalpha; 黍 and 庄方宜: KKUTS faces with
decal layers) in one kept main-game scene by day, the face close and the upper body, the switch off and on at the very same
camera with the eye held. Both styles (anime, photoreal). Prints the takeover's log lines for the layers.

    python tools/rtbot/scripts/uts_face_layers_ab.py --install
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

FEMALE = kks_paths.card(r'2026-10新增') + chr(92)
CARDS = [('vulpis', FEMALE + 'Vulpisfoglia.png', 1),
         ('shu', FEMALE + '\u9ecd\\\u9ecd_G\u6574\u5408\u5305.png', 4),
         ('zhuang', FEMALE + '\u5e84\u65b9\u5b9c\\\u5e84\u65b9\u5b9c01.png', 4)]
VIEWS = 'cf_J_Nose_tip@0.45@-20@0|cf_j_spine03@1.0@-30@5'
SWEEP = 'Unified shading|UTS layers over the face lit as the face|false|true'


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--styles', nargs='+', default=['Anime', 'Photoreal'])
    a = p.parse_args()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_uts_face_layers')
    session = Session(folder=folder, idle=600, install=a.install).start()
    try:
        with Bot(session=session, caps=['config'], name='uts_face_layers') as bot:
            for tag, card, outfit in CARDS:
                try:
                    bot.scene('uf_' + tag, map=18, mapmatch='', door='0', cycle='Daytime', member=[(card, outfit)], settle=8)
                    for style in a.styles:
                        bot.set('Style', 'Rendering style', style)
                        pics = bot.shots('uf_%s_%s' % (tag, style.lower()), shots='bodyonly', bodyviews=VIEWS, sweep=SWEEP,
                                         holdeye=True, pershot=1)['pictures']
                        print(tag, style, pics, flush=True)
                    bot.set('Unified shading', 'UTS layers over the face lit as the face', 'false')
                    bot.set('Style', 'Rendering style', 'Anime')
                except Exception as e:
                    print('card', tag, 'failed:', e, flush=True)
            bot.leave()
    finally:
        session.close()
    log = os.path.join(folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if re.search(r'KKUTS layer over the face|KKUTS layers over the face|not taken to FaceOverlayPlus|MECopy', line):
                    print(line.rstrip()[:240])
    print(folder)


if __name__ == '__main__':
    main()
