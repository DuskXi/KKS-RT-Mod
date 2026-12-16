"""2026-12-12: video memory held beside a test run (vram_hold.cpp), to see what the bridge does on a card that is full.

    with pressure.hold(16000):   # MB
        ...

Only inside a heavy run (the card to itself): the other lines' games would lose their memory too. It lets go at once when the
user's own game starts (tools/standalone/kksr/usergame.py), when the block ends, when this process ends, and after --seconds.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import contextlib
import os
import subprocess
import sys
import threading

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
SOURCE = os.path.join(ROOT, 'tools', 'vram', 'vram_hold.cpp')
EXE = os.path.join(ROOT, 'obj', 'vram_hold', 'vram_hold.exe')
VCVARS = kks_paths.vcvars()


def build():
    if os.path.isfile(EXE) and os.path.getmtime(EXE) >= os.path.getmtime(SOURCE):
        return EXE
    folder = os.path.dirname(EXE)
    os.makedirs(folder, exist_ok=True)
    bat = os.path.join(folder, 'build.bat')
    with open(bat, 'w', encoding='ascii') as f:
        f.write('@echo off\r\ncall "%s" >nul 2>&1\r\ncl /nologo /EHsc /O2 /W4 /Fe:"%s" /Fo:"%s\\\\" "%s" d3d12.lib dxgi.lib\r\n' % (VCVARS, EXE, folder, SOURCE))
    done = subprocess.run(['cmd', '/c', bat], capture_output=True)
    if done.returncode != 0:
        raise RuntimeError('vram_hold.cpp: ' + (done.stdout + done.stderr).decode('mbcs', 'replace'))
    return EXE


@contextlib.contextmanager
def hold(megabytes, seconds=900, log=print):
    sys.path.insert(0, os.path.join(ROOT, 'tools', 'standalone', 'kksr'))
    import usergame
    if usergame.user_game_running():
        raise RuntimeError('用户的游戏正在运行：不占显存')
    p = subprocess.Popen([build(), str(int(megabytes)), str(int(seconds))], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True)
    over = threading.Event()

    def read():
        for line in p.stdout:
            log('  占显存：' + line.strip())

    def watch():
        while not over.wait(3) and p.poll() is None:
            if usergame.user_game_running():
                log('用户开了自己的游戏：立即放掉显存')
                p.stdin.close()
                return

    threading.Thread(target=read, daemon=True).start()
    threading.Thread(target=watch, daemon=True).start()
    try:
        yield p
    finally:
        over.set()
        with contextlib.suppress(OSError):
            p.stdin.close()
        try:
            p.wait(20)
        except subprocess.TimeoutExpired:
            p.kill()


if __name__ == '__main__':
    import time
    with hold(float(sys.argv[1]), float(sys.argv[2])):
        time.sleep(float(sys.argv[2]))
