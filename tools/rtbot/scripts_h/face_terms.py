"""A live test (2026-11-11): in Free H the face looks flat and grey next to the hands and thighs, as if the ray-traced shading
were taken off the head. The skin's debug views at a face view of that test's scene (missionary, her own clothes half
off, the camera where its dump had it), to see which term the face lacks against the hands: 3 the skin's regions
(Koikatsu's masks: yellow the face's T-zone), 10 the specular's smoothness, 11 the lights' highlight alone, 13 the colour
the skin shades with (unlit), 14 what the skin mirrors of the room alone. H keys only through HBot (docs/bot_h).

    python tools/rtbot/scripts_h/face_terms.py [--views "cf_J_Nose_tip@0.6@0@38"] [--debug 3|10|11|13|14]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

HEROINE = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='face_terms', caps=['config']) as h:
            h.hscene('ft', heroine=arg('--heroine', HEROINE), timezone=3, pose=arg('--pose', 'sonyu/1'), outfit=0,
                     malesilhouette=0.69, settle=10)
            h.clothes(top=1, bra=1, bottom=1, shorts=1)
            h.wait(2)
            got = h.shots('ft', shots='bodyonly', bodyviews=arg('--views', 'cf_J_Nose_tip@0.6@0@38'), portraits='',
                          holdeye=True, steady=10, sweep='Skin|Debug view|' + arg('--debug', '0|3|10|11|13|14'))
            pictures += [p for p in got['pictures'] if p.endswith('.png')]
            h.set('Skin', 'Debug view', '0')
            h.leave()
    finally:
        session.close()
    print(session.folder)
    paths = [os.path.join(session.folder, p) for p in sorted(pictures)]
    if paths:
        sheet(paths, os.path.join(session.folder, '_terms.jpg'), columns=3, width=900,
              labels=[os.path.basename(p)[3:-4] for p in paths])


if __name__ == '__main__':
    main()
