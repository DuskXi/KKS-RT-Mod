"""WP9 T4, follow-up: when an accessory's o_Mask(Clone) comes and goes on the bot's way into Free H and on the host's.

    python tools/standalone/kksr/trials/t4_mask.py [name]

A thread asks the host for the objects of that name every 0.25 s while the bot enters (and settles), then while the host
enters; prints each change with the time, and the instance log's lines between the changes are in <session>/game.log.
"""
import os
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from reference import CARD  # noqa: E402
from assemble import host  # noqa: E402

NAME = sys.argv[1] if len(sys.argv) > 1 else 'o_Mask(Clone)'
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
stop = threading.Event()
t0 = time.time()


def watch(label):
    last = None
    while not stop.is_set():
        try:
            r = host(folder, 'findNamed', name=NAME, timeout=30)
            now = (len(r['found']), tuple(r['found']))
            if now != last:
                print('%6.1f s %-5s frame %s game %s: %d %s' % (time.time() - t0, label, r['frame'], r['time'], now[0],
                                                              [f[-90:] for f in now[1]]), flush=True)
                last = now
        except Exception as e:  # noqa: BLE001
            print('watch: %s' % e, flush=True)
        time.sleep(0.25)


with HBot(session=s, caps=['config'], name='t4mask') as h:
    for label, enter in (('bot', lambda: h.hscene('bot', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)),
                         ('host', lambda: host(folder, 'enterFreeH', card=CARD, map=18, timeZone=1, outfit=1, settle=10, timeout=300))):
        stop.clear()
        th = threading.Thread(target=watch, args=(label,), daemon=True)
        th.start()
        print('%6.1f s %s: entering' % (time.time() - t0, label), flush=True)
        enter()
        print('%6.1f s %s: entered' % (time.time() - t0, label), flush=True)
        time.sleep(8)
        stop.set()
        th.join()
        h.title()
s.close()
print('folder', folder)
