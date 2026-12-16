"""Which parts make a studio scene's surfaces (2026-11-17, the realistic / photoreal line: cs0006226's backdrop black in the
photoreal style's albedo view, its ground blotched): the scene in the photoreal style from its own camera, the picture with the
bridge's debug views 13 (the hits' normals) and 14 (the diffuse colour), then [Debug] Pick parts at screen point at the given
points (the parts under each logged nearest first, with their materials, shaders and queues). Look only. Heavy (33 people).

    python tools/rtbot/scripts/studio_pick.py [--install] [--checkout <dir>] [--scene S] [--points "x,y;x,y"]
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scene = arg('--scene', 'Official/koikatu_cs0006226.png')
    points = arg('--points', '')
    session = Session(idle=900, install='--install' in sys.argv, studio=True, checkout=arg('--checkout', None)).start()
    try:
        with Bot(session=session, caps=['config'], name='studio_pick', dirty='clean') as bot:
            bot.set('Style', 'Rendering style', 'Photoreal')
            bot.studio_scene(scene, settle=30)
            name = 'pk_' + os.path.splitext(os.path.basename(scene))[0]
            # --debugviews (default 13,14), --face: the first person's face too (the camera is left there for the points)
            face = {'faceviews': 'front', 'facedist': 0.6} if '--face' in sys.argv else {}
            print(bot.shots(name, shots='default', portraits='', steady=12, debugshot='*', debugviews=arg('--debugviews', '13,14'),
                            **face)['pictures'], flush=True)
            if points:
                bot.set('Debug', 'Pick parts at screen point', points)
                bot.wait(3)
            # --hide "a;b": each name part hidden in turn ([Debug] Hide parts), a picture each, then shown again (' ' = none)
            for k, part in enumerate([x for x in arg('--hide', '').split(';') if x.strip()]):
                bot.set('Debug', 'Hide parts (name part)', part)
                bot.wait(4)
                print(part, bot.shots('%s_hide%d' % (name, k), shots='default', portraits='', steady=8)['pictures'], flush=True)
                bot.set('Debug', 'Hide parts (name part)', ' ')
    finally:
        session.close()
    log = os.path.join(session.folder, 'game.log')
    print(session.folder)
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            text = f.read()
        i = text.find('Pick parts')
        print(text[i:i + 6000] if i >= 0 else 'no pick lines')


if __name__ == '__main__':
    main()
