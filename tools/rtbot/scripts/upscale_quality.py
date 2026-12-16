"""Super resolution's picture against native (2026-11-12: with DLSS / FSR on the picture looked lower in resolution, and DLSS made objects' edges flicker).
One main-game scene (the street outside the minshuku, daytime: plants and a fence behind the character), one camera; for each
mode a still and a burst of consecutive frames at full size, then two numbers against native:

- sharpness: the mean gradient magnitude of the still (whole picture and the background behind the character);
- flicker: over the burst, the mean frame-to-frame change on edge pixels (where the native still has strong gradients) - the
  scene's own motion (wind, breathing) is in native's too, so the excess over native is the upscaler's flicker.

Modes (--modes, comma separated): native, fsr, dlss, dlss_unitymv (Unity's motion vectors instead of the rays'), dlss_nobias (no
texture mip bias), dlss_oldaa (the stack's SMAA left on before the upscaler, as before 2026-11-12), dlss_flipx / dlss_flipy (the
jitter as told to DLSS negated: a wrong sign shows as more flicker and a softer still).

    python tools/rtbot/scripts/upscale_quality.py [--install] [--modes native,fsr,dlss,dlss_unitymv,dlss_nobias,dlss_oldaa]
        [--frames 16] [--step 0.1] [--pan 0] [--fps 0]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session, bot_kwargs, describe_upscale  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
VIEW = 'cf_j_spine01@3.6@-30@4'  # the look bench's wide view: the whole body and the street behind it

MODES = {
    'native': [('Performance', 'Super resolution', 'Off')],
    'fsr': [('Performance', 'Super resolution', 'Fsr')],
    'dlss': [('Performance', 'Super resolution', 'Dlss')],
    'dlss_unitymv': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Super resolution motion from the rays', 'false')],
    'dlss_nobias': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Super resolution texture mip bias', 'false')],
    'dlss_oldaa': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'No post antialiasing over MSAA', 'false')],
    'bilinear': [('Performance', 'Super resolution', 'Bilinear')],  # the inner-size picture stretched: what no upscaling looks like
    'dlss_nojitter': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '16')],
    'dlss_flipxy': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '3')],
    'fsr_flipx': [('Performance', 'Super resolution', 'Fsr'), ('Performance', 'Debug super resolution jitter flip', '2')],
    'fsr_flipy': [('Performance', 'Super resolution', 'Fsr'), ('Performance', 'Debug super resolution jitter flip', '1')],
    'fsr_flipxy': [('Performance', 'Super resolution', 'Fsr'), ('Performance', 'Debug super resolution jitter flip', '3')],
    'dlss_zeromv': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '64')],
    'dlss_reset': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '128')],
    # 2026-11-13 (a live test: the flicker and the blur were the same session, and switching the game's
    # own depth of field off ended both): the game's blur over the upscaled picture. Under super resolution it is measured in
    # the smaller inner picture, so it blurs more than at full size - and a blur refocused each frame makes every edge crawl
    'dlss_gamedof': [('Performance', 'Super resolution', 'Dlss'), ('Look', 'Game depth of field', 'Game')],
    'native_gamedof': [('Performance', 'Super resolution', 'Off'), ('Look', 'Game depth of field', 'Game')],
    # 2026-11-13: the rays given the unjittered projection, as before the fix (the world they rebuild from the jittered depth
    # moved with the jitter, so their motion vectors carried a sub-pixel wobble of their own)
    'dlss_oldrt': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '1024')],
    # 2026-11-13: DLSS told the previous / next frame's jitter (is the jitter paired with its frame? the right one is sharpest)
    'dlss_prevjitter': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '256')],
    'dlss_nextjitter': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '512')],
    'fsr_zeromv': [('Performance', 'Super resolution', 'Fsr'), ('Performance', 'Debug super resolution jitter flip', '64')],
    'fsr_reset': [('Performance', 'Super resolution', 'Fsr'), ('Performance', 'Debug super resolution jitter flip', '128')],
    # the upscaler's input itself, stretched (bit 32: no hand-over), with the mip bias and jitter on / the bias off
    'dlss_stretch': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '32')],
    'dlss_stretch_nobias': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '32'),
                            ('Performance', 'Super resolution texture mip bias', 'false')],
    'dlss_flipx': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '2')],
    'dlss_flipy': [('Performance', 'Super resolution', 'Dlss'), ('Performance', 'Debug super resolution jitter flip', '1')],
}
DEFAULTS = {('Performance', 'Super resolution motion from the rays'): 'true', ('Performance', 'Super resolution texture mip bias'): 'true',
            ('Performance', 'No post antialiasing over MSAA'): 'true', ('Performance', 'Debug super resolution jitter flip'): '0'}
# 2026-11-13: everything else that decides the picture, set by name before every mode, whatever the shared test copy holds.
# Another line's killed worker left Reference path tracing on and Exposure 4 in it, and a whole run measured path tracing's
# noise (this scene's native sharpness 9.3 where it is 3.9: "DLSS twice as sharp as native").
# These were skipped for a while when the bot had renderclean, on the idea that it restored them; since ed9c980 it no longer
# touches exposure, the film curve, the grade or the style (the review of 5e7dcd3), and run 20261113_124803 duly went out in
# the realistic style while every earlier run was anime. So they are always set here now, and written into quality.json, so
# each run says what it was on. The values follow full-test's defaults as of 2026-11-13 (Exposure 0.6 since 03d2ad2); what
# matters for a sweep is that every mode of a run gets the same ones, and that the run records which.
PICTURE = {('Style', 'Rendering style'): 'Anime',
           ('Unified lighting', 'Exposure'): '0.6',
           ('Unified lighting', 'Film curve'): 'Neutral',
           ('Look', 'Grade'): 'true',
           ('Look (trial)', 'Near key light'): 'false',
           ('Debug', 'Reference path tracing'): 'false',
           ('Eye adaptation', 'Eye adaptation (as in games)'): 'true',
           ('Glare', 'Glare round bright light'): 'true',
           ('Air', 'Light in the air (ray traced)'): 'true',
           # the game's own blur is what the *_gamedof modes compare; off for every other mode
           ('Look', 'Game depth of field'): 'Off'}


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def lum(path):
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64)
    return 0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]


def gradient(y):
    gx = np.zeros_like(y)
    gy = np.zeros_like(y)
    gx[:, 1:-1] = (y[:, 2:] - y[:, :-2]) / 2
    gy[1:-1, :] = (y[2:, :] - y[:-2, :]) / 2
    return np.hypot(gx, gy)


def main():
    modes = [m for m in arg('--modes', 'native,fsr,dlss,dlss_unitymv,dlss_nobias,dlss_oldaa').split(',') if m]
    frames = int(arg('--frames', '16'))
    # --step: game seconds between burst frames (0.1 by default; 0.02 is about every frame at 50 fps - the frame-to-frame edge
    # flicker seen in the live test does not show in frames 5 apart)
    step = float(arg('--step', '0.1'))
    # --pan: deg/s the camera turns while each burst is taken (0: the still scene, as before)
    pan = float(arg('--pan', '0'))
    # --fps: Unity's fixed capture frame rate, so every mode steps the same game time (and pan angle) a frame
    fps = int(arg('--fps', '0'))
    times = '0-%.3f/%.3f' % ((frames - 1) * step, step)
    session = Session(idle=900, install='--install' in sys.argv, native=False).start()
    stills, bursts = {}, {}
    try:
        with Bot(session=session, name='upscale_quality', caps=['config'], **bot_kwargs()) as bot:
            bot.scene('uq', member=[(CARD, 1)], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18',
                      cycle='Daytime')
            # renderclean where the bot has it, for whatever it still puts back; the picture settings are set by name after it
            # either way (PICTURE)
            clean = any(c.get('name') == 'renderclean' for c in bot.api() if isinstance(c, dict))
            for mode in modes:
                # 2026-11-13: the bot keeps depth of field off while it drives the camera (0.6.2). The *_gamedof modes are
                # exactly the case of the live test, so they ask for the game's own effect back; every other mode asks for it off
                bot.camera_effect('UnityStandardAssets.ImageEffects.DepthOfField', mode.endswith('_gamedof'))
                if clean:
                    bot.call('renderclean')
                for (section, key), value in PICTURE.items():
                    bot.set(section, key, value)
                for (section, key), value in DEFAULTS.items():
                    bot.set(section, key, value)
                for section, key, value in MODES[mode]:
                    bot.set(section, key, value)
                r = bot.shots('uq_' + mode, shots='bodyonly', bodyviews=VIEW, portraits='', steady=12)
                stills[mode] = r['pictures'][0] if r.get('pictures') else None
                if fps:
                    # 2026-11-13: every mode steps the same game time a frame, and so the same pan angle, whatever its frame
                    # rate: without it a slower mode catches its frames further apart and measures worse for that alone
                    # (native 48 px a frame against DLSS's 41 in the first panning run)
                    bot.capture_fps(fps)
                if pan != 0.0:
                    # 2026-11-13: the burst taken while the camera turns at a steady rate - the flicker of the live test is in
                    # motion (a still scene hides it: every upscaler's history converges and nothing moves between frames)
                    bot.camera_pan(rate=pan, seconds=(frames + 2) * step + 1.0)
                bot.burst_start('uq_' + mode, times=times, size='3840x2160')
                bursts[mode] = bot.burst_wait().get('frames', [])
    finally:
        session.close()

    folder = session.folder
    # 2026-11-13: what the run was on, so two runs are only compared when these agree
    out = {'folder': folder, 'modes': {}, 'picture': {'%s/%s' % k: v for k, v in PICTURE.items()},
           'pan': pan, 'fps': fps, 'frames': frames, 'step': step}
    native_still = stills.get('native')
    edges = bg = None
    if native_still:
        g = gradient(lum(os.path.join(folder, native_still)))
        edges = g > np.percentile(g, 90)
        # the background: the upper third beside the middle (the character stands in the middle)
        h, w = g.shape
        bg = np.zeros_like(edges)
        bg[: h // 3, :] = True
        bg[:, w // 3: 2 * w // 3] = False
    for mode in modes:
        m = {}
        if stills.get(mode):
            p = os.path.join(folder, stills[mode])
            y = lum(p)
            g = gradient(y)
            m['sharpness'] = round(float(g.mean()), 3)
            if bg is not None:
                m['sharpness_background'] = round(float(g[bg].mean()), 3)
            m['superResolution'] = describe_upscale(record(p).get('superResolution'))
            m['rayTracing'] = record(p).get('rayTracing')
        seq = [os.path.join(folder, f) for f in bursts.get(mode, [])]
        if len(seq) >= 3:
            ys = [lum(p) for p in seq]
            diffs = [np.abs(b - a) for a, b in zip(ys, ys[1:])]
            d = np.mean(diffs, axis=0)
            m['flicker_all'] = round(float(d.mean()), 3)
            if edges is not None and edges.shape == d.shape:
                m['flicker_edges'] = round(float(d[edges].mean()), 3)
                m['flicker_edges_over_8'] = round(float((d[edges] > 8).mean() * 100), 2)  # % of edge pixels changing > 8/255 a frame
            if bg is not None and bg.shape == d.shape:
                m['flicker_background'] = round(float(d[bg].mean()), 3)
            m['frames'] = len(seq)
        out['modes'][mode] = m
    base = out['modes'].get('native', {})
    for mode, m in out['modes'].items():
        if base.get('sharpness') and m.get('sharpness'):
            m['sharpness_vs_native'] = round(m['sharpness'] / base['sharpness'], 3)
        if base.get('flicker_edges') and m.get('flicker_edges'):
            m['flicker_edges_vs_native'] = round(m['flicker_edges'] / base['flicker_edges'], 3)
    with open(os.path.join(folder, 'quality.json'), 'w', encoding='utf-8') as f:
        json.dump(out, f, ensure_ascii=False, indent=1)
    pics = [os.path.join(folder, stills[m]) for m in modes if stills.get(m)]
    if pics:
        sheet(pics, os.path.join(folder, '_stills.png'), columns=2, width=1280, labels=[m for m in modes if stills.get(m)])
        # crops of the background at full size, side by side (what the live test showed on the plants and the fence)
        crops = []
        for m in modes:
            if stills.get(m):
                im = Image.open(os.path.join(folder, stills[m]))
                w, h = im.size
                c = im.crop((int(w * 0.05), int(h * 0.05), int(w * 0.05) + 960, int(h * 0.05) + 540))
                cp = os.path.join(folder, '_crop_%s.png' % m)
                c.save(cp)
                crops.append(cp)
        sheet(crops, os.path.join(folder, '_crops.png'), columns=2, width=960, labels=[m for m in modes if stills.get(m)])
    print(folder)
    print('%-14s %9s %9s %9s %9s %9s %9s  %s' % ('mode', 'sharp', 'vs nat', 'sharp bg', 'flick e', 'vs nat', 'e>8 %', 'ran'))
    for mode in modes:
        m = out['modes'][mode]
        print('%-14s %9s %9s %9s %9s %9s %9s  %s' % (mode, m.get('sharpness'), m.get('sharpness_vs_native'), m.get('sharpness_background'),
                                                   m.get('flicker_edges'), m.get('flicker_edges_vs_native'), m.get('flicker_edges_over_8'),
                                                   m.get('superResolution')))
    return 0


if __name__ == '__main__':
    sys.exit(main())
