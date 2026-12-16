"""显存线 2026-12-12（22:33 可用内存只剩 2.8 GB，有实例还在载入、工作集 14–16 GB）：一个实例从进程出现到载入落定的
工作集 / 私有内存曲线，0.25 秒一行，看驱动映射的着色器缓存在启动和载入期间占多少、裁剪跟不跟得上。

    python tools/vram/start_memory_probe.py [--label 旧版] [--runs 2] [--tier fast] [--big] [--outside off|on|both]
                                            [--people 17 --tier heavy --upscale Fsr]

--big：只算拿到 16 GB 缓存文件的局。驱动按"同时在跑的第几个进程"分配缓存文件，第一个拿大的，后面的拿 1 GB、512 MB……拿到小的
那局什么也说明不了（12-12 晚先跑的两局就是这样）。开局前等大文件空出来，开局后核对，没拿到就关掉重来。
--outside on：进程出现后由本脚本从外面裁（EmptyWorkingSet），直到插件自己的裁剪线程接手；治插件加载之前那一段。both：轮流。

输出：启动段（进程出现到能接指令）和载入段各自的工作集峰值、超过 8 GB 的秒数、耗时，以及日志里的裁剪行；曲线存进会话目录。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import ctypes as C
import glob
import os
import sys
import threading
import time
from ctypes import wintypes as W

import psutil

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
MINE = 'kksr_instances\\line_kks_bridge_vram'
MB = 1048576.0


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


K = C.WinDLL('kernel32', use_last_error=True)


class Region(C.Structure):  # MEMORY_BASIC_INFORMATION64
    _fields_ = [('base', C.c_uint64), ('alloc', C.c_uint64), ('alloc_protect', W.DWORD), ('pad', W.DWORD), ('size', C.c_uint64),
                ('state', W.DWORD), ('protect', W.DWORD), ('type', W.DWORD), ('pad2', W.DWORD)]


K.OpenProcess.restype = W.HANDLE
K.OpenProcess.argtypes = [W.DWORD, W.BOOL, W.DWORD]
K.CloseHandle.argtypes = [W.HANDLE]
K.VirtualQueryEx.restype = C.c_size_t
K.VirtualQueryEx.argtypes = [W.HANDLE, C.c_uint64, C.POINTER(Region), C.c_size_t]
K.K32GetMappedFileNameW.argtypes = [W.HANDLE, C.c_uint64, W.LPWSTR, W.DWORD]
K.K32EmptyWorkingSet.argtypes = [W.HANDLE]


def mapped(pid, least=256 << 20):
    """这个进程里有文件名的大映射：[(MB, 文件名)]。只读查询。"""
    h = K.OpenProcess(0x0410, False, pid)
    found, at, m = [], 0, Region()
    if not h:
        return found
    while K.VirtualQueryEx(h, at, C.byref(m), C.sizeof(m)):
        if m.type == 0x40000 and m.state == 0x1000 and m.size >= least:
            name = C.create_unicode_buffer(1024)
            if K.K32GetMappedFileNameW(h, m.base, name, 1024):
                found.append((m.size >> 20, os.path.basename(name.value)))
        if m.base + m.size <= at:
            break
        at = m.base + m.size
    K.CloseHandle(h)
    return found


def big(pid):
    return any(mb >= 8192 for mb, _ in mapped(pid))


def wait_big_free():
    """等到没有别的游戏进程占着大缓存文件。"""
    told = False
    while True:
        holders = [p.pid for p in psutil.process_iter(['name']) if p.info['name'] in ('KoikatsuSunshine.exe', 'CharaStudio.exe') and big(p.pid)]
        if not holders:
            return
        if not told:
            print('  等大缓存文件空出来（进程 %s 占着）' % holders, flush=True)
            told = True
        time.sleep(10)


class Watch(threading.Thread):
    """等本线实例的游戏进程出现，然后每 0.25 秒记一行：时刻、工作集、私有、整机可用、缺页数。"""

    def __init__(self, outside=False):
        super().__init__(daemon=True)
        self.rows, self.born, self.stop = [], None, False
        self.outside, self.trims, self.trim_ms, self.last_trim = outside, 0, 0.0, 0.0
        # 本线可能同时有另一局（别的脚本）：动手之前就在的进程不认
        self.old = {p.pid for p in psutil.process_iter()}

    def find(self):
        for p in psutil.process_iter(['name']):
            if p.pid not in self.old and p.info['name'] in ('KoikatsuSunshine.exe', 'CharaStudio.exe'):
                try:
                    if MINE in p.exe():
                        return p
                except psutil.Error:
                    pass
        return None

    def run(self):
        game = None
        while not self.stop and game is None:
            game = self.find()
            time.sleep(0.2)
        if game is None:
            return
        self.born, self.pid = game.create_time(), game.pid
        while not self.stop:
            try:
                m = game.memory_info()
            except psutil.Error:
                return
            self.rows.append((time.time(), m.wset / MB, m.private / MB, psutil.virtual_memory().available / MB, m.num_page_faults))
            # 从外面裁：工作集比私有多 2 GB 以上（多出来的是文件页），进程出现后 40 秒内；只动自己刚开的这个实例
            if self.outside and time.time() - self.born < 40 and m.wset - m.private > 2048 * MB and time.time() - self.last_trim > 1:
                h = K.OpenProcess(0x0500, False, game.pid)  # PROCESS_QUERY_INFORMATION | PROCESS_SET_QUOTA
                begun = time.perf_counter()
                done = bool(h) and bool(K.K32EmptyWorkingSet(h))
                self.trim_ms += (time.perf_counter() - begun) * 1000
                self.trims += done
                self.last_trim = time.time()
                if h:
                    K.CloseHandle(h)
            time.sleep(0.25)


def part(rows, a, b):
    rows = [r for r in rows if a <= r[0] <= b]
    if not rows:
        return '没采到'
    over = sum(y[0] - x[0] for x, y in zip(rows, rows[1:]) if x[1] > 8000)
    return '用时 %.1f s，工作集峰值 %.0f MB，超过 8 GB 共 %.1f s，私有峰值 %.0f MB，工作集减私有最大 %.0f MB' % (
        b - a, max(r[1] for r in rows), over, max(r[2] for r in rows), max(r[1] - r[2] for r in rows))


def main():
    label = arg('--label', '')
    outsides = {'off': [False], 'on': [True], 'both': [False, True]}[arg('--outside', 'off')]
    wanted, done, tries = int(arg('--runs', '2')), 0, 0
    while done < wanted and tries < wanted * 5:
        tries += 1
        n, outside = done, outsides[done % len(outsides)]
        if '--big' in sys.argv:
            wait_big_free()
        watch = Watch(outside)
        watch.start()
        tier, people = arg('--tier', 'fast'), int(arg('--people', '2'))
        more = {'upscale': arg('--upscale', '')} if '--upscale' in sys.argv else {}
        session = Session(idle=1800, instance=True, tier=tier, load='heavy' if tier == 'heavy' else 'light', **more).start()
        ready = time.time()
        if getattr(session, 'pid', None) not in (None, getattr(watch, 'pid', None)):
            print('  警告：采样的进程 %s 不是这一局的 %s，这一局作废' % (getattr(watch, 'pid', None), session.pid), flush=True)
        maps = mapped(watch.pid) if getattr(watch, 'pid', None) else []
        if '--big' in sys.argv and not any(mb >= 8192 for mb, _ in maps):
            print('  这一局没拿到大缓存文件（%s），不算，重来' % maps, flush=True)
            session.close()
            watch.stop = True
            continue
        done += 1
        try:
            with Bot(session=session, name='start_memory', caps=['config']) as bot:
                bot.wait(5)
                begun = time.time()
                bot.scene('start_memory', member=[(CARDS[(1 + i) % len(CARDS)], 4) for i in range(people)], settle=12, staybefore=2, mapmatch='MinsyukuOutside',
                          cycle='Daytime', spawn='1.61,0,-62.27', door='19|18')
                loaded = time.time()
                bot.wait(45)
                end = time.time()
        finally:
            session.close()
            watch.stop = True
        rows = watch.rows
        with open(os.path.join(session.folder, 'start_memory.csv'), 'w', encoding='utf-8') as f:
            f.write('进程出现后秒,工作集MB,私有MB,整机可用MB,累计缺页\n')
            f.writelines('%.2f,%.0f,%.0f,%.0f,%d\n' % (r[0] - watch.born, r[1], r[2], r[3], r[4]) for r in rows)
        print('== %s 第 %d 局 %s' % (label, n + 1, session.folder))
        print('  映射 %s；从外面裁：%s，%d 次，共 %.0f ms' % (maps, '开' if outside else '关', watch.trims, watch.trim_ms))
        print('  启动：' + part(rows, watch.born, ready))
        print('  载入：' + part(rows, begun, loaded))
        print('  载入后 45 秒：' + part(rows, loaded, end))
        last = sorted(rows[-60:], key=lambda r: r[1])
        if last:
            print('  稳定（最后 15 秒中位）：工作集 %.0f MB，私有 %.0f MB' % (last[len(last) // 2][1], sorted(r[2] for r in last)[len(last) // 2]))
        print('  时刻（UTC）：载入 %s，落定 %s，结束 %s' % tuple(time.strftime('%H:%M:%S', time.gmtime(t)) for t in (begun, loaded, end)))
        step = max(1, len(rows) // 40)
        print('  曲线（秒:工作集/私有 GB）：' + ' '.join('%.0f:%.1f/%.1f' % (r[0] - watch.born, r[1] / 1024, r[2] / 1024) for r in rows[::step]))
        with open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'Mapped caches' in line:
                    print('  ' + line[line.index('Mapped caches'):].rstrip()[:230])
        sys.stdout.flush()


if __name__ == '__main__':
    main()
