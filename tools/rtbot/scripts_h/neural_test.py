"""H: the neural MPM (RTMPM v0.1, tools/liquid_neural/rtmpm_sidecar.py) in the game's own finish, in the standalone renderer
(the liquid line, 2026-12-06; rendered in the standalone renderer's free H scene, with little video memory beside the user's
own game). The game must start with LIQUID_AMPM_NEURAL=1 in its environment (this script sets it for the instance it starts;
an instance already running without it is no good: run without KKSBOT_INSTANCE_KEEP).

One free H scene in the open-legged missionary (sonyu/1, the male as the game's silhouette: his emitters follow his
animation), the heroine nude; settled; her meshes exported as they stand ([Skin] Export the scene for the liquid line) for
the network's collision geometry (v0.1 takes still solids); the network's process started on that export (warmed up before
the game's liquid); the semen's adaptive MPM on (its worker talks to the process); a burst from the moment of the finish.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts_h/neural_test.py [--tag t1] [--times 0.1-12/0.1] [--heroine <card>]
        [--sidecar-args "--guard low"] [--fast]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import ctypes
import glob
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from semen_test import default_heroine, game_folder  # noqa: E402

VENV_PY = kks_paths.sibling(r'RTMPM\.venv\Scripts\python.exe')
SIDECAR = os.path.join(ROOT, 'tools', 'liquid_neural', 'rtmpm_sidecar.py')
SIDECAR_V2 = os.path.join(ROOT, 'tools', 'liquid_neural', 'rtmpm_sidecar_v2.py')  # (12-13: RTMPM v0.2, LiquidSession)


def gpu_priority(pid, cls):
    """A process's GPU scheduling priority class (D3DKMT: 0 idle .. 2 normal, 3 above normal, 4 high); the class read back"""
    from ctypes import wintypes
    k, g = ctypes.windll.kernel32, ctypes.windll.gdi32
    k.OpenProcess.restype = wintypes.HANDLE
    h = k.OpenProcess(0x0200 | 0x0400, False, int(pid))
    if not h:
        return None
    try:
        g.D3DKMTSetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.c_int]
        g.D3DKMTSetProcessSchedulingPriorityClass(h, cls)
        now = ctypes.c_int(-1)
        g.D3DKMTGetProcessSchedulingPriorityClass.argtypes = [wintypes.HANDLE, ctypes.POINTER(ctypes.c_int)]
        g.D3DKMTGetProcessSchedulingPriorityClass(h, ctypes.byref(now))
        return now.value
    finally:
        k.CloseHandle(h)


