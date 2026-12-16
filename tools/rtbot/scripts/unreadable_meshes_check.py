"""2026-11-13: the unreadable character meshes (managed/Geometry/UnreadableMeshes.cs: a mesh the game loaded without a CPU copy
read once from the GPU into a copy the rays trace and the creator tools pick) checked in the game.

studio: Studio's sample scene ill_ss_sample_00 (its two yukata and the kanzashi have no CPU copy), in one session with the switch
    [Characters] Read meshes without a CPU copy from the GPU off (before: left out of the rays, as the bridge was) and then on
    (after): from the scene's camera the picture and the rays' own views (occlusion, the first light's visibility: what the yukata
    casts and blocks), and a pick on the yukata ([Creator] Pick at screen point (test)) - approximate by bounds before, its
    triangles after. The log's lines about these meshes are listed. Then the scenes switched twelve times at once (the
    characters go while their meshes' reads are pending: the reads must be dropped, never reach the rays) and one kept past the
    sweep: a picture, the rays ready, nothing about a device.
main: the main game's beach with six characters: the frame times (frametimes=, the bot's line) with the machine's load beside
    them, a picture, and any line about meshes read from the GPU or not readable. For a build A/B run it back to back with
    --install --build <checkout> for each build.

    python tools/rtbot/scripts/unreadable_meshes_check.py studio [--install] [--build <checkout>] [--points "0.380,0.681|0.547,0.519"]
    python tools/rtbot/scripts/unreadable_meshes_check.py main [--install] [--build <checkout>] [--seconds 15]
    python tools/rtbot/scripts/unreadable_meshes_check.py toggle [--install] [--seconds 15]
toggle: the frame times in one session with the switch on, off, on, off (Studio's sample scene) - the comparison that holds
    while other programs share the GPU (runs apart do not).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.load import LoadMonitor  # noqa: E402

GAME = kks_paths.game()
SWITCH = ('Characters', 'Read meshes without a CPU copy from the GPU')
CARDS = sorted(glob.glob(os.path.join(GAME, r'UserData\chara\female\2026-10新增\*.png')))
WORDS = ('not readable', 'read from the GPU', 'could not be read from the GPU', 'not skinned on the GPU', 'refused', 'dropped before',
         'DEVICE', 'device removed', 'TDR', 'Crash', 'FAILED', 'Exception')


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


class Log:
    """The game's live log, read from where the last read stopped."""

    def __init__(self):
        self.path = os.path.join(GAME, 'output_log.txt')
        self.at = os.path.getsize(self.path) if os.path.exists(self.path) else 0

    def new(self):
        if not os.path.exists(self.path):
            return []
        with open(self.path, 'rb') as f:
            f.seek(self.at)
            data = f.read()
        self.at += len(data)
        return data.decode('utf-8', errors='replace').splitlines()


def notable(lines):
    return [l.strip() for l in lines if any(w in l for w in WORDS)]


def picks(lines):
    return [l[l.index('Creator:'):].strip() for l in lines if 'Creator:' in l and ('pick' in l or 'hit ' in l or '网格' in l)]


def session_for():
    return Session(idle=900, install='--install' in sys.argv, studio=sys.argv[1] in ('studio', 'toggle'), fast=True, native=True,
                   checkout=os.path.abspath(arg('--build')) if arg('--build') else None)


def studio():
    session = session_for().start()
    report = []
    try:
        with Bot(session=session, name='unreadable_meshes_studio', caps=('config',)) as bot:
            log = Log()
            report.append('scene: %s' % bot.studio_scene(arg('--scene', 'ill_ss_sample_00.png'), settle=20))
            # points on the yukata from the sample scene's camera, as [Creator] Pick at screen point (test) takes them: fractions
            # from the top left, as in a screenshot (the left one's knee at 730, 735 px, the right one's lap at 1050, 560)
            points = arg('--points', '0.380,0.681|0.547,0.519').split('|')
            # the pictures first, both phases (a pick's outline would show in the second phase's pictures), then the picks
            for phase, on in (('before', False), ('after', True)):
                bot.set(SWITCH[0], SWITCH[1], 'true' if on else 'false')
                # the reads take a few frames; the rays' trees and histories settle after (the shots wait for the frames too)
                end = time.time() + (20 if on else 6)
                seen = []
                while time.time() < end:
                    seen += log.new()
                    if on and sum('read from the GPU' in l for l in seen) >= 4:
                        break
                    time.sleep(0.5)
                bot.wait(4)
                r = bot.shots(phase, shots='default', portraits='', holdeye=1, debugshot='*', debugviews='2,3')
                seen += log.new()
                report.append('%s pictures (switch %s): %s' % (phase, 'on' if on else 'off', r.get('pictures')))
                report += ['  ' + l for l in notable(seen)]
            for phase, on in (('before', False), ('after', True)):
                bot.set(SWITCH[0], SWITCH[1], 'true' if on else 'false')
                bot.wait(3)
                for point in points:
                    log.new()
                    bot.set('Creator', 'Pick at screen point (test)', '-')  # a setting acts when its value changes
                    bot.set('Creator', 'Pick at screen point (test)', point)
                    bot.wait(2)
                    got = picks(log.new())
                    report.append('%s pick at %s (switch %s):' % (phase, point, 'on' if on else 'off'))
                    report += ['  ' + l for l in got if 'hit 1' in l or 'hit 2' in l or 'pick (' in l or '网格' in l]
            bot.set('Creator', 'Pick at screen point (test)', '-')
            # a read must never outlive its mesh's renderer into the rays. Scenes switched at once, again and
            # again, so the characters go while their meshes' reads are pending; then a scene kept past the sweep (10 s) and a
            # picture: the rays still ready, nothing about a device
            log.new()
            for _ in range(6):
                for scene in ('ill_ss_sample_00.png', 'ill_ss_sample_02.png'):
                    bot.studio_scene(scene, settle=0)
            bot.studio_scene('ill_ss_sample_00.png', settle=20)
            bot.wait(12)
            r = bot.shots('churn_after', shots='default', portraits='')
            seen = log.new()
            report.append('churn (12 scene loads at once, then one kept): %s; %d reads dropped before they finished, %d reads done' % (
                r.get('pictures'), sum('dropped before it finished' in l for l in seen), sum('read from the GPU:' in l for l in seen)))
            report += ['  ' + l for l in notable(seen)][:40]
    finally:
        session.close()
    print(session.folder)
    for l in report:
        print(l)


