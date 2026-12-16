"""显存线 2026-12-12：实例的资产驻留（KKSR_RESIDENT，默认开，没有上限）在走过不同场景时占多少显存 / 内存。
轻任务（2 人、不计时），这条线自己的实例。两局：驻留开（默认）、驻留关（KKSR_RESIDENT=0）。每局：
  刚开机的标题 → 三张不同的图（各 2 人，停 30 s）→ 回标题停 25 s → 第一张图再进一次停 30 s。
旁边要跑 gpu_by_process.ps1（按实例目录取 Windows 每进程显存）。打印每段的起止时间，再从采样表里取每段显存中位数；
私有内存取实例自己的性能记录。

    python tools/vram/residency_memory.py --csv <采样表.csv>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv
import glob
import os
import sys
import time

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
MAPS = (('MinsyukuOutside', dict(spawn='1.61,0,-62.27', door='19|18')), ('HotelOutside', dict(spawn='-53.95,0,-74.61', door='')),
        ('Beach', {}))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def utc():
    return time.strftime('%H:%M:%S', time.gmtime())


OWNER = ('Performance', 'Release composites of characters gone')


ACCOUNT = ('Performance', 'Account for memory now')


def instance_pid():
    """这条线的实例进程号（按可执行文件目录找）。"""
    import subprocess
    out = subprocess.run(['powershell', '-NoProfile', '-Command',
                          "Get-Process KoikatsuSunshine -ErrorAction SilentlyContinue | Where-Object { $_.Path -like '*line_kks_bridge_vram*' } | "
                          "Select-Object -First 1 -ExpandProperty Id"], capture_output=True, text=True).stdout.strip()
    return int(out) if out.isdigit() else None


def account(bot, label, folder_notes):
    """一步的内存记账：进程内（日志里的 Memory account 行）+ 进程外按区域（regions.ps1），写进 folder_notes。"""
    import subprocess
    bot.set(*ACCOUNT, 'false')
    bot.wait(1)
    bot.set(*ACCOUNT, 'true')
    bot.wait(6)
    pid = instance_pid()
    if pid:
        out = subprocess.run(['powershell', '-NoProfile', '-File', os.path.join(_HERE, 'regions.ps1'), '-ProcessId', str(pid)],
                             capture_output=True, text=True, encoding='utf-8', errors='replace').stdout
        folder_notes.append((label, out))


HEAP = ('Performance', 'Find holders of the managed heap')


def heap(bot):
    """一次托管堆持有者扫描（写进日志，Managed heap 行）。"""
    bot.set(*HEAP, 'false')
    bot.wait(1)
    bot.set(*HEAP, 'true')
    bot.wait(45)


CARDS_GONE = ('Performance', 'Release the cards of characters gone')


def run(resident, owner=None, cards=None):
    if resident is not None:
        os.environ['KKSR_RESIDENT'] = '1' if resident else '0'
    marks, pictures, notes = [], [], []
    memory = '--memory' in sys.argv
    # 2026-12-12（非强保真需求一律降压力）：内存和分辨率基本无关，用 fast 档（1080p）；要保真档时写 --tier faithful
    session = Session(idle=900, instance=True, tier=arg('--tier', 'fast'), load='light').start()
    try:
        with Bot(session=session, name='residency_memory_' + ('on' if resident else 'off'), caps=['config']) as bot:
            if '--census' in sys.argv:  # 普查：每 10 s 一次，好让每段里都有一次新普查
                for key, value in (('Record performance', 'true'), ('Texture census interval (s)', '10'), ('Render texture ledger', 'true'),
                                   ('Record texture makers', 'true'), ('Census finds texture users', 'true')):
                    bot.set('Performance', key, value)
            if owner is not None:
                bot.set(*OWNER, 'true' if owner else 'false')
            if cards is not None:  # 修法 F 的 A/B
                bot.set(*CARDS_GONE, 'true' if cards else 'false')
            bot.wait(20)
            start = utc()
            bot.wait(20)
            marks.append(('刚开机的标题', start, utc()))
            if memory:
                account(bot, '刚开机的标题', notes)
            for i, (name, keys) in enumerate(MAPS):
                members = [(CARDS[(1 + 2 * i + k) % len(CARDS)], 4) for k in range(2)]  # 每张图换两张新卡
                begun = time.time()
                bot.scene('res_%d' % i, member=members, settle=12, staybefore=2, mapmatch=name, cycle='Daytime', **keys)
                print('  载入 %s：%.1f s' % (name, time.time() - begun), flush=True)
                bot.wait(5)
                start = utc()
                bot.wait(30)
                marks.append(('第 %d 张图 %s' % (i + 1, name), start, utc()))
                if memory:
                    account(bot, '第 %d 张图 %s' % (i + 1, name), notes)
                if i == 0 and '--heap' in sys.argv:
                    heap(bot)
                if i == 0 and '--pictures' in sys.argv:
                    pictures += bot.shots('first', shots='group', groupviews='front', portraits='', steady=5)['pictures']
            bot.leave()
            bot.wait(10)
            start = utc()
            bot.wait(20)
            marks.append(('回到标题', start, utc()))
            if memory:
                account(bot, '回到标题', notes)
            if '--heap' in sys.argv:
                heap(bot)
            members = [(CARDS[1], 4), (CARDS[2], 4)]
            begun = time.time()
            bot.scene('res_again', member=members, settle=12, staybefore=2, mapmatch=MAPS[0][0], cycle='Daytime', **MAPS[0][1])
            print('  再进 %s：%.1f s' % (MAPS[0][0], time.time() - begun), flush=True)
            bot.wait(5)
            start = utc()
            bot.wait(30)
            marks.append(('第一张图再进', start, utc()))
            if memory:
                account(bot, '第一张图再进', notes)
            if '--pictures' in sys.argv:
                pictures += bot.shots('again', shots='group', groupviews='front', portraits='', steady=5)['pictures']
    finally:
        session.close()
    if notes:
        with open(os.path.join(session.folder, 'regions.txt'), 'w', encoding='utf-8') as f:
            for label, text in notes:
                f.write('## %s\n%s\n' % (label, text))
    return session.folder, marks, pictures


def main():
    path = arg('--csv', '')
    which = arg('--resident', 'both')  # both / on / off
    if '--owner' in sys.argv:  # 修法 E 的 A/B：开关关 / 开各一局，驻留用实例默认
        results = [(label, run(None, owner)) for label, owner in (('走了的人的合成贴图：不放（关）', False), ('放（开）', True))]
    elif '--cards' in sys.argv:  # 修法 F 的 A/B：走了的人的卡片不放 / 放各一局
        results = [(label, run(None, None, on)) for label, on in (('走了的人的卡片：不放（关）', False), ('放（开）', True))]
    else:
        results = [(label, run(on)) for label, on in (('驻留开（默认）', True), ('驻留关', False)) if which == 'both' or which == ('on' if on else 'off')]
    win = []
    if path and os.path.exists(path):
        for row in list(csv.reader(open(path, encoding='utf-8-sig')))[1:]:
            if len(row) > 5 and 'line_kks_bridge_vram' in row[5]:
                win.append((row[0], float(row[3])))
    for label, (folder, marks, pictures) in results:
        print('\n== %s：%s' % (label, folder))
        for name, a, b in marks:
            v = sorted(d for t, d in win if a <= t <= b)
            print('  %-26s %s–%s  Windows 显存中位 %s MB' % (name, a, b, '%.0f' % v[len(v) // 2] if v else '没采到'))
        if len(pictures) == 2:
            from empty_camera_check import difference
            print('  第一张图整幅画面，第一次 ↔ 再进：%s' % difference(*(os.path.join(folder, p) for p in pictures)))
        log = os.path.join(folder, 'game.log')
        if os.path.exists(log):
            with open(log, encoding='utf-8', errors='replace') as f:
                lines = [l for l in f if 'Dropped composites: released' in l]
            if lines:
                print('  ' + lines[-1][lines[-1].index('Dropped composites'):].rstrip()[:420])
            errors = {}  # 日志里的异常行 -> 次数
            with open(log, encoding='utf-8', errors='replace') as f:
                for l in f:
                    if 'Cards of characters gone' in l:
                        print('  ' + l[l.index('Cards of'):].rstrip()[:200])
                    if 'Exception' in l:
                        errors[l.strip()[:150]] = errors.get(l.strip()[:150], 0) + 1
                    if 'Managed heap' in l:
                        print('  ' + l[l.index('Managed heap'):].rstrip()[:330])
                    if 'Memory account' in l:
                        print('  ' + l[l.index('Memory account'):].rstrip()[:700])
            print('  日志里的异常：%d 次，%d 种' % (sum(errors.values()), len(errors)))
            for text, n in sorted(errors.items(), key=lambda x: -x[1])[:8]:
                print('    %d 次 %s' % (n, text))


if __name__ == '__main__':
    main()
