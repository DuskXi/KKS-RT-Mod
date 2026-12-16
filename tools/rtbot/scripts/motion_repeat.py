"""Grain while the camera moves, measured by repetition (2026-12-16): the same orbit round a character taken several times, the same
game time and so the same camera pose a frame. What differs between the takes at one pose is noise - no aligning of frames, no
vignette or exposure in it (motion_noise.py's first readings were mostly the vignette's).

Her idle motion has another phase in every take: she is masked by what differs far more than the light could, and the walls and
furniture round her, outlines included, are what is read.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/motion_repeat.py [--takes 6] [--rate 40] [--arms off,on,...] [--analyse <folder>]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths
import glob
import json

import numpy as np
from PIL import Image
from scipy import ndimage

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
from motion_noise import ARMS as OTHERS, BASE, FPS, arg, linear  # noqa: E402

ARMS = dict(OTHERS)
ARMS['still'] = {}  # the camera standing: what is left when nothing moves
ARMS['di_off'] = {('Indirect light', 'Reuse light samples (ReSTIR DI)'): 'false'}
ARMS['air_off'] = {('Air', 'Light in the air (ray traced)'): 'false'}
# as a player has it: FSR at quality, the rays' resolution by itself; standing and moving, the three fixes off and on
PLAYER = {('Performance', 'Super resolution'): 'Fsr', ('Performance', 'Super resolution quality'): 'Quality', ('Performance', 'Ray tracing resolution'): 'Auto'}
for name, more in (('user', {}), ('user_all', OTHERS['all']), ('user_still', {}), ('user_all_still', OTHERS['all'])):
    ARMS[name] = {**PLAYER, **more}
BASE.update({('Indirect light', 'Reuse light samples (ReSTIR DI)'): 'true', ('Air', 'Light in the air (ray traced)'): 'true'})
SCALES = (0, 2, 8)
GRAIN = 6  # pixels of the half-size picture: finer than this is grain, coarser is the slow swell


def report(folder, arms, takes):
    result, pictures = {}, {}
    with open(os.path.join(folder, 'starts.json'), encoding='utf-8') as f:
        starts = json.load(f)
    for arm in arms:
        sets = []
        for k in range(takes):
            # by the frames since the turn began: the commands between its start and the burst's take a varying number of frames
            with open(os.path.join(folder, 'mr_%s_%d_burst_burst.json' % (arm, k)), encoding='utf-8') as f:
                frames = json.load(f)['frames']
            sets.append({r['frame'] - starts.get('%s_%d' % (arm, k), frames[0]['frame']): os.path.join(folder, r['picture']) for r in frames})
        shared = sorted(set.intersection(*(set(s) for s in sets)))
        if not shared:
            print('%-9s 各遍没有共同的机位：%s' % (arm, [(min(s), max(s)) for s in sets]), flush=True)
            continue
        rows = {s: {'flat': [], 'outline': []} for s in SCALES}
        for i in shared[-4:]:
            f = np.stack([linear(s[i]) for s in sets])
            f /= np.median(f, axis=(1, 2), keepdims=True) / np.median(f)
            mean = f.mean(0)
            level = ndimage.gaussian_filter(mean, 12) + 0.005
            rough = ndimage.gaussian_filter((f.max(0) - f.min(0)) / level, 6)
            her = ndimage.binary_dilation(rough > 0.25, iterations=12)
            g = ndimage.gaussian_gradient_magnitude(mean, 1.5) / level
            edge = g > np.percentile(g, 95)
            near = ndimage.binary_dilation(edge, iterations=6) & ~her
            flat = ~ndimage.binary_dilation(edge, iterations=16) & ~her
            for s in SCALES:
                d = f - mean
                if s:
                    d = np.stack([ndimage.gaussian_filter(x, s) for x in d])
                else:
                    d = d - np.stack([ndimage.gaussian_filter(x, GRAIN) for x in d])
                sd = d.std(0, ddof=1) / level
                rows[s]['flat'].append(float(sd[flat].mean()))
                rows[s]['outline'].append(float(sd[near].mean()))
                if i == shared[-1] and s == 2:
                    pictures[arm] = (sd, her)
        result[arm] = {str(s): {k: round(100 * float(np.mean(v)), 3) for k, v in r.items()} for s, r in rows.items()}
        result[arm]['masked'] = round(100 * float(her.mean()), 1)
        print('%-9s 共同机位 %d 个（第 %d - %d 帧）  ' % (arm, len(shared), shared[0], shared[-1]) + '   '.join('%s: %.3f / %.3f' % ({0: '颗粒', 2: '尺度 2', 8: '大片起伏'}[s], result[arm][str(s)]['flat'], result[arm][str(s)]['outline']) for s in SCALES) +
              '   遮掉 %.1f%%' % result[arm]['masked'], flush=True)
    with open(os.path.join(folder, 'motion_repeat.json'), 'w', encoding='utf-8') as f:
        json.dump(result, f, ensure_ascii=False, indent=1)
    cells = [np.clip(sd * 255 / 0.06, 0, 255).astype(np.uint8)[::2, ::2] for sd, _ in pictures.values()]
    while len(cells) % 3:
        cells.append(np.zeros_like(cells[0]))
    Image.fromarray(np.vstack([np.hstack(cells[i:i + 3]) for i in range(0, len(cells), 3)])).save(os.path.join(folder, 'motion_repeat.png'))
    print('噪点：同一机位各遍之间的标准差，占亮度的百分比（平坦处 / 轮廓旁）；图（6%% 为白，顺序 %s）：%s' % (', '.join(pictures), os.path.join(folder, 'motion_repeat.png')))


def own_exposure(bot, session, name, **keys):
    """The exposure the game itself comes to, held from here on: returns it. --exposure gives a value instead."""
    picture = bot.shots(name, steady=10, **keys)['pictures'][-1]
    with open(os.path.join(session.folder, picture[:-4] + '.json'), encoding='utf-8') as f:
        want = float(arg('--exposure', json.load(f)['exposure']))
    got = bot.call('exposure', value=want)['cameraExposure']
    got = bot.call('exposure', value=want * want / got)['cameraExposure']
    print('曝光锁定在 %.2f（要求 %.2f）' % (got, want), flush=True)
    return got


def main():
    takes, rate = int(arg('--takes', '6')), float(arg('--rate', '40'))
    arms = arg('--arms', 'still,off,on,gi_off,ao_off,di_off,refl_off,air_off,fsr_off,fsr_on').split(',')
    if '--analyse' in sys.argv:
        return report(arg('--analyse', ''), arms, takes)
    starts = {}
    session = Session(idle=900, native=True, tier='faithful', load='light').start()
    try:
        with Bot(session=session, name='motion_repeat', caps=['config']) as bot:
            for (section, key), value in BASE.items():
                bot.set(section, key, value)
            bot.scene('mr', member=[(kks_paths.card(r'2026-10新增\Vulpisfoglia.png'), 4)], map=18, mapmatch='', door='', cycle=arg('--cycle', 'WakeUp'), settle=8, staybefore=0)
            view = None
            for v in ('front', 'left', 'right', 'back'):
                if bot.shots('mr_try_' + v, shots='group', groupviews=v, portraits='', steady=4).get('pictures'):
                    view = v
                    break
            if view is None:
                raise SystemExit('四个机位都被挡住')
            print('机位：' + view, flush=True)
            # held: the eye came to rest up to 0.4 stops apart from take to take. The command's value is before the Exposure setting
            own_exposure(bot, session, 'mr_exposure', shots='group', groupviews=view, portraits='')
            for arm in arms:
                for (section, key), value in {**BASE, **ARMS[arm]}.items():
                    bot.set(section, key, value)
                for k in range(takes):
                    bot.shots('mr_%s_%d' % (arm, k), shots='group', groupviews=view, portraits='', steady=8)
                    bot.capture_fps(FPS)
                    if not arm.endswith('still'):
                        starts['%s_%d' % (arm, k)] = bot.camera_pan(rate=rate, seconds=2.0, distance=float(arg('--distance', '1.5')))['frame']
                    bot.burst_start('mr_%s_%d' % (arm, k), times='0.4-%.4f/%.4f' % (0.4 + 23 / FPS, 1 / FPS), size='3840x2160')
                    bot.burst_wait()
                    bot.capture_fps(0)
            bot.leave()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'starts.json'), 'w', encoding='utf-8') as f:
            json.dump(starts, f)
    report(session.folder, arms, takes)


if __name__ == '__main__':
    main()
