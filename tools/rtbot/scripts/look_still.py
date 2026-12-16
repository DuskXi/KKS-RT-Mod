"""The converged still against the real-time picture (2026-11-12, the look line; docs/release/无噪点渲染模式.md; a render
mode must have no noise). One studio scene: the real-time picture, then [Look] Converged still on, the frames summed, its picture;
the switch off at the end (time runs again). Crops of both at full size for the noise and the edges.

    python tools/rtbot/scripts/look_still.py [--install] [--scene Official/koikatu_cs0005956.png] [--frames 256] [--wait 25]
        [--split]  (first the pair with depth of field off: the sub-pixel jitter alone, then the lens too)
        [--nojitter]  (depth of field off, one moment held: without / with the sub-pixel shifts, then both with ReSTIR DI off)
        [--upscale Dlss]  (the live picture under super resolution; the still steps it aside, the frames at the screen's size)
"""
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scene = arg('--scene', 'Official/koikatu_cs0005956.png')
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast=True).start()
    pictures = []
    try:
        with Bot(session=session, name='look_still', caps=['config']) as bot:
            bot.studio_scene(scene, settle=20)
            bot.set('Look', 'Converged still: frames', arg('--frames', '256'))
            if '--upscale' in sys.argv:
                bot.set('Performance', 'Super resolution', arg('--upscale', 'Dlss'))
                bot.wait(seconds=5)

            def still(tag):
                bot.set('Look', 'Converged still', 'true')
                bot.wait(seconds=float(arg('--wait', '25')))
                shot = bot.shots(tag, shots='default', portraits='', holdeye=1, steady=2)['pictures']
                bot.set('Look', 'Converged still', 'false')
                bot.wait(seconds=2)
                return shot

            if '--nojitter' in sys.argv:
                # 2026-11-12: depth of field off, one moment held (a setting changed restarts the sum, time stays stopped):
                # without the sub-pixel shifts, with them, then both again with ReSTIR DI off - does the shifting itself move
                # the averaged light, and through the reused light samples?
                wait = float(arg('--wait', '25'))
                bot.set('Look', 'Depth of field', 'false')
                bot.set('Look', 'Converged still: sub-pixel shifts', 'false')
                bot.set('Look', 'Converged still', 'true')
                for tag, section, key, value in (('still_nojitter', None, None, None),
                                                 ('still_jitter', 'Look', 'Converged still: sub-pixel shifts', 'true'),
                                                 ('still_jitter_norestir', 'Indirect light', 'Reuse light samples (ReSTIR DI)', 'false'),
                                                 ('still_nojitter_norestir', 'Look', 'Converged still: sub-pixel shifts', 'false')):
                    if section:
                        bot.set(section, key, value)
                    bot.wait(seconds=wait)
                    pictures += bot.shots(tag, shots='default', portraits='', holdeye=1, steady=2)['pictures']
                bot.set('Look', 'Converged still', 'false')
                bot.wait(seconds=2)
            else:
                if '--split' in sys.argv:  # 2026-11-12: the jitter alone (depth of field off), then the jitter and the lens
                    bot.set('Look', 'Depth of field', 'false')
                    pictures += bot.shots('realtime_nodof', shots='default', portraits='', holdeye=0, steady=10)['pictures']
                    pictures += still('still_nodof')
                    bot.set('Look', 'Depth of field', 'true')
                    bot.wait(seconds=3)
                pictures += bot.shots('realtime', shots='default', portraits='', holdeye=0, steady=10)['pictures']
                pictures += still('still')
            bot.restore()
    finally:
        session.close()
    paths = [os.path.join(session.folder, p) for p in pictures if p.endswith('_default.png')]
    if paths:
        sheet(paths, os.path.join(session.folder, '_still.png'), columns=2, width=960)
    print(session.folder)


if __name__ == '__main__':
    main()
