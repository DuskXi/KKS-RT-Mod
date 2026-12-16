"""显存线 2026-12-13：卡片贴图压缩的一次性迁移，以及法线压缩有没有损失。两局，本线自己的实例：
  甲 旧配置（Compress card textures = false，没有版本号）：应被打开一次并写进日志、记下版本号；同时打开逐张检查，量每张贴图
     压缩前后的误差（法线量两个法线的夹角，颜色量 0–255 的均方根差）；
  乙 用户手动关过（false，版本号 1）：应保持关着。
两局同卡同机位出图（脸、上身、整幅），比较压缩开 / 关的画面。

实例的配置由启动器从测试副本拷来，所以等游戏进程出现后、插件读配置之前再改实例里的那一份；测试副本的不动。

    python tools/vram/card_compress_check.py [--cards 4]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys
import threading
import time

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
sys.path.insert(0, _HERE)
from kksbot import Bot, Session  # noqa: E402
from empty_camera_check import difference  # noqa: E402
from start_memory_probe import Watch  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
KEY, VERSION, CHECK = 'Compress card textures', 'Card texture settings version', 'Check compressed card textures'


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def read(cfg, key):
    m = re.search(r'(?m)^%s = (.*)$' % re.escape(key), open(cfg, encoding='utf-8-sig').read())
    return m.group(1).strip() if m else None


def prepare(version, check, done):
    """等这一局的进程出现，马上改它那个实例的配置。"""
    watch = Watch()
    while getattr(watch, 'found', None) is None and not done.get('stop'):
        game = watch.find()
        if game is not None:
            watch.found = game
            break
        time.sleep(0.2)
    else:
        return
    cfg = os.path.join(os.path.dirname(game.exe()), 'BepInEx', 'config', 'kks.rtbridge.cfg')
    text = open(cfg, encoding='utf-8-sig').read()
    text = re.sub(r'(?m)^%s = .*\n' % re.escape(VERSION), '', text)
    text = re.sub(r'(?m)^%s = .*\n' % re.escape(CHECK), '', text)
    extra = ('%s = %d\n' % (VERSION, version) if version else '') + ('%s = true\n' % CHECK if check else '')
    text, n = re.subn(r'(?m)^%s = .*\n' % re.escape(KEY), '%s = false\n%s' % (KEY, extra), text)
    with open(cfg, 'w', encoding='utf-8') as f:
        f.write(text)
    done.update(cfg=cfg, replaced=n, after=round(time.time() - game.create_time(), 1))


def run(label, version, check):
    done = {}
    editor = threading.Thread(target=prepare, args=(version, check, done), daemon=True)
    editor.start()
    time.sleep(1)  # 先记下已有的进程
    session = Session(idle=900, instance=True, tier='fast', load='light').start()
    done['stop'] = True
    pictures = []
    count = int(arg('--cards', '4'))
    try:
        # 本线可能同时有另一局（_2）：改到别的实例的配置上，这一局就不作数
        if not done.get('cfg', '').lower().startswith(session.instance.lower() + os.sep):
            raise SystemExit('这一局作废：改的是 %s，跑的是 %s' % (done.get('cfg'), session.instance))
        state = {k: read(done['cfg'], k) for k in (KEY, VERSION)}
        with Bot(session=session, name='card_compress', caps=['config']) as bot:
            bot.scene('card_compress', member=[(CARDS[(1 + i) % len(CARDS)], 4) for i in range(count)], settle=12, staybefore=2,
                      mapmatch='MinsyukuOutside', cycle='Daytime', spawn='1.61,0,-62.27', door='19|18')
            bot.wait(10)
            pictures = bot.shots('compress_' + label, shots='group', groupviews='front', portraits='all', steady=5)['pictures']
    finally:
        session.close()
    with open(os.path.join(session.folder, 'game.log'), encoding='utf-8', errors='replace') as f:
        lines = f.read().splitlines()
    print('== %s：%s\n  配置在进程出现后 %s 秒改好（替换 %s 处）；插件启动后配置里：%s' % (label, session.folder, done.get('after'), done.get('replaced'), state))
    for line in lines:
        if '已按新默认打开' in line or re.search(r'Card textures: \d+ compressed', line):
            print('  ' + line[line.index(']') + 2:][:260])
    found = {}
    for line in lines:
        m = re.search(r'Card texture check \d+: (normal|colour) (\S+): mean ([\d.]+), 99th percentile ([\d.]+), most ([\d.]+)', line)
        if m:
            found.setdefault(m.group(1), []).append((float(m.group(3)), float(m.group(4)), float(m.group(5)), m.group(2)))
    for kind, unit in (('normal', '度'), ('colour', '/255')):
        v = found.get(kind)
        if v:
            print('  %s %d 张：平均误差 中位 %.3f、最差 %.3f %s；99 分位 中位 %.2f、最差 %.2f；单像素最大 %.1f' % (
                '法线' if kind == 'normal' else '颜色', len(v), sorted(x[0] for x in v)[len(v) // 2], max(x[0] for x in v), unit,
                sorted(x[1] for x in v)[len(v) // 2], max(x[1] for x in v), max(x[2] for x in v)))
            for x in sorted(v, reverse=True)[:4]:
                print('     最差的：%s 平均 %.3f，99 分位 %.2f，最大 %.1f' % (x[3], x[0], x[1], x[2]))
    return session.folder, pictures


def main():
    a = run('甲_旧配置', 0, True)
    b = run('乙_手动关过', 1, False)
    print('画面：压缩开（甲）↔ 关（乙）')
    for x, y in zip(a[1], b[1]):
        print('  %-40s %s' % (os.path.basename(x)[-40:], difference(os.path.join(a[0], x), os.path.join(b[0], y))))


if __name__ == '__main__':
    main()
