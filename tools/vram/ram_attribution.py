"""显存线 2026-12-12：轻场景私有内存里"认不出来的"7–8 GB 归谁。两局，同一张图 2 人：
  甲：默认；  乙：光追桥不加载（实例自己的配置 [General] Enabled = false，跑完改回原样）。
每局：刚开机标题 → 区域扫描（带映射文件名）→ 场景停 30 s → 区域扫描。两局的差就是光追桥和它的 D3D12 设备、驱动带来的。
私有 / 工作集直接问进程（Get-Process），不靠插件。

    python tools/vram/ram_attribution.py
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import subprocess
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402
from residency_memory import instance_pid  # noqa: E402



def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
CFG = kks_paths.state(r'kksr_instances\line_kks_bridge_vram\BepInEx\config\kks.rtbridge.cfg')


def set_enabled(value):
    """[General] Enabled 改成 value（true / false），返回原值。只在我的实例没有在跑时改。"""
    if instance_pid():
        raise RuntimeError('实例还在跑，不改配置')
    with open(CFG, encoding='utf-8') as f:
        lines = f.read().split('\n')
    section, old = '', None
    for i, l in enumerate(lines):
        if l.startswith('['):
            section = l.strip()
        elif section == '[General]' and l.startswith('Enabled = '):
            old = l[len('Enabled = '):].strip()
            lines[i] = 'Enabled = ' + value
    if old is None:
        raise RuntimeError('没找到 [General] Enabled')
    with open(CFG, 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines))
    return old


def snapshot(label, out):
    pid = instance_pid()
    mem = subprocess.run(['powershell', '-NoProfile', '-Command',
                          "$p = Get-Process -Id %d; '{0:F0} {1:F0}' -f ($p.PrivateMemorySize64/1MB), ($p.WorkingSet64/1MB)" % pid],
                         capture_output=True, text=True).stdout.split()
    regions = subprocess.run(['powershell', '-NoProfile', '-File', os.path.join(_HERE, 'regions.ps1'), '-ProcessId', str(pid)],
                             capture_output=True).stdout
    try:  # PowerShell 5.1 把输出按控制台代码页编码（GBK），不是 UTF-8
        regions = regions.decode('utf-8')
    except UnicodeDecodeError:
        regions = regions.decode('gbk', errors='replace')
    out.append('## %s：私有 %s MB，工作集 %s MB\n%s' % (label, mem[0], mem[1], regions))
    print('%s：私有 %s MB，工作集 %s MB' % (label, mem[0], mem[1]), flush=True)


def run(label, dirty='stop'):
    out = []
    session = Session(idle=900, instance=True, native=True, load='light').start()
    try:
        with Bot(session=session, name='ram_attribution', caps=['config'], dirty=dirty) as bot:
            bot.wait(int(arg('--title-wait', '15')))
            snapshot(label + ' 标题', out)
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(2)]
            bot.scene('ram_attribution', member=members, settle=12, staybefore=2, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(int(arg('--scene-wait', '30')))
            snapshot(label + ' 场景 2 人', out)
    finally:
        session.close()
    with open(os.path.join(session.folder, 'regions.txt'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(out))
    print('结果目录：%s' % session.folder, flush=True)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for l in f:
                if 'Mapped caches' in l:
                    print('  ' + l[l.index('Mapped caches'):].rstrip()[:300])
    return session.folder


def main():
    a = '' if '--only-b' in sys.argv else run('甲（默认）')
    if '--only-a' in sys.argv:
        print('区域明细：%s 里的 regions.txt' % a)
        return
    old = set_enabled('false')
    try:
        b = run('乙（光追桥不加载）', dirty='warn')
    finally:
        set_enabled(old)
        print('配置改回 Enabled = %s' % old)
    print('区域明细：%s 和 %s 里的 regions.txt' % (a, b))


if __name__ == '__main__':
    main()
