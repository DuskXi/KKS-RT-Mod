"""The standalone renderer (docs/standalone/): the game's engine started from a private instance (no test copy, no queue
behind light runs), the render bot serving in it as in the game. Scripts use it the way they use Session / Bot.

    from kksbot.standalone import Renderer
    with Renderer() as r:                                  # <state root>\\kksr_instances\\t1 (tools/standalone/kksr/instance.py)
        with r.bot(caps=['config']) as bot:                # the usual kksbot.Bot, on the instance
            bot.scene('day', map=4, mapmatch='Beach', cycle='Daytime', member=[(card, 1)])
            pic = r.frame(bot, 'front')                    # one converged still, pose and face held, exposure fixed
            frames = r.burst(bot, 'turn', times='0-2/0.1') # a sequence (the bot's burst)
        r.live()                                           # the window in front: look and adjust by hand
        r.dump()                                           # the probe's dump of this frame (parity checks)

H (free H, positions, motions) is in kksbot.standalone_h.HRenderer (docs/bot_h), as H is in kksbot.h.HBot.

What it adds to a Session: the instance (start, render lock as a light run, registry settings, memory per stage in
r.session.times['memory']), frame() with the parity settings (the stage hold, a fixed exposure, the converged still), dump().
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys
import time

_HERE = os.path.dirname(os.path.abspath(__file__))
_KKSR = os.path.join(os.path.dirname(os.path.dirname(_HERE)), 'standalone', 'kksr')
if _KKSR not in sys.path:
    sys.path.insert(0, _KKSR)

from .core import Bot  # noqa: E402

DEFAULT_INSTANCE = kks_paths.state(r'kksr_instances\t1')


def _request(folder, name, payload, timeout=600):
    from reference import request
    return request(folder, name, payload, timeout)


def _steps(times):
    """[t, ...] from a list or 'a-b/step' (both ends in)"""
    if not isinstance(times, str):
        return [float(t) for t in times]
    span, step = times.split('/')
    a, b = (float(x) for x in span.split('-'))
    n = int(round((b - a) / float(step)))
    return [round(a + k * float(step), 6) for k in range(n + 1)]


class Renderer:
    """One instance process. instance: an instance folder (instance.py build); size: (w, h); native: no super resolution;
    idle: the game ends after this many s without a command."""

    BOT = Bot

    def __init__(self, instance=DEFAULT_INSTANCE, folder=None, size=(3840, 2160), native=True, upscale=None, idle=600):
        from launch import InstanceSession
        self.session = InstanceSession(instance, folder=folder, size=size, native=native, upscale=upscale, idle=idle)

    def start(self):
        self.session.start()
        return self

    def close(self):
        self.session.close()

    def __enter__(self):
        return self.start()

    def __exit__(self, *exc):
        self.close()

    @property
    def folder(self):
        return self.session.folder

    def bot(self, caps=(), name=None):
        """the kksbot Bot (or HBot for HRenderer) on this instance"""
        return self.BOT(session=self.session, caps=caps, name=name)

    # ---------------------------------------------------------------- pictures

    def hold(self, on=True, time_=0.3, eyes=0, mouth=0, eyebrow=0):
        """every character held at one moment (KKSR Stage): the animators at a fixed normalised time, the face fixed"""
        payload = {'id': 'hold%d' % int(time.time() * 1000), 'hold': bool(on)}
        if on:
            payload.update(time=time_, eyes=eyes, mouth=mouth, eyebrow=eyebrow)
        return _request(self.folder, 'stage', payload)

    def frame(self, bot, name, still_frames=256, exposure=3.4, settle_frames=300, still_wait=300.0, hold=True):
        """one repeatable still of the kept scene from its current camera: held (pose, face), settled, the exposure fixed
        (bot exposure; 0 = the eye adapts), the bridge's converged still. Returns the picture's path (its record beside it)."""
        if hold:
            self.hold(True)
        # settled by frames, not seconds (the ray tracing's histories advance per frame; two instances share the card)
        _request(self.folder, 'stage', {'id': 'settle%d' % int(time.time() * 1000), 'waitFrames': settle_frames}, timeout=1800)
        if exposure > 0:
            bot.call('exposure', value=exposure)
        bot.set('Look', 'Converged still: frames', str(still_frames))
        bot.set('Look', 'Converged still', 'true')
        # summed in full, however fast this instance renders (two at once share the card)
        _request(self.folder, 'stage', {'id': 'still%d' % int(time.time() * 1000), 'waitStill': still_frames, 'timeout': still_wait})
        try:
            shot = bot.shots(name, shots='default', portraits='', holdeye=1, steady=2)
        finally:
            bot.set('Look', 'Converged still', 'false')
            if hold:
                self.hold(False)
        self.session.memory(name)
        pictures = [os.path.join(self.folder, p) for p in shot.get('pictures', []) if p.endswith('.png')]
        return pictures[0] if pictures else None

    def burst(self, bot, name, times='0.3-0.5/0.05', still_frames=64, settle_frames=300, exposure=3.4):
        """a repeatable sequence of the kept scene from its current camera: the characters held, their animators stepped
        through the normalised times (a list, or 'a-b/step'), each step a converged still. The same in every run frame by
        frame: the pose a function of the time, the noise summed away. What does not move: the dynamic bones (frozen at their
        initial pose), the face and the H processor (paused). Returns {'frames': [pictures], 'times': [...]}. For the scene
        moving in real time (hair swinging, voices) use burst_live."""
        steps = _steps(times)
        self.hold(True, time_=steps[0])
        frames = []
        try:
            for k, t in enumerate(steps):
                _request(self.folder, 'stage', {'id': 'pose%d_%d' % (int(time.time() * 1000), k), 'pose': t})
                pic = self.frame(bot, '%s_%02d' % (name, k), still_frames=still_frames, exposure=exposure,
                                 settle_frames=settle_frames, hold=False)
                frames.append(pic)
        finally:
            self.hold(False)
        record = {'name': name, 'times': steps, 'frames': frames, 'still_frames': still_frames, 'settle_frames': settle_frames}
        with open(os.path.join(self.folder, name + '_burst.json'), 'w', encoding='utf-8') as f:
            json.dump(record, f, indent=1, ensure_ascii=False)
        return record

    def burst_live(self, bot, name, times='0-3/0.1', size='960x540'):
        """the scene as it runs (the bot's burst: game time, the camera as the last shots left it); not repeatable frame by
        frame (hair physics, voices, the noise of single frames). Returns the frames"""
        bot.burst_start(name, times=times, size=size)
        return bot.burst_wait()

    def live(self):
        """the instance's window brought to the front for looking and adjusting by hand (scripts may go on sending commands)"""
        import ctypes
        user32 = ctypes.windll.user32
        found = []

        def each(hwnd, _):
            pid = ctypes.c_ulong()
            user32.GetWindowThreadProcessId(hwnd, ctypes.byref(pid))
            if pid.value == self.session.pid and user32.IsWindowVisible(hwnd):
                found.append(hwnd)
            return True

        proc = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)(each)
        user32.EnumWindows(proc, 0)
        for hwnd in found:
            ex = user32.GetWindowLongW(hwnd, -20)
            user32.SetWindowLongW(hwnd, -20, ex & ~0x08000000)  # the launcher made it never-activated (background rendering)
            user32.SetForegroundWindow(hwnd)
        if not found:
            # 2026-12-12: an instance is started on a desktop of its own (tools/standalone/kksr/desktop.py): nothing to bring forward
            print('kksr: the instance has no window on this desktop; start it with KKSR_DESKTOP=0 to look at it by hand', flush=True)
        return bool(found)

    def dump(self, sections=None, thumb=64):
        """the probe's dump of this frame into <session>/probe_<time>/ (tools/standalone/kksr/parity.py compares two)"""
        stamp = time.strftime('%H%M%S')
        payload = {'id': 'dump' + stamp, 'out': os.path.join(self.folder, 'probe_' + stamp), 'thumb': thumb}
        if sections:
            payload['sections'] = list(sections)
        return _request(self.folder, 'request', payload)['out']

    def times(self):
        """the start's times and memory so far (process, title, scene, pictures)"""
        return json.loads(json.dumps(self.session.times))
