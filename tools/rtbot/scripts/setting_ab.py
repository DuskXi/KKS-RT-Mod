"""One camera, one bridge setting at each of several values: the frame times and a picture at each (the perf probe's CSV has
the steps' GPU times for the same seconds). The camera is placed first (the group's front view) and stays: frametimes= runs
where the camera stands when a shots call starts.

    python tools/rtbot/scripts/setting_ab.py --section Performance --key "Foliage LOD" --values true,false
        [--install] [--place beach|room|minshuku] [--count 1] [--seconds 10] [--preset "Super resolution=Fsr"]
    --preset: other settings held for the whole run, "Key=Value" (the same section) or "Section|Key=Value", several split by ';'
        (the session starts from the copy's own config)
    --steps "label:Key=Value&Key=Value;label:..." instead of --key / --values: several settings per measurement (the same forms)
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
PLACES = {
    'beach': dict(map=4, mapmatch='Beach', door='', cycle='Daytime'),
    'room': dict(map=18, mapmatch='', door='', cycle='Night'),
    'minshuku': dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'),
}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    section, key = arg('--section', 'Performance'), arg('--key', '')
    values = arg('--values', '').split(',')
    place = arg('--place', 'beach')
    count = int(arg('--count', '1'))
    seconds = int(arg('--seconds', '10'))
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    tag = re.sub(r'[^A-Za-z0-9]+', '', key)[:12]
    try:
        with Bot(session=session, name='setting_ab', caps=['config']) as bot:
            members = [(CARDS[(1 + i) % len(CARDS)], 1) for i in range(count)]
            for preset in arg('--preset', '').split(';'):
                if preset:
                    name, _, held = preset.partition('=')
                    where, _, name = name.rpartition('|')
                    bot.set(where or section, name, held)
            bot.scene('ab', member=members, settle=10, staybefore=4, **PLACES[place])
            bot.shots('ab_place', shots='group', groupviews='front', portraits='', steady=8)
            steps = [(tag + '_' + v, [(section, key, v)]) for v in values] if '--steps' not in sys.argv else []
            for spec in arg('--steps', '').split(';'):
                if not spec:
                    continue
                label, _, sets = spec.partition(':')
                pairs = []
                for one in sets.split('&'):
                    name, _, held = one.partition('=')
                    where, _, name = name.rpartition('|')
                    pairs.append((where or section, name, held))
                steps.append((re.sub(r'[^A-Za-z0-9]+', '', label), pairs))
            for label, pairs in steps:
                for where, name, held in pairs:
                    bot.set(where, name, held)
                got = bot.shots('ab_' + label, shots='group', groupviews='front', portraits='', steady=12, frametimes=seconds)
                pictures += got['pictures']
            bot.leave()
    finally:
        session.close()
    if pictures:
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
