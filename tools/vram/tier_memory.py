"""显存线 2026-12-12（各档的载入峰值和稳定值，给实例名额规则用）。这条线自己的实例，依次 fastest / fast / balanced /
faithful 四档，同一个场景（MinsyukuOutside，2 人）：标题稳定 → 载入（峰值 = 从发载入命令到落定后 20 s 的最大值）→ 停 30 s
（稳定值 = 最后 25 s 的中位数）。显存取 Windows 每进程专用显存（采样脚本 1 秒一行，按实例目录挑），内存取进程的私有 / 工作集。

    python tools/vram/tier_memory.py --csv <1 秒采样表.csv> [--tiers fastest,fast,balanced,faithful]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv
import glob
import os
import subprocess
import sys
import threading
import time

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402
from residency_memory import instance_pid  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def utc():
    return time.strftime('%H:%M:%S', time.gmtime())


class RamPoll(threading.Thread):
    """每秒问一次进程的私有 / 工作集（MB），峰值和最后的中位数用。"""

    def __init__(self, pid):
        super().__init__(daemon=True)
        self.pid, self.rows, self.stop = pid, [], False

    def run(self):
        code = ("while ($true) { $p = Get-Process -Id %d -ErrorAction SilentlyContinue; if (-not $p) { break }; "
                "'{0:F0} {1:F0}' -f ($p.PrivateMemorySize64/1MB), ($p.WorkingSet64/1MB); Start-Sleep -Milliseconds 900 }" % self.pid)
        self.proc = subprocess.Popen(['powershell', '-NoProfile', '-Command', code], stdout=subprocess.PIPE, text=True)
        for line in self.proc.stdout:
            if self.stop:
                break
            v = line.split()
            if len(v) == 2:
                self.rows.append((utc(), float(v[0]), float(v[1])))

    def end(self):
        self.stop = True
        try:
            self.proc.kill()
        except Exception:
            pass


def med(v):
    v = sorted(v)
    return v[len(v) // 2] if v else float('nan')


def main():
    path = arg('--csv', '')
    out = []
    for tier in arg('--tiers', 'fastest,fast,balanced,faithful').split(','):
        # 2026-12-12：只传 tier='balanced' 时启动器不会打开超分（实测记录是 native MSAA 8x，等于又跑一遍 faithful），要自己带上
        more = {'upscale': 'Fsr'} if tier == 'balanced' else {}
        session = Session(idle=900, instance=True, tier=tier, load='light', **more).start()
        try:
            with Bot(session=session, name='tier_memory_' + tier, caps=['config']) as bot:
                bot.wait(15)
                poll = RamPoll(instance_pid())
                poll.start()
                members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(2)]
                start = utc()
                bot.scene('tier_' + tier, member=members, settle=12, staybefore=2, mapmatch='MinsyukuOutside', cycle='Daytime',
                          spawn='1.61,0,-62.27', door='19|18')
                bot.wait(20)
                peak_end = utc()
                bot.wait(30)
                end = utc()
                poll.end()
        finally:
            session.close()
        out.append((tier, session.folder, start, peak_end, end, poll.rows))
        print('%s：%s，载入 %s，峰值窗口到 %s，稳定到 %s' % (tier, session.folder, start, peak_end, end), flush=True)
    win = []
    if path:
        for row in list(csv.reader(open(path, encoding='utf-8-sig')))[1:]:
            if len(row) > 5 and 'line_kks_bridge_vram' in row[5]:
                win.append((row[0], float(row[3])))
    print('\n档位       | 显存 峰值 / 稳定（Windows 专用 MB） | 私有 峰值 / 稳定 | 工作集 峰值 / 稳定')
    for tier, folder, start, peak_end, end, ram in out:
        vp = [d for t, d in win if start <= t <= peak_end]
        vs = [d for t, d in win if peak_end < t <= end][5:]
        rp = [r for r in ram if start <= r[0] <= peak_end]
        rs = [r for r in ram if peak_end < r[0] <= end][5:]
        print('%-10s | %6.0f / %6.0f                     | %6.0f / %6.0f | %6.0f / %6.0f'
              % (tier, max(vp) if vp else float('nan'), med(vs), max((r[1] for r in rp), default=float('nan')), med([r[1] for r in rs]),
                 max((r[2] for r in rp), default=float('nan')), med([r[2] for r in rs])))


if __name__ == '__main__':
    main()
