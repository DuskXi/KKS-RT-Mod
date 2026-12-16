"""The studio taken over (2026-11-11): scene files loaded one after another, each pictured from the camera the scene left, with
the bridge's debug views of what the rays see (1 indirect light, 2 occlusion, 3 the key light's visibility) - where a scene's
objects are missing from the rays these come out empty there. --save: after the first scene the studio saves it (the save guard:
the game's shaders back while saving; the file goes to UserData/Studio/scene/_kksrt_test). The log's "Picture makers" lines
tell which cameras draw which layers in each scene.

    python tools/rtbot/scripts/studio_takeover.py [--install] [--scenes "a.png|b.png"] [--official 3] [--save] [--views 1,2,3]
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


def _safe(text):
    enc = sys.stdout.encoding or 'utf-8'
    return text.encode(enc, errors='replace').decode(enc, errors='replace')


def main():
    scenes = [s for s in arg('--scenes', 'ill_ss_sample_00.png|ill_ss_sample_02.png|Official/koikatu_cs0006226.png').split('|') if s]
    # a few more of the official scenes, spread over the folder (the same ones each time)
    official = sorted(os.path.relpath(p, ROOT) for p in glob.glob(os.path.join(ROOT, 'Official', '*.png')))
    extra = int(arg('--official', '3'))
    for k in range(extra):
        if official:
            scenes.append(official[(k + 1) * len(official) // (extra + 1)])
    views = arg('--views', '1,2,3')
    session = Session(idle=900, install='--install' in sys.argv, studio=True, fast='--fast' in sys.argv).start()
    pictures, report = [], []
    try:
        with Bot(session=session, name='studio_takeover', caps=['config']) as bot:
            for i, scene in enumerate(scenes):
                tag = 't%d' % i
                try:
                    got = bot.studio_scene(scene, settle=20)
                except Exception as e:
                    report.append('%s %s: NOT LOADED (%s)' % (tag, scene, e))
                    continue
                report.append('%s %s: %s characters' % (tag, scene, got.get('characters')))
                pictures += bot.shots(tag, shots='default', portraits='', holdeye=1, steady=12, frametimes=6, debugshot='*', debugviews=views)['pictures']
                if i == 0 and '--save' in sys.argv:
                    report.append('saved: %s' % bot.studio_save().get('file'))
    finally:
        session.close()
    main_pictures = [p for p in pictures if re.match(r't\d+_default\.png$', p)]
    if main_pictures:
        sheet([os.path.join(session.folder, p) for p in main_pictures], os.path.join(session.folder, '_takeover.png'), columns=3, width=960)
    print(session.folder)
    for line in report:
        print(line)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            text = f.read()
        for pattern in (r'frametimes \[.*', r'Picture makers: .*', r'Unified shading: .*', r'Save guard: .*', r'Room geometry: .*'):
            for m in re.finditer(pattern, text):
                print(_safe(m.group(0)[:600]))
        bad = [l for l in text.splitlines() if re.search(r'DEVICE_HUNG|DEVICE_REMOVED|bridge stopped|ERROR in |Exception', l)
               and not re.search(r'AutoTranslator|XUnity|fontSize', l)]
        print('problems in the log: %d' % len(bad))
        for l in bad[:12]:
            print(_safe('  ' + l[:220]))


if __name__ == '__main__':
    main()