def toggle():
    """The frame times with the switch on, off, on, off in one session (2026-11-13: the GPU is shared with the
    user's other programs since 08:00, runs apart do not compare): Studio's sample scene, whose yukata and kanzashi have no CPU
    copy - what the switch changes is whether they are in the rays."""
    seconds = int(arg('--seconds', '15'))
    session = session_for().start()
    report = []
    try:
        with Bot(session=session, name='unreadable_meshes_toggle', caps=('config',)) as bot:
            log = Log()
            # every setting the measurement depends on pinned in the job (the test copy's file was left with a killed run's
            # debug values once: reference path tracing, exposure 4...): unreadable_meshes_pins.json, or --pin <file>
            pin_file = arg('--pin', os.path.join(os.path.dirname(os.path.abspath(__file__)), 'unreadable_meshes_pins.json'))
            with open(pin_file, encoding='utf-8') as f:
                pins = json.load(f)
            for k, v in pins.items():
                section, key = k.split('|', 1)
                bot.set(section, key, str(v))
            report.append('pinned: %s' % pins)
            report.append('scene: %s' % bot.studio_scene(arg('--scene', 'ill_ss_sample_00.png'), settle=20))
            for i, on in enumerate((True, False, True, False)):
                bot.set(SWITCH[0], SWITCH[1], 'true' if on else 'false')
                bot.wait(6)  # the reads (on) or the meshes leaving the rays (off), the histories after
                tag = 'toggle%d_%s' % (i, 'on' if on else 'off')
                with LoadMonitor(tag) as load:
                    bot.shots(tag, shots='', portraits='', frametimes=seconds)
                report.append('%s load: %s' % (tag, load.summary()))
            report += ['  ' + l for l in notable(log.new()) if 'NullReference' not in l][:30]
    finally:
        session.close()
    path = os.path.join(session.folder, 'game.log')
    if os.path.exists(path):
        with open(path, encoding='utf-8', errors='replace') as f:
            report += [re.sub(r'^.*?frametimes', 'frametimes', l.strip()) for l in f if 'frametimes [' in l]
    print(session.folder)
    for l in report:
        print(l)


def main_game():
    seconds = int(arg('--seconds', '15'))
    session = session_for().start()
    report = []
    try:
        with Bot(session=session, name='unreadable_meshes_main', caps=('config',)) as bot:
            log = Log()
            bot.set('Performance', 'Vertical sync', 'Off')  # pinned in the job (the user turns it on in the panel)
            members = [(CARDS[i % len(CARDS)], 1) for i in range(6)]
            bot.scene('um_beach6', map=4, mapmatch='Beach', door='', cycle='Daytime', member=members, settle=12, staybefore=4)
            with LoadMonitor('um_beach6') as load:
                bot.shots('um_beach6', shots='', portraits='', frametimes=seconds)
            report.append('load: ' + load.summary())
            r = bot.shots('um_beach6_pic', shots='default', portraits='')
            report.append('picture: %s' % r.get('pictures'))
            report += ['  ' + l for l in notable(log.new())]
            bot.leave()
    finally:
        session.close()
    path = os.path.join(session.folder, 'game.log')
    if os.path.exists(path):
        with open(path, encoding='utf-8', errors='replace') as f:
            report += [re.sub(r'^.*?frametimes', 'frametimes', l.strip()) for l in f if 'frametimes [' in l]
    print(session.folder)
    for l in report:
        print(l)


if __name__ == '__main__':
    if len(sys.argv) < 2 or sys.argv[1] not in ('studio', 'main', 'toggle'):
        raise SystemExit(__doc__)
    {'studio': studio, 'main': main_game, 'toggle': toggle}[sys.argv[1]]()
