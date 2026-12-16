"""H: the semen (ejaculation) experiment through the bot API (kksbot.h.HBot; docs/bot_h). Replaces semen_test.ps1 (kept until
the skin line's branch has the API).

The liquid line's test jet (Liquid|Test emitter: 4 mL/s for 0.5 s = 2 mL, 1.5 m/s, 3 degrees, from 15 cm straight above in
world axes) lands on each region of a heroine lying on her back (aibu, night lamp, nude), one H scene per region (no liquid
left from the last). Each region is one burst from the moment the jet starts:
    high speed:   0.1 - 0.5 s every 0.1 s, then 0.75, 1, 1.5, 2, 3 s
    steady state: 5, 10, 15, 20 s
1920x1080, in game time (the liquid simulation's clock). The liquid's statistics at each frame: from the burst's record
(<job>_<label>_burst.json, the plugins' BotStats) when the liquid system gives them, else from game.log next to the frame
marks as before -> semen_moments.csv (every moment), semen_steady.txt (the steady ones).

    python tools/rtbot/scripts_h/semen_test.py                               # the five regions
    python tools/rtbot/scripts_h/semen_test.py --regions belly vulva --compare  # also with [Skin] Liquid layer with its surfaces off
    python tools/rtbot/scripts_h/semen_test.py --tag gel --liquid semen.thin --set "Liquid|Test emitter speed (m per s)|0.3"
    python tools/rtbot/scripts_h/semen_test.py --regions belly --tag ampm_on --frametimes 8 --set "Liquid|Adaptive MPM for semen|true"
                                                                             # + frame times while a 3 s jet pours and settles
    python tools/rtbot/scripts_h/semen_test.py --regions breast --tag jitter --jitter --set "Liquid|Adaptive MPM for semen|true"
                                                                             # + does a transparent drawn after the liquid keep
                                                                             #   super resolution's jitter (jitter_regions.py)
    python tools/rtbot/scripts_h/semen_test.py --regions belly --tag ampm_move --pose sonyu/1 --hmotion WLoop@0.5 --set "Liquid|Adaptive MPM for semen|true"
                                                                             # the jet onto a body in motion (thrusting)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import csv
import glob
import json
import math
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

# where the jet lands (its bone, the offset from it in world axes, m) and the camera (bodyviews=)
WHERE = {
    'nipple': ('cf_j_bnip02_L', '0 0.15 0', 'cf_j_bnip02_L@0.25@-50@40'),
    'areola': ('cf_j_bnip02_L', '0.015 0.15 0', 'cf_j_bnip02_L@0.25@-50@40'),
    'breast': ('cf_s_bust02_L', '0 0.15 0', 'cf_s_bust02_L@0.35@-50@35'),
    'belly': ('cf_j_spine01', '0 0.15 0', 'cf_j_spine01@0.4@-45@40'),
    'vulva': ('cf_j_kokan', '0 0.15 0', 'cf_j_kokan@0.3@-40@45'),
    'face': ('cf_j_head', '0 0.15 0', 'cf_j_head@0.4@0@40'),
    # onto the top of her breast while she stands, seen from her side: what runs down it and hangs from the nipple
    'breast_top': ('cf_s_bust02_L', '0 0.12 0', 'cf_s_bust02_L@0.35@-80@5'),
    # the floor beside her (floor_spot: placed when the scene is loaded): from 30 cm onto what she lies on, half a metre
    # out from her body's middle line (2026-11-13: the check that liquid falling onto a floor stays on it)
    'floor': ('cf_j_spine01', None, None),
}
# regions in a position of their own: (the region it copies, pose, hmotion). belly_move: the jet onto her belly in the
# open-legged missionary with the thrusting loop held - a body in motion (2026-11-13, AMPM's merge checks)
MOVING = {
    'belly_move': ('belly', 'sonyu/1', 'WLoop@0.5'),
    'finish': ('belly', 'sonyu/1', ''),
    'finish_move': ('belly', 'sonyu/1', ''),
    # the game's own finish in paizuri with the mouth (houshi 15, as the user plays it): its spurts go up from about 0.45 m,
    # onto her face and hair (2026-11-14, a live test: a dark smudge on her hair after it)
    'facial': ('face', 'houshi/15', ''),
    # (2026-11-14: the strings too, as when it drips from a nipple) standing (aibu 0): the jet onto the top
    # of her breast, the liquid running down it and hanging from the nipple; a long --times to see the string form and part
    'drip': ('breast_top', 'aibu/0/kha_f_00', ''),
}
# the game's own finish instead of the test jet (2026-11-13, a live test: the first spurts semen.thin on the particle
# layers, which make the films, then semen on AMPM): the male drawn as the game's silhouette (its emitter follows his
# animation), a burst from the moment of the finish; finish_move then holds the thrusting loop and bursts again (held
# through the finish it would cancel the finish's own animation)
FINISH = {'finish', 'finish_move', 'facial'}


def floor_spot(h, bone, out=0.5, drop=0.30):
    """The floor region's jet and camera: the spot half a metre out from her middle line (square to her length, eyes to
    the bone), at her root's height (what she lies on); the jet's offset from the bone in world axes, and a views= camera
    from beyond the spot and above it, her body behind it."""
    loc = h.locate(0, bones=(bone,))
    eyes, root = loc['eyes'], loc['root']
    spot = (loc.get('bones') or {}).get(bone) or eyes
    ax, az = eyes[0] - spot[0], eyes[2] - spot[2]
    n = math.hypot(ax, az) or 1.0
    side = (-az / n, ax / n)
    land = (spot[0] + out * side[0], root[1], spot[2] + out * side[1])
    offset = '%.4f %.4f %.4f' % (land[0] - spot[0], land[1] + drop - spot[1], land[2] - spot[2])
    camera = (land[0] + 0.35 * side[0], land[1] + 0.45, land[2] + 0.35 * side[1])
    view = 'floorview:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (camera + (land[0] - 0.1 * side[0], land[1], land[2] - 0.1 * side[1]))
    print('floor: lands at (%.3f, %.3f, %.3f), the jet %.2f m over it' % (land + (drop,)))
    return offset, view


def game_folder():
    path = os.path.join(ROOT, 'local.game.txt')
    if os.path.exists(path):
        with open(path, encoding='utf-8-sig') as f:
            return f.readline().strip()
    return kks_paths.game()


def default_heroine(game):
    found = glob.glob(os.path.join(game, 'UserData', 'chara', 'female', '**', 'Vulpisfoglia.png'), recursive=True)
    if not found:
        raise SystemExit('Vulpisfoglia.png not found under ' + game + ': give --heroine')
    return found[0]


def stats_from_records(folder):
    """{job: [(t, stats), ...]} from the bursts' records, where the liquid gives statistics."""
    out = {}
    for path in glob.glob(os.path.join(folder, '*_burst.json')):
        with open(path, encoding='utf-8') as f:
            r = json.load(f)
        for frame in r.get('frames', []):
            numbers = {}
            for source in (frame.get('stats') or {}).values():
                if isinstance(source, dict):
                    numbers.update(source)
            if any(k.lower().startswith('liquid') for k in numbers):
                out.setdefault(r['job'], []).append((frame['gameTime'], numbers))
    return out


