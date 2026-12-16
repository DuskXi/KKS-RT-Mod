"""WP4 check of the Python API (kksbot.standalone): one instance, the free-H reference scene, frame() and burst(), the times
and memory. Run two at once (two instances) for the parallel check:

    python tools/standalone/kksr/api_check.py <state root>\\kksr_instances\\t1
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'tools', 'rtbot'))
sys.path.insert(0, os.path.join(os.path.dirname(os.path.dirname(HERE)), 'rtbot'))
from kksbot.standalone_h import HRenderer  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def main():
    instance = sys.argv[1] if len(sys.argv) > 1 else kks_paths.state(r'kksr_instances\t1')
    t0 = time.time()
    with HRenderer(instance) as r:
        with r.bot(caps=['config']) as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            h.hscene('api', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
            t = time.time()
            pic = r.frame(h, 'api_frame')
            t_frame = time.time() - t
            t = time.time()
            frames = r.burst(h, 'api_burst', times='0.3-0.5/0.1')
            t_burst = time.time() - t
            h.restore()
        out = dict(instance=instance, picture=pic, frame_s=round(t_frame, 1), burst_s=round(t_burst, 1),
                   burst_frames=len(frames['frames']),
                   total_s=round(time.time() - t0, 1), times=r.times())
    print(json.dumps(out, indent=1, ensure_ascii=False))


if __name__ == '__main__':
    main()
