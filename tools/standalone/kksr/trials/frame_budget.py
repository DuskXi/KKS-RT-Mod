"""WP9 9G's decision material (2026-11-18): where a frame's time goes with 1, 4 and 17 characters.

    python tools/standalone/kksr/trials/frame_budget.py [counts] [tier]   # default 1,4,17; tier fast (1080p, no MSAA; default)
                                                                          # or faithful (4K, MSAA 8x: the game's own settings)

Per count: minshuku outside, held, the host's settle; then the host's noRender (120 frames rendered as usual, then 120 with
PostLateUpdate/FinishFrameRendering out: what is left is the scripts, the animation, the physics), and the bridge's
BotStats over 120 frames (rayTracingGpuMs: the ray tracing's GPU time as the bridge measures it). One session per count
(17: the heavy tier). Results: <folder of the first>/frame_budget.json and printed.
"""
import json
import os
import statistics
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402
from reference import request  # noqa: E402
from assemble import host  # noqa: E402

counts = [int(x) for x in (sys.argv[1] if len(sys.argv) > 1 else '1,4,17').split(',')]
tier = sys.argv[2] if len(sys.argv) > 2 else 'fast'
HOLD = {'id': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0, 'look': False}
out, first = {}, None
for n in counts:
    s = Session(load='heavy' if n > 4 else 'light', idle=300, fast=(tier == 'fast'), native=None if tier == 'fast' else True).start()
    first = first or s.folder
    with Bot(session=s, caps=['config'], name='frame_budget') as b:
        b.scene('fb%d' % n, member=reference._members(n), settle=12, staybefore=4, **reference.MINSHUKU)
        request(s.folder, 'stage', HOLD)
        host(s.folder, 'settle')
        nr = host(s.folder, 'noRender', frames=120)
        shot = b.shots('fb%d' % n, shots='default', pershot=0)
        pic = [p for p in shot.get('pictures', []) if p.endswith('.png')][-1]
        with open(os.path.join(s.folder, os.path.splitext(pic)[0] + '.json'), encoding='utf-8') as f:
            rec = json.load(f)
        bstats = rec.get('stats', {}).get('KKS_RTBridge', {})
        request(s.folder, 'stage', {'id': 'letgo', 'hold': False})
        b.title()
    s.close()
    out[n] = {'tier': tier, 'frame ms (rendered)': nr['baseline']['msMean'], 'frame ms median (rendered)': nr['baseline']['msMedian'],
              'frame ms (no rendering)': nr['without']['msMean'], 'frame ms median (no rendering)': nr['without']['msMedian'],
              'rendering share ms': round(nr['baseline']['msMean'] - nr['without']['msMean'], 1),
              'ray tracing GPU ms (bridge)': bstats.get('rayTracingGpuMs'), 'indirect rays': bstats.get('indirectRays')}
    print(n, json.dumps(out[n]), flush=True)
with open(os.path.join(first, 'frame_budget_%s.json' % tier), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
