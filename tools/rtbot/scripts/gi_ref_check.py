"""The hybrid's light against the bridge's own reference path tracer (2026-11-13; the look line found the minshuku street's
shadowed ground taking none of the ray-traced indirect light). One card in the minshuku street (the look line's half-body view),
each variant of the hybrid and the reference at 0 / 1 / 5 bounces; optionally the same street by day and the hotel lobby by
night. Median luminance of the look line's boxes (fence x 5-30 % y 25-45 %, shadowed ground x 70-95 % y 80-98 %) and of a
4 x 4 grid, printed and written to gi_ref.json in the session folder:
  pic   the picture's own linear luminance (sRGB decoded), as the look line measured it;
  scene the scene's light before the film curve (PBR Neutral with its look undone: exposure, contrast, the toe), so ratios are
        the light's own. At Exposure 1 a night street's shade sits at sRGB code 1 - 2 (the toe squares the light): shoot the
        night with --exposure 8 (and --noglare: the lamps' glare spread over the dark boxes) and compare in scene light;
  pic1  the scene light drawn again at Exposure 1 (the look line's numbers without the 8-bit steps).

    python tools/rtbot/scripts/gi_ref_check.py [--install] [--build <checkout>] [--night h1,h2,h3,h4,r0,r1,r5] [--day h1,h4,r0,r1,r5]
        [--room h1,h4,r0,r1,r5] [--exposure 8] [--dayexposure 1] [--roomexposure 4] [--noglare] [--debug h2:1,2,7,14]
        [--pick "0.82,0.89;0.17,0.35"] [--look]   (--look: the night again at the look line's own settings, Exposure 1, glare on)
    python tools/rtbot/scripts/gi_ref_check.py --measure <session folder>   (the numbers again, no game)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import io
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARD = (kks_paths.card(r'2026-10') + '\u65b0\u589e' + r'\Vulpisfoglia.png', 4)
VIEW = 'cf_j_spine03@1.7@-30@8'  # the look line's half body (look_cards.py)
WIDE = 'cf_j_spine01@3.6@-30@4'
FACE = 'cf_J_Nose_tip@0.45@-20@5'  # the look bench's face close-up (the cheek box below sits on the cheek in it)
# 2026-11-13: every switch a picture of this script depends on is set here, the reference path tracer included: a run of
# another line (or a run of this one killed before it put its settings back) must never decide what these shots are
BASE = [('Style', 'Rendering style', 'Anime'), ('Unified lighting', 'Film curve', 'Neutral'),
        ('Eye adaptation', 'Eye adaptation (as in games)', 'false'), ('Air', 'Light in the air (ray traced)', 'false'),
        ('Look', 'Depth of field', 'false'), ('Look', 'Grade', 'false'),
        ('Debug', 'Reference path tracing', 'false'), ('Debug', 'Reference: bounces', '5'),
        ('Indirect light', 'Ray-traced indirect light', 'true'), ('Indirect light', 'Probe volume (every bounce)', 'true'),
        ('Indirect light', 'Probes from the third bounce', 'true'), ('Room lighting', 'Multiple bounces', '1'),
        ('Indirect light', 'Reuse samples (ReSTIR GI)', 'true'), ('Indirect light', 'Reuse light samples (ReSTIR DI)', 'true'),
        ('Ambient occlusion', 'Room AO strength', '0.6'), ('Room lighting', 'Large meshes in the rays', 'true'),
        ('Indirect light', 'Bounce hits reflect with their highlight', 'true'),
        ('Indirect light', 'Bounce shadow rays pass glass and leaves', 'true'),
        ('Indirect light', 'Reuse light samples: shadow test once', 'true'), ('Debug', 'Indirect reuse: hidden neighbours', '1')]
# what the test copy's config holds when no run is going (the shared G: copy; a killed run leaves its own values behind and
# every other line then shoots with them). Written back by --restore-config, and by this script when it ends
IDLE_CONFIG = [('Debug', 'Reference path tracing', 'false'), ('Debug', 'Reference: bounces', '1'),
               ('Unified lighting', 'Exposure', '0.6'), ('Unified lighting', 'Film curve', 'AgX'),
               ('Eye adaptation', 'Eye adaptation (as in games)', 'true'), ('Glare', 'Glare round bright light', 'true'),
               ('Air', 'Light in the air (ray traced)', 'true')]
VARIANTS = {
    'h1': [('Indirect light', 'Ray-traced indirect light', 'false')],
    'h2': [('Indirect light', 'Probe volume (every bounce)', 'false'), ('Room lighting', 'Multiple bounces', '0')],
    # h2 without the samples' reuse (the rays' plain mean), h2 / h4 without the ray-traced occlusion's darkening
    'h2n': [('Indirect light', 'Probe volume (every bounce)', 'false'), ('Room lighting', 'Multiple bounces', '0'),
            ('Indirect light', 'Reuse samples (ReSTIR GI)', 'false')],
    'h2a': [('Indirect light', 'Probe volume (every bounce)', 'false'), ('Room lighting', 'Multiple bounces', '0'),
            ('Ambient occlusion', 'Room AO strength', '0')],
    'h3': [('Indirect light', 'Probes from the third bounce', 'false')],
    'h4': [],
    'h4a': [('Ambient occlusion', 'Room AO strength', '0')],
    # the bounces' hits diffuse only (before 2026-11-13)
    'h2d': [('Indirect light', 'Probe volume (every bounce)', 'false'), ('Room lighting', 'Multiple bounces', '0'),
            ('Indirect light', 'Bounce hits reflect with their highlight', 'false')],
    'h4d': [('Indirect light', 'Bounce hits reflect with their highlight', 'false')],
    # ReSTIR DI off (lights 4 - 15 by two samples a texel, averaged: no reuse to bias them)
    'h1r': [('Indirect light', 'Ray-traced indirect light', 'false'), ('Indirect light', 'Reuse light samples (ReSTIR DI)', 'false')],
    'h4r': [('Indirect light', 'Reuse light samples (ReSTIR DI)', 'false')],
    # each fix of 2026-11-13 off alone, and all of them off (the build before them, in the same session)
    # the skin's own reflectance scale at 1 (the reference path tracer has no such scale: a cheek is only comparable with it)
    'h4k': [('Skin', 'Skin reflectance scale', '1')],
    'h40k': [('Skin', 'Skin reflectance scale', '1'), ('Room lighting', 'Large meshes in the rays', 'false'),
             ('Indirect light', 'Bounce hits reflect with their highlight', 'false'),
             ('Indirect light', 'Bounce shadow rays pass glass and leaves', 'false'),
             ('Indirect light', 'Reuse light samples: shadow test once', 'false')],
    'h4L': [('Room lighting', 'Large meshes in the rays', 'false')],
    'h4T': [('Indirect light', 'Bounce shadow rays pass glass and leaves', 'false')],
    'h4S': [('Indirect light', 'Reuse light samples: shadow test once', 'false')],
    'h1S': [('Indirect light', 'Ray-traced indirect light', 'false'), ('Indirect light', 'Reuse light samples: shadow test once', 'false')],
    'h40': [('Room lighting', 'Large meshes in the rays', 'false'), ('Indirect light', 'Bounce hits reflect with their highlight', 'false'),
            ('Indirect light', 'Bounce shadow rays pass glass and leaves', 'false'), ('Indirect light', 'Reuse light samples: shadow test once', 'false')],
    'h10': [('Indirect light', 'Ray-traced indirect light', 'false'), ('Room lighting', 'Large meshes in the rays', 'false'),
            ('Indirect light', 'Reuse light samples: shadow test once', 'false')],
    # 2026-11-17: the GI spatial reuse with a neighbour's point hidden from here ([Debug] Indirect reuse: hidden neighbours):
    # 0 its light lost (before 2026-11-17), 1 the texel's own sample (default), 2 checked before the choice, left out
    'h4m0': [('Debug', 'Indirect reuse: hidden neighbours', '0')],
    'h4m1': [('Debug', 'Indirect reuse: hidden neighbours', '1')],
    'h4m2': [('Debug', 'Indirect reuse: hidden neighbours', '2')],
    'r0': [('Debug', 'Reference path tracing', 'true'), ('Debug', 'Reference: bounces', '0')],
    'r1': [('Debug', 'Reference path tracing', 'true'), ('Debug', 'Reference: bounces', '1')],
    'r5': [('Debug', 'Reference path tracing', 'true'), ('Debug', 'Reference: bounces', '5')],
}
LOOK_EXPOSURE, LOOK_CONTRAST = 1.4, 1.25  # [Unified lighting] Neutral look: exposure / contrast (CameraTonemap.shader)


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def luminance(path):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64) / 255.0
    a = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    return 0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]


def to_scene(pic, exposure):
    """The picture's luminance back to the scene's light: PBR Neutral's toe (6.25 y^2 below y 0.08, y - 0.04 above; its
    shoulder from 0.76 not undone) and the look before it, y = 0.18 (1.4 E x / 0.18)^1.25."""
    import numpy as np
    pic = np.asarray(pic, dtype=np.float64)
    y = np.where(pic < 0.04, np.sqrt(np.maximum(pic, 0.0) / 6.25), pic + 0.04)
    return 0.18 / (LOOK_EXPOSURE * exposure) * (y / 0.18) ** (1.0 / LOOK_CONTRAST)


def to_picture(scene, exposure=1.0):
    import numpy as np
    y = 0.18 * (LOOK_EXPOSURE * exposure * np.asarray(scene, dtype=np.float64) / 0.18) ** LOOK_CONTRAST
    return np.where(y < 0.08, 6.25 * y * y, y - 0.04)


def measure(path, exposure):
    import numpy as np
    y = luminance(path)
    h, w = y.shape

    def box(x0, x1, y0, y1):
        p = float(np.median(y[int(y0 * h):int(y1 * h), int(x0 * w):int(x1 * w)]))
        s = float(to_scene(p, exposure))
        return {'pic': p, 'scene': s, 'pic1': float(to_picture(s))}
    grid = [[box(c / 4.0, (c + 1) / 4.0, r / 4.0, (r + 1) / 4.0)['scene'] for c in range(4)] for r in range(4)]
    # 2026-11-13 (the deficit is not only at night, and the face is where the user feels it): the cheek in the
    # face close-up, and the brightest tenth of the picture (a daylit surface: the sunlit ground, a wall)
    y = luminance(path)
    bright = float(np.percentile(y, 95))
    return {'exposure': exposure, 'fence': box(0.05, 0.30, 0.25, 0.45), 'ground': box(0.70, 0.95, 0.80, 0.98),
            'cheek': box(0.50, 0.60, 0.40, 0.52), 'bright': {'pic': bright, 'scene': float(to_scene(bright, exposure))},
            'all': box(0, 1, 0, 1), 'grid': grid}


def report(folder):
    rows = {}
    for name in sorted(os.listdir(folder)):
        if name.endswith('.png') and '_dbg' not in name and ('_body_' in name or '_face_' in name):
            exposure = 1.0
            record = os.path.join(folder, name[:-4] + '.json')
            if os.path.exists(record):
                try:
                    with open(record, encoding='utf-8') as f:
                        exposure = float(json.load(f).get('settings', {}).get('Unified lighting|Exposure', 1.0))
                except (ValueError, OSError):
                    pass
            rows[name[:-4]] = measure(os.path.join(folder, name), exposure)
    with open(os.path.join(folder, 'gi_ref.json'), 'w') as f:
        json.dump(rows, f, indent=1)
    for k, v in rows.items():
        print('%-46s E %-3g fence %.4f | ground %.4f | cheek %.4f | bright %.4f | all %.4f  (scene light)' % (
            k, v['exposure'], v['fence']['scene'], v['ground']['scene'], v['cheek']['scene'], v['bright']['scene'],
            v['all']['scene']))
    return rows


def restore_config(game):
    """The test copy's bridge config back to IDLE_CONFIG (section-aware, nothing else touched). Only with the game ended:
    a running one saves its own values over any write."""
    path = os.path.join(game or kks_paths.game(), 'BepInEx', 'config', 'kks.rtbridge.cfg')
    if not os.path.exists(path):
        print('config not found: ' + path)
        return
    want = {(s, k): v for s, k, v in IDLE_CONFIG}
    with io.open(path, encoding='utf-8-sig', newline='') as f:
        raw = f.read()
    nl = '\r\n' if '\r\n' in raw else '\n'
    lines = raw.split(nl)
    section, changed = '', []
    for i, line in enumerate(lines):
        s = line.strip()
        if s.startswith('[') and s.endswith(']'):
            section = s[1:-1]
        elif '=' in line and not s.startswith('#'):
            key = line.split('=', 1)[0].strip()
            value = want.get((section, key))
            if value is not None and line.split('=', 1)[1].strip() != value:
                lines[i] = '%s = %s' % (key, value)
                changed.append('[%s] %s = %s' % (section, key, value))
    if changed:
        with io.open(path, 'w', encoding='utf-8', newline='') as f:
            f.write(nl.join(lines))
    print('the test copy\'s config: ' + (', '.join(changed) if changed else 'already at its idle values'))


def shoot(bot, tag, variants, debug, view, extra_settings):
    pictures = []
    for v in variants:
        bot.restore()  # (also takes the pick setting back: set again by the caller when wanted)
        for s in BASE + extra_settings + VARIANTS[v]:
            bot.set(*s)
        extra = dict(debugshot='*', debugviews=debug[v]) if v in debug else {}
        pictures += bot.shots('%s_%s' % (tag, v), shots='bodyonly', bodyviews=view, portraits='', holdeye=0, steady=10,
                              **extra)['pictures']
    return pictures


def main():
    if '--measure' in sys.argv:
        report(arg('--measure', '.'))
        return
    if '--restore-config' in sys.argv:  # after a run was killed: the test copy's config back (no game may be running)
        restore_config(arg('--restore-config', kks_paths.game()))
        return
    build = arg('--build', '')
    debug = dict(d.split(':', 1) for d in arg('--debug', '').split(';') if ':' in d)
    glare = [('Glare', 'Glare round bright light', 'false')] if '--noglare' in sys.argv else []

    def exposure(name, default, night=False):  # --noglare: the night's shots only (day and room as the look line takes them)
        return [('Unified lighting', 'Exposure', arg(name, default))] + (glare if night else [])
    if '--attach' in sys.argv:  # a session folder whose launcher is queued or serving (its own script gone): wait and serve it
        import time
        folder = os.path.abspath(arg('--attach', ''))
        while not os.path.exists(os.path.join(folder, 'ready.json')):
            time.sleep(2)
        session = Session.attach(folder)
    else:
        session = Session(idle=900, install='--install' in sys.argv, fast=True,
                          checkout=os.path.abspath(build) if build else None).start()
    try:
        with Bot(session=session, name='gi_ref_check', caps=['config']) as bot:
            night = [v for v in arg('--night', 'h1,h2,h4,r0,r1,r5').split(',') if v]
            day = [v for v in arg('--day', '').split(',') if v]
            room = [v for v in arg('--room', '').split(',') if v]
            bot.scene('street', member=[CARD], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18',
                      cycle='Night')
            shoot(bot, 'night', night[:1], debug, VIEW, exposure('--exposure', '1', True))
            picks = arg('--pick', '')
            if picks:  # the camera as the first shot left it (the half-body view)
                bot.set('Debug', 'Pick parts at screen point', picks)
                bot.wait(seconds=2)
            shoot(bot, 'night', night[1:], debug, VIEW, exposure('--exposure', '1', True))
            if '--look' in sys.argv:
                shoot(bot, 'look', ['h40', 'h4', 'r5'], {}, VIEW, [('Unified lighting', 'Exposure', '1')])
            face = [v for v in arg('--face', '').split(',') if v]
            if face:  # the character's cheek against the reference, at night (the same scene as the boxes above)
                # its own exposure: a face at the boxes' exposure is white (the cheek then measures the clip, not the light)
                shoot(bot, 'nightface', face, debug, FACE, exposure('--faceexposure', '1', True))
            if day:
                bot.restore()
                bot.cycle('Daytime')
                shoot(bot, 'day', day, debug, VIEW, exposure('--dayexposure', '1'))
                if face:  # and by day (the look line's finding: a daylit cheek 0.58 stops under the reference)
                    shoot(bot, 'dayface', face, debug, FACE, exposure('--dayfaceexposure', '0.6'))
            if room:
                bot.restore()
                bot.leave()
                bot.scene('lobby', member=[CARD], settle=12, map=11, door='0', cycle='Night')
                shoot(bot, 'lobby', room, debug, WIDE, exposure('--roomexposure', '4'))
            bot.restore()
    finally:
        session.close()
        # 2026-11-13: and the shared test copy's config back to its idle values, whatever this run (or a killed one before it)
        # left there: every other line's run reads it (the look line shot a session path-traced and over-exposed on 11-13).
        # After the game has ended: a running one holds its own values and saves them over any write
        restore_config(session.game)
    report(session.folder)
    print(session.folder)


if __name__ == '__main__':
    main()
