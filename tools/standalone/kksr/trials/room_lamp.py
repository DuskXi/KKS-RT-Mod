"""房间主灯停在点光 / 光追里少网格（皮肤线 2026-12-12 发现）：反复载入民宿自室，看每次的网格数、灯的判定和实际亮度。

    python tools/standalone/kksr/trials/room_lamp.py [会话数] [每个会话载入次数] [人数，默认 1] [时段，默认 Night]

每次：回标题 → 民宿自室（地图 18）→ 等灯判定 → 组图。会话的第一次载入，房间就是进程里的第一个场景。
从游戏日志按载入切段，取：最后一行 "RT normals: room a of b"（光追里的房间网格数）、最后一行 "Lamp at"（灯的判定）、
"sent as"（灯每次状态改变后实际送出去的样子）、"reads under way at the shutdown asked again"（桥重启时放回队列的读取：
旧版在这里丢网格）、第一张图的测光 ÷ 曝光（场景亮度，与曝光无关）。
结果：<会话>/room_lamp.json，打印中文报告。
"""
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
loads = int(sys.argv[2]) if len(sys.argv) > 2 else 3
people = int(sys.argv[3]) if len(sys.argv) > 3 else 1
PLACE = dict(map=18, mapmatch='MinsyukuMyroom', door='', cycle=sys.argv[4] if len(sys.argv) > 4 else 'Night')
total = []
for n in range(sessions):
    s = Session(load='light', idle=300, fast=True).start()
    folder = s.folder
    with Bot(session=s, caps=['config'], name='room_lamp') as b:
        for i in range(loads):
            b.title()
            b.scene('R%d' % i, member=reference._members(people), settle=8, staybefore=4, **PLACE)
            time.sleep(6)  # 灯的判定最多等 8 s，落定之后再留一段
            b.shots('R%d' % i, shots='group', groupviews='', portraits='', pershot=0)
    s.close()
    lines = open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace').read().splitlines()
    starts = [k for k, l in enumerate(lines) if re.search(r'render bot: R\d+: ==== scene', l)] + [len(lines)]
    rows = []
    for i in range(len(starts) - 1):
        part = lines[starts[i]:starts[i + 1]]
        mesh = [m.group(0) for m in (re.search(r'RT normals: room \d+ of \d+', l) for l in part) if m]
        lamp = [l.split('Lamp at ', 1)[1] for l in part if 'Lamp at ' in l]
        sent = [l.split(' sent as ', 1)[1] for l in part if ' sent as ' in l and 'bonbori' in l]
        again = [int(m.group(1)) for m in (re.search(r'Room meshes: (\d+) reads under way', l) for l in part) if m]
        shot = [m for m in (re.search(r'shot (\w+) ->.*?bridge meter ([\d.]+) at exposure x([\d.]+)', l) for l in part) if m]
        light = round(float(shot[-1].group(2)) / float(shot[-1].group(3)), 4) if shot else None
        rows.append({'load': i + 1, 'meshes': mesh[-1].replace('RT normals: ', '') if mesh else '', 'down': bool(lamp) and 'shines down only' in lamp[-1],
                     'lamp': lamp[-1] if lamp else '', 'sent': sent, 'asked again': again, 'scene light': light,
                     'exposure': float(shot[-1].group(3)) if shot else None, 'view': shot[-1].group(1) if shot else ''})
        r = rows[-1]
        print('会话 %d 第 %d 次：%s；灯 %s；放回队列 %s；场景亮度 %s 曝光 x%s（%s）' % (
            n + 1, i + 1, r['meshes'] or '没有网格数', '只向下照' if r['down'] else '不对：' + r['lamp'][:110], again or '没有', light, r['exposure'], r['view']), flush=True)
        print('      送出：' + ('  →  '.join(x[:90] for x in sent) or '没有记录'), flush=True)
    with open(os.path.join(folder, 'room_lamp.json'), 'w', encoding='utf-8') as f:
        json.dump(rows, f, ensure_ascii=False, indent=1)
    print('会话目录', folder, flush=True)
    total += rows
print('合计 %d 次载入：灯对 %d 次；旧版会丢网格的 %d 次' % (len(total), sum(r['down'] for r in total), sum(bool(r['asked again']) for r in total)))
