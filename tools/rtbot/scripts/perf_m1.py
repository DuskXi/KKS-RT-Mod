"""M1's acceptance scenes (docs/release/性能优化方案.md §3): one character in a room at night, the pool, many characters
outside (the beach with 10 cards, the minshuku with 15), each from the group's front view placed first and then measured
(frametimes= runs where the camera stands when the call starts). Free H is scripts_h/perf_h.py (H keys only through HBot).
The perf probe's CSV has the steps' GPU times for the same seconds. 2026-11-12: the machine's load during each measurement
(CPU, GPU, the other processes taking the most CPU: kksbot/load.py) is printed with the frame times - a drift hours apart is
not a regression without it.

    python tools/rtbot/scripts/perf_m1.py [--install] [--vanilla] [--seconds 15] [--only room,pool,beach10,minshuku15]
        [--abset "Look|Depth of field|false;Look|Grade|false"]   (each scene measured again with these set: an A/B in one session)
        [--gate 120]   (2026-11-13: the power gate's watts before the game starts; 0: none. The result is printed first)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.load import LoadMonitor  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
ALL_CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))

SCENES = [
    ('room', dict(map=18, mapmatch='', door='', cycle='Night'), 1, 1),
    ('pool', dict(map=0, mapmatch='HotelOutside', spawn='-53.95,0,-74.61', place='water', door='', cycle='Daytime'), 1, 4),
    ('beach10', dict(map=4, mapmatch='Beach', door='', cycle='Daytime'), 10, 1),
    ('minshuku15', dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'), 15, 4),
]


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    seconds = int(arg('--seconds', '15'))
    only = arg('--only', '').split(',') if '--only' in sys.argv else None
    vanilla = '--vanilla' in sys.argv
    # 2026-11-12 (docs/bot/超分默认.md): performance baselines are native, explicitly (the bot's default is DLSS quality);
    # --dlss measures with DLSS quality instead (the frame-time lines and perf CSV say which)
    # 2026-11-13: the power gate (kksbot/load.py): the card under 120 W before the game starts, or the run is marked
    session = Session(idle=900, install='--install' in sys.argv, vanilla=vanilla, fast='--fast' in sys.argv,
                      native=vanilla or '--dlss' not in sys.argv, power_gate=int(arg('--gate', '120'))).start()
    loads = []
    abset = [x for x in arg('--abset', '').split(';') if x.strip()]
    try:
        with Bot(session=session, name='perf_m1' + ('_vanilla' if vanilla else ''), caps=['config'] if abset else []) as bot:
            for name, place, count, outfit in SCENES:
                if only and name not in only:
                    continue
                cards = CARDS if count <= len(CARDS) else ALL_CARDS
                members = [(cards[(1 + i) % len(cards)], outfit) for i in range(count)]
                bot.scene('m1_' + name, member=members, settle=12, staybefore=4, **place)
                bot.shots('m1_' + name + '_place', shots='group', groupviews='front', portraits='', steady=8)
                with LoadMonitor('m1_' + name) as load:
                    bot.shots('m1_' + name, shots='group', groupviews='front', portraits='', steady=5, frametimes=seconds)
                loads.append(load.summary())
                if abset:
                    for item in abset:
                        section, key, value = item.split('|')
                        bot.set(section, key, value)
                    with LoadMonitor('m1_' + name + '_b') as load:
                        bot.shots('m1_' + name + '_b', shots='group', groupviews='front', portraits='', steady=5, frametimes=seconds)
                    loads.append(load.summary())
                    bot.restore()
            bot.leave()
    finally:
        session.close()
    print(session.folder)
    print(session.power_gate_line())
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                m = re.search(r'frametimes \[.*', line)
                if m:
                    print(m.group(0)[:260])
    for line in loads:
        print(line)


if __name__ == '__main__':
    main()
