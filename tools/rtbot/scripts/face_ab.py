"""Faces that come out black in the studio (2026-11-11): one scene, the same view, the face's own handling switched off one at a
time - [Unified shading] Face: flatten shading (normals bent towards the view) and Face: keep cast shadows off (the head probe's
light in place of the face's own shadows) - to tell which of them darkens the faces. The exposure is held at the first
picture's, so the pictures compare as they are.

    python tools/rtbot/scripts/face_ab.py [--install] [--scene Official/koikatu_cs0003895.png]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


VARIANTS = [
    ('default', {}),
    ('noflatten', {'Face: flatten shading': '0'}),
    ('noshadowmask', {'Face: keep cast shadows off': '0'}),
    ('neither', {'Face: flatten shading': '0', 'Face: keep cast shadows off': '0'}),
]
DEFAULTS = {'Face: flatten shading': '0.6', 'Face: keep cast shadows off': '0.75'}


def main():
    scenes = [s for s in arg('--scene', 'Official/koikatu_cs0003895.png|ill_ss_sample_00.png').split('|') if s]
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='face_ab', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                bot.studio_scene(scene, settle=30)
                held = None
                for name, keys in VARIANTS:
                    for k, v in DEFAULTS.items():
                        bot.set('Unified shading', k, keys.get(k, v))
                    shot = bot.shots('f%d_%s' % (i, name), shots='default', portraits='', holdeye=1, steady=12)['pictures'][:1]
                    pictures += shot
                    if held is None and shot:
                        held = record(os.path.join(session.folder, shot[0])).get('exposure')
                for k, v in DEFAULTS.items():
                    bot.set('Unified shading', k, v)
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_face_ab.png'), columns=4, width=720)
    for p in pictures:
        print(p, 'exposure', record(os.path.join(session.folder, p)).get('exposure'))
    print(session.folder)


if __name__ == '__main__':
    main()
