"""Does each studio scene bring its map? (2026-11-12: a scene with a map loaded right after another scene with a map came up
without its own - the magic circle once in its classroom, once on black; the pool once by the minshuku, once on black.)
Loads the scenes in order, one picture each, then lists the game log's map loads and unloads between the scene loads.

    python tools/rtbot/scripts/studio_map_check.py [--install] [--vanilla] [--fast] [--scenes "a.png|b.png"] [--settle 20]

--vanilla: the game without the bridge (its plugin folders held aside by run_jobs): Studio's own behaviour.
"""
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    scenes = [s for s in arg('--scenes', 'ill_ss_sample_00.png|Official/koikatu_cs0005842.png|ill_ss_sample_02.png|ill_ss_sample_00.png').split('|') if s]
    settle = float(arg('--settle', '20'))
    vanilla = '--vanilla' in sys.argv
    session = Session(idle=900, install='--install' in sys.argv, studio=True, vanilla=vanilla, fast='--fast' in sys.argv).start()
    pictures = []
    try:
        with Bot(session=session, name='studio_map_check') as bot:
            for i, scene in enumerate(scenes):
                bot.studio_scene(scene, settle=settle)
                pictures += bot.shots('m%d' % i, shots='default', portraits='')['pictures'][:1]
    finally:
        session.close()
    sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_maps.png'), columns=2, width=960)
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'studio scene (kept)' in line:
                    print('--', re.sub(r'^.*studio scene \(kept\): ', '', line.strip()))
                elif re.search(r'SceneManager\.scene(Loaded|Unloaded) - ', line):
                    print('   ', re.sub(r'^.*SceneManager\.', '', line.strip()))


if __name__ == '__main__':
    main()
