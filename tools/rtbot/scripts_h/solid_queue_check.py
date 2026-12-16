"""The main game unchanged by [Debug] Solid parts out of see-through queues (2026-11-17: the studio's solid parts sorted past the
opaque queues taken over into the opaque pass): the FreeH room (MinsyukuMyroom) and HotelOutside by day, the game's camera, in
the photoreal and the anime style, the switch true / false in the same session (every part taken over again at each switch).
Light (one card).

    python tools/rtbot/scripts_h/solid_queue_check.py [--install] [--checkout <dir>] [--sweep <Section|Key|v1|v2;...>]

2026-11-17: --sweep replaces the switch swept (e.g. with [Debug] Room micro relief as before beside it).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
SWEEP = 'Debug|Solid parts out of see-through queues|true|false'


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    sweep = arg('--sweep', SWEEP)
    session = Session(idle=900, install='--install' in sys.argv, load='light', checkout=arg('--checkout', None)).start()
    try:
        with HBot(session=session, caps=['config'], name='solid_queue_check', dirty='clean') as h:
            for style in ('Photoreal', 'Anime'):
                h.set('Style', 'Rendering style', style)
                h.hscene('sq_room_' + style, heroine=CARD, outfit=1, timezone=1, settle=15, ready=1)
                print(h.shots('sq_room_' + style, shots='default', portraits='', pershot=8, steady=8, sweep=sweep)['pictures'], flush=True)
                h.leave()
                h.scene('sq_hotel_' + style, member=[(CARD, 1)], settle=12, staybefore=2, mapmatch='HotelOutside', cycle='Daytime')
                print(h.shots('sq_hotel_' + style, shots='default', portraits='', pershot=8, steady=8, sweep=sweep)['pictures'], flush=True)
                h.leave()
    finally:
        session.close()
    print(session.folder)


if __name__ == '__main__':
    main()
