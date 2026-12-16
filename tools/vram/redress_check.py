"""显存线 2026-12-12：载入瞬间的显存尖峰（比稳定值高 3–4 GB）来自 bot 载入后把同一套衣服又重载一遍。比较老做法（redress=1）和
新做法（默认）：同一局、同两张卡、同一张图，按 老 新 老 新 老 新 各载三次，看每次的显存峰值、载入耗时、画面差异。

显存取实例性能记录的 DXGI 已用（每秒一行，所以一两帧的尖峰有可能漏采，峰值只会偏低）。

    python tools/vram/redress_check.py [--outfit 4] [--people 2]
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
from empty_camera_check import difference  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def utc():
    return time.strftime('%H:%M:%S', time.gmtime())


def give_way_now(session, bot):
    """让位规则的实机一次：只在本进程里假装用户在玩、整卡只剩 1 GB、没有别的实例，看自己的真游戏有没有被结束、脚本收到什么。"""
    import give_way
    import launch
    import usergame
    pid = session.pid
    usergame.user_games = lambda: [{'name': '假装的用户游戏', 'why': 'test'}]
    launch.gpu_used_mb = lambda: launch.CARD_TOTAL_MB - 1000
    launch.kept_games = lambda: []
    slots = launch._slots
    launch._slots = lambda: [(p, r) for p, r in slots() if r.get('game') == pid]
    begun = time.time()
    try:
        bot.wait(60)
        print('让位实测：失败，60 秒内没有让位')
    except give_way.UserNeedsMemory as e:
        print('让位实测：%.1f 秒后收到 UserNeedsMemory（%s）；游戏进程还在：%s' % (time.time() - begun, e, launch._process_alive(pid)))


def main():
    people, outfit = int(arg('--people', '2')), int(arg('--outfit', '4'))
    session = Session(idle=900, instance=True, tier='fast', load='light').start()
    visits = []
    try:
        with Bot(session=session, name='redress_check', caps=['config']) as bot:
            bot.set('Performance', 'Record performance', 'true')
            bot.wait(5)
            for i in range(6):
                old = i % 2 == 0
                members = [(CARDS[(1 + k) % len(CARDS)], outfit) for k in range(people)]
                start, begun = utc(), time.time()
                bot.scene('redress_%d' % i, member=members, settle=12, staybefore=2, mapmatch='MinsyukuOutside', cycle='Daytime',
                          spawn='1.61,0,-62.27', door='19|18', redress=1 if old else 0)
                seconds, loaded = time.time() - begun, utc()
                bot.wait(15)
                picture = bot.shots('redress_%d' % i, shots='group', groupviews='front', portraits='', steady=5)['pictures'][0]
                visits.append((old, start, loaded, utc(), seconds, os.path.join(session.folder, picture)))
                bot.leave()
                bot.wait(12)
            if '--give-way' in sys.argv:
                give_way_now(session, bot)
    finally:
        session.close()
    rows = []
    for path in glob.glob(kks_paths.state(r'kksr_instances\line_kks_bridge_vram*\BepInEx\KKS_RTBridge_perf\perf_*.csv')):
        if os.path.getmtime(path) > time.time() - 7200:
            for r in csv.DictReader(open(path, encoding='utf-8-sig')):
                try:
                    rows.append((r['time'], float(r['vram_used_mb'])))
                except (ValueError, KeyError, TypeError):
                    pass
    print(session.folder)
    for old, start, loaded, end, seconds, picture in visits:
        peak = [v for t, v in rows if start <= t <= loaded]
        calm = sorted(v for t, v in rows if loaded < t <= end)
        print('%s %s：载入 %.1f s，显存峰值 %.0f MB，落定中位 %.0f MB' % (
            '老' if old else '新', start, seconds, max(peak or [0]), calm[len(calm) // 2] if calm else 0))
    print('画面差（整幅；老–老、新–新是底噪）：')
    for a, b in ((0, 2), (2, 4), (1, 3), (3, 5), (0, 1), (2, 3), (4, 5)):
        print('  %s–%s：%s' % ('老' if visits[a][0] else '新', '老' if visits[b][0] else '新', difference(visits[a][5], visits[b][5])))
    with open(os.path.join(session.folder, 'run.log'), encoding='utf-8', errors='replace') as f:
        for line in f:
            if 'members loaded in' in line or 'as kept or loaded' in line or ', changed ' in line:
                print('  ' + line.strip()[:170])


if __name__ == '__main__':
    main()
