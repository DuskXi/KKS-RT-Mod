"""用户独占规则（user_first.py）的离线检查：不开游戏，"用户的游戏"是本脚本起的一个空转 python 进程（KKSR_USER_FIRST_TEST），不影响别的线。
  1. 谁算用户的：不带 -kksr / -rtbot 的 KKS 算；带的不算；命令行一时读不到的不马上算；正在退出的自家实例不算
  2. 实例：看到用户的游戏后几秒内结束自己的游戏，名额和锁当场放掉，文件夹写上"不完整"；用户在玩和刚退出时不重跑，之后从头重跑
  3. 离线显卡检查（gpu_slot.py）：正在跑的被结束，之后从头再跑，返回码是第二次的
  1b. 别的游戏：只有确定的（铺满屏幕且在画、占 1.5 GB 以上且在画、名单里带 +）才全停，可疑的不停；看守记下的别的游戏各处都认，
      带上进程和依据；记录过期或进程没了就不算
  1c. 看守：宽限期内不动手，之后只结束我们的实例、绝不碰用户的；编译降级，用户退出并过了等待时间才恢复；没有用户时什么都不做
  4. 锁脚本（with_lock.ps1）：用户在玩时不开始，退出后才开始

    python tools/standalone/kksr/trials/user_first_check.py
"""
import os
import subprocess
import sys
import tempfile
import time

sys.stdout.reconfigure(encoding='utf-8')
KKSR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, KKSR)
PART = os.environ.get('USER_FIRST_PART')
AFTER = 4.0


def dummy(seconds=120):
    return subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(%d)' % seconds])


def who():
    import user_first as u
    lines = {1: 'KoikatsuSunshine.exe', 2: '"C:/x/KoikatsuSunshine.exe" -rtbot-serve a -kksr a', 3: 'CharaStudio.exe -rtbot', 4: None, 5: None, 6: 'CharaStudio.exe'}
    names = {1: 'KoikatsuSunshine.exe', 2: 'KoikatsuSunshine.exe', 3: 'CharaStudio.exe', 4: 'KoikatsuSunshine.exe', 5: 'KoikatsuSunshine.exe', 6: 'CharaStudio.exe', 7: 'chrome.exe'}
    u.processes = lambda: [(p, 0, n) for p, n in names.items()]
    u.command_line = lines.get
    u._slot_games = lambda: {5}
    users, ours = u.kks()
    assert [p for p, _ in users] == [1, 6] and [p for p, _ in ours] == [2, 3], (users, ours)
    u._unread.update({4: time.time() - 10, 5: time.time() - 10})
    assert [p for p, _ in u.kks()[0]] == [1, 4, 6], '一直读不到命令行、又不在名额里的才算用户的'
    procs = [(10, 1, 'Unity.exe'), (11, 10, 'UnityShaderCompiler.exe'), (12, 11, 'x.exe'), (20, 1, 'Unity.exe'), (21, 20, 'UnityShaderCompiler.exe'), (30, 1, 'csc.exe'), (40, 10, 'asus.exe')]
    line = {10: 'Unity.exe -batchmode -projectPath C:/p', 20: 'Unity.exe', 30: 'csc @C:/Users/x/project/kks_bridge/obj/a.rsp'}.get
    when = {10: 100, 11: 101, 12: 102, 20: 100, 21: 101, 30: 50, 40: 3}.get  # 40 比它"父进程" 10 早：10 号是后来重复使用的号
    assert u.compilers(procs, line, when) == {10, 11, 12, 30}, '只有批处理的 Unity 和它下面的、给我们的工作树编的；认错的孩子不算'
    print('1. 谁算用户的游戏、谁算我们的编译：对', flush=True)


