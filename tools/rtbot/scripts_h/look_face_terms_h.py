"""The look comparison's H scene, the face up close (2026-11-12: the face looks like a plastic
shell): the skin's debug views at the face, to see which term makes it plastic - 0 the picture, 10 the specular's
smoothness, 11 the lights' highlight alone, 13 the colour the skin shades with (unlit), 14 what the skin mirrors of the room
alone. The same scene as look_compare_h.py (bikini, lying on the tatami). H keys only through HBot (docs/bot_h).

    python tools/rtbot/scripts_h/look_face_terms_h.py [--install] [--views "cf_J_Nose_tip@0.55@0@70"] [--debug 0|10|11|13|14]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='look_face_terms', caps=['config']) as h:
            h.hscene('lf', heroine=CARDS[int(arg('--card', '1'))], outfit=1, pose=arg('--pose', 'aibu/1/kha_f_01'), settle=10)
            got = h.shots('lf', shots='bodyonly', bodyviews=arg('--views', 'cf_J_Nose_tip@0.55@0@70'), portraits='',
                          holdeye=True, steady=10, sweep='Skin|Debug view|' + arg('--debug', '0|10|11|13|14'))
            pictures += [p for p in got['pictures'] if p.endswith('.png')]
            h.set('Skin', 'Debug view', '0')
            h.leave()
    finally:
        session.close()
    print(session.folder)
    paths = [os.path.join(session.folder, p) for p in sorted(pictures)]
    if paths:
        sheet(paths, os.path.join(session.folder, '_face_terms.jpg'), columns=3, width=900,
              labels=[os.path.basename(p)[3:-4] for p in paths])


if __name__ == '__main__':
    main()
