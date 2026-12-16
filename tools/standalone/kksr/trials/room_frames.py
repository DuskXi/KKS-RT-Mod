"""房间光两个修复（丢网格、材质颜色停在顶替色）的整图对照：修前 | 修后 | 原版，同一机位，打游戏的距离。

    python tools/standalone/kksr/trials/room_frames.py <修前构建的检出目录> [--tries 4] [--no-vanilla] [--have day=<修后会话>,<修前会话>]
    python tools/standalone/kksr/trials/room_frames.py sheet <修前会话,...> <修后会话,...> <原版会话或空> <输出.jpg>

每局只载入一个场景，让房间就是进程里的第一个场景（毛病只在这时随机出现）。修前最多试 tries 局，取画面里的光最暗的一局
（json 的 _KKSU_Meter[2]，已除去曝光），并打印每局的值：出现几次就是几次，不只挑坏的说。原版在测试副本上拍，桥和 GP 都不加载。
"""
import glob
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
KKSR = os.path.dirname(HERE)
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(KKSR)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, KKSR)
from kksbot import Session, Bot, fingerprint  # noqa: E402
import reference  # noqa: E402

SCENES = {'day': ('房间白天 4 人', 4, 'Daytime'), 'night': ('房间夜里 1 人', 1, 'Night')}
VIEWS = 'cf_j_spine01@3.6@-30@4|cf_j_spine01@3.0@150@4'
STYLES = ('Anime', 'Photoreal')


def light(folder):
    """画面里的光（除去曝光），人背后那个机位、动漫风格的（正面那个机位白天隔着墙，不能用来判断）"""
    for p in sorted(glob.glob(os.path.join(folder, '*_ani_body_*_150*.json'))):
        return json.load(open(p, encoding='utf-8'))['lighting']['_KKSU_Meter'][2]
    return None


def shoot(scene, checkout=None, vanilla=False):
    name, people, cycle = SCENES[scene]
    if vanilla:
        os.environ.pop('KKSBOT_INSTANCE', None)
        s = Session(idle=300, install=False, load='light', vanilla=True, native=True).start()
    else:
        os.environ['KKSBOT_INSTANCE'] = '1'
        s = Session(load='light', idle=300, tier='faithful', **({'checkout': checkout} if checkout else {})).start()
    try:
        with Bot(session=s, name='room_frames', caps=() if vanilla else ('config',)) as b:
            b.scene(scene, member=reference._members(people), settle=8, staybefore=4, map=18, mapmatch='MinsyukuMyroom', door='', cycle=cycle)
            b.wait(8)
            for style in (('game',) if vanilla else STYLES):
                if not vanilla:
                    b.set('Style', 'Rendering style', style)
                    b.wait(6)
                b.shots('%s_%s' % (scene, style[:3].lower()), shots='bodyonly', portraits='', bodyviews=VIEWS, steady=6, pershot=1)
    finally:
        s.close()
    return s.folder


def picture(folders, scene, style, view):
    for f in folders:
        found = sorted(glob.glob(os.path.join(f, '%s_%s_body_*_%s*.png' % (scene, style, view))))
        if found:
            return found[0]
    return None


def sheet(before, after, game, out):
    from PIL import Image, ImageDraw, ImageFont
    font = ImageFont.truetype('msyh.ttc', 20)
    rows = []
    for scene in SCENES:
        for view in (('150',) if scene == 'day' else ('-30', '150')):  # 白天 4 人：正面机位隔着墙
            for style in STYLES:
                trio = [picture(before, scene, style[:3].lower(), view), picture(after, scene, style[:3].lower(), view), picture(game, scene, 'gam', view)]
                if trio[0] and trio[1]:
                    fingerprint.warn(trio[:2])
                    rows.append(('%s %s' % (SCENES[scene][0], {'Anime': '动漫', 'Photoreal': '拟真'}[style]), trio))
    w, h = 800, 450
    page = Image.new('RGB', (w * 3, h * len(rows)))
    for y, (title, trio) in enumerate(rows):
        for x, (p, side) in enumerate(zip(trio, ('修前', '修后', '原版'))):
            if p:
                page.paste(Image.open(p).convert('RGB').resize((w, h), Image.LANCZOS), (x * w, y * h))
            ImageDraw.Draw(page).text((x * w + 8, y * h + 6), '%s %s' % (title, side if p else side + '（没有图）'), fill=(255, 255, 0), font=font,
                                      stroke_width=2, stroke_fill=(0, 0, 0))
    page.save(out, quality=90)
    print('拼图', out, '%d 行' % len(rows), flush=True)


if __name__ == '__main__':
    if sys.argv[1] == 'sheet':
        sheet(*[[f for f in a.split(',') if f] for a in sys.argv[2:5]], sys.argv[5])
        sys.exit()
    old = os.path.abspath(sys.argv[1])
    tries = int(sys.argv[sys.argv.index('--tries') + 1]) if '--tries' in sys.argv else 4
    before, after, game = [], [], []
    have = dict(x.split('=', 1) for x in [sys.argv[sys.argv.index('--have') + 1]]) if '--have' in sys.argv else {}
    for scene in SCENES:
        if scene in have:  # 已经拍过的：只补原版
            a, b = have[scene].split(',')
            after.append(a)
            before.append(b)
            print('%s 用已有的：修后光 %.4f，修前 %.4f' % (SCENES[scene][0], light(a), light(b)), flush=True)
            if '--no-vanilla' not in sys.argv:
                game.append(shoot(scene, vanilla=True))
                print('%s 原版：%s' % (SCENES[scene][0], game[-1]), flush=True)
            continue
        good = shoot(scene)
        after.append(good)
        want = light(good)
        print('%s 修后：光 %.4f  %s' % (SCENES[scene][0], want, good), flush=True)
        seen = []
        for k in range(tries):
            f = shoot(scene, old)
            seen.append((light(f), f))
            print('%s 修前第 %d 局：光 %.4f（修后的 %.0f %%）  %s' % (SCENES[scene][0], k + 1, seen[-1][0], 100 * seen[-1][0] / want, f), flush=True)
            if seen[-1][0] < 0.9 * want:
                break
        before.append(min(seen)[1])
        if '--no-vanilla' not in sys.argv:
            game.append(shoot(scene, vanilla=True))
            print('%s 原版：%s' % (SCENES[scene][0], game[-1]), flush=True)
    sheet(before, after, game, os.path.join(after[0], 'room_frames.jpg'))