def others():
    import usergame as g
    q = lambda **k: dict({'pid': 1, 'name': 'x.exe', 'mb': 0, 'engine3d': 0, 'foreground': False, 'full': False}, **k)
    for row, why, want in ((q(foreground=True, full=True, engine3d=40, mb=300), 'foreground, 3D 40 %', True),
                           (q(foreground=True, full=True, engine3d=0), 'foreground, full screen', False),      # 铺满屏幕但没在画
                           (q(foreground=True, engine3d=70, mb=77), 'foreground, 3D 70 %', False),             # 播放器那一类
                           (q(engine3d=60, mb=77), '3D 60 %', False), (q(mb=4000, engine3d=45), '4000 MB', True),
                           (q(mb=1000, engine3d=45), '1000 MB', False), (q(), 'listed (+)', True), (q(mb=9000, engine3d=90), None, False)):
        assert g.sure(row, why) == want, (row, why)
    assert 'cloudmusic.exe' in g.EXCLUDED and g.big_card().startswith('luid_0x'), g.big_card()
    folder = tempfile.mkdtemp(prefix='user_first_')
    mark = os.path.join(folder, 'stand_in.txt')
    code = "import sys; sys.path.insert(0, r'%s'); import user_first as u; print(u.held() or '可以开')" % KKSR
    shell = ". '%s'; $h = Get-UserHold; if ($h) { $h } else { '可以开' }" % os.path.join(ROOT, 'tools', 'rtbot', 'user_first.ps1')
    env = dict(os.environ, KKSR_USER_FIRST_TEST=mark, KKSR_USER_FIRST_AFTER_S='60', PYTHONIOENCODING='utf-8')

    def ask(when, pid):
        with open(os.path.join(folder, 'user_first_seen'), 'w', encoding='utf-8') as f:
            f.write('%.1f %d Endfield.exe|前台，显存 6000 MB，3D 80 %%' % (when, pid))
        a = subprocess.run([sys.executable, '-c', code], env=env, capture_output=True).stdout.decode('utf-8').strip()
        b = subprocess.run(['powershell', '-NoProfile', '-Command', '[Console]::OutputEncoding=[Text.Encoding]::UTF8; ' + shell], env=env, capture_output=True).stdout.decode('utf-8').strip()
        return a, b
    for x in ask(time.time(), os.getpid()):
        assert x.startswith('用户在玩（Endfield.exe，进程 %d，判断依据：前台' % os.getpid()), x
    for x in ask(time.time() - 30, os.getpid()) + ask(time.time() - 5, 999999):
        assert x.startswith('用户刚退出游戏（Endfield.exe）'), x
    for x in ask(time.time() - 100, os.getpid()):
        assert x == '可以开', x
    print('1b. 别的游戏：确定的才全停，说明写出进程和依据；Python 和 PowerShell 两边一致', flush=True)


def guard():
    """看守的循环照真的跑，进程表、结束和降级换成记录"""
    import importlib
    import threading
    import user_first
    u = importlib.reload(user_first)
    folder = tempfile.mkdtemp(prefix='user_first_')
    u.TEST, u.SEEN, u.GUARD, u.LOG = None, os.path.join(folder, 'seen'), os.path.join(folder, 'guard'), os.path.join(folder, 'log')
    u.GRACE_S, u.AFTER_S = 2.0, 3.0
    state, done, t0 = {'user': False}, [], time.time()
    ours = {201: 'KoikatsuSunshine.exe -kksr a', 202: 'CharaStudio.exe -rtbot-serve b'}
    u.kks = lambda: ([(100, 'KoikatsuSunshine.exe')] if state['user'] else [], list(ours.items()))
    u.end = lambda pid: (done.append(('结束', pid, time.time())), ours.pop(pid, None))
    u.compilers = lambda: {301}
    u.quieten = lambda pids, before: [done.append(('降级', p, time.time())) or before.__setitem__(p, 0x4000) for p in pids if p not in before]
    u.restore = lambda before: (done.append(('恢复', sorted(before), time.time())), before.clear())
    u._others = lambda: None
    threading.Thread(target=u.guard, daemon=True).start()
    time.sleep(2.5)
    assert not done, ('没有用户的游戏就动手了', done)
    state['user'], t = True, time.time()
    until(lambda: len([d for d in done if d[0] == '结束']) == 2, 8, '看守结束遗留的实例')
    assert {d[1] for d in done if d[0] == '结束'} == {201, 202}, done
    first = min(d[2] for d in done if d[0] == '结束') - t
    assert first >= 2.0 and any(d[0] == '降级' for d in done), (first, done)
    state['user'], t = False, time.time()
    back = until(lambda: any(d[0] == '恢复' for d in done), 10, '恢复编译') - t
    assert back >= 1.5, back
    with open(u.GUARD, 'w') as f:
        f.write('1 99')  # 让它把位置交出去
    print('1c. 看守：用户没玩时不动；宽限 2 秒后 %.1f 秒结束两个遗留实例，没碰用户的；编译降级，用户退出 %.1f 秒后恢复' % (first, back), flush=True)


