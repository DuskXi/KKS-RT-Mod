"""第二着色器线 12-11 在实例里两次进自由 H 超时（地图 18 民宿自室，HandCtrl.LoadItemObject 里 KeyNotFoundException）。
复现并分辨原因：同一个 hscene（Vulpisfoglia，outfit 1，timezone 1，地图由 FreeHDefaults 选），按参数给的环境变量开一个会话。

    python tools/standalone/kksr/trials/h_map18.py "KKSR_RESIDENT=0"      # 空串 = 实例默认

打印：进没进去、用时；失败时游戏日志里的异常行。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
ENV = dict(kv.split('=', 1) for kv in sys.argv[1].split(',')) if len(sys.argv) > 1 and sys.argv[1] else {}
os.environ.update(ENV)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
s = Session(load='light', idle=300, fast=True).start()
ok, err = False, ''
t = time.time()
try:
    with HBot(session=s, caps=['config'], name='h_map18') as h:
        h.hscene('m18', heroine=CARD, outfit=1, timezone=1, settle=15, ready=1)
        ok = True
except Exception as e:  # noqa: BLE001
    err = str(e)
secs = round(time.time() - t, 1)
folder = s.folder
s.close()
print('环境 %s：%s，%.1f s %s' % (ENV or '实例默认', '进入成功' if ok else '失败', secs, err[:200]))
log = os.path.join(folder, 'game.log')
if os.path.exists(log):
    lines = open(log, encoding='utf-8', errors='replace').read().splitlines()
    for i, l in enumerate(lines):
        if 'Exception' in l and 'DirectoryNotFound' not in l:
            print('  游戏日志 %d: %s | %s' % (i + 1, l[:120], lines[i + 3][:120] if i + 3 < len(lines) else ''))
print('会话目录', folder)
