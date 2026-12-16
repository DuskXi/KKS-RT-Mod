"""The converged recording against the plain one (2026-11-12, the look line; docs/release/无噪点渲染模式.md; a render
mode must have no noise). One studio scene recorded by VideoExport (as a user records it): a few frames with [Look] Converged
recording off, then on. The frames moved into the session folder (live_*/, converged_*/); the frame-to-frame change of the
still parts of the picture (the boiling noise) printed for both.

    python tools/rtbot/scripts/look_record.py [--install] [--scene Official/koikatu_cs0005956.png] [--frames 6] [--fps 30]
        [--per 64]  (frames summed per picture)
        [--upscale Dlss]  (under super resolution: the converged recording steps it aside, the plain one records upscaled)
"""
import os
import shutil
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def take(bot, session, tag, frames, fps):
    result = bot.record(frames=frames, fps=fps, timeout=1800)
    print(tag, {k: v for k, v in result.items() if k != 'folder'})
    folder = result.get('folder')
    target = os.path.join(session.folder, tag)
    if folder and os.path.isdir(folder):
        shutil.move(folder, target)  # VideoExport's frames folder in the test copy: moved, not copied
    return target


def flicker(folder):
    """Mean frame-to-frame change where the picture holds still (the change below 0.08: no edge of anything moving)."""
    import numpy as np
    from PIL import Image
    names = sorted(n for n in os.listdir(folder) if n.lower().endswith(('.png', '.bmp', '.jpg')))
    frames = [np.asarray(Image.open(os.path.join(folder, n)).convert('L')).astype(float) / 255 for n in names]
    out = []
    for a, b in zip(frames, frames[1:]):
        d = np.abs(a - b)
        out.append(d[d < 0.08].mean())
    return names, out


def main():
    scene = arg('--scene', 'Official/koikatu_cs0005956.png')
    frames, fps = int(arg('--frames', '6')), int(arg('--fps', '30'))
    session = Session(idle=1800, install='--install' in sys.argv, studio=True, fast=True).start()
    folders = []
    try:
        with Bot(session=session, name='look_record', caps=['config']) as bot:
            bot.studio_scene(scene, settle=20)
            if '--upscale' in sys.argv:
                bot.set('Performance', 'Super resolution', arg('--upscale', 'Dlss'))
                bot.wait(seconds=5)
            bot.set('Look', 'Converged recording', 'false')
            folders.append(take(bot, session, 'live', frames, fps))
            bot.set('Look', 'Converged recording', 'true')
            bot.set('Look', 'Converged recording: frames per picture', arg('--per', '64'))
            folders.append(take(bot, session, 'converged', frames, fps))
            bot.restore()
    finally:
        session.close()
    for folder in folders:
        if os.path.isdir(folder):
            names, change = flicker(folder)
            print(os.path.basename(folder), len(names), 'frames; frame-to-frame change of the still parts:',
                  ' '.join('%.4f' % c for c in change))
    print(session.folder)


if __name__ == '__main__':
    main()