def session_part(folder):
    """子进程：一个假会话，轮到让位"""
    import launch
    import give_way
    import user_first

    class Fake(launch.InstanceSession):
        def __new__(cls):
            return object.__new__(cls)

        def __init__(self):
            self.process, self._slot, self.instance, self.folder, self.times = dummy(), os.path.join(folder, 'slot.json'), 'fake_instance', folder, {}
            open(self._slot, 'w').close()
            self._lock, self.pid = None, self.process.pid
    waited = user_first.wait('重跑的脚本') if os.environ.get('KKSR_GAVE_WAY') else 0
    if waited or os.environ.get('KKSR_GAVE_WAY'):
        print('重跑，等了 %.1f 秒' % waited, flush=True)
        with open(os.path.join(folder, 'whole.txt'), 'w') as f:
            f.write(str(time.time()))
        sys.exit(7)
    launch.kept_games = lambda: []
    s = Fake()
    give_way.watch(s)
    with open(os.path.join(folder, 'running.txt'), 'w') as f:
        f.write(str(s.pid))
    for _ in range(200):
        time.sleep(0.1)
        try:
            s._call('x', 'ping', None, 5) if getattr(s, 'gave_way', None) else None
        except Exception as e:  # noqa: BLE001
            print('错误：被 except Exception 吃掉了 %r' % e, flush=True)
            sys.exit(1)
    sys.exit(1)


def gpu_part(folder):
    """子进程：gpu_slot 的整条路，名额目录和显卡读数换成假的"""
    import launch
    import gpu_slot
    launch.SLOTS, launch.WAITING = os.path.join(folder, 'slots'), os.path.join(folder, 'slots', 'waiting')
    os.makedirs(launch.WAITING, exist_ok=True)
    launch._slots, launch._waiters, launch.gpu_used_mb = lambda: [], lambda: [], lambda: 0
    launch._heavy_queued, launch._open_shared_lock = lambda: False, lambda alone=False: 0
    launch.user_game_running = lambda: False
    launch.ctypes.windll.kernel32.CloseHandle.argtypes = [launch.ctypes.c_void_p]
    count = os.path.join(folder, 'count.txt')
    work = "import os,sys,time; p=r'%s'; n=int(open(p).read()) if os.path.exists(p) else 0; open(p,'w').write(str(n+1)); time.sleep(60 if n==0 else 0.5); sys.exit(5)" % count
    sys.argv = ['gpu_slot.py', '--mb', '100', '--', sys.executable, '-c', work]
    sys.exit(gpu_slot.main())


def until(test, seconds, what):
    end = time.time() + seconds
    while time.time() < end:
        if test():
            return time.time()
        time.sleep(0.05)
    raise AssertionError('没等到：' + what)


def stand_in_run(part, running, stopped, after):
    """子进程跑起来 → "用户的游戏"出现 → 量多久停下 → 它退出 → 量多久后重跑完；返回 (停下用时, 退出后多久跑完, 返回码, 输出)"""
    folder = tempfile.mkdtemp(prefix='user_first_')
    mark = os.path.join(folder, 'stand_in.txt')
    env = dict(os.environ, USER_FIRST_PART=part, USER_FIRST_FOLDER=folder, KKSR_USER_FIRST_TEST=mark, KKSR_USER_FIRST_AFTER_S=str(AFTER), PYTHONIOENCODING='utf-8')
    out = open(os.path.join(folder, 'out.txt'), 'w+', encoding='utf-8')
    p = subprocess.Popen([sys.executable, os.path.abspath(__file__)], env=env, stdout=out, stderr=subprocess.STDOUT)
    until(lambda: running(folder), 30, part + ' 跑起来')
    time.sleep(1.0)
    user = dummy()
    with open(mark, 'w') as f:
        f.write(str(user.pid))
    t = time.time()
    stop = until(lambda: stopped(folder), 10, part + ' 让出') - t
    time.sleep(3)
    assert p.poll() is None, part + '：用户还在玩就跑完了'
    user.kill()
    user.wait()
    t = time.time()
    code = p.wait(timeout=60)
    out.seek(0)
    return stop, time.time() - t, code, out.read(), folder


