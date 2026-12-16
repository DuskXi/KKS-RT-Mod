"""显存线 2026-12-11：单实例显存 / 内存基线（目标：单实例压到 8 GB，多实例时一个实例占多少直接决定能开几个）。

在这条线自己的独立渲染器实例里（KKSBOT_INSTANCE，line_kks_bridge_vram），按重任务独占整机，依次：
  1. 17 人，MinsyukuOutside（重场景）：落定 60 s → 普查 → 帧时间 15 s；
  2. 同一张图 2 人（轻场景的人数）：同上；
  3. 回标题：停 45 s，看留下多少。
旁边要同时跑 tools/vram/gpu_by_process.ps1（Windows 每进程计数器，带可执行文件目录，好挑出这个实例）。DXGI 的列偏低，不作数。

打印（中文）：每段的显存普查（渲染贴图 / 相机缓冲）、桥自己的显存（按模块）、私有内存、工作集、托管堆、帧时间。

    python tools/vram/instance_baseline.py [--outfit 4]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    outfit = int(arg('--outfit', '4'))
    session = Session(idle=1800, instance=True, native=True, load='heavy').start()
    marks = []
    try:
        with Bot(session=session, name='instance_baseline', caps=['config']) as bot:
            for key, value in (('Record performance', 'true'), ('Texture census interval (s)', '20'), ('Render texture ledger', 'true'),
                               ('Census collects garbage first', 'true')):
                bot.set('Performance', key, value)
            for count in (17, 2):
                members = [(CARDS[(1 + i) % len(CARDS)], outfit) for i in range(count)]
                bot.scene('baseline_%d' % count, member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                          spawn='1.61,0,-62.27', door='19|18')
                bot.wait(60)
                bot.shots('frames_%d' % count, shots='group', groupviews='front', portraits='', steady=5, frametimes=15)
                bot.wait(25)
                marks.append('%d 人' % count)
            bot.leave()
            bot.wait(45)
            bot.restore()
    finally:
        session.close()
    folder = session.folder
    print('结果目录（folder）：%s' % folder)
    log = os.path.join(folder, 'game.log')
    if not os.path.exists(log):
        print('没有 game.log')
        return
    with open(log, encoding='utf-8', errors='replace') as f:
        lines = [l.rstrip() for l in f]
    # 每段最后一次普查（RT ledger）和帧时间
    for l in lines:
        if 'frametimes [' in l:
            print('帧时间（frametimes）：' + l[l.index('frametimes ['):][:240])
    ledgers = [l for l in lines if 'RT ledger (' in l]
    for l in ledgers[-1:] + [x for x in ledgers if 'Title' in x][-1:]:
        m = re.search(r'(\d+) MB of render textures.*?managed heap (\d+) MB \((\d+) live\).*?private (\d+) MB, working set (\d+) MB', l)
        if m:
            print('普查：渲染贴图 %s MB，托管堆 %s MB（活 %s MB），私有内存 %s MB，工作集 %s MB' % m.groups())
    census = [l for l in lines if 'texture census' in l]
    for l in census[-3:]:
        m = re.search(r'Unity \(camera\) (\d+)x (\d+) MB', l)
        if m:
            print('相机缓冲（Unity camera）：%s 张，%s MB' % m.groups())
    print('分段：%s；Windows 计数器请对 gpu_by_process 的 CSV 按目录 line_kks_bridge_vram 取' % ' / '.join(marks))


if __name__ == '__main__':
    main()
