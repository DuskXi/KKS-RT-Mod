"""WP4 check of live(): the instance's window brought to the front, the camera turned while it runs, a picture taken after.

    python tools/standalone/kksr/live_check.py <state root>\\kksr_instances\\t1
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import sys
import time

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rtbot'))
from kksbot.standalone import Renderer  # noqa: E402

CARD = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))[0]


def main():
    instance = sys.argv[1] if len(sys.argv) > 1 else kks_paths.state(r'kksr_instances\t1')
    out = {}
    with Renderer(instance) as r:
        with r.bot(caps=['config']) as bot:
            bot.scene('live', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(CARD, 1)], settle=8)
            before = bot.shots('live_before', shots='group', groupviews='front', portraits='', steady=5)['pictures']  # places (pins) the camera
            out['window_in_front'] = r.live()
            out['pan'] = bot.camera_pan(rate=30.0, seconds=2.0)
            bot.wait(seconds=4)
            after = bot.shots('live_after', shots='default', portraits='', steady=5)['pictures']  # the camera as the pan left it
            bot.leave()
        a = os.path.join(r.folder, [p for p in before if p.endswith('.png')][0])
        b = os.path.join(r.folder, [p for p in after if p.endswith('.png')][0])
        x = np.asarray(Image.open(a).convert('RGB')).astype(np.int16)
        y = np.asarray(Image.open(b).convert('RGB')).astype(np.int16)
        out['before'], out['after'] = a, b
        out['before_vs_after_mean'] = round(float(np.abs(x - y).mean()), 2)
        out['times'] = r.times()
    print(json.dumps(out, indent=1, ensure_ascii=False, default=str))


if __name__ == '__main__':
    main()
