"""Ray-traced light that swims while the camera moves (2026-12-16): bands and grain that sweep over the walls and along the
outlines as the camera turns, gone in a converged still.

The camera turns in place at a steady rate, the same game time a frame (capture_fps), so two frames in a row differ by a known
rotation: the earlier one is turned onto the later one (a homography, exact for everything that stands still) and what is left
is light that changed although nothing moved. Reported as a share of the brightness, at several scales (a band or a blotch
survives the low-pass, grain and edge aliasing do not), for flat areas and for the neighbourhood of outlines apart.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/motion_noise.py [--frames 24] [--rate 12] [--arms off,on,...]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths
import glob
import json

import numpy as np
from PIL import Image
from scipy import ndimage

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


BETWEEN = ('Debug', 'Light history between texels')
STYLE = ('Style', 'Rendering style')
# the style first: the shared test copy keeps whichever the last run left, and Steadier ray-traced light is the anime style's
BASE = {STYLE: arg('--style', 'Anime'), BETWEEN: 'false', ('Indirect light', 'Ray-traced indirect light'): 'true', ('Ambient occlusion', 'Ray-traced AO'): 'true',
        ('Reflections', 'Ray-traced reflections'): 'true', ('Performance', 'Super resolution'): 'Off',
        # as in play: a fixed capture rate would otherwise raise the quality, and 4K traces at a third
        ('Performance', 'Full quality while recording'): 'false', ('Performance', 'Ray tracing resolution'): 'Third',
        ('Look', 'Depth of field'): 'false', ('Look', 'Game depth of field'): 'Off'}
GI = 'Indirect light'
EVERY_OTHER = ('Performance', 'Indirect light: new rays every other frame')
FRESH = ('Debug', 'Newly uncovered surfaces get more samples')
STEADY = ('Debug', 'Indirect light averaged longer')
STEADIER = ('Performance', 'Steadier ray-traced light')  # the three together, as the anime style has them
BASE.update({FRESH: 'false', STEADY: 'false', STEADIER: 'false', EVERY_OTHER: 'true', (GI, 'Reuse samples (ReSTIR GI)'): 'true', (GI, 'Reuse: frames kept'): '8', (GI, 'Reuse: rays per texel'): '2',
             (GI, 'Reuse: neighbours'): '4', (GI, 'Reuse: reach (texels)'): '12', (GI, 'Probe volume (every bounce)'): 'true'})
ARMS = {'steady': {STEADY: 'true'}, 'all': {STEADIER: 'true'},
        'fresh': {FRESH: 'true'},  # more samples where the history is short
        'fresh_on': {FRESH: 'true', BETWEEN: 'true'},
        'every': {EVERY_OTHER: 'false'},                          # new rays every frame
        'noreuse': {(GI, 'Reuse samples (ReSTIR GI)'): 'false'},  # 4 rays a texel, averaged
        'kept2': {(GI, 'Reuse: frames kept'): '2'},
        'rays8': {(GI, 'Reuse: rays per texel'): '8', EVERY_OTHER: 'false'},
        'alone': {(GI, 'Reuse: neighbours'): '0'},
        'noprobes': {(GI, 'Probe volume (every bounce)'): 'false'},
        'half': {('Performance', 'Ray tracing resolution'): 'Half'},
        'every_on': {EVERY_OTHER: 'false', BETWEEN: 'true'},
        'off': {}, 'on': {BETWEEN: 'true'}, 'off2': {},
        'gi_off': {('Indirect light', 'Ray-traced indirect light'): 'false'},
        'ao_off': {('Ambient occlusion', 'Ray-traced AO'): 'false'},
        'refl_off': {('Reflections', 'Ray-traced reflections'): 'false'},
        'fsr_off': {('Performance', 'Super resolution'): 'Fsr'},
        'fsr_on': {('Performance', 'Super resolution'): 'Fsr', BETWEEN: 'true'}}
FPS = 60
SCALES = (2, 8, 24)


def linear(path):
    a = np.asarray(Image.open(path).convert('RGB').resize((1920, 1080), Image.BOX), np.float32) / 255
    a = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    return a @ np.array([0.2126, 0.7152, 0.0722], np.float32)


def basis(forward):
    f = np.array(forward, float)
    f /= np.linalg.norm(f)
    r = np.cross([0, 1, 0], f)
    r /= np.linalg.norm(r)
    return np.array([r, np.cross(f, r), f])


def turned(image, forward, fov, degrees):
    """The earlier frame seen from the later frame's direction (the yaw between them in degrees), and where it has data."""
    h, w = image.shape
    focal = h / 2 / np.tan(np.radians(fov) / 2)
    y, x = np.mgrid[0:h, 0:w]
    rays = np.stack([(x - (w - 1) / 2) / focal, ((h - 1) / 2 - y) / focal, np.ones_like(x, float)], -1)
    a = np.radians(degrees)
    yaw = np.array([[np.cos(a), 0, np.sin(a)], [0, 1, 0], [-np.sin(a), 0, np.cos(a)]])
    then = basis(forward)
    now = basis(yaw @ then[2])
    v = rays @ now @ then.T
    px = v[..., 0] / v[..., 2] * focal + (w - 1) / 2
    py = (h - 1) / 2 - v[..., 1] / v[..., 2] * focal
    inside = (px > 1) & (px < w - 2) & (py > 1) & (py < h - 2)
    return ndimage.map_coordinates(image, [py, px], order=1, mode='nearest'), inside


