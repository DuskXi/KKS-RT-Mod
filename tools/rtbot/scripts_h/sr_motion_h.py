"""Super resolution in motion (docs/release/超分接入设计.md): Free H with its motion held (the bodies moving, the game's H camera
still), a picture and the frame times for each upscaler and motion vector source - native, FSR / DLSS with the rays' motion,
FSR with Unity's motion vector pass, FSR told there is no motion (what smearing looks like). H keys only through HBot
(docs/bot_h).

    python tools/rtbot/scripts_h/sr_motion_h.py [--install] [--pose sonyu/0] [--motion WLoop@0.5] [--seconds 6] [--levels Dlss]
        (--levels <upscaler>: native, then that upscaler at each quality level instead of the motion vector variants)
        [--views "cf_j_spine01@1.0@-30@10|cf_s_bust02_L@fit0.5@-30@15"]
    (the bot's views on the bodies: the game's H camera may face a wall; the frame times where the first view stands)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
SR = 'Super resolution'
RAYS = 'Super resolution motion from the rays'
NONE = 'Debug super resolution without motion vectors'
# name, settings in turn ([Performance]); every variant sets all three so none carries over
VARIANTS = [
    ('native', {SR: 'Off', RAYS: 'true', NONE: 'false'}),
    ('fsr_rays', {SR: 'Fsr', RAYS: 'true', NONE: 'false'}),
    ('fsr_unity', {SR: 'Fsr', RAYS: 'false', NONE: 'false'}),
    ('fsr_nomotion', {SR: 'Fsr', RAYS: 'true', NONE: 'true'}),
    ('dlss_rays', {SR: 'Dlss', RAYS: 'true', NONE: 'false'}),
]


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    pose = arg('--pose', 'sonyu/0')
    motion = arg('--motion', 'WLoop@0.5')
    seconds = int(arg('--seconds', '6'))
    views = arg('--views', 'cf_j_spine01@1.0@-30@10|cf_s_bust02_L@fit0.5@-30@15')
    camera = dict(shots='bodyonly', bodyviews=views, portraits='')
    variants = VARIANTS
    if '--levels' in sys.argv:
        upscaler = arg('--levels', 'Dlss')
        variants = [('native', {SR: 'Off'})] + [(upscaler.lower() + '_' + q.lower(), {SR: upscaler, 'Super resolution quality': q})
                                                for q in ('Quality', 'Balanced', 'Performance', 'UltraPerformance')]
    session = Session(idle=900, install='--install' in sys.argv).start()
    pictures = []
    try:
        with HBot(session=session, name='sr_motion_h', caps=['config']) as h:
            h.hscene('srm', heroine=CARDS[1], pose=pose, settle=10)
            if motion:
                h.motion(motion)
            h.shots('srm_place', steady=8, **camera)
            for name, settings in variants:
                for key, value in settings.items():
                    h.set('Performance', key, value)
                got = h.shots('srm_' + name, steady=6, frametimes=seconds, **camera)
                pictures += got['pictures']
            for key, value in VARIANTS[0][1].items():
                h.set('Performance', key, value)
            h.set('Performance', 'Super resolution quality', 'Quality')
            h.leave()
    finally:
        session.close()
    if pictures:
        sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_compare.png'), columns=2, width=960)
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for m in re.finditer(r'frametimes \[.*', f.read()):
                print(m.group(0)[:200])
    for p in pictures:
        print(p)


if __name__ == '__main__':
    main()
