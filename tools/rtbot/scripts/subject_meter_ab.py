"""Subject priority metering (2026-11-11, "Eye adaptation|Meter the characters first"), off and on, on studio scenes where a
character in the sun sits before a shaded background (the station) and a few others: the same view, the eye let settle each time.

    python tools/rtbot/scripts/subject_meter_ab.py [--install] [--scenes "Official/koikatu_cs0006226.png|..."]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0006226.png|Official/koikatu_cs0003895.png|ill_ss_sample_00.png').split('|') if s]
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='subject_meter_ab', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                bot.studio_scene(scene, settle=20)
                for state in ('false', 'true'):
                    bot.set('Eye adaptation', 'Meter the characters first', state)
                    tag = 's%d_%s' % (i, 'on' if state == 'true' else 'off')
                    pictures += bot.shots(tag, shots='default', portraits='', holdeye=1, steady=12)['pictures'][:1]
            bot.set('Eye adaptation', 'Meter the characters first', 'false')
    finally:
        session.close()
    paths = [os.path.join(session.folder, p) for p in pictures]
    for p in paths:
        print(os.path.basename(p), 'exposure', record(p).get('exposure'))
    sheet(paths, os.path.join(session.folder, '_subject_ab.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
