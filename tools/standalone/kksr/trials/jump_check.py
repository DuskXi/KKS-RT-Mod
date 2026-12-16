"""Does a stand-in colour of the bridge's asynchronous read-backs ever show (2026-11-18, the condition for 1156b25:
no visible jump in the game)? A read-back still pending while the screen is not a load screen is a frame that may show the
stand-in (a room material's range middle, the skin as the card draws it); the rays' history drags it a few frames more.

    python tools/standalone/kksr/trials/jump_check.py [game]     # game: the plain test copy (KKSBOT_INSTANCE not set)

Recorded as the player sees it (the bot's record: every frame's readbacksPending, a picture every 0.1 s) over three moments:
  1. a map scene loaded (the load screen and after),        2. the player through a door to another map (gomap),
  3. Free H: the heroine's clothes half off, then nude.
Per moment: the frames with read-backs pending, how many outside a load, the last such frame and how long after the load
screen ended. Results printed and in <session>/jump_check.json.
"""
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
if not (len(sys.argv) > 1 and sys.argv[1] == 'game'):
    os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
from kksbot.h import HBot  # noqa: E402
import reference  # noqa: E402


def summary(folder, name):
    with open(os.path.join(folder, name + '_rec.json'), encoding='utf-8') as f:
        rec = json.load(f)
    frames = rec.get('frames', [])
    pending = rec.get('readbacksPendingFrames', [])
    outside = [p for p in pending if not p.get('loading')]
    loads_end = [frames[i]['t'] for i in range(1, len(frames)) if frames[i - 1].get('loading') and not frames[i].get('loading')]
    return {'recorded': len(frames), 'pendingFrames': len(pending), 'pendingOutsideLoad': len(outside),
            'outside': outside[:30], 'loadScreenEnds': loads_end}


out = {}
s = Session(load='light', idle=300, fast=True).start()
folder = s.folder
with HBot(session=s, caps=['config'], name='jump_check') as b:
    b.record_start('j1', seconds=60, every=0.1)
    b.scene('j1', member=reference._members(4), settle=6, **reference.MINSHUKU)
    time.sleep(3)
    b.record_wait(stop=True)
    out['scene load'] = summary(folder, 'j1')
    print('scene load', json.dumps(out['scene load'])[:600], flush=True)
    b.record_start('j2', seconds=60, every=0.1)
    b.gomap(mapmatch='MinsyukuLobby', settle=4)
    time.sleep(3)
    b.record_wait(stop=True)
    out['map change'] = summary(folder, 'j2')
    print('map change', json.dumps(out['map change'])[:600], flush=True)
    b.title()
    b.record_start('j3', seconds=90, every=0.1)
    b.hscene('j3', heroine=reference._members(1)[0][0], outfit=1, settle=4)
    time.sleep(2)
    b.clothes(top=1, bra=1, bottom=1)
    time.sleep(3)
    b.nude(True)
    time.sleep(3)
    b.record_wait(stop=True)
    out['H clothes'] = summary(folder, 'j3')
    print('H clothes', json.dumps(out['H clothes'])[:600], flush=True)
    b.title()
s.close()
with open(os.path.join(folder, 'jump_check.json'), 'w', encoding='utf-8') as f:
    json.dump(out, f, ensure_ascii=False, indent=1)
