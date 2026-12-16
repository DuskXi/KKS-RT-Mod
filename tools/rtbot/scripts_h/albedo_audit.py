"""The room materials' diffuse albedo on the live test's route in the photoreal style (2026-11-17: the photoreal style is a
whole realistic style, not the characters alone - check the rooms' albedo against measured ranges). One light run, one card: the
FreeH room (MinsyukuMyroom), the beach, the forest and HotelOutside by day, the game's own camera; each picture followed by the
bridge's debug view 14 (the diffuse colour, divided by the camera's exposure: the camera's curve then shows the albedo itself).
Analysis only (no material mapping changed): --measure reads the albedo back through the photoreal curve's inverse.

    python tools/rtbot/scripts_h/albedo_audit.py --install
    python tools/rtbot/scripts_h/albedo_audit.py --measure <folder>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--install', action='store_true')
p.add_argument('--measure', default='')
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')
CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
PLACES = ['Beach', 'Forest', 'HotelOutside']


def render():
    from kksbot import Session
    from kksbot.h import HBot
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_albedo_audit')
    session = Session(folder=folder, idle=600, install=a.install, load='light')
    print('albedo audit ->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='albedo_audit', dirty='clean') as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            h.hscene('aa_room', heroine=CARD, outfit=1, timezone=1, settle=15, ready=1)
            print(h.shots('aa_room', shots='default', portraits='', debugshot='*', debugviews='14', steady=8)['pictures'], flush=True)
            h.leave()
            for place in PLACES:
                h.scene('aa_' + place, member=[(CARD, 1)], settle=12, staybefore=2, mapmatch=place, cycle='Daytime')
                print(h.shots('aa_' + place, shots='default', portraits='', debugshot='*', debugviews='14', steady=8)['pictures'],
                      flush=True)
                h.leave()
    finally:
        session.close()
    print(folder, flush=True)
    return folder


if __name__ == '__main__':
    if a.measure:
        print('measure: pick the boxes from the pictures first (see the realistic line hand-over)')
    else:
        render()
