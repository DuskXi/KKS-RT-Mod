"""What is not taken over (2026-11-11, Diagnostics/TakeoverHighlight): each studio scene pictured as it is and with
"[Debug] Highlight what is not taken over" on (magenta surfaces, orange overlays left on their own shaders). The log's
"Highlight, not taken over:" lines list the shaders and counts.

    python tools/rtbot/scripts/highlight_check.py [--install] [--scenes "a.png|b.png"] [--official 4]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

ROOT = kks_paths.game(r'UserData\Studio\scene')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', 'Official/koikatu_cs0006226.png|ill_ss_sample_00.png|ill_ss_sample_02.png').split('|') if s]
    official = sorted(os.path.relpath(p, ROOT) for p in glob.glob(os.path.join(ROOT, 'Official', '*.png')))
    extra = int(arg('--official', '3'))
    for k in range(extra):
        if official:
            scenes.append(official[(k + 1) * len(official) // (extra + 1)])
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='highlight_check', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                bot.studio_scene(scene, settle=20)
                bot.set('Debug', 'Highlight what is not taken over', 'false')
                pictures += bot.shots('h%d_plain' % i, shots='default', portraits='', holdeye=1, steady=12)['pictures'][:1]
                bot.set('Debug', 'Highlight what is not taken over', 'true')
                pictures += bot.shots('h%d_marked' % i, shots='default', portraits='', holdeye=1, steady=4)['pictures'][:1]
            bot.set('Debug', 'Highlight what is not taken over', 'false')
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_highlight.png'), columns=2, width=960)
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'Highlight, not taken over:' in line:
                    print(re.sub(r'^.*Highlight, not taken over: ', '', line.strip())[:400])


if __name__ == '__main__':
    main()