def stats_from_log(log):
    """[{Job, T, ...}] from game.log: the first "Liquid: ..." line after each bot frame mark (semen_test.ps1's reading)."""
    def num(line, pattern):
        m = re.search(pattern, line)
        return float(m.group(1)) if m else None
    rows, pending, box = [], [], ''
    with open(log, encoding='utf-8', errors='replace') as f:
        for line in f:
            m = re.search(r'render bot: (\S+): burst (\S+): frame at ([\d.]+) s \(game time\)', line)
            if m:
                pending.append((m.group(1), float(m.group(3))))
                continue
            m = re.search(r'\] Liquid: (\d+) particles \((\d+) free, (\d+) on surfaces\)', line)
            # (2026-11-17) with AMPM on the coarse layer's line reads 0 particles: it leaves the burst to AMPM's line below
            if pending and m and int(m.group(1)) > 0:
                for job, t in pending:
                    rows.append({
                        'Job': job, 'T': t, 'Particles': int(m.group(1)), 'Free': int(m.group(2)), 'OnSurfaces': int(m.group(3)),
                        'AtlasColumns': num(line, r'on the atlas (\d+) columns'), 'MeanHeightMm': num(line, r'mean height ([\d.]+) mm'),
                        'MeanSpeedMmS': num(line, r'mean speed ([\d.]+) mm/s'), 'FastestMS': num(line, r'fastest ([\d.]+) m/s'),
                        'LeftSurfaces': num(line, r'(\d+) left surfaces'), 'EmittedMl': num(line, r'emitted ([\d.]+) mL'),
                        'ParticlesMl': num(line, r'= particles ([\d.]+)'), 'FilmsMl': num(line, r'\+ films ([\d.]+)'),
                        'ResidueMl': num(line, r'\+ residue ([\d.]+)'), 'LostMl': num(line, r'\+ lost ([\d.]+)'),
                        'UnaccountedPct': num(line, r'unaccounted [-\d.]+, ([-\d.]+) %'), 'SimulatedS': num(line, r'simulated ([\d.]+) s'),
                    })
                pending = []
                continue
            # (2026-11-17) AMPM's own line (the semen with AMPM on): its particles, their volume, the fastest, the simulated
            # time, the particles gone and the volume lost past its box's faces (the table read all zeros)
            # (2026-11-17) the box's line comes just before it (the films, the lost past the faces): kept for it
            if 'liquid: AMPM past its box:' in line:
                box = line
                continue
            m = re.search(r'liquid: AMPM (\d+) particles \(([\d.]+) mL', line)
            if m and box:
                line = line + ' ' + box
                box = ''
            if pending and m:
                for job, t in pending:
                    rows.append({
                        'Job': job, 'T': t, 'Particles': int(m.group(1)), 'Free': None, 'OnSurfaces': None, 'AtlasColumns': None,
                        'MeanHeightMm': None, 'MeanSpeedMmS': None, 'FastestMS': num(line, r'fastest ([\d.e+]+) m/s'),
                        'LeftSurfaces': None, 'EmittedMl': None, 'ParticlesMl': float(m.group(2)),
                        # the atlas' films and residue (the films of the liquid that left the box among them); in a log from
                        # before the line carried them, the volume AMPM handed on as film
                        'FilmsMl': num(line, r'holds ([\d.]+) mL of film') if 'holds' in line else num(line, r'([\d.]+) mL handed on as film'),
                        'ResidueMl': num(line, r'([\d.]+) mL residue'),
                        'LostMl': num(line, r'([\d.]+) mL lost past its faces'), 'UnaccountedPct': None,
                        'SimulatedS': num(line, r'simulated ([\d.]+) s'), 'Gone': num(line, r'(\d+) gone'),
                    })
                pending = []
    return rows


