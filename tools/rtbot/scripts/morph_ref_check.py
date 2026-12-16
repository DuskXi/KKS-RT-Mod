"""Do the rays see a face's blend shapes? (2026-11-13: the reference path tracer showed a closed slit where the
picture had a SAC uncensor's open labia - a control that is not intimate: a face with its mouth held wide open, the picture
against the reference path tracer with 0 bounces (the first hit and the lights only: the traced meshes as they are), sandwiched
between two pictures so a change of shape over time shows). The eye's adaptation, the air, clouds and the sun's motion off,
so every picture has the same light. If the mouth is closed in the reference, the rays miss blend shapes in general; if it is
open there, what the SAC meshes miss is their own.

    python tools/rtbot/scripts/morph_ref_check.py [--install] [--card 1] [--views "cf_J_Nose_tip@0.35@-20@5|cf_J_Nose_tip@0.45@-70@10"]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
HELD = [('Eye adaptation', 'Eye adaptation (as in games)', 'false'),
        ('Air', 'Light in the air (ray traced)', 'false'),
        ('Clouds', 'Coverage', '0'),
        ('Sun', 'Move the sun', 'false'),
        ('Look', 'Depth of field', 'false')]


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    card = CARDS[int(arg('--card', '1'))]
    views = arg('--views', 'cf_J_Nose_tip@0.35@-20@5|cf_J_Nose_tip@0.45@-70@10')
    session = Session(idle=900, install='--install' in sys.argv, load='light', any_copy=True).start()
    pictures = []
    try:
        with Bot(session=session, name='morph_ref_check', caps=['config']) as bot:
            for section, key, value in HELD:
                bot.set(section, key, value)
            bot.scene('mr', member=[(card, 1)], settle=10, staybefore=4, mouth=1, map=4, mapmatch='Beach', door='', cycle='Daytime')
            keys = dict(shots='bodyonly', bodyviews=views, portraits='', steady=8)
            # and the bridge debug views 7 (the primary rays' hits) and 13 (their normals): the traced face at full size
            pictures += bot.shots('mr_01_h', debugshot='*', debugviews='7,13', **keys)['pictures']
            bot.set('Debug', 'Reference path tracing', 'true')
            bot.set('Debug', 'Reference: bounces', '0')
            pictures += bot.shots('mr_02_ref0', pershot=20, **dict(keys, steady=4))['pictures']
            bot.set('Debug', 'Reference path tracing', 'false')
            bot.set('Debug', 'Reference: bounces', '5')
            pictures += bot.shots('mr_03_h', **keys)['pictures']
            bot.leave()
    finally:
        session.close()
    if pictures:
        sheet([os.path.join(session.folder, p) for p in pictures if 'default' not in p], os.path.join(session.folder, '_morph_ref.png'),
              columns=2, width=900)
    print(session.folder)
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
