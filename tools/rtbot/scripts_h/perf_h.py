"""M1 (docs/release/性能优化方案.md): the H scene's frame (2026-11-11: the many-character fixes do little for H; H is tested
and optimised on its own). Free H, a position with its motion held (the bodies moving, as in play), the game's own H
camera; at each Ray tracing resolution the frame times, the first also the scripts' times (scriptprofile). The perf probe's
CSV has every step's GPU time for the same seconds. H keys only through HBot (docs/bot_h).

    python tools/rtbot/scripts_h/perf_h.py [--install] [--pose sonyu/0] [--motion WLoop@0.5] [--sizes Half,Third]
    python tools/rtbot/scripts_h/perf_h.py --key "Indirect light: new rays every other frame" --values false,true
        (any [Performance] setting, or --section for another; the values in turn, the first back at the end)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    pose = arg('--pose', 'sonyu/0')
    motion = arg('--motion', 'WLoop@0.5')
    section, key = arg('--section', 'Performance'), arg('--key', 'Ray tracing resolution')
    sizes = arg('--values', arg('--sizes', 'Half,Third')).split(',')
    session = Session(idle=900, install='--install' in sys.argv).start()
    try:
        with HBot(session=session, name='perf_h', caps=['config']) as h:
            h.hscene('ph', heroine=CARDS[1], pose=pose, settle=10)
            if motion:
                h.motion(motion)
            # the game's H camera; the first call only lets the scene settle there
            h.shots('ph_place', shots='default', portraits='', steady=8)
            for i, size in enumerate(sizes):
                h.set(section, key, size)
                keys = dict(shots='default', portraits='', steady=10, frametimes=10)
                if i == 0:
                    keys['scriptprofile'] = 8
                h.shots('ph_' + size, **keys)
            h.set(section, key, 'Auto' if key == 'Ray tracing resolution' else sizes[0])
            h.leave()
    finally:
        session.close()
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            text = f.read()
        for m in re.finditer(r'frametimes \[.*', text):
            print(m.group(0)[:260])
        m = re.search(r'scriptprofile \[.*?(?=\n\[)', text, re.S)
        if m:
            print('\n'.join(m.group(0).split('\n')[:24]))


if __name__ == '__main__':
    main()