# --jitter (the DLSS bot line's method, 2026-11-13): under super resolution every frame is drawn with a different sub-pixel
# jitter, so a still scene shifts a fraction of a pixel from frame to frame in the upscaler's input; what is drawn with the
# unjittered projection stays put. Bursts one frame apart (capture_fps 30) of a view with a shoulder (opaque, surely jittered)
# and front hair (queue 2850: drawn after the liquid composite at BeforeForwardAlpha, under the camera matrices its command
# buffer restores) let jitter_regions.py in the DLSS line's notes compare the two shift series directly.
# (burst name, super resolution, debug jitter flip): 32 = no hand-over, the upscaler's input itself, stretched; + 1024 =
# RayProjection gives back the plain projection, so the composite's restore is unjittered again as before 05cf8d5 - the
# control for that fix in the same game, no second build; native = the floor of the hair's own sway
JITTER_RUNS = (('jr_dlss', 'Dlss', 32), ('jr_dlss_old', 'Dlss', 32 | 1024), ('jr_native', 'Off', 0))


def jitter_bursts(h, job, bone):
    """The three bursts from one still camera: from the side and above, the body's axis (eyes to the jet's bone) across the
    picture, so the front hair, a shoulder and the liquid are all in view (the composite has liquid to draw)."""
    loc = h.locate(0, bones=(bone,))
    eyes = loc['eyes']
    spot = (loc.get('bones') or {}).get(bone) or eyes
    target = [(e + s) * 0.5 for e, s in zip(eyes, spot)]
    ax, az = eyes[0] - spot[0], eyes[2] - spot[2]
    n = math.hypot(ax, az) or 1.0
    side = (-az / n, ax / n)
    camera = (target[0] + 0.55 * side[0], target[1] + 0.65, target[2] + 0.55 * side[1])
    view = 'jframe:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (camera + tuple(target))
    h.shots(job + '_jframe', shots='bodyonly', bodyviews='', portraits='', views=view, holdeye=True, pershot=1)
    names = []
    try:
        for name, upscale, flip in JITTER_RUNS:
            h.set('Performance', 'Super resolution', upscale)
            h.set('Performance', 'Super resolution quality', 'Quality')
            h.set('Performance', 'Debug super resolution jitter flip', str(flip))
            h.capture_fps(30)
            burst = job + '_' + name
            # from half a second on: the upscaler's change of resolution and its history settled
            h.burst_start(burst, times='0.5-1/0.0333', size='3840x2160')
            h.burst_wait()
            names.append(burst)
    finally:
        h.capture_fps(0)
    return names