def alive(path):
    import user_first
    try:
        pid = int(open(path).read())
    except (OSError, ValueError):
        return True
    return any(q == pid for q, _, _ in user_first.processes())


def main():
    who()
    others()
    guard()
    stop, again, code, text, folder = stand_in_run(
        'session', lambda f: os.path.exists(os.path.join(f, 'running.txt')),
        lambda f: not alive(os.path.join(f, 'running.txt')) and not os.path.exists(os.path.join(f, 'slot.json')), None)
    assert code == 7 and os.path.exists(os.path.join(folder, 'whole.txt')) and os.path.exists(os.path.join(folder, 'GAVE_WAY.txt')), text
    assert again >= AFTER - 1.5, '用户刚退出就重跑了：%.1f 秒' % again
    print('2. 实例：%.1f 秒内结束游戏并放掉名额；用户退出 %.1f 秒后从头重跑完（规定等 %.0f 秒）' % (stop, again, AFTER), flush=True)
    stop, again, code, text, folder = stand_in_run(
        'gpu', lambda f: os.path.exists(os.path.join(f, 'count.txt')), lambda f: '从头再跑' in open(os.path.join(f, 'out.txt'), encoding='utf-8').read(), None)
    assert code == 5 and open(os.path.join(folder, 'count.txt')).read() == '2' and again >= AFTER - 1.5, text
    print('3. 离线显卡检查：%.1f 秒内结束，用户退出 %.1f 秒后第二次跑完，返回码对' % (stop, again), flush=True)
    folder = tempfile.mkdtemp(prefix='user_first_')
    mark, done = os.path.join(folder, 'stand_in.txt'), os.path.join(folder, 'done.txt')
    script = os.path.join(folder, 'work.ps1')
    with open(script, 'w', encoding='utf-8-sig') as f:
        f.write("Set-Content -LiteralPath '%s' -Value 1\n" % done)
    user = dummy()
    with open(mark, 'w') as f:
        f.write(str(user.pid))
    env = dict(os.environ, KKSR_USER_FIRST_TEST=mark, KKSR_USER_FIRST_AFTER_S=str(AFTER))
    log = os.path.join(folder, 'out.txt')
    said = lambda: open(log, 'rb').read()
    with open(log, 'wb') as out:
        p = subprocess.Popen(['powershell', '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', os.path.join(ROOT, 'tools', 'rtbot', 'with_lock.ps1'), '-Script', script, '-Load', 'light'],
                             env=env, stdout=out, stderr=subprocess.STDOUT)
    # 用户在玩：不排队、不拿锁；退出后：排队（别的线占着真的锁时）或拿到锁
    turn = lambda: b'queued:' in said() or b'the lock is ours' in said()
    until(lambda: b'with_lock:' in said(), 60, 'with_lock 说出在等')
    time.sleep(4)
    assert not turn() and not os.path.exists(done) and p.poll() is None, '用户在玩，锁脚本却动了'
    user.kill()
    user.wait()
    t = time.time()
    until(turn, 60, 'with_lock 去排队或拿锁')
    print('4. 锁脚本：用户在玩时不排队也不拿锁，退出 %.1f 秒后才去（%s）' % (time.time() - t, '拿到锁' if b'the lock is ours' in said() else '排上队'), flush=True)
    p.kill()
    print('全部通过')


if __name__ == '__main__':
    if PART == 'session':
        session_part(os.environ['USER_FIRST_FOLDER'])
    elif PART == 'gpu':
        gpu_part(os.environ['USER_FIRST_FOLDER'])
    else:
        main()
