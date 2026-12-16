"""Whole-picture metering against characters-first metering (2026-11-12: the studio scenes where a bright backdrop left the
girl a black silhouette, a black backdrop burnt her white, a bright painted backdrop came out dull). Each scene pictured with
[Eye adaptation] Meter the characters first off and on, the eye let free (no hold) and settled; a sheet per scene pair.

    python tools/rtbot/scripts/studio_meter_ab.py [--install] [--scenes "a.png|b.png"]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0007330.png|Official/koikatu_cs0002292.png|Official/koikatu_cs0002750.png|'
                                       'Official/koikatu_cs0000866.png|Official/koikatu_cs0005193.png').split('|') if s]
    session = Session(idle=600, install='--install' in sys.argv, studio=True, fast=True).start()
    pictures = []
    key = ('Eye adaptation', 'Meter the characters first')
    try:
        with Bot(session=session, name='studio_meter_ab', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                try:
                    bot.studio_scene(scene, settle=20)
                except Exception as e:
                    print('%s: not loaded (%s)' % (scene, e))
                    continue
                for mode in ('false', 'true'):
                    bot.set(key[0], key[1], mode)
                    tag = 's%d_%s' % (i, 'subject' if mode == 'true' else 'whole')
                    pictures += bot.shots(tag, shots='default', portraits='', holdeye=0, steady=10)['pictures']
            bot.set(key[0], key[1], 'false')
    finally:
        session.close()
    main_pictures = [os.path.join(session.folder, p) for p in pictures if p.endswith('_default.png')]
    if main_pictures:
        sheet(main_pictures, os.path.join(session.folder, '_meter_ab.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
