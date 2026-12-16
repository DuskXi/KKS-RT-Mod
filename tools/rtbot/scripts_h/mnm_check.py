"""Microfacet-based normal mapping in RoomStandard (2026-11-17, [Debug] Room normal maps without microfacet shading): the main
game's FreeH room (MinsyukuMyroom), HotelOutside and the beach by day, the game's camera, in the photoreal and the anime style,
the switch false / true in the same session (a global: nothing is taken over again); on the beach in the photoreal style every
frame's time with it false / true / false (15 s each, native). One card; timings, so the session is not a light one.

    python tools/rtbot/scripts_h/mnm_check.py [--install] [--checkout <dir>] [--seconds 15]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
SECTION, KEY = 'Debug', 'Room normal maps without microfacet shading'
SWEEP = SECTION + '|' + KEY + '|false|true'


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    seconds = int(arg('--seconds', '15'))
    session = Session(idle=900, install='--install' in sys.argv, native=True, checkout=arg('--checkout', None)).start()
    try:
        with HBot(session=session, caps=['config'], name='mnm_check', dirty='clean') as h:
            for style in ('Photoreal', 'Anime'):
                h.set('Style', 'Rendering style', style)
                h.set(SECTION, KEY, False)
                h.hscene('mn_room_' + style, heroine=CARD, outfit=1, timezone=1, settle=15, ready=1)
                print(h.shots('mn_room_' + style, shots='default', portraits='', pershot=8, steady=8, sweep=SWEEP)['pictures'], flush=True)
                h.leave()
                for place in ('HotelOutside', 'Beach'):
                    tag = 'mn_%s_%s' % (place.lower(), style)
                    h.scene(tag, member=[(CARD, 1)], settle=12, staybefore=2, mapmatch=place, cycle='Daytime')
                    print(h.shots(tag, shots='default', portraits='', pershot=8, steady=8, sweep=SWEEP)['pictures'], flush=True)
                    if place == 'Beach' and style == 'Photoreal':
                        for k, before in enumerate((False, True, False)):
                            h.set(SECTION, KEY, before)
                            h.wait(4)
                            h.shots('%s_ft%d_%s' % (tag, k, 'before' if before else 'mnm'), shots='', portraits='', frametimes=seconds)
                        h.set(SECTION, KEY, False)
                    h.leave()
    finally:
        session.close()
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'frametimes [' in line:
                    print(re.sub(r'^.*?frametimes', 'frametimes', line.strip()))


if __name__ == '__main__':
    main()
