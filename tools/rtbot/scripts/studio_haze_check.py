"""What lights a studio scene's air white (2026-11-12, the rooftop scene koikatu_cs0004328: the whole picture a white veil).
One studio scene, pictured as it is, with the ray-traced air off, with the glare off, and with both off.

    python tools/rtbot/scripts/studio_haze_check.py [--install] [--scene Official/koikatu_cs0004328.png]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scene = arg('--scene', 'Official/koikatu_cs0004328.png')
    session = Session(idle=600, install='--install' in sys.argv, studio=True, fast=True).start()
    pictures = []
    try:
        with Bot(session=session, name='studio_haze_check', caps=['config']) as bot:
            bot.studio_scene(scene, settle=20)
            air, glare, left = ('Air', 'Light in the air (ray traced)'), ('Glare', 'Glare round bright light'), \
                ('Debug', 'Leftovers at Unity own scale')
            defaults = {air: 'true', glare: 'true', left: 'false'}
            variants = [('as_is', {}),
                        ('no_glare', {glare: 'false'}),
                        ('leftovers_unscaled', {left: 'true'}),
                        ('no_air', {air: 'false'})]
            for tag, settings in variants:
                for key in (air, glare, left):
                    bot.set(key[0], key[1], settings.get(key, defaults[key]))
                # the eye let free a moment (a held eye would keep the last variant's exposure)
                pictures += bot.shots(tag, shots='default', portraits='', holdeye=0, steady=8)['pictures']
            for key in (air, glare, left):
                bot.set(key[0], key[1], defaults[key])
    finally:
        session.close()
    main_pictures = [os.path.join(session.folder, p) for p in pictures if p.endswith('_default.png')]
    if main_pictures:
        sheet(main_pictures, os.path.join(session.folder, '_haze.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
