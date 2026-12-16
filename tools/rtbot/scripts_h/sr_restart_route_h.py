"""DLSS through every bridge restart, on the route of a live test (2026-11-13 evening, kp/reports/live_20261113_2041).

With [General] Keep ray tracing across map changes off, the native bridge starts afresh at every map change. In that
session Streamline came up at the first four starts; at the fifth, slShutdown crashed inside Streamline (sl.common.dll, the
same place as in every minidump Streamline wrote since 11-11), slInit failed from then on, and the picture stayed an
inner-size frame stretched to the screen ("the upscaler not ready") until the end of the session. Since then Streamline is
initialised once per process and never shut down; a restart frees only the old device's DLSS feature (native/Upscale.h).

This walks that route with DLSS Quality and the keep setting off: H in the minshuku room, then the main game with
seventeen characters through MinsyukuOutside, HotelOutside, HotelLobby, HotelOutside, Beach, LightHouse - twice by default,
so there are well over five bridge starts. Each stop: a group picture and 15 s of frame times. Afterwards the game's log is
read for every bridge start (did Streamline / DLSS come up, how long), every DLSS evaluation, the minidump message, device
losses, and the bridge's per-scene performance lines.

H in it, so it lives here (scripts_h) and uses HBot.

    python tools/rtbot/scripts_h/sr_restart_route_h.py --install [--laps 2] [--seconds 15]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import glob
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, HERE)
from kksbot import Session, bot_kwargs  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

HEROINE = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))
ROUTE = ['MinsyukuOutside', 'HotelOutside', 'HotelLobby', 'HotelOutside', 'Beach', 'LightHouse']

# what the log says about each bridge start and the upscaler
PATTERNS = [
    ('bridge ready', r'\] Ready at [\d.]+ s'),
    ('device: a new object', r'D3D12 device \S+,? (device \d+ )?\(a new object\)'),
    ('device: same object', r'D3D12 device \S+,? (device \d+ )?\(the same object'),
    ('Streamline initialised', r'Streamline initialised'),
    ('slInit failed', r'slInit failed'),
    ('slSetD3DDevice failed', r'slSetD3DDevice failed'),
    ('DLSS supported', r'DLSS supported on this GPU'),
    ('DLSS running', r'DLSS running \('),
    ('FSR running', r'FSR running \('),
    ('FSR context made', r'FSR context for'),
    ('FSR failed', r'ffxCreateContext failed|ffxDispatch failed|FSR not available'),
    ('DLSS not available', r'DLSS not available'),
    ('DLSS evaluation failed', r'DLSS evaluation failed'),
    ('NGX evaluate failed', r'NGX evaluate feature failed'),
    ('Streamline exception', r'Exception detected'),
    ('slFreeResources error', r'slFreeResources for the old device returned'),
    ('unavailable, native', r'cannot run in this session'),
    ('DLSS chosen, FSR instead', r'FSR \w+ upscales instead'),
    ('slow render events', r'slow render event'),
    ('device removed', r'D3D12 device removed'),
    ('bridge failed', r'The native bridge failed'),
]


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--laps', type=int, default=2)
    p.add_argument('--seconds', type=int, default=15)
    p.add_argument('--no-h', action='store_true', help='skip the H part')
    p.add_argument('--mode', choices=['dlss', 'fsr', 'native', 'dlss-chosen'], default='fsr',
                   help='the upscaler (dlss: Streamline loaded, the device held over every bridge start; '
                        'dlss-chosen picks DLSS as a player would, Streamline off: FSR must upscale in its place)')
    a = p.parse_args()
    upscale = {'dlss': 'Dlss', 'fsr': 'Fsr', 'native': 'Off', 'dlss-chosen': 'Dlss'}[a.mode]
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_sr_restart_route_' + a.mode)
    started = time.time()
    if a.mode in ('dlss', 'dlss-chosen'):
        os.environ['KKSRT_STREAMLINE'] = '1' if a.mode == 'dlss' else '0'  # 2026-12-12: on by default again; 0 turns it off
    session = Session(folder=folder, idle=900, install=a.install, upscale=upscale).start()
    members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(17)]
    stops = []
    try:
        with HBot(session=session, caps=['config'], name='sr_restart_route', **bot_kwargs()) as h:
            h.set('General', 'Keep ray tracing across map changes', 'false')
            h.set('Performance', 'Super resolution', upscale)
            h.set('Performance', 'Super resolution quality', 'Quality')
            if not a.no_h:
                t0 = time.time()
                h.hscene('route_h', heroine=HEROINE, outfit=1, mapmatch='MinsyukuMyroom', timezone=0, settle=12, ready=1)
                h.shots('route_h', shots='default', steady=5, frametimes=a.seconds)
                stops.append(('H MinsyukuMyroom', time.time() - t0))
            for lap in range(a.laps):
                for m in ROUTE:
                    t0 = time.time()
                    name = 'route_%d_%s' % (lap + 1, m)
                    h.scene(name, member=members, mapmatch=m, cycle='Daytime', settle=12)
                    h.shots(name, shots='group', groupviews='front', portraits='', steady=5, frametimes=a.seconds)
                    stops.append(('%d %s' % (lap + 1, m), time.time() - t0))
                    print('lap %d %s done (%.0f s)' % (lap + 1, m, time.time() - t0), flush=True)
            h.leave()
    finally:
        session.close()

    log = os.path.join(folder, 'game.log')
    if not os.path.exists(log):
        print('no game log')
        return 1
    lines = open(log, encoding='utf-8', errors='replace').read().splitlines()
    print('--- counts')
    from kksbot.losses import verdict
    print(verdict('\n'.join(lines)))
    for label, pattern in PATTERNS:
        print('%-24s %d' % (label, sum(1 for l in lines if re.search(pattern, l))))
    print('--- every bridge start: its init steps')
    for l in lines:
        if 'init steps (ms)' in l or 'slInit failed' in l or 'Exception detected' in l:
            print('  ' + l.split('] ', 1)[-1][:200])
    print('--- slow render events (by stage)')
    for l in [l for l in lines if 'slow render event' in l][:30]:
        print('  ' + l.split('] ', 1)[-1][:300])
    print('--- frame times per stop')
    for l in lines:
        m = re.search(r'frametimes \[[^\]]*\].*', l)
        if m:
            print('  ' + m.group(0)[:240])
    print('--- the bridge\'s scene performance lines')
    for l in lines:
        if re.search(r'Performance: scene .* over \d+ s', l):
            print('  ' + l.split('] ', 1)[-1][:300])
    for stop, seconds in stops:
        print('stop %s: %.0f s' % (stop, seconds))
    perf_report(lines, started)
    print(folder)
    return 0


def perf_report(lines, started):
    """The perf probe's CSV of this session: RT GPU and frame times per scene and upscale state, and (2026-11-13:
    the budget fell from 23.37 to 19.0 GB while the bridge lived) every change of the video memory budget beside
    the bridge starts (\"Ready at\" seconds, the same clock as the CSV's seconds column)."""
    import csv
    files = [f for f in glob.glob(kks_paths.game(r'BepInEx\KKS_RTBridge_perf\perf_*.csv')) if os.path.getmtime(f) >= started]
    if not files:
        print('no perf CSV from this session')
        return
    path = max(files, key=os.path.getmtime)
    rows = list(csv.DictReader(open(path, encoding='utf-8-sig', errors='replace')))
    print('--- %s: %d rows' % (os.path.basename(path), len(rows)))
    groups = {}
    for r in rows:
        if '+' not in r['scene'] and r['scene'] not in ('H',):
            continue
        groups.setdefault((r['scene'], r['upscale']), []).append(r)

    def med(values):
        values = sorted(values)
        return values[len(values) // 2] if values else float('nan')

    def fl(text):
        try:
            return float(text)
        except ValueError:
            return float('nan')
    for (scene, upscale), g in groups.items():
        rt = [fl(r['rt_gpu_ms']) for r in g if fl(r['rt_gpu_ms']) > 0.7]
        frame = [fl(r['frame_ms']) for r in g if fl(r['frame_ms']) == fl(r['frame_ms'])]
        vram = [fl(r['vram_used_mb']) for r in g if fl(r['vram_used_mb']) == fl(r['vram_used_mb'])]
        budget = [fl(r['vram_budget_mb']) for r in g if fl(r['vram_budget_mb']) == fl(r['vram_budget_mb'])]
        print('  %-28s %-34s n=%3d rt med %6.2f max %7.2f | frame med %7.2f | vram max %5.0f budget min %5.0f' % (
            scene, upscale, len(g), med(rt), max(rt) if rt else float('nan'), med(frame),
            max(vram) if vram else float('nan'), min(budget) if budget else float('nan')))
    readies = [float(m.group(1)) for l in lines for m in [re.search(r'\] Ready at ([\d.]+) s', l)] if m]
    print('--- budget changes over 500 MB (seconds; the nearest bridge start before it)')
    last = None
    for r in rows:
        try:
            b = float(r['vram_budget_mb'])
            s = float(r['seconds'])
        except ValueError:
            continue  # a row before the bridge measured anything
        if last is not None and abs(b - last) > 500:
            before = [x for x in readies if x <= s]
            print('  %7.1f s: %5.0f -> %5.0f MB (%s), scene %s, rt %s ms' % (
                s, last, b, ('%.1f s after the start at %.1f s' % (s - before[-1], before[-1])) if before else 'before any start',
                r['scene'], r['rt_gpu_ms']))
        last = b


if __name__ == '__main__':
    sys.exit(main())
