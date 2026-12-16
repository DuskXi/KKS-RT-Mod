"""M1 (docs/release/性能优化方案.md): where the many-character scene's main-thread time goes. Ten cards on the beach (twelve
characters with the player and the bot's extras), frame times, then scriptprofile=<s> in the bot (RtBot.cs: every live script
type's Update / LateUpdate / FixedUpdate timed, by type and by assembly). With the bridge the perf probe's CSV row also has
send_parts (sending the characters by part). --vanilla: the game alone (the bridge and Graphics Port set aside).

    python tools/rtbot/scripts/perf_profile.py [--install] [--vanilla] [--seconds 15] [--count 10] [--compare | --gamebones]
        [--place beach|minshuku]   (minshuku: perf_m1.py's seventeen-character scene, --count 15)

--compare: [Performance] Dynamic bones: compare with the game on (the game's code runs, the parallel result is checked against
it, the bridge logs the differences); --gamebones: Dynamic bones in parallel off (the game's code, for the before / after).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
ALL_CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))
PLACES = {
    'beach': (dict(map=4, mapmatch='Beach', door='', cycle='Daytime'), 1),
    'minshuku': (dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'), 4),
}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    seconds = int(arg('--seconds', '15'))
    count = int(arg('--count', '10'))
    vanilla = '--vanilla' in sys.argv
    # 2026-11-12 (docs/bot/超分默认.md): performance baselines are native, explicitly (the bot's default is DLSS quality);
    # --dlss measures with DLSS quality instead (the frame-time lines and perf CSV say which)
    session = Session(idle=900, install='--install' in sys.argv, vanilla=vanilla, fast='--fast' in sys.argv,
                      native=vanilla or '--dlss' not in sys.argv).start()
    try:
        caps = [] if vanilla else ['config']
        with Bot(session=session, name='perf_profile' + ('_vanilla' if vanilla else ''), caps=caps) as bot:
            if '--compare' in sys.argv:
                bot.set('Performance', 'Dynamic bones: compare with the game', 'true')
            if '--gamebones' in sys.argv:
                bot.set('Performance', 'Dynamic bones in parallel', 'false')
            place, outfit = PLACES[arg('--place', 'beach')]
            cards = CARDS if count <= len(CARDS) else ALL_CARDS
            many = [(cards[i % len(cards)], outfit) for i in range(count)]
            name = 'pp_' + arg('--place', 'beach')
            bot.scene(name, member=many, settle=12, staybefore=4, **place)
            # the group's front view placed first (frametimes= measures where the camera stands when a call starts)
            bot.shots(name + '_place', shots='group', groupviews='front', portraits='', steady=8)
            bot.shots(name, shots='', portraits='', frametimes=10, scriptprofile=seconds)
            if '--compare' in sys.argv:
                bot.set('Performance', 'Dynamic bones: compare with the game', 'false')
            if '--gamebones' in sys.argv:
                bot.set('Performance', 'Dynamic bones in parallel', 'true')
            bot.leave()
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    print(session.folder)
    if not os.path.exists(log):
        return
    with open(log, encoding='utf-8', errors='replace') as f:
        text = f.read()
    for m in re.finditer(r'(frametimes \[|Dynamic bones (in parallel|compare)).*', text):
        print(m.group(0))
    m = re.search(r'scriptprofile \[.*?(?=\n\[)', text, re.S)
    if m:
        print(m.group(0))


if __name__ == '__main__':
    main()
