"""Reference shots in the game for the standalone renderer's parity checks (docs/standalone/开发任务书.md WP0).

    python tools/standalone/kksr/reference.py [--runs 2] [--name freeh_vulpi] [--frames 256] [--game "<test copy>"]
        [--checkout <checkouts>\\kks_bridge] [--no-install]

The free-H reference: Vulpisfoglia, outfit 1, MinsyukuMyroom, daytime, Photoreal, 4K native (no super resolution), the
game's own camera. Each run is one start of the game (the render lock, load='light'):
  the scene loaded -> every character held at one moment (KKSR Stage: pose and face fixed) -> settled -> the bridge's converged
  still (time stopped, exposure held, the frames summed) -> the picture with the bot's record -> locate (for the skin patches)
  -> the probe's dump of the frame (KKSR Probe) -> let go.
Two runs give the game-vs-game floor (floor.json): what the renderer is allowed to differ by. The probe must be in the test
copy (tools/standalone/install_probe.ps1); the mod and bot are the --checkout's bin, installed as every line's runs install
theirs, so the renderer's instance uses the very same files (their SHA-256 are in the dump's plugins section).

Output: renders/standalone_ref/<name>/<time>_run<n>/ (the bot's session folder: picture, record, locate, probe/, logs) and
renders/standalone_ref/<name>/<time>_floor.json, <time>_l1.txt (the two runs' dumps compared: what is unstable in the game).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import json
import os
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))  # the checkout
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
import parity  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def request(folder, name, payload, timeout=600):
    """a KKSR Probe / Stage request through the session folder; waits for its done file"""
    probe = os.path.join(folder, 'probe')
    os.makedirs(probe, exist_ok=True)
    done = os.path.join(probe, 'done_%s.json' % payload['id'])
    if os.path.exists(done):
        os.remove(done)
    tmp = os.path.join(probe, name + '.tmp')
    with open(tmp, 'w', encoding='utf-8') as f:
        json.dump(payload, f, ensure_ascii=False)
    os.replace(tmp, os.path.join(probe, name + '.json'))
    start = time.time()
    while not os.path.exists(done):
        if time.time() - start > timeout:
            raise RuntimeError('%s %s: no answer in %d s (is the probe installed? see game.log)' % (name, payload['id'], timeout))
        time.sleep(0.5)
    time.sleep(0.2)
    with open(done, encoding='utf-8') as f:
        answer = json.load(f)
    if not answer.get('ok'):
        raise RuntimeError('%s %s failed: %s' % (name, payload['id'], answer.get('error')))
    return answer


def pin_settings(h, folder, pin_path):
    """the bridge's settings made those of a probe dump's configs.json (the test copy's config changes between runs: other
    lines set it). Only the ones that differ are set (bot set: put back when the script ends). Returns how many."""
    with open(pin_path, encoding='utf-8') as f:
        want = json.load(f)['configs'].get('kks.rtbridge', {})
    now = request(folder, 'request', {'id': 'pin', 'out': os.path.join(folder, 'probe_pin'), 'sections': ['configs']})
    with open(os.path.join(now['out'], 'configs.json'), encoding='utf-8') as f:
        have = json.load(f)['configs'].get('kks.rtbridge', {})
    n = 0
    for key, value in want.items():
        if have.get(key) != value and '|' in key:
            section, name = key.split('|', 1)
            if section in ('Style',):  # set by the script itself
                continue
            try:
                h.set(section, name, value)
                n += 1
            except Exception as e:  # noqa: BLE001 - a key this build does not have: say so
                print('pin: %s not set: %s' % (key, e))
    return n


def _memory(session, times, label):
    """the game's memory at this point (the instance's own process, or the test copy's game by the bot's pid)"""
    from launch import process_memory
    if session.pid:
        times.setdefault('memory', {})[label] = process_memory(session.pid)


# WP6 (2026-11-17): the main game's minshuku street, as perf_m1's minshuku15 places it; 1 or 17 characters (the first the
# free-H heroine, the rest the 2026-10 cards in name order), all in outfit 1, the group's front view placed by the bot
MINSHUKU = dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime')


def _members(count):
    import glob
    others = [c for c in sorted(glob.glob(os.path.join(os.path.dirname(CARD), '**', '*.png'), recursive=True)) if os.path.normcase(c) != os.path.normcase(CARD)]
    return [(CARD, 1)] + [(c, 1) for c in others[:count - 1]]


def adapted_exposure(h):
    """the eye's adapted exposure now, on the scale the bot's exposure command forces (the camera exposure it gives is that
    times the bridge's own Exposure factor: read once let go and once forced to 1)"""
    free = h.call('exposure', value=0).get('cameraExposure')
    unit = h.call('exposure', value=1).get('cameraExposure')
    h.call('exposure', value=0)
    return round(free / unit, 3) if free and unit else None


def one_run(folder, args, instance=None):
    """one start: in the test copy (instance None: the game as every line runs it) or in a standalone renderer instance"""
    times = {}
    t0 = time.time()
    load = 'heavy' if (args.scene == 'minshuku' and args.count > 2) or args.scene == 'studio' else 'light'  # light: at most two characters
    studio = args.scene == 'studio'
    if instance:
        from launch import InstanceSession
        size = tuple(int(x) for x in args.size.lower().split('x')) if getattr(args, 'size', None) else (3840, 2160)
        session = InstanceSession(instance, folder=folder, idle=900, load=load, studio=studio, size=size,
                                  pool=getattr(args, 'pool', None)).start()  # WP8 8c: pool 'use' takes the waiting one
    else:
        session = Session(folder=folder, game=args.game, load=load, native=True, install=not args.no_install,
                          checkout=args.checkout, idle=900, studio=studio).start()
    times['start'] = time.time() - t0
    folder = session.folder
    try:
        with HBot(session=session, name='kksr_reference', caps=['config']) as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            if args.pin:
                pinned = pin_settings(h, folder, args.pin)
                print('pinned %d settings to %s' % (pinned, args.pin))
            # 2026-11-17: the eye adaptation stays on, as the user plays. Turned off it brings back the old calibration of the
            # room's lights against the picture (stateful, unconverged: two runs 74x apart). Its own 0.025 stops between runs
            # is taken by the floor-relative exposure mark
            t = time.time()
            if studio:
                # WP7: a studio scene file, its own camera, its people in the poses its author left
                h.studio_scene(args.studio_scene, settle=10)
                times['scene'] = time.time() - t
            elif args.scene == 'minshuku':
                h.scene('ref', member=_members(args.count), settle=12, staybefore=4, **MINSHUKU)
                times['scene'] = time.time() - t
                h.shots('ref_place', shots='group', groupviews='front', portraits='', steady=4)  # places the camera
            else:
                h.hscene('ref', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=args.scene_settle)  # 1 = daytime (0 morning, 2 evening, 3 night)
                times['scene'] = time.time() - t
            _memory(session, times, 'scene')
            # WP8: the load's timing so far (KKSR Probe Timers: cards, Load, the controllers' OnReload, assets, Sideloader,
            # Material Editor ...), then from zero again
            try:
                tm = request(folder, 'request', {'id': 'timing', 'out': os.path.join(folder, 'probe_timing'), 'sections': ['timing', 'texload'], 'reset': True})
                print('timing: %s' % tm.get('files'))
            except Exception as e:  # noqa: BLE001 - an older probe without timing: go on
                print('timing: not read (%s)' % e)
            if args.fps:
                request(folder, 'stage', {'id': 'fps', 'fps': args.fps})
                print('frame rate capped at %d' % args.fps)
            face = -1 if studio else 0  # studio: the poses and faces its author left (time -1: each its own moment)
            held = request(folder, 'stage', {'id': 'hold', 'hold': True, 'time': -1 if studio else args.pose_time,
                                             'eyes': face, 'mouth': face, 'eyebrow': face, 'props': studio})
            print('held: %s' % [(c['card'], c['state']) for c in held['characters']])
            settled = request(folder, 'stage', {'id': 'settle', 'waitFrames': args.settle_frames}, timeout=1800)
            print('settled: %s frames in %.1f s' % (settled['frames'], settled['seconds']))
            if args.exposure == 'auto':
                # WP6: the scene's own adapted exposure, measured in the first run and forced in every later one (and in the
                # instance: compare_instance takes it from the floor)
                args.exposure = adapted_exposure(h)
                print('exposure: adapted %s, forced from here on' % args.exposure)
            args.exposure = float(args.exposure)
            times['exposure'] = args.exposure
            if args.exposure > 0:
                # 2026-11-17: the exposure locked, so the comparison measures the rendering, not the eye's history
                got = h.call('exposure', value=args.exposure)
                print('exposure forced to %s: camera exposure %s' % (args.exposure, got.get('cameraExposure')))
                h.wait(seconds=2)
            if args.ray_frame:
                # WP8 (a test hook): the still's first frame traced at this ray frame number in every run (the
                # seed of all the rays' random numbers; counted from 0 at each fresh bridge), the histories dropped there
                got = h.call('rayframe', value=args.ray_frame)
                print('still rays from frame %s' % got.get('rayFrame'))
            if args.still_at:
                # WP8: the still begun at the same frame in every run (the rays' random numbers follow the frame number). The bot
                # sets both first (it records the values to put back at bye: off), then the stage switches it on at that frame
                h.set('Look', 'Converged still: frames', str(args.frames))
                h.set('Look', 'Converged still', 'false')
                begun = request(folder, 'stage', {'id': 'stillat', 'stillAt': args.still_at, 'frames': args.frames}, timeout=1800)
                print('still begun at frame %s' % begun['frame'])
            else:
                h.set('Look', 'Converged still: frames', str(args.frames))
                h.set('Look', 'Converged still', 'true')
            summed = request(folder, 'stage', {'id': 'still', 'waitStill': args.frames, 'timeout': args.still_wait})
            print('still: %s of %s frames in %.1f s' % (summed['summed'], summed['wanted'], summed['seconds']))
            t = time.time()
            shot = h.shots('ref', shots='default', portraits='', holdeye=1, steady=2)
            times['shot'] = time.time() - t
            _memory(session, times, 'shot')
            pictures = [p for p in shot['pictures'] if p.endswith('.png')]
            from kksbot import look
            loc = h.locate(who=0, bones=look.BONES)
            for p in pictures:
                with open(os.path.join(folder, os.path.splitext(p)[0] + '_locate.json'), 'w', encoding='utf-8') as f:
                    json.dump(loc, f, ensure_ascii=False, indent=1)
            t = time.time()
            # 2026-11-17: the full dump of a big scene took 7 min (renderers: 33 characters, 6293
            # items); light leaves out the renderers and the textures, none skips the dump
            payload = {'id': 'ref', 'out': os.path.join(folder, 'probe_dump'), 'thumb': 64, 'maxSeconds': 120}
            if args.dump == 'light':
                payload['sections'] = ['engine', 'plugins', 'configs', 'cameras', 'lights', 'environment', 'globals', 'characters', 'game']
            dump = request(folder, 'request', payload, timeout=900) if args.dump != 'none' else {'files': [], 'seconds': 0}
            # the memory account at the shot (multi-instance work: what the process's memory and video memory go to)
            try:
                request(folder, 'request', {'id': 'memory', 'out': os.path.join(folder, 'probe_memory'), 'sections': ['memory']}, timeout=300)
            except Exception as e:  # noqa: BLE001 - an older probe: go on
                print('memory: not read (%s)' % e)
            times['probe'] = time.time() - t
            print('probe: %s in %.1f s' % (dump['files'], dump['seconds']))
            h.set('Look', 'Converged still', 'false')
            request(folder, 'stage', {'id': 'release', 'hold': False})
            h.restore()
    finally:
        session.close()
    times['total'] = time.time() - t0
    if getattr(session, 'times', None):
        times['instance'] = session.times
    with open(os.path.join(folder, 'shot_times.json'), 'w', encoding='utf-8') as f:
        json.dump(times, f, indent=1)
    return [os.path.join(folder, p) for p in pictures], times


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument('--runs', type=int, default=2)
    ap.add_argument('--name', default='freeh_vulpi')
    ap.add_argument('--frames', type=int, default=256)
    # WP8 8b (2026-11-17, settle_curve.py): stills after 0 - 2400 frames of settling differed from the 2400-frame one by
    # 1.06 - 1.49 (p99 2 - 3) on the same view and 0.79 - 1.27 after a camera cut, inside the run-to-run noise (0.97 - 1.89):
    # 300 frames instead of 1200. The scene's own settle stays 10 s: at 3 s one run in three caught the H scene's start in
    # another moment (the heroine elsewhere, mean 6.95)
    ap.add_argument('--settle-frames', type=int, default=300, help='frames after the hold before the still')
    ap.add_argument('--scene-settle', type=float, default=10, help="s the bot's hscene waits after the scene (free H)")
    ap.add_argument('--settle', type=float, default=20.0, help='s after the hold before the still (bones, eye adaptation)')
    ap.add_argument('--still-wait', type=float, default=300.0, help='s at most for the converged still to sum its frames')
    ap.add_argument('--pose-time', type=float, default=0.3, help='the animators\' normalised time held')
    ap.add_argument('--game', default=kks_paths.game())
    ap.add_argument('--checkout', default=ROOT, help='whose bin (mod + bot) is installed (default: this checkout)')
    ap.add_argument('--no-install', action='store_true')
    ap.add_argument('--exposure', default='3.4',
                    help='the eye exposure forced for the shot (bot exposure; 0 = the eye adapts; auto = the first run adapts and '
                         'measures it, later runs and the instance (from the floor) force that). 3.4: what the free-H shot adapts to')
    ap.add_argument('--ray-frame', type=int, default=4096,
                    help='the converged still traced from this ray frame number in every run (bot rayframe; 0: as it comes; WP8)')
    ap.add_argument('--still-at', type=int, default=0,
                    help='begin the converged still at this frame number in every run (0: when the script gets there; WP8)')
    ap.add_argument('--pool', choices=['use'], help='with --instance: take the instance waiting in the warm pool (pool.py) if one waits (WP8 8c)')
    ap.add_argument('--size', help='with --instance: the window size, e.g. 1920x1080 (1920 wide or less: no MSAA, as run_jobs -Fast)')
    ap.add_argument('--dump', choices=['full', 'light', 'none'], default='full',
                    help='the probe dump after the shot: full; light (no renderers, no textures: big scenes, timing runs); none')
    ap.add_argument('--fps', type=int, default=0, help='cap the frame rate from the hold on (WP8: a single run at the rate of two sharing the card)')
    ap.add_argument('--scene', default='freeh', choices=['freeh', 'minshuku', 'studio'],
                    help='freeh: the free-H room; minshuku: the main game street (WP6); studio: a studio scene file (WP7, heavy)')
    ap.add_argument('--studio-scene', default='Official/koikatu_cs0005956.png', help='studio: the scene file (UserData/Studio/scene/...)')
    ap.add_argument('--count', type=int, default=1, help='minshuku: characters (1 or 17; over 2 the game runs are heavy)')
    ap.add_argument('--pin', default=os.path.join(HERE, 'pins', 'freeh_vulpi_20261117.json'),
                    help='a probe dump configs.json: the bridge settings set to it before the shot')
    ap.add_argument('--floor-with', help='an earlier run folder: the floor taken between it and the first run here')
    ap.add_argument('--instance', help='run in this standalone renderer instance instead of the test copy (WP3)')
    ap.add_argument('--floor', help='with --instance: the floor.json of the game reference, for the verdict')
    ap.add_argument('--against', help='with --instance: the game reference run folder (picture, probe_dump) to compare with')
    args = ap.parse_args()
    stamp = time.strftime('%Y%m%d_%H%M%S')
    if args.instance:
        compare_instance(args, stamp)
        return
    base = os.path.join(ROOT, 'renders', 'standalone_ref', args.name)
    os.makedirs(base, exist_ok=True)
    runs = []
    for n in range(1, args.runs + 1):
        folder = os.path.join(base, '%s_run%d' % (stamp, n))
        pictures, times = one_run(folder, args)
        print('run %d: %s %s' % (n, pictures, {k: (round(v, 1) if isinstance(v, float) else v) for k, v in times.items()}))
        runs.append((folder, pictures))
    if args.floor_with:
        earlier = [os.path.join(args.floor_with, p) for p in os.listdir(args.floor_with) if p.endswith('_default.png')]
        runs.insert(0, (args.floor_with, earlier))
    if len(runs) >= 2 and runs[0][1] and runs[1][1]:
        a, b = runs[0][1][0], runs[1][1][0]
        floor = parity.picture_diff(a, b)
        floor['runs'] = [runs[0][0], runs[1][0]]
        floor['exposure'] = args.exposure
        floor['scene'] = {'scene': args.scene, 'count': args.count}
        with open(os.path.join(base, stamp + '_floor.json'), 'w', encoding='utf-8') as f:
            json.dump(floor, f, indent=1, ensure_ascii=False)
        print('floor: mean %.3f p99 %.2f max %.0f skin dE %s exposure %s stops' % (
            floor['mean'], floor['p99'], floor['max'], floor.get('skin_de'), floor.get('exposure_stops')))
        da, db = os.path.join(runs[0][0], 'probe_dump'), os.path.join(runs[1][0], 'probe_dump')
        if os.path.isdir(da) and os.path.isdir(db):
            r = parity.compare_dumps(parity.load_dump(da), parity.load_dump(db), parity.load_allow(os.path.join(HERE, 'parity_allow.json')))
            with open(os.path.join(base, stamp + '_l1.json'), 'w', encoding='utf-8') as f:
                json.dump(r, f, indent=1, ensure_ascii=False)
            print('game vs game, L1: %d differences in %d parts (%s_l1.json)' % (r['differences'], len(r['parts']), stamp))
    print(base)


def compare_instance(args, stamp):
    """WP3: the same shot in an instance, compared with a game run: L1 (dumps) and L2 (pictures) against the floor"""
    base = os.path.join(ROOT, 'renders', 'kksr', args.name)
    os.makedirs(base, exist_ok=True)
    folder = os.path.join(base, stamp + '_instance')
    if args.exposure == 'auto' and args.floor:
        with open(args.floor, encoding='utf-8') as f:
            args.exposure = json.load(f).get('exposure', 'auto')
    pictures, times = one_run(folder, args, instance=args.instance)
    print('instance: %s %s' % (pictures, json.dumps(times)))
    if not args.against:
        return
    game_pics = [os.path.join(args.against, p) for p in os.listdir(args.against) if p.endswith('_default.png')]
    report = {'times': times}
    if pictures and game_pics:
        d = parity.picture_diff(game_pics[0], pictures[0])
        if args.floor:
            with open(args.floor, encoding='utf-8') as f:
                d['judgement'] = parity.judge(d, json.load(f))
        report['l2'] = d
        print('L2: mean %.3f p99 %.2f max %.0f skin dE %s exposure %s stops; %s' % (
            d['mean'], d['p99'], d['max'], d.get('skin_de'), d.get('exposure_stops'),
            'PASS' if d.get('judgement', {}).get('passed') else ('FAIL' if 'judgement' in d else '(no floor)')))
    da, db = os.path.join(args.against, 'probe_dump'), os.path.join(folder, 'probe_dump')
    if os.path.isdir(da) and os.path.isdir(db):
        r = parity.compare_dumps(parity.load_dump(da), parity.load_dump(db), parity.load_allow(os.path.join(HERE, 'parity_allow.json')))
        report['l1'] = {k: r[k] for k in ('differences', 'allowed', 'parts')}
        with open(os.path.join(base, stamp + '_l1.json'), 'w', encoding='utf-8') as f:
            json.dump(r, f, indent=1, ensure_ascii=False)
        parity._print_l1(r, limit=30)
    with open(os.path.join(base, stamp + '_report.json'), 'w', encoding='utf-8') as f:
        json.dump(report, f, indent=1, ensure_ascii=False)
    print(base)


if __name__ == '__main__':
    main()
