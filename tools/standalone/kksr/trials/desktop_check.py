"""实例放在独立桌面上（desktop.py）：能启动、能载场景、能拍图，用户的桌面上始终没有它的窗口。
    python tools/standalone/kksr/trials/desktop_check.py [0]     # 带 0：旧方式（窗口在用户桌面），作对照
"""
import json
import os
import sys
import threading
import time

KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
if sys.argv[1:] == ['0']:
    os.environ['KKSR_DESKTOP'] = '0'
import desktop  # noqa: E402
import reference  # noqa: E402
from kksbot import Session, Bot  # noqa: E402

s = Session(load='light', idle=300, fast=True, tier='fastest')
seen, over = [], threading.Event()


def watch():
    while not over.is_set():
        pid = getattr(s, 'pid', None)
        if pid:
            for hwnd, r in desktop.windows_on_screen(pid):
                seen.append((time.time(), r))
        time.sleep(0.1)


threading.Thread(target=watch, daemon=True).start()
s.start()
with Bot(session=s, name='desktop_check') as b:
    b.scene('dc', member=reference._members(1), settle=8, staybefore=4, **reference.MINSHUKU)
    loc = b.locate(0)
    shot = b.shots('dc', shots='none', views=Bot.view('fixed', loc['eyes'], loc['front'], 2.4, -15, 0.2))
    b.title()
over.set()
print('会话', s.folder)
print('图', shot.get('pictures'))
print('启动到可用 %s 秒' % json.dumps(s.times.get('ready_s', s.times), ensure_ascii=False, default=str)[:400])
print('用户桌面上看到它的窗口：%d 次%s' % (len(seen), '，大小 %s' % sorted({(r[2] - r[0], r[3] - r[1]) for _, r in seen}) if seen else ''))
s.close()
