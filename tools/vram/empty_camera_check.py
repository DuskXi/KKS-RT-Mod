"""显存线 2026-12-11：修法 D（[Performance] No MSAA for cameras that draw nothing）的证据。
轻任务（2 人、不计时），这条线自己的实例，同一局里：地图上 关 → 拍图 → 停 30 s → 开 → 拍图 → 停 30 s；回标题后 关 / 开 各停 30 s。
旁边要跑 tools/vram/gpu_by_process.ps1（按实例目录 line_kks_bridge_vram 取 Windows 每进程显存）。
打印：每个阶段的起止时间（好对采样表）、修法自己的日志行、开 / 关两张图逐像素的差（均值、p99，0–255）、开之后的相机清单。

    python tools/vram/empty_camera_check.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys
import time

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
KEY = ('Performance', 'No MSAA for cameras that draw nothing')
LIST = ('Performance', 'List cameras and their targets now')


def difference(a, b):
    try:
        import numpy as np
        from PIL import Image
        x = np.asarray(Image.open(a).convert('RGB'), dtype=np.float32)
        y = np.asarray(Image.open(b).convert('RGB'), dtype=np.float32)
        d = np.abs(x - y)
        return '均值 %.3f，p99 %.1f，最大 %.0f（0–255）' % (float(d.mean()), float(np.percentile(d, 99)), float(d.max()))
    except Exception as e:
        return '没比成（%s）' % e


def main():
    marks = []
    session = Session(idle=900, instance=True, native=True, load='light').start()
    pictures = {}
    try:
        with Bot(session=session, name='empty_camera_check', caps=['config']) as bot:
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(2)]
            bot.scene('empty_camera', member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            # 2026-12-11：每个状态拍两张（隔约 10 s），关–关 / 开–开 是底噪，关–开 和它比
            for phase, value in (('关', 'false'), ('开', 'true')):
                bot.set(*KEY, value)
                bot.wait(10)
                for k in (1, 2):
                    pictures[phase + str(k)] = bot.shots('map_%s%d' % ('off' if value == 'false' else 'on', k), shots='group',
                                                         groupviews='front', portraits='', steady=5)['pictures']
                start = time.strftime('%H:%M:%S', time.gmtime())
                bot.wait(30)
                marks.append('地图 %s：%s–%s' % (phase, start, time.strftime('%H:%M:%S', time.gmtime())))
            bot.set(*LIST, 'true')
            bot.wait(4)
            bot.leave()
            bot.wait(10)
            for phase, value in (('关', 'false'), ('开', 'true')):
                bot.set(*KEY, value)
                start = time.strftime('%H:%M:%S', time.gmtime())
                bot.wait(30)
                marks.append('标题 %s：%s–%s' % (phase, start, time.strftime('%H:%M:%S', time.gmtime())))
            bot.restore()
    finally:
        session.close()
    folder = session.folder
    print('结果目录（folder）：%s' % folder)
    for m in marks:
        print('阶段（UTC）：' + m)
    for label, x, y in (('底噪 关1–关2', '关1', '关2'), ('关2–开1', '关2', '开1'), ('底噪 开1–开2', '开1', '开2')):
        for a, b in zip(pictures.get(x, []), pictures.get(y, [])):
            print('%s（%s）：%s' % (label, os.path.basename(b), difference(os.path.join(folder, a), os.path.join(folder, b))))
    with open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            if 'Empty cameras' in line or ('Cameras:' in line and ('BackCamera' in line or 'MSAA render texture' in line)):
                print(line.rstrip()[:300])


if __name__ == '__main__':
    main()
