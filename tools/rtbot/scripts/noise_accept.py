"""Performance, Steadier ray-traced light, off and on, as a player has the game (FSR quality, rays' resolution Auto):
1. the game's time and the exposure held: noise of the room (group picture) and of the skin (body pictures, bikini);
2. the daylight setting cut to 30 % in one step: how long the light takes to follow.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/noise_accept.py [--pictures 8]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths
import json

import numpy as np
from PIL import Image
from scipy import ndimage

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
from motion_noise import arg, linear  # noqa: E402
from motion_repeat import ARMS, BASE, own_exposure  # noqa: E402

DAY = ('Unified lighting', 'Daylight (lux per unit)')
VIEWS = {'room': dict(shots='group', groupviews='back', portraits=''),
         'torso': dict(shots='bodyonly', portraits='', bodyviews='cf_j_spine02@0.9@-20@0'),
         'legs': dict(shots='bodyonly', portraits='', bodyviews='cf_j_thigh00_L@0.9@-20@0')}
TIMES, STEP = '0-5/0.1', 0.1


def main():
    count = int(arg('--pictures', '8'))
    session = Session(idle=900, native=True, tier='faithful', load='light').start()
    files, bursts, cost = {}, {}, {}
    try:
        with Bot(session=session, name='noise_accept', caps=['config']) as bot:
            for (section, key), value in BASE.items():
                bot.set(section, key, value)
            bot.scene('na', member=[(kks_paths.card(r'2026-10新增\Vulpisfoglia.png'), 1)], map=18, mapmatch='', door='', cycle='WakeUp', settle=8, staybefore=0)
            own_exposure(bot, session, 'na_exposure', **VIEWS['torso'])
            for arm in ('user', 'user_all'):
                for (section, key), value in {**BASE, **ARMS[arm]}.items():
                    bot.set(section, key, value)
                bot.shots('na_%s_first' % arm, steady=8, **VIEWS['room'])
                bot.call('timescale', scale=0)
                for view, keys in VIEWS.items():
                    bot.shots('na_%s_%s_settle' % (arm, view), steady=5, **keys)
                    names = [os.path.join(session.folder, bot.shots('na_%s_%s_%d' % (arm, view, k), steady=1, **keys)['pictures'][-1]) for k in range(count)]
                    files['%s|%s' % (arm, view)] = names
                    with open(names[-1][:-4] + '.json', encoding='utf-8') as f:
                        cost['%s|%s' % (arm, view)] = json.load(f)['stats']['KKS_RTBridge'].get('rayTracingGpuMs')
                    print(arm, view, len(names), flush=True)
                bot.call('timescale', scale=1)
                bot.shots('na_%s_step' % arm, steady=6, **VIEWS['room'])
                bot.capture_fps(60)
                bot.burst_start('na_%s_light' % arm, times=TIMES, size='1920x1080')
                bot.set(*DAY, '30000')
                r = bot.burst_wait()
                bot.capture_fps(0)
                bot.set(*DAY, '100000')
                bursts[arm] = [os.path.join(session.folder, n) for n in r['frames']]
                print(arm, 'light', len(bursts[arm]), flush=True)
            bot.leave()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'noise_accept.json'), 'w', encoding='utf-8') as f:
            json.dump({'files': files, 'bursts': bursts, 'cost': cost}, f, indent=1)
    report(files, bursts, cost)
    print(session.folder)


def report(files, bursts, cost):
    print('冻结时间、机位不动：各张之间的标准差，占亮度的百分比')
    for name, pictures in files.items():
        f = np.stack([linear(p) for p in pictures])
        whole = np.median(f, axis=(1, 2))
        f = f / (whole / whole.mean())[:, None, None]
        level = ndimage.gaussian_filter(f.mean(0), 12) + 0.005
        grain = (f - np.stack([ndimage.gaussian_filter(x, 6) for x in f])).std(0, ddof=1) / level
        swell = np.stack([ndimage.gaussian_filter(x, 8) for x in f]).std(0, ddof=1) / level
        a = np.asarray(Image.open(pictures[0]).convert('RGB').resize((1920, 1080), Image.BOX), np.float32) / 255
        r, g, b = a[..., 0], a[..., 1], a[..., 2]
        areas = {'全画面': np.ones(level.shape, bool)}
        if 'room' not in name:  # 皮肤：画面中间、偏暖、不太暗的部分
            middle = np.zeros(level.shape, bool)
            middle[80:1000, 620:1300] = True
            areas['皮肤'] = ndimage.binary_erosion(middle & (r > 0.35) & (r > g) & (g > b * 0.95) & (r - b > 0.06) & (r - b < 0.5), iterations=4)
        else:
            dark = np.zeros(level.shape, bool)
            dark[60:480, 1500:1800] = True
            areas['近暗墙'] = dark
        print('%-16s' % name, '   '.join('%s 颗粒 %.3f 起伏 %.3f 亮 %.4f (%.0f%%)' % (
            n, 100 * grain[m].mean(), 100 * swell[m].mean(), f.mean(0)[m].mean(), 100 * m.mean()) for n, m in areas.items() if m.any()),
            '  光追 %s ms' % cost.get(name), flush=True)
    print('日光设置一步改到三成：各处亮度走完 90 %% 变化所用的时间（每 %.1f 秒一张）' % STEP)
    for arm, frames in bursts.items():
        f = [linear(p) for p in frames]
        for n, (x0, y0, x1, y1) in (('近暗墙', (1500, 60, 1800, 480)), ('榻榻米', (150, 700, 600, 950)), ('人物背面', (850, 400, 1050, 900))):
            v = np.array([x[y0:y1, x0:x1].mean() for x in f])
            end = v[-5:].mean()
            done = (v[0] - v) / (v[0] - end) if abs(v[0] - end) > 1e-5 else np.zeros(len(v))
            t = lambda q: next((i * STEP for i in range(len(v)) if done[i:].min() >= q), None)
            print('%-9s %s：%.4f → %.4f   一半 %s 秒   90%% %s 秒' % (arm, n, v[0], end, t(0.5), t(0.9)), flush=True)


if __name__ == '__main__':
    main()
