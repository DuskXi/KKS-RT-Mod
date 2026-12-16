"""M1 (docs/release/性能优化方案.md): the indirect light's new rays every other frame ([Performance] Indirect light: new rays
every other frame) on moving characters - Free H with its motion held, a close view of the bodies, off and on: the picture and
the indirect light alone (debug view 1, where a tile pattern would show), and a burst of frames each way (flicker).
H keys only through HBot (docs/bot_h).

    python tools/rtbot/scripts_h/gi_interleave_check.py [--pose sonyu/0] [--motion WLoop@0.6] [--view cf_j_spine01@1.0@0@40]
    python tools/rtbot/scripts_h/gi_interleave_check.py --key "Super resolution" --values Off,Fsr --debugviews ""
        (any [Performance] setting at each value; the first value again at the end)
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
KEY = 'Indirect light: new rays every other frame'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='gi_interleave', caps=['config']) as h:
            h.hscene('gi', heroine=CARDS[1], pose=arg('--pose', 'sonyu/0'), malesilhouette=0.69, settle=10)
            h.motion(arg('--motion', 'WLoop@0.6'))
            view = arg('--view', 'cf_j_spine01@1.0@0@40')
            parts = view.split('@')
            label = 'body_' + parts[0] + '_' + parts[2]  # the bodyview's picture label: a burst of it
            key = arg('--key', KEY)
            values = arg('--values', 'false,true').split(',')
            debugviews = arg('--debugviews', '1')
            for value in values:
                h.set('Performance', key, value)
                extra = dict(debugshot='*', debugviews=debugviews) if debugviews else {}
                got = h.shots('gi_' + value, shots='bodyonly', bodyviews=view, portraits='', holdeye=True, steady=8,
                              burst=label, bursttimes='0.1-0.6/0.1', burstsize='1920x1080', **extra)
                pictures += [p for p in got['pictures'] if p.endswith('.png')]
            h.set('Performance', key, values[0])
            h.leave()
    finally:
        session.close()
    print(session.folder)
    paths = [os.path.join(session.folder, p) for p in sorted(pictures)]
    if paths:
        sheet(paths, os.path.join(session.folder, '_gi.jpg'), columns=4, width=720, labels=[os.path.basename(p)[3:-4] for p in paths])


if __name__ == '__main__':
    main()
