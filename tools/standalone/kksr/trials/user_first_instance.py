"""用户独占规则的真实例验证：一局真的实例（启动、载 1 人、出图），出图途中"用户的游戏"出现（一个空转进程当替身，别的线不受影响），
量实例多久让出显卡；替身玩 40 秒后退出，脚本应当自动从头重跑并跑完。

    python tools/standalone/kksr/trials/user_first_instance.py
"""
import os
import subprocess
import sys
import tempfile
import threading
import time

sys.stdout.reconfigure(encoding='utf-8')
KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
os.environ['KKSBOT_INSTANCE'] = '1'
os.environ.setdefault('KKSR_USER_FIRST_TEST', os.path.join(tempfile.mkdtemp(prefix='user_first_'), 'stand_in.txt'))
os.environ.setdefault('KKSR_USER_FIRST_AFTER_S', '20')
import gpumem  # noqa: E402,F401
import launch  # noqa: E402
import reference  # noqa: E402
import user_first  # noqa: E402
from kksbot import Bot, Session  # noqa: E402

MARK = os.environ['KKSR_USER_FIRST_TEST']
again = os.environ.get('KKSR_GAVE_WAY')
T = lambda: time.strftime('%H:%M:%S')
if again:
    print(T(), '第 %s 次重跑开始（替身%s）' % (again, '还在' if user_first.playing() else '已退出'), flush=True)


def user_comes(s):
    time.sleep(6)
    held = launch.gpu_dedicated_by_pid().get(s.pid, 0)
    user = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(40)'])
    with open(MARK, 'w') as f:
        f.write(str(user.pid))
    t, pid, slot = time.time(), s.pid, s._slot
    print(T(), '"用户的游戏"开始；实例 %d 占显存 %d MB' % (pid, held), flush=True)
    while any(p == pid for p, _, _ in user_first.processes()) and time.time() - t < 60:
        time.sleep(0.05)
    gone = time.time() - t
    while os.path.exists(slot) and time.time() - t < 60:
        time.sleep(0.05)
    print(T(), '实例 %.1f 秒后结束，名额 %.1f 秒后放掉；整卡现在 %d MB' % (gone, time.time() - t, launch.gpu_used_mb()), flush=True)


s = Session(load='light', idle=300, fast=True, tier='fastest').start()
with Bot(session=s, name='user_first') as b:
    b.scene('uf', member=reference._members(1), settle=8, staybefore=4, **reference.MINSHUKU)
    if not again:
        threading.Thread(target=user_comes, args=(s,), daemon=True).start()
    for i in range(6):
        try:
            shot = b.shots('uf%d' % i, shots='group', groupviews='', portraits='')
            time.sleep(3)
        except Exception as e:  # noqa: BLE001 - 脚本常见的写法：单张失败继续下一张；让位不应被它吃掉
            print('单张失败：%r' % e, flush=True)
s.close()
print(T(), '跑完：%s 次重跑，6 张图，最后一张 %s；会话 %s' % (again or 0, shot.get('pictures'), s.folder), flush=True)