# --debugviews: (name, (section, key, value, value after))
DEBUG_VIEWS = [
    ('thickness', ('Liquid', 'Surface terms', 'Thickness', 'All')),
    ('normals', ('Liquid', 'Surface terms', 'Normals', 'All')),
    ('lieson', ('Liquid', 'Surface terms', 'LiesOn', 'All')),
    ('behind', ('Liquid', 'Surface terms', 'Behind', 'All')),
    ('types', ('Skin', 'Debug view', '15', '0')),
    ('lights', ('Skin', 'Debug view', '17', '0')),
    ('around', ('Skin', 'Debug view', '18', '0')),
]


def main():
    p = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    p.add_argument('--regions', nargs='+', choices=sorted(WHERE) + sorted(MOVING), default=['nipple', 'areola', 'breast', 'belly', 'vulva'])
    p.add_argument('--compare', action='store_true', help='each region also with [Skin] Liquid layer with its surfaces off')
    p.add_argument('--tag', default='test')
    p.add_argument('--liquid', default='semen')
    p.add_argument('--times', default='0.1-0.5/0.1,0.75,1,1.5,2,3,5,10,15,20')
    p.add_argument('--steady', nargs='+', type=float, default=[5, 10, 15, 20])
    p.add_argument('--heroine', default='')
    p.add_argument('--set', default='', help='more settings, "Section|Key|value ; ..." (body-fluid ones go through set_fluid)')
    p.add_argument('--foreground', action='store_true')
    p.add_argument('--install', action='store_true', help='install the checkout\'s built plugin and bot under the lock first')
    p.add_argument('--frametimes', type=float, default=0.0,
                   help='after each burst: the jet once more (--frames-pour s) and every frame\'s time for this many seconds while '
                        'it pours and settles (the game.log "frametimes [<job>_frames]" line): the cost of the liquid solver, e.g. '
                        '[Liquid] Adaptive MPM for semen on against off')
    p.add_argument('--frames-pour', type=float, default=3.0, help='the jet\'s duration for --frametimes, s (4 mL/s)')
    p.add_argument('--pose', default='aibu/1/kha_f_01',
                   help='the H position (docs/bot_h): lying on her back by default; sonyu/1 with --hmotion for a body in motion')
    p.add_argument('--hmotion', default='',
                   help='the motion held through the job, "<state>[@<speed 0-1>]", e.g. WLoop@0.5 (thrusting): does the liquid '
                        'stay on a moving body')
    p.add_argument('--views', default='',
                   help='more still views of each region after its bursts, "@<distance>@<yaw>@<pitch>;..." from its bone')
    p.add_argument('--dlss', action='store_true',
                   help='the session under DLSS Quality from its start (with --jitter: switching to it mid-run restarts ray '
                        'tracing to load Streamline, and the restart clears the liquid)')
    p.add_argument('--load', choices=['light', 'heavy'], default='light',
                   help='the load of the run (docs/bot/双实例.md): light runs in pairs, one per test copy; heavy with --frametimes')
    p.add_argument('--outfit', type=int, default=1, help='the outfit of the heroine (1: the bikini)')
    p.add_argument('--dressed', action='store_true', help='in her clothes (as the H scene has them), not nude: liquid on and under cloth')
    p.add_argument('--debugviews', action='store_true',
                   help='after the views of a finish region: its first view again under each liquid debug view (thickness, normals, '
                        'where it lies, the picture behind it, the liquids by type, the light on it), the same frame for all')
    p.add_argument('--roomdebug', default='',
                   help='after the views of a finish region: its first view again under these room and character debug views '
                        '(_KKSU_RoomDebug, comma-separated, e.g. 14,1,3: the diffuse colour, the light around, the first light\'s '
                        'visibility; docs/ARCHITECTURE.md), the same frame for all: what darkens a wet lock of hair')
    p.add_argument('--jitter', nargs='*', default=None,
                   help='after each region (or the regions named after it): three bursts one frame apart (DLSS; DLSS with the liquid composite\'s camera restore '
                        'unjittered again; native) of a view with a shoulder and front hair, for jitter_regions.py')
    a = p.parse_args()
    game = game_folder()
    heroine = a.heroine or default_heroine(game)
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_semen_' + a.tag)
    # the run's load (docs/bot/双实例.md): one heroine in an H room, no timing - light by default, whichever test copy is free
    session = Session(folder=folder, foreground=a.foreground, install=a.install, idle=300, dlss=True if a.dlss else None,
                      load=a.load, any_copy=a.load == 'light')
    print('semen test:', ', '.join(a.regions), '(with the old optics too)' if a.compare else '', a.liquid, '->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='semen_test') as h:
            for region in a.regions:
                base, pose, hmotion = MOVING.get(region, (region, a.pose, a.hmotion))
                bone, offset, view = WHERE[base]
                for surfaces in ([True, False] if a.compare else [True]):
                    job = 'semen_%s_%s%s' % (a.tag, region, '' if surfaces else '_old')
                    extra = {'hmotion': hmotion} if hmotion else {}
                    if region in FINISH:
                        extra['malesilhouette'] = 0.69
                    h.hscene(job, heroine=heroine, outfit=a.outfit, nude=not a.dressed, timezone=3, pose=pose, settle=8, **extra)
                    h.set('Skin', 'Debug view', '0')
                    h.set('Skin', 'Liquid layer with its surfaces', 'true' if surfaces else 'false')
                    h.set('Liquid', 'Statistics every (s)', '0.5')
                    cam = {'bodyviews': view}
                    if base == 'floor':
                        offset, floorview = floor_spot(h, bone)
                        cam = {'bodyviews': '', 'views': floorview}
                    for key, value in (('Test emitter', 'false'), ('Test emitter bone', bone), ('Test emitter space', 'WorldAxes'),
                                       ('Test emitter offset', offset), ('Test emitter direction', '0 -1 0'),
                                       ('Test emitter rate (litres per second)', '0.004'), ('Test emitter speed (m per s)', '1.5'),
                                       ('Test emitter spread (degrees)', '3'), ('Test emitter liquid', a.liquid),
                                       ('Test emitter duration (s)', '0.5')):
                        h.set_fluid('Liquid', key, value)
                    for one in [x.strip() for x in a.set.split(';') if x.strip()]:
                        section, key, value = [x.strip() for x in one.split('|', 2)]
                        try:
                            h.set_fluid(section, key, value)
                        except Exception:
                            h.set(section, key, value)
                    if region in FINISH:
                        # from above her belly: in sonyu/1 her raised thigh hides it from the belly region's own view
                        cam = {'bodyviews': bone + '@0.45@-20@65'}
                        if region == 'facial':
                            cam = {'bodyviews': bone + '@0.4@0@40'}
                        h.shots(job + '_frame', shots='bodyonly', holdeye=True, pershot=1, **cam)
                        h.burst_start(job + '_finish', times=a.times, size='1920x1080')
                        h.finish()
                        h.burst_wait()
                        if region == 'finish_move':
                            h.motion('WLoop@0.5')
                            h.burst_start(job + '_moving', times='0.2-4/0.2', size='1920x1080')
                            h.burst_wait()
                            h.motion('')
                        for i, spec in enumerate([x.strip() for x in a.views.split(';') if x.strip()]):
                            h.shots(job + '_view%d' % i, shots='bodyonly', bodyviews=bone + spec, holdeye=True, pershot=1)
                        specs = [x.strip() for x in a.views.split(';') if x.strip()]
                        if a.debugviews and specs:
                            # which layer draws what (2026-11-14: sticker-edged white patches, grey blocks inside them)
                            for name, (section, key, value, back) in DEBUG_VIEWS:
                                h.set(section, key, value)
                                h.shots(job + '_dbg_' + name, shots='bodyonly', bodyviews=bone + specs[0], holdeye=True, pershot=1)
                                h.set(section, key, back)
                        if a.roomdebug and specs:
                            h.shots(job + '_room', shots='bodyonly', bodyviews=bone + specs[0], holdeye=True, pershot=1,
                                    debugshot='*', debugviews=a.roomdebug)
                        print(job, 'finish bursts')
                        h.restore()
                        continue
                    r = h.shots(job, shots='bodyonly', holdeye=True, pershot=1, sweepburst=True, burstonly=True,
                                burstsize='1920x1080', bursttimes=a.times, sweep='Liquid|Test emitter|true', **cam)
                    print(job, len(r['pictures']), 'frames')
                    if a.frametimes > 0:
                        # the jet again, longer, and the frames' times from just after it starts (the pour, then the
                        # liquid settling): one picture after them
                        h.set_fluid('Liquid', 'Test emitter duration (s)', '%g' % a.frames_pour)
                        h.set_fluid('Liquid', 'Test emitter', 'false')
                        h.set_fluid('Liquid', 'Test emitter', 'true')
                        h.shots(job + '_frames', shots='bodyonly', holdeye=True, pershot=1, frametimes='%g' % a.frametimes, **cam)
                        print(job + '_frames: frame times in game.log ("frametimes [%s_frames]")' % job)
                    # --jitter alone: after every region; --jitter breast: after those only
                    if a.jitter is not None and (not a.jitter or region in a.jitter):
                        for burst in jitter_bursts(h, job, bone):
                            print(burst + ': jitter_regions.py <session folder> ' + burst + ' <skin box> <hair box>')
                    h.restore()
    finally:
        session.close()
    # the liquid's statistics at each frame
    by_record = stats_from_records(folder)
    rows = []
    if by_record:
        for job, frames in sorted(by_record.items()):
            for t, numbers in frames:
                rows.append(dict({'Job': job, 'T': t}, **numbers))
    elif os.path.exists(os.path.join(folder, 'game.log')):
        rows = stats_from_log(os.path.join(folder, 'game.log'))
    if not rows:
        print('no liquid statistics (neither in the bursts\' records nor next to frame marks in game.log)')
        return 0
    keys = []
    for r in rows:
        keys += [k for k in r if k not in keys]
    with open(os.path.join(folder, 'semen_moments.csv'), 'w', newline='', encoding='utf-8') as f:
        w = csv.DictWriter(f, fieldnames=keys)
        w.writeheader()
        w.writerows(rows)
    lines = ['steady state, %s (2 mL test jet): the liquid at each moment' % a.liquid]
    for job in sorted({r['Job'] for r in rows}):
        mine = [r for r in rows if r['Job'] == job]
        for t in a.steady:
            best = min(mine, key=lambda r: abs(r['T'] - t))
            if abs(best['T'] - t) < 0.5:
                lines.append('  '.join('%s=%s' % (k, best.get(k)) for k in keys))
    with open(os.path.join(folder, 'semen_steady.txt'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print('\n'.join(lines))
    print('moments:', os.path.join(folder, 'semen_moments.csv'))
    return 0


if __name__ == '__main__':
    sys.exit(main())
