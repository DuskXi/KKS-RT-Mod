"""一档的实测：超分真的在跑吗，载入峰值和稳定后各占多少显存（2026-12-12：默认改均衡档；快、均衡、最快档的峰值原来没量过）。

    python tools/standalone/kksr/trials/tier_check.py [档，不写 = 默认] [人数，默认 4]

启动 → 民宿外白天 → 稳定 20 s → 组图 → 再载一次民宿自室。每 0.3 s 读一次本实例的专用显存（Windows 计数）。
"""
import glob
import json
import os
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
from kksbot import Session, Bot  # noqa: E402
import gpumem  # noqa: E402
import reference  # noqa: E402

tier = sys.argv[1] if len(sys.argv) > 1 and not sys.argv[1].isdigit() else None
people = int(sys.argv[-1]) if sys.argv[-1].isdigit() else 4
s = Session(load='light', idle=600, **({'tier': tier} if tier else {}))
rows, phase, going = [], ['启动'], [True]


def watch():
    while going[0]:
        pid = getattr(s, 'pid', None)
        if pid:
            try:
                rows.append((time.time(), phase[0], gpumem.dedicated_by_pid().get(pid, 0)))
            except OSError:
                pass
        time.sleep(0.3)


threading.Thread(target=watch, daemon=True).start()
s.start()
with Bot(session=s, name='tier_check') as b:
    phase[0] = '标题'
    b.wait(3)
    phase[0] = '载入街景'
    b.scene('street', member=reference._members(people), settle=8, **reference.MINSHUKU)
    phase[0] = '街景稳定'
    b.wait(20)
    b.shots('street', shots='group', groupviews='', portraits='')
    phase[0] = '载入房间'
    b.scene('room', member=reference._members(people), settle=8, map=18, mapmatch='MinsyukuMyroom', door='', cycle='Daytime')
    phase[0] = '房间稳定'
    b.wait(15)
going[0] = False
s.close()
print('档 %s，%d 人；会话 %s' % (s.tier, people, s.folder))
for p in sorted(glob.glob(os.path.join(s.folder, 'street_*.json')))[:1]:
    print('图旁记录的超分：', json.load(open(p, encoding='utf-8'))['superResolution'])
for name in ('启动', '标题', '载入街景', '街景稳定', '载入房间', '房间稳定'):
    v = [m for _, n, m in rows if n == name and m]
    if v:
        print('  %-6s 最高 %5d MB，末尾 %5d MB' % (name, max(v), v[-1]))
json.dump(rows, open(os.path.join(s.folder, 'tier_check.json'), 'w', encoding='utf-8'), ensure_ascii=False)
