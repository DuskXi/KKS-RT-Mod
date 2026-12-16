"""WP8 8b: how many frames the picture needs to settle after the hold. One instance, the free-H reference scene held; converged
stills (256 frames, from ray frame 4096) taken after 0, 150, 300, 600, 1200, 2400 frames of settling, each compared with the
last. The still stops time but the rays' histories go on, so a still after N frames has seen N + 256.

    python tools/standalone/kksr/settle_curve.py <state root>\\kksr_instances\\t1
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rtbot'))
from kksbot.h import HBot  # noqa: E402
from launch import InstanceSession  # noqa: E402
from reference import CARD, pin_settings, request  # noqa: E402

PIN = os.path.join(HERE, 'pins', 'freeh_vulpi_20261117.json')

STEPS = [0, 150, 300, 600, 1200, 2400]
# --cut (2026-11-17): before each step the camera goes to another view and back (two camera cuts: the
# screen's histories, the reflections' and the reservoirs' start again), so each still measures the settle after a cut
VIEW_AWAY, VIEW = 'cf_j_head@0.4@0@40', 'cf_j_hips@2.2@25@12'


def main():
    cut = '--cut' in sys.argv
    argv = [a for a in sys.argv[1:] if not a.startswith('--')]
    instance = argv[0] if argv else kks_paths.state(r'kksr_instances\t1')
    session = InstanceSession(instance, idle=900).start()
    folder = session.folder
    out = []
    try:
        with HBot(session=session, name='settle_curve', caps=['config']) as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            pin_settings(h, folder, PIN)
            h.hscene('sc', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
            request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0})
            h.call('exposure', value=3.4)
            h.call('rayframe', value=4096)
            h.set('Look', 'Converged still: frames', '256')
            done = 0
            for k, target in enumerate(STEPS):
                if cut:
                    # away and back: the settle counted from the cut (the placing shots are pictures of their own, unused)
                    h.shots('cut%d_away' % k, shots='bodyonly', bodyviews=VIEW_AWAY, portraits='', steady=1)
                    h.shots('cut%d_back' % k, shots='bodyonly', bodyviews=VIEW, portraits='', steady=1)
                    done = 0
                if target > done:
                    request(folder, 'stage', {'id': 'settle%d' % k, 'waitFrames': target - done}, timeout=1800)
                    done = target
                h.set('Look', 'Converged still', 'true')
                request(folder, 'stage', {'id': 'still%d' % k, 'waitStill': 256, 'timeout': 300})
                shot = h.shots(('cut_' if cut else 'sc_') + '%04d' % target, shots='default', portraits='', holdeye=1, steady=2)
                h.set('Look', 'Converged still', 'false')
                done += 256  # the still's own frames
                pic = [p for p in shot['pictures'] if p.endswith('.png')][0]
                out.append((target, os.path.join(folder, pic)))
                print('settled %d frames (+ the still): %s' % (target, pic), flush=True)
            h.set('Look', 'Converged still', 'false')
            request(folder, 'stage', {'id': 'release', 'hold': False})
            h.restore()
    finally:
        session.close()
    last = np.asarray(Image.open(out[-1][1]).convert('RGB')).astype(np.int16)
    rows = []
    for target, path in out:
        d = np.abs(np.asarray(Image.open(path).convert('RGB')).astype(np.int16) - last).max(axis=2)
        rows.append({'settle_frames': target, 'mean': round(float(d.mean()), 3), 'p99': float(np.percentile(d, 99))})
        print('settle %5d vs %d: mean %.3f p99 %.0f' % (target, STEPS[-1], d.mean(), np.percentile(d, 99)), flush=True)
    with open(os.path.join(folder, 'settle_curve%s.json' % ('_cut' if cut else '')), 'w', encoding='utf-8') as f:
        json.dump(rows, f, indent=1)
    print(folder)


if __name__ == '__main__':
    main()
