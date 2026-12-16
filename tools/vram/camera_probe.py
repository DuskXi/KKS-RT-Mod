"""显存线 2026-12-11：哪台相机拥有那块一直在的 4K 8 倍 MSAA 目标（506 MB，标题画面也在）。
轻任务（2 人、不计时），在这条线自己的实例里：标题 → 2 人场景 → 回标题，每处列一次相机和它们实际渲染进的目标
（[Performance] List cameras and their targets now）。打印日志里的相机清单。

    python tools/vram/camera_probe.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
KEY = ('Performance', 'List cameras and their targets now')


def list_now(bot):
    bot.set(*KEY, 'false')
    bot.wait(1)
    bot.set(*KEY, 'true')
    bot.wait(4)


def main():
    session = Session(idle=900, instance=True, native=True, load='light').start()
    try:
        with Bot(session=session, name='camera_probe', caps=['config']) as bot:
            bot.wait(5)
            list_now(bot)
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(2)]
            bot.scene('camera_probe', member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(20)
            list_now(bot)
            bot.leave()
            bot.wait(15)
            list_now(bot)
            bot.restore()
    finally:
        session.close()
    print('结果目录（folder）：%s' % session.folder)
    with open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            if 'Cameras' in line:
                print(line.rstrip()[:330])


if __name__ == '__main__':
    main()
