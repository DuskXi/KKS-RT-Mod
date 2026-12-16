"""The skin's CPU time in a crowded studio scene (2026-11-12: cs0006226, 33 characters, skin 90 - 140 ms on some
frames): the skin's sections (SkinScattering.cs SkinSections) and the frame times, on this checkout's test copy.
    python skin_studio_perf.py [--scene Official/koikatu_cs0006226.png] [--seconds 40] [--tag p1]
        [--toggle 'Skin|Skin inter-reflection in creases|true,false,true,false'] (an A/B in one session)"""
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.load import LoadMonitor  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scene = arg('--scene', 'Official/koikatu_cs0006226.png')
    seconds = int(arg('--seconds', '40'))
    tag = arg('--tag', 'p1')
    # 2026-11-12 (docs/bot/超分默认.md): performance baselines are native, explicitly (the bot's default is DLSS quality);
    # --dlss measures with DLSS quality instead (the frame-time lines and perf CSV say which)
    session = Session(idle=600, install=True, studio=True,
                      native='--dlss' not in sys.argv).start()
    try:
        with Bot(session=session, name='skin_studio_perf', caps=['config']) as bot:
            for spec in [x for x in arg('--set', '').split(';') if x]:  # 'Section|Key|value;...' before the scene
                section, key, value = spec.split('|')
                bot.set(section, key, value)
            got = bot.studio_scene(scene, settle=15)
            print('characters', got.get('characters'), flush=True)
            # 2026-11-13 (a measurement while other lines compiled ran 3 - 5 times slower in every step): the
            # machine's load beside it; a run with other processes over 3 cores does not count
            # 2026-11-13: --toggle 'Section|Key|v1,v2,...' measures the same scene at each value in turn (an A/B in one session,
            # interleaved so a drift in the machine's load falls on both sides), the first value set back at the end
            toggle = arg('--toggle', '')
            section, key, values = toggle.split('|') if toggle else ('', '', '')
            for i, value in enumerate(values.split(',') if toggle else ['']):
                if toggle:
                    bot.set(section, key, value)
                part = '%s_%d_%s' % (tag, i, value) if toggle else tag
                with LoadMonitor(part) as load:
                    print(bot.shots(part, shots='default', portraits='', steady=8, frametimes=seconds)['pictures'], flush=True)
                print(load.summary(), flush=True)
            if toggle:
                bot.set(section, key, values.split(',')[0])
    finally:
        session.close()
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if re.search(r'Skin: (CPU a frame|slow frame)|frametimes \[', line):
                    print(line.rstrip()[:900])


if __name__ == '__main__':
    main()
