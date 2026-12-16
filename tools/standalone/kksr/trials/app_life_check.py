"""KKSR.exe 接管进程生命周期的真引擎验证：子脚本用我们的程序开实例、进场景，然后不收尾直接死掉（os._exit，像崩溃一样）。
量：我们的程序多久让游戏关掉、是不是正常关的（app.log）、它派生的子进程有没有留下、名额有没有被下一个人认作空出。

    python tools/standalone/kksr/trials/app_life_check.py
"""
import json
import os
import subprocess
import sys
import time

sys.stdout.reconfigure(encoding='utf-8')
KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)

if os.environ.get('APP_LIFE_CHILD'):
    os.environ['KKSBOT_INSTANCE'] = '1'
    os.environ['KKSR_APP'] = '1'
    import reference
    from kksbot import Bot, Session
    s = Session(load='light', idle=300, fast=True, tier='fastest').start()
    b = Bot(session=s, name='app_life')
    b.__enter__()
    b.scene('al', member=reference._members(1), settle=8, staybefore=4, **reference.MINSHUKU)
    print(json.dumps({'pid': s.pid, 'folder': s.folder}), flush=True)
    time.sleep(3)
    os._exit(9)  # 不 close、不 bye：像脚本崩了

import user_first  # noqa: E402

child = subprocess.Popen([sys.executable, os.path.abspath(__file__)], env=dict(os.environ, APP_LIFE_CHILD='1', PYTHONIOENCODING='utf-8'),
                         stdout=subprocess.PIPE, text=True, encoding='utf-8')
info = None
for line in child.stdout:
    print('  子脚本：' + line.rstrip()[:200], flush=True)
    if line.startswith('{'):
        info = json.loads(line)
child.wait()
t = time.time()
pid = info['pid']
kids = [p for p, parent, n in user_first.processes() if parent == pid]
print('子脚本已死（返回码 %s）；游戏 %d，它的子进程 %s' % (child.returncode, pid, kids), flush=True)
while any(p == pid for p, _, _ in user_first.processes()) and time.time() - t < 90:
    time.sleep(0.2)
gone = time.time() - t
left = [p for p in kids if any(q == p for q, _, _ in user_first.processes())]
log = open(os.path.join(info['folder'], 'app.log'), encoding='utf-8-sig').read().strip() if os.path.exists(os.path.join(info['folder'], 'app.log')) else '（没有 app.log）'
print('游戏在子脚本死后 %.1f 秒退出（规定：先请机器人退出，60 s 后关窗口，120 s 后强制结束）；子进程留下 %s' % (gone, left or '没有'))
print('app.log：' + log.replace('\n', ' | '))