def video(folder, job, fps):
    """The burst's frames in time order as an mp4 (H.264, near lossless) in their folder."""
    import re
    import subprocess

    rx = re.compile(r'_(\d+\.\d+)s\.png$')
    fs = sorted((float(rx.search(f).group(1)), f) for f in glob.glob(os.path.join(folder, job + '*burst*_*s.png')) if rx.search(f))
    if not fs:
        raise RuntimeError('no frames of %s in %s' % (job, folder))
    lst = os.path.join(folder, job + '_frames.txt')
    with open(lst, 'w', encoding='utf-8') as o:
        for _, f in fs:
            o.write("file '%s'\nduration %.6f\n" % (f.replace('\\', '/'), 1.0 / fps))
    out = os.path.join(folder, job + '_%dfps.mp4' % fps)
    subprocess.run(['ffmpeg', '-y', '-loglevel', 'error', '-f', 'concat', '-safe', '0', '-i', lst, '-r', str(fps), '-c:v', 'libx264', '-crf', '16',
                    '-pix_fmt', 'yuv420p', out], check=True, creationflags=0x08000000)
    print('video: %s (%d frames, %.2f s at %d fps)' % (out, len(fs), len(fs) / fps, fps))
    return out


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='neural')
    p.add_argument('--times', default='0.1-12/0.1')
    p.add_argument('--terms', default='', help='after the burst, a still under each of these [Liquid] Surface terms (comma list: Thickness,Normals,LiesOn,BodyOnly,HighlightsOnly,Fresnel,Behind,NoHighlights ...) and one at Surface resolution Full: the optics loop\'s separate views')
    p.add_argument('--video-fps', type=int, default=60, help='the burst as a video at this rate: the game at Unity\'s fixed capture rate, a frame each 1/fps of game time, an mp4 beside the frames (12-13: motion is judged by eye from a 60 fps video); 0: the --times frames alone')
    p.add_argument('--heroine', default='')
    p.add_argument('--port', type=int, default=47613)
    p.add_argument('--sidecar-args', default='')
    p.add_argument('--view', default='cf_j_spine01@0.45@-20@65', help='bodyviews of the burst')
    p.add_argument('--far-views', default='', help='with --terms: the same held state from these bodyviews too (semicolon list), e.g. cf_j_spine01@1.2@-20@65;cf_j_spine01@0.9@-60@20')
    p.add_argument('--far-terms', default='LiesOn', help='the surface terms shot from each of --far-views beside the whole picture (comma list)')
    p.add_argument('--again', type=float, default=0, help='after the finish wait this many seconds, load the H scene anew and shoot the skin\'s liquid view: the dry traces kept across scenes')
    p.add_argument('--faithful', action='store_true', help='4K + MSAA (default: the fast tier, 1080p, less video memory)')
    p.add_argument('--day', action='store_true', help='after the finish: the liquid view in the H, in a main-game scene with her, and after the game\'s next day (the dry traces: kept, then gone)')
    p.add_argument('--set', default='', help='settings for the run, "Section|Key|value;..." (e.g. the semen volume)')
    p.add_argument('--timezone', type=int, default=3, help='the H scene\'s time of day as the bot takes it (3: the night the tests ran in so far)')
    p.add_argument('--outfit', type=int, default=1, help='her outfit (1: the bikini)')
    p.add_argument('--clothed', action='store_true', help='dressed (the liquid on her clothes: their wetting profiles)')
    p.add_argument('--pour', default='', help='after the finish, the test jet pours this liquid over her chest (e.g. water.sea)')
    p.add_argument('--debug-times', default='', help='after the burst, the same times again under each debug view (LiesOn, types)')
    p.add_argument('--polite', action='store_true', help='the network process below normal CPU priority (the user playing)')
    p.add_argument('--with-export', action='store_true', help='the network started on her export (the old way); default: no export, '
                   'the lattice round the first jet and the body from the game bricks alone (as the user plays)')
    p.add_argument('--gpu-class', type=int, default=-1, help='GPU scheduling class of the network process (3 above normal; -1 as started)')
    p.add_argument('--engine', choices=('v2', 'v1'), default='v2', help='v2: RTMPM v0.2 (the sparse model, moving solids native, '
                   '15.6 ms windows in batches; no export); v1: v0.1 (125 ms windows)')
    a = p.parse_args()
    if a.engine == 'v2' and a.with_export:
        raise SystemExit('--with-export is v0.1 only (v0.2 takes the body from the game bricks alone)')
    os.environ['LIQUID_AMPM_NEURAL'] = '127.0.0.1:%d' % a.port
    game = game_folder()
    heroine = a.heroine or default_heroine(game)
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_neural_' + a.tag)
    os.makedirs(folder, exist_ok=True)
    session = Session(folder=folder, idle=300, load='light', fast=not a.faithful)
    print('neural test ->', folder)
    session.start()
    side = None
    side_log = os.path.join(folder, 'sidecar.log')
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='neural_test') as h:
            job = 'neural_%s_finish' % a.tag
            h.hscene(job, heroine=heroine, outfit=a.outfit, nude=not a.clothed, timezone=a.timezone, pose='sonyu/1', settle=8, malesilhouette=0.69)
            h.set('Skin', 'Debug view', '0')
            h.set('Liquid', 'Statistics every (s)', '0.5')
            # (12-13: the instances are made with the liquid simulation off - only this line's own tests run it)
            h.set('Liquid', 'Liquid simulation', 'true')
            # her meshes as they stand, for the network's collision geometry
            inst = getattr(session, 'instance', None) or game
            exports = os.path.join(inst, 'UserData', 'kks_rt')
            before = set(glob.glob(os.path.join(exports, 'scene_export_*')))
            new = []
            if a.with_export:
                h.set('Skin', 'Export the scene for the liquid line', 'true')
            for _ in range(30 if a.with_export else 0):
                h.wait(1)
                new = sorted(set(glob.glob(os.path.join(exports, 'scene_export_*'))) - before)
                if new and os.path.exists(os.path.join(new[-1], 'scene.bin')):
                    break
            if a.with_export and not new:
                raise SystemExit('no scene export in %s (see the game log)' % exports)
            export = new[-1] if new else ''
            time.sleep(1.0)
            print('export:', export or '(none: the body from the game)')
            # the network's process on it (warmed up before it answers)
            out = open(os.path.join(folder, 'sidecar.out'), 'w', encoding='utf-8')
            env = dict(os.environ, PYTHONDONTWRITEBYTECODE='1', PYTHONUTF8='1', PYTHONIOENCODING='utf-8', TRITON_DEFAULT_FP_FUSION='1')
            cmd = [VENV_PY, '-I', SIDECAR_V2 if a.engine == 'v2' else SIDECAR] + (['--export', export] if export else []) + ['--port', str(a.port), '--log', side_log] + a.sidecar_args.split()
            side = subprocess.Popen(cmd, stdout=out, stderr=subprocess.STDOUT, env=env,
                                    # (normal CPU priority: below normal, the network's process lost the CPU to the game's
                                    # threads - its graph launches and the guard's host syncs - and ran half as fast, 12-06)
                                    # (CREATE_NO_WINDOW: no console window on the user's desktop)
                                    creationflags=0x08000000 | (getattr(subprocess, 'BELOW_NORMAL_PRIORITY_CLASS', 0) if a.polite else 0))
            t0 = time.time()
            while time.time() - t0 < 600:
                text = open(side_log, encoding='utf-8').read() if os.path.exists(side_log) else ''
                if 'READY' in text:
                    break
                if side.poll() is not None:
                    raise SystemExit('the network process ended (%s)' % os.path.join(folder, 'sidecar.out'))
                h.wait(2)
            print('network ready in %.0f s' % (time.time() - t0))
            if a.gpu_class >= 0:
                print('GPU scheduling class of the network process: %s' % gpu_priority(side.pid, a.gpu_class))
            for item in [x for x in a.set.split(';') if x.strip()]:
                section, key, value = item.split('|')
                try:
                    h.set(section, key, value)
                except Exception:
                    h.set_fluid(section, key, value)  # (settings that fire body fluids are the H module's)
                print('%s / %s = %s' % (section, key, value))
            for section, key, value in (('Liquid', 'Adaptive MPM for semen', 'true'),):
                try:
                    h.set_fluid(section, key, value)
                except Exception:
                    h.set(section, key, value)
            h.wait(2)
            cam = {'bodyviews': a.view}
            h.shots(job + '_frame', shots='bodyonly', holdeye=True, pershot=1, **cam)
            times = a.times
            if a.video_fps > 0:
                span = a.times.split('/')[0]
                times = '%s/%.6f' % (span, 1.0 / a.video_fps)
                h.call('capturefps', fps=a.video_fps)
            h.burst_start(job + '_finish', times=times, size='1280x720x800' if a.video_fps > 0 else '1920x1080')
            h.finish()
            h.burst_wait()
            if a.video_fps > 0:
                h.call('capturefps', fps=0)
                try:
                    video(folder, job + '_finish', a.video_fps)
                except Exception as e:
                    print('video failed:', e)
            # (which liquid draws what: LiesOn - green on the skin, red in the air; Debug view 15 - each liquid its own colour,
            # the skin's films too) the frames after the burst, as they stand
            for name, section, key, value, back in (('lieson', 'Liquid', 'Surface terms', 'LiesOn', 'All'),
                                                    ('types', 'Skin', 'Debug view', '15', '0')):
                if not a.debug_times:
                    break
                h.set(section, key, value)
                h.shots(job + '_dbg_' + name, shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set(section, key, back)
            if a.terms:
                h.call('timescale', scale=0)  # (one state of the liquid under every view)
                h.shots(job + '_term_All', shots='bodyonly', holdeye=True, pershot=1, **cam)
                for term in a.terms.split(','):
                    h.set('Liquid', 'Surface terms', term)
                    h.shots(job + '_term_' + term, shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set('Liquid', 'Surface terms', 'All')
                for k, far in enumerate(v for v in a.far_views.split(';') if v):  # (12-14: from further off and at awkward angles)
                    h.shots(job + '_far%d' % k, shots='bodyonly', holdeye=True, pershot=1, bodyviews=far)
                    for term in (t for t in a.far_terms.split(',') if t):
                        h.set('Liquid', 'Surface terms', term)
                        h.shots(job + '_far%d_%s' % (k, term), shots='bodyonly', holdeye=True, pershot=1, bodyviews=far)
                    h.set('Liquid', 'Surface terms', 'All')
                h.set('Liquid', 'Surface resolution', 'Full')
                h.wait(1)
                h.shots(job + '_res_Full', shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set('Liquid', 'Surface resolution', 'Auto')
                h.call('timescale', scale=1)
            if a.debug_times:
                h.shots(job + '_after', shots='bodyonly', holdeye=True, pershot=1, **cam)
                # (her body after the finish, beside the one the network collides with: how far apart)
                before2 = set(glob.glob(os.path.join(exports, 'scene_export_*')))
                h.set('Skin', 'Export the scene for the liquid line', 'true')
                for _ in range(20):
                    h.wait(1)
                    later = sorted(set(glob.glob(os.path.join(exports, 'scene_export_*'))) - before2)
                    if later and os.path.exists(os.path.join(later[-1], 'scene.bin')):
                        print('export after the finish:', later[-1])
                        break
            if a.pour:
                # (12-14: water marks by what is dissolved in the water) the liquid line's test jet over her chest
                # with this liquid (profiles.liquids: water, water.sea, water.pool, water.onsen, sweat ...), 4 s at 10 mL/s;
                # a still of it lying, and the skin's liquid view. Its mark: with --again (the game's log: "dry trace kept")
                for key, value in (('Test emitter liquid', a.pour), ('Test emitter bone', 'cf_j_spine03'),
                                   ('Test emitter offset', '0 0.3 0'), ('Test emitter direction', '0 -1 0'),
                                   ('Test emitter rate (litres per second)', '0.01'), ('Test emitter speed (m per s)', '0.5'),
                                   ('Test emitter duration (s)', '4'), ('Test emitter', 'true')):
                    h.call('fluid_set', section='Liquid', key=key, value=value)
                h.wait(12)
                h.shots(job + '_pour', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine03@0.5@-20@65')
                h.set('Skin', 'Debug view', '15')
                h.shots(job + '_pour_view', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine03@0.5@-20@65')
                h.set('Skin', 'Debug view', '0')
                h.call('fluid_set', section='Liquid', key='Test emitter', value='false')
            if a.again:
                # (12-14: the dry traces last past the H) the skin's liquid view (15: films and residue, each its
                # colour) now; then the H scene loaded anew with her - the atlas is another, her renderers other ones - and
                # the same view once her traces are written back (the game's log: "dry trace kept / written back")
                h.set('Skin', 'Debug view', '15')
                h.shots(job + '_traces_before', shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set('Skin', 'Debug view', '0')
                h.wait(a.again)
                h.hscene(job + '_again', heroine=heroine, outfit=a.outfit, nude=not a.clothed, timezone=3, pose='sonyu/1', settle=8, malesilhouette=0.69)
                h.set('Liquid', 'Liquid simulation', 'true')
                h.wait(12)
                h.shots(job + '_traces_again_All', shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set('Skin', 'Debug view', '15')
                h.shots(job + '_traces_again', shots='bodyonly', holdeye=True, pershot=1, **cam)
                if a.pour:
                    h.shots(job + '_pour_again_view', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine03@0.5@-20@65')
                    h.set('Skin', 'Debug view', '0')
                    h.shots(job + '_pour_again', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine03@0.5@-20@65')
                h.set('Skin', 'Debug view', '0')
            if a.day:
                # (12-14: the traces go along out of the H and last until the game's day changes) the liquid view
                # in the H; then a main-game scene with her - her traces written back there -; then the game's next day
                # (Cycle.NextWeek, the bot's nextweek): the log's "the day changed ... forgotten", the view empty
                h.set('Skin', 'Debug view', '15')
                h.shots(job + '_day_h', shots='bodyonly', holdeye=True, pershot=1, **cam)
                h.set('Skin', 'Debug view', '0')
                h.wait(8)
                h.scene(job + '_main', map=4, mapmatch='Beach', door='', cycle='Daytime', member=[(heroine, 1)], settle=6)
                h.set('Liquid', 'Liquid simulation', 'true')
                h.wait(14)
                h.set('Skin', 'Debug view', '15')
                h.shots(job + '_day_main', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine01@0.9@0@10')
                print('nextweek:', h.call('nextweek'))
                h.wait(10)
                h.shots(job + '_day_next', shots='bodyonly', holdeye=True, pershot=1, bodyviews='cf_j_spine01@0.9@0@10')
                h.set('Skin', 'Debug view', '0')
            print(job, 'finish burst done')
            h.restore()
    finally:
        if side is not None and side.poll() is None:
            side.terminate()
            try:
                side.wait(10)
            except Exception:
                side.kill()
        session.close()
    print('folder:', folder)
    return 0


if __name__ == '__main__':
    sys.exit(main())
