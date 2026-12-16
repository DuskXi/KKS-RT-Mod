"""The slow swell of the light with nothing moving (2026-12-16): the game's time held (her idle motion, the clouds), the exposure held,
the camera standing, the same picture taken again and again. All that differs between the pictures is noise.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/still_swell.py [--pictures 10] [--arms off,noprobes,...]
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
from motion_repeat import ARMS, BASE, PLAYER  # noqa: E402

GI = 'Indirect light'
MEMORY = (GI, 'Probe memory')
BASE[MEMORY] = '0.97'
ARMS['slowprobes'] = {MEMORY: '0.99'}
ARMS['long'] = {(GI, 'Reuse: frames kept'): '20'}
ARMS['noreuse_steady'] = {**ARMS['noreuse'], **ARMS['steady']}


def main():
    count = int(arg('--pictures', '10'))
    arms = arg('--arms', 'off,noprobes,slowprobes,noreuse,alone,rays8,kept2,long,steady,gi_off,di_off,air_off,off2').split(',')
    session = Session(idle=900, native=True, tier='faithful', load='light').start()
    files = {}
    try:
        with Bot(session=session, name='still_swell', caps=['config']) as bot:
            bot.scene('sw', member=[(kks_paths.card(r'2026-10新增\Vulpisfoglia.png'), 4)], map=18, mapmatch='', door='', cycle='WakeUp', settle=8, staybefore=0)
            want = 16.5
            got = bot.call('exposure', value=want)['cameraExposure']
            bot.call('exposure', value=want * want / got)
            bot.shots('sw_first', shots='group', groupviews='back', portraits='', steady=10)
            bot.call('timescale', scale=0)
            for arm in arms:
                for (section, key), value in {**BASE, **ARMS[arm]}.items():
                    bot.set(section, key, value)
                bot.shots('sw_%s_settle' % arm, shots='group', groupviews='back', portraits='', steady=6)  # seconds at most
                files[arm] = [os.path.join(session.folder, bot.shots('sw_%s_%d' % (arm, k), shots='group', groupviews='back', portraits='', steady=1)['pictures'][-1])
                              for k in range(count)]
                print(arm, len(files[arm]), flush=True)
            bot.call('timescale', scale=1)
            bot.leave()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'still_swell_files.json'), 'w', encoding='utf-8') as f:
            json.dump(files, f)
    cells, names = [], []
    print('时间冻结、机位不动时各张之间的标准差，占亮度的百分比')
    for arm, pictures in files.items():
        f = np.stack([linear(p) for p in pictures])
        whole = np.median(f, axis=(1, 2))
        f = f / (whole / whole.mean())[:, None, None]
        level = ndimage.gaussian_filter(f.mean(0), 12) + 0.005
        low = np.stack([ndimage.gaussian_filter(x, 8) for x in f])
        wide = np.stack([ndimage.gaussian_filter(x, 40) for x in f])
        grain = (f - np.stack([ndimage.gaussian_filter(x, 6) for x in f])).std(0, ddof=1) / level
        swell = low.std(0, ddof=1) / level
        print('%-15s 颗粒 %.3f   起伏（尺度 8）%.3f   大起伏（尺度 40）%.3f   整图明暗 %.3f   平均亮度 %.4f' % (
            arm, 100 * grain.mean(), 100 * swell.mean(), 100 * (wide.std(0, ddof=1) / level).mean(), 100 * whole.std(ddof=1) / whole.mean(), f.mean()), flush=True)
        cells.append(np.clip(swell * 255 / 0.05, 0, 255).astype(np.uint8)[::3, ::3])
        names.append(arm)
    while len(cells) % 3:
        cells.append(np.zeros_like(cells[0]))
    path = os.path.join(session.folder, 'still_swell.png')
    Image.fromarray(np.vstack([np.hstack(cells[i:i + 3]) for i in range(0, len(cells), 3)])).save(path)
    print('起伏图（5%% 为白，顺序 %s）：%s' % (', '.join(names), path))


if __name__ == '__main__':
    main()
