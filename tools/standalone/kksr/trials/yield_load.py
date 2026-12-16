"""A plain load for the yielding test (2026-11-18): minshuku outside with 4 characters, the group's shots, twice; run with
KKSBOT_PRIORITY=low beside the user's game and watch it queue and yield (yield_watch.py records both)."""
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402

t0 = time.time()
s = Session(load='light', idle=300, fast=True).start()
print('serving after %.0f s (waited for the slot: %s)' % (time.time() - t0, s.times.get('slot_wait') if hasattr(s, 'times') else '?'), flush=True)
with Bot(session=s, caps=['config'], name='yieldload') as b:
    for i in range(2):
        t = time.time()
        b.scene('y%d' % i, member=reference._members(4), settle=12, staybefore=4, **reference.MINSHUKU)
        b.shots('y%d' % i, shots='group', groupviews='', portraits='', pershot=0)
        print('round %d: %.0f s' % (i + 1, time.time() - t), flush=True)
        b.title()
s.close()
print('done after %.0f s' % (time.time() - t0), flush=True)
