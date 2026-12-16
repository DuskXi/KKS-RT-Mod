"""同一间房同一机位，光有时差一倍（2026-12-12）：载入后停在原地，一次只动一件事，看哪一步让光翻转。

    python tools/standalone/kksr/trials/room_flip.py [会话数] [人数，默认 4] [时段，默认 Daytime]

每个会话：民宿自室是进程里的第一个场景 → 静置拍两次（相隔 10 s）→ 重送网格种类 → 重送材质参数 → 贴图副本重拷 →
房间几何关再开 → 重启桥。（参考路径追踪沿用同一套材质和贴图副本，判不了对错：第一版试过，暗的照样暗）
每步打印：图中测光 ÷ 曝光（场景亮度，与曝光无关）、曝光、人物处入射照度（lx）。结果：<会话>/room_flip.json。
"""
import glob
import json
import os
import re
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import reference  # noqa: E402

sessions = int(sys.argv[1]) if len(sys.argv) > 1 else 3
people = int(sys.argv[2]) if len(sys.argv) > 2 else 4
PLACE = dict(map=18, mapmatch='MinsyukuMyroom', door='', cycle=sys.argv[3] if len(sys.argv) > 3 else 'Daytime')


def live_log(s):
    """运行中的日志在实例目录里（game.log 是会话结束时才拷来的）"""
    for name in (os.path.join('BepInEx', 'LogOutput.log'), 'output_log.txt', os.path.join('KoikatsuSunshine_Data', 'output_log.txt')):
        p = os.path.join(s.instance, name)
        if os.path.isfile(p):
            return open(p, encoding='utf-8', errors='replace').read()
    return ''


for n in range(sessions):
    s = Session(load='light', idle=300, fast=True).start()
    rows = []
    with Bot(session=s, caps=['config'], name='room_flip') as b:
        def shot(name, text):
            b.shots(name, shots='group', groupviews='', portraits='', pershot=0)
            found = sorted(glob.glob(os.path.join(s.folder, name + '_*.json')), key=os.path.getmtime)
            d = json.load(open(found[-1], encoding='utf-8'))
            light, exposure = d['lighting']['_KKSU_Meter'][2], d['exposure']
            s_ = d['stats']['KKS_RTBridge']
            lx = re.findall(r'incident meter at the subject [\d.]+ \(daylight units; ([\d.]+) lx', live_log(s))
            rows.append({'step': text, 'scene light': round(light, 4), 'exposure': round(exposure, 2), 'lx': float(lx[-1]) if lx else None})
            print('  %-14s 场景亮度 %.4f  曝光 x%-6.2f 间接光 %.4f  房间颜色 [材质, 顶替中, 平均反照率] %s' % (text, light, exposure, sum(s_['bounceLight']) / 3, s_.get('roomColours')), flush=True)

        b.title()
        b.scene('R0', member=reference._members(people), settle=8, staybefore=4, **PLACE)
        time.sleep(6)
        print('会话 %d %s' % (n + 1, s.folder), flush=True)
        for i in range(2):
            shot('still%d' % i, '静置 %d' % (i + 1))
            time.sleep(10)
        b.set('Debug', 'Room sent again', 4)  # 每个房间材质送给光线的颜色写进日志
        # 一次只重送一样；哪一步之后亮度翻转，问题就在那一样里
        for part, text in ((3, '网格种类图层'), (1, '材质参数'), (2, '贴图副本重拷')):
            b.set('Debug', 'Room sent again', part)
            time.sleep(10)
            shot('again%d' % part, text)
        b.set('Ambient occlusion', 'Room geometry', False)
        time.sleep(4)
        b.set('Ambient occlusion', 'Room geometry', True)
        time.sleep(15)
        shot('geometry', '房间几何重送')
        b.set('Performance', 'Restart the bridge now', True)
        time.sleep(20)
        shot('restart', '重启桥')
    s.close()
    with open(os.path.join(s.folder, 'room_flip.json'), 'w', encoding='utf-8') as f:
        json.dump(rows, f, ensure_ascii=False, indent=1)
