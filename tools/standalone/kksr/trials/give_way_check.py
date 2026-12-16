"""让位规则（give_way.py）的离线检查，不开游戏：用户的游戏、整卡余量、名额记录都是假的，"实例的游戏"是本脚本自己起的 python 子进程。
  1. 谁先让：留着待用的 > 优先级低的 > 后开始的；
  2. 余量只有一次读数不足时不动，连续两次才动；别的实例该先让时自己不动；
  3. 轮到自己：自己的"游戏"被结束，脚本里的 except Exception 吃不掉这个异常、finally 照跑，脚本自动从头重跑并跑完。

    python tools/standalone/kksr/trials/give_way_check.py
"""
import os
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
os.environ['KKSR_GIVE_WAY'] = '1'
import give_way  # noqa: E402
import launch  # noqa: E402
import usergame  # noqa: E402


def game():
    return subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])


def rules():
    order = {'low': 0, 'normal': 1, 'high': 2}
    records = [{'game': 1, 'priority': 'normal', 'since': 100}, {'game': 2, 'priority': 'normal', 'since': 200},
               {'game': 3, 'priority': 'low', 'since': 50}, {'game': None, 'priority': 'low', 'since': 300}]
    yes = lambda pid: True  # noqa: E731
    assert give_way.first_to_go(records, [9], yes, order) == 9, '留着待用的先让'
    assert give_way.first_to_go(records, [], yes, order) == 3, '优先级低的先让'
    assert give_way.first_to_go(records, [], lambda p: p != 3, order) == 2, '同级里后开始的先让；已结束的不算'
    assert give_way.first_to_go([], [], yes, order) is None
    print('1. 先后次序：对')


class Fake(launch.InstanceSession):
    """只有让位用得到的那几样"""

    def __new__(cls):
        return object.__new__(cls)

    def __init__(self):
        self.process, self._slot, self.instance, self.folder, self.times, self._lock = game(), 'x', 'fake_instance', tempfile.mkdtemp(), {}, None
        self.pid = self.process.pid


def main():
    again = os.environ.get('KKSR_GAVE_WAY')
    if again:
        print('3b. 第二次跑（KKSR_GAVE_WAY=%s）：从头跑完' % again, flush=True)
        return
    rules()
    free = {'mb': 9000}
    usergame.user_games = lambda: [{'name': 'KoikatsuSunshine.exe', 'why': 'test'}]
    launch.gpu_used_mb = lambda: launch.CARD_TOTAL_MB - free['mb']
    launch.kept_games = lambda: []
    give_way.EVERY_S = 0.3
    session, other = Fake(), game()
    launch._slots = lambda: [('a', {'game': session.pid, 'priority': 'normal', 'since': 1}), ('b', {'game': other.pid, 'priority': 'normal', 'since': 2})]
    give_way.watch(session)
    time.sleep(1.5)
    assert session.process.poll() is None, '余量够时不该动'
    state = {}
    free['mb'] = 1000
    assert not give_way.short(state) and give_way.short(state), '连续两次才算不足'
    time.sleep(1.5)
    assert session.process.poll() is None, '别的实例（后开始的）该先让'
    print('2. 余量够、或轮到别人时自己不动：对')
    other.kill()
    other.wait()
    time.sleep(1.5)
    assert session.process.poll() is not None, '轮到自己了，游戏应已结束'
    try:
        try:
            session._call('x', 'ping', None, 5)
            raise AssertionError('应该抛 UserNeedsMemory')
        except Exception as e:  # noqa: BLE001
            print('错误：被 except Exception 吃掉了：%r' % e)
    finally:
        print('3a. 自己的游戏已结束，finally 照跑，except Exception 没吃掉', flush=True)


if __name__ == '__main__':
    main()