def measure(paths, forward, fov, step):
    """Per pair of frames: the turn between them found from the pictures (a burst can drop a frame), the whole picture's change of
    brightness (the eye adapting) taken out, then what is left. pairs: the turns found, in steps."""
    frames = [linear(p) for p in paths]
    out = {str(s): {'flat': [], 'outline': []} for s in SCALES}
    pairs, total = [], 0.0
    for a, b in zip(frames, frames[1:]):
        la, lb = a[::4, ::4], b[::4, ::4]
        tries = {}
        for k in (-3, -2, -1, 0, 1, 2, 3):
            image, ok = turned(la, forward, fov, k * step)
            tries[k] = float(np.abs(image - lb)[ok].mean())
        best = min(tries, key=tries.get)
        pairs.append(best)
        image, ok = turned(a, forward, fov, best * step)
        image = image * np.median(b[ok] / np.maximum(image[ok], 1e-4))
        level = ndimage.gaussian_filter(b, 12) + 0.005
        g = ndimage.gaussian_gradient_magnitude(b, 1.5) / level
        edge = g > np.percentile(g, 95)
        near = ndimage.binary_dilation(edge, iterations=10) & ~ndimage.binary_dilation(edge, iterations=3)
        flat = ~ndimage.binary_dilation(edge, iterations=16)
        for s in SCALES:
            d = np.abs(ndimage.gaussian_filter(b - image, s)) / level
            if best in (-1, 1):  # the same step only: a dropped frame leaves more for that alone
                out[str(s)]['flat'].append(float(d[ok & flat].mean()))
                out[str(s)]['outline'].append(float(d[ok & near].mean()))
    return {s: {k: round(100 * float(np.mean(v)), 3) for k, v in r.items()} for s, r in out.items()}, pairs


def report(folder, arms, step):
    result = {}
    for arm in arms:
        paths = sorted(glob.glob(os.path.join(folder, 'mn_%s_burst_burst_*.png' % arm)) or glob.glob(os.path.join(folder, 'mn_%s_burst_burst_*.jpg' % arm)))
        still = [q for q in glob.glob(os.path.join(folder, 'mn_%s_*.json' % arm)) if 'burst' not in q][0]
        with open(still, encoding='utf-8') as f:
            view = json.load(f)['camera']
        result[arm], pairs = measure(paths, view['forward'], view['fov'], step)
        print('%-9s 帧 %d，各对的转角（步）%s' % (arm, len(paths), pairs), flush=True)
    print('\n移动镜头时不该变的光变了多少（占亮度的百分比；平坦处 / 轮廓旁）')
    for arm, r in result.items():
        print('%-9s ' % arm + '   '.join('尺度 %s: %.3f / %.3f' % (s, v['flat'], v['outline']) for s, v in r.items()))
    with open(os.path.join(folder, 'motion_noise.json'), 'w', encoding='utf-8') as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    print(folder)



def main():
    frames, rate = int(arg('--frames', '24')), float(arg('--rate', '12'))
    arms = arg('--arms', 'off,on,off2,gi_off,ao_off,refl_off,fsr_off,fsr_on').split(',')
    step = 1.0 / FPS
    if '--analyse' in sys.argv:
        return report(arg('--analyse', ''), arms, rate * step)
    session = Session(idle=900, native=True, tier='faithful', load='light').start()
    try:
        with Bot(session=session, name='motion_noise', caps=['config']) as bot:
            bot.scene('mn', member=[(kks_paths.card(r'2026-10新增\Vulpisfoglia.png'), 4)], map=18, mapmatch='', door='', cycle='Night', settle=8, staybefore=0)
            # (where she stands changes from load to load; a view a wall blocks is skipped: the first that comes out, for every arm)
            view = None
            for v in ('front', 'left', 'right', 'back'):
                if bot.shots('mn_try_' + v, shots='group', groupviews=v, portraits='', steady=4).get('pictures'):
                    view = v
                    break
            if view is None:
                raise SystemExit('四个机位都被挡住')
            print('机位：' + view, flush=True)
            for arm in arms:
                for (section, key), value in {**BASE, **ARMS[arm]}.items():
                    bot.set(section, key, value)
                bot.shots('mn_' + arm, shots='group', groupviews=view, portraits='', steady=12)
                bot.capture_fps(FPS)
                bot.camera_pan(rate=rate, seconds=(frames + 4) * step + 1.0)
                bot.burst_start('mn_' + arm, times='0.2-%.4f/%.4f' % (0.2 + (frames - 1) * step, step), size='3840x2160')
                bot.burst_wait()
                bot.capture_fps(0)
            bot.leave()
    finally:
        session.close()
    report(session.folder, arms, rate * step)

if __name__ == '__main__':
    main()
