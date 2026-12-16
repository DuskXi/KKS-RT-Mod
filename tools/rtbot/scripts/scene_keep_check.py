"""Ray tracing kept across scene changes (2026-11-13: every map change restarts the ray tracing, about 4 s before the
picture settles - can it be kept?). [General] Fresh bridge per scene restarts the native bridge on every scene change since 0.9.3
(a second H scene hung the GPU) and 2026-11-12 (the studio lost the device at scene changes). This check runs the changes that
broke then with the restart off (or on, --fresh, for comparison): the main game's map changes inside one Action scene (the
user's case: maps loaded additively), then the studio's scene loads one after another. A picture after each change; the game's
log scanned for a lost or hung device, fence timeouts, restarts and stops.

    python tools/rtbot/scripts/scene_keep_check.py --install [--fresh] [--maps "Beach|HotelOutside|..."] [--no-studio]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

CARD = kks_paths.card(r'download\107537880_p7.png')
MAPS = 'Beach|MinsyukuOutside|HotelOutside|Harbor|Forest|Beach|AquariumOutside|MinsyukuOutside'
SCENES = 'ill_ss_sample_00.png|ill_ss_sample_02.png|Official/koikatu_cs0006226.png|Timeline/1620047645628.png|ill_ss_sample_00.png'
BAD = re.compile(r'DEVICE_HUNG|DEVICE_REMOVED|0x887A000|device removed|bridge stopped|did not reach fence|fence timed out|'
                 r'Starting the native bridge again|starts afresh|starting again|Stop\(|ERROR in |FAILED|hung', re.I)


def scan(folder, label, report):
    log = os.path.join(folder, 'game.log')
    if not os.path.exists(log):
        report.append('%s: no game.log' % label)
        return
    with open(log, encoding='utf-8', errors='replace') as f:
        lines = f.read().splitlines()
    bad = [l for l in lines if BAD.search(l)]
    loads = [l for l in lines if re.search(r'Scene \w+ \(\w+\) loaded at', l)]
    report.append('%s: %d scene loads, %d problem lines' % (label, len(loads), len(bad)))
    report += ['  ' + l[:220] for l in bad[:20]]


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--fresh', action='store_true', help='keep the restart on (the comparison)')
    p.add_argument('--keep-maps', action='store_true', help='2026-11-13: the restart on, [General] Keep ray tracing across map changes on: '
                                                             'map changes keep the bridge, single-mode loads restart it')
    p.add_argument('--maps', default=MAPS)
    p.add_argument('--scenes', default=SCENES)
    p.add_argument('--no-studio', action='store_true')
    a = p.parse_args()
    fresh = 'true' if a.fresh or a.keep_maps else 'false'
    tag = 'keepmaps' if a.keep_maps else 'fresh' if a.fresh else 'kept'
    stamp = time.strftime('%Y%m%d_%H%M%S')
    report = []
    folder = os.path.join(ROOT, 'renders', stamp + '_scene_keep_' + tag)
    session = Session(folder=folder, idle=600, install=a.install).start()
    try:
        with Bot(session=session, caps=['config'], name='scene_keep') as bot:
            bot.set('General', 'Fresh bridge per scene', fresh)
            bot.set('General', 'Keep ray tracing across map changes', 'true' if a.keep_maps else 'false')
            for i, m in enumerate(m for m in a.maps.split('|') if m):
                t0 = time.time()
                try:
                    bot.scene('sk_%d_%s' % (i, m), mapmatch=m, cycle='Daytime', member=[(CARD, 1)], settle=6)
                    pics = bot.shots('sk_%s_%d_%s' % (tag, i, m), shots='default', steady=4)['pictures']
                    report.append('map %d %s: %.1f s, %s' % (i, m, time.time() - t0, pics))
                except Exception as e:
                    report.append('map %d %s: FAILED %s' % (i, m, e))
            bot.leave()
    finally:
        session.close()
    scan(folder, 'main game', report)
    if not a.no_studio:
        folder2 = os.path.join(ROOT, 'renders', stamp + '_scene_keep_studio_' + tag)
        session = Session(folder=folder2, idle=600, install=a.install, studio=True).start()  # another line may install between
        try:
            with Bot(session=session, caps=['config'], name='scene_keep_studio') as bot:
                bot.set('General', 'Fresh bridge per scene', fresh)
                bot.set('General', 'Keep ray tracing across map changes', 'true' if a.keep_maps else 'false')
                for i, s in enumerate(x for x in a.scenes.split('|') if x):
                    t0 = time.time()
                    try:
                        got = bot.studio_scene(s, settle=10)
                        pics = bot.shots('sks_%s_%d' % (tag, i), shots='default', portraits='', steady=4)['pictures']
                        report.append('studio %d %s: %.1f s, %s characters, %s' % (i, s, time.time() - t0, got.get('characters'), pics))
                    except Exception as e:
                        report.append('studio %d %s: FAILED %s' % (i, s, e))
        finally:
            session.close()
        scan(folder2, 'studio', report)
    for line in report:
        print(line, flush=True)


if __name__ == '__main__':
    main()
