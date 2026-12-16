"""整幅为什么发灰、发虚、偏亮（2026-12-12，实机测试；观感线）：以用户自己的画面设置为底（kksbot.user_look），同一局、同一机位，
一次只改一项，和原版同机位比。

量的不是"最暗 5%"一个数，而是整条对应关系：把两张图按 16 像素的块对齐，按原版那一块的 L* 分档，看我们的 L*、a*、b* 落在哪里。
发灰 = 原版 L* 0–20 的块在我们这里是多少；发虚 = 整条曲线的斜率（对比）和彩度比；偏亮 = 中间那几档抬了多少。

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/grey_terms.py run [--looks now,fog,...] [--styles Anime,Realistic,Photoreal]
        [--cards zhuang,vulpis] [--places street,room] [--tag gt] [--debug 1]
    python tools/rtbot/scripts/grey_terms.py vanilla [--tag gt]          # 原版：共用测试副本，一局
    python tools/rtbot/scripts/grey_terms.py report <我们的目录> <原版目录> [--out x.jpg]

负载：轻（1 人，不计时）。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot import user_look  # noqa: E402

PLACES = {'street': dict(mapmatch='MinsyukuOutside', cycle='Daytime'), 'room': dict(map=18, mapmatch='', door='0', cycle='Night'),
          'beach': dict(mapmatch='Beach', cycle='Evening'), 'lobby': dict(mapmatch='HotelLobby', cycle='Daytime'),
          'forest': dict(mapmatch='Forest', cycle='Daytime'),
          'hotelout': dict(mapmatch='HotelOutside', cycle='Daytime')}
FEMALE = kks_paths.card() + chr(92)
CARDS = {'zhuang': (FEMALE + '2026-10\u65b0\u589e\\\u5e84\u65b9\u5b9c\\\u5e84\u65b9\u5b9c01.png', 4),
         'vulpis': (FEMALE + '2026-10\u65b0\u589e\\Vulpisfoglia.png', 1),
         'kaines': (FEMALE + '\u8d4c\u724c\u6e38\u620f\\FATE\\FATE - \u51ef\u59ae\u4e1d.png', 1)}
# 只在这个风格里有意义的组
ONLY = {'contrast125': 'Anime', 'toe1': 'Anime', 'rcontrast15': 'Realistic', 'keep0': 'Anime', 'flat0': 'Anime', 'fshadow0': 'Anime', 'rim0': 'Anime', 'glint0': 'Anime', 'ref': 'Anime', 'nobacklight': 'Photoreal', 'toe0': 'Anime', 'toe05': 'Anime', 'toe025': 'Anime', 'contrast1': 'Anime', 'gain1': 'Anime', 'c1s1': 'Anime', 'agx': 'Anime', 'aces': 'Anime', 'rcontrast1': 'Realistic', 'rcontrast12': 'Realistic'}
VIEWS = ('cf_j_spine01@3.6@-30@4', 'cf_j_spine02@1.6@-25@5')
VIEW_KEYS = ('cf_j_spine01_-30', 'cf_j_spine02_-25')
BACKLIT = ('cf_j_spine01@3.6@150@4', 'cf_j_spine01@3.6@240@4')      # 海滩傍晚：人在太阳那一侧的天空前面（HDR 线的机位）


def views(place):
    return (BACKLIT, ('cf_j_spine01_150', 'cf_j_spine01_240')) if place == 'beach' else (VIEWS, VIEW_KEYS)
LOOKS = {
    'now': [],
    'cloud': [('Clouds', 'Shadows on the ground', 'true')],     # 云影（默认开）；其余各组都不要云影：它几分钟一变，盖过要比的东西
    'median': [('Eye adaptation', 'Matrix: subject by the light on it', 'false')],   # 矩阵测光按人物自己的明暗（12-12 以前）
    'copy': [('Unified lighting', 'Film curve', 'AgX'), ('Look', 'Exposure for the face', 'true'), ('Eye adaptation', 'Matrix: subject weight', '2'),
             ('Eye adaptation', 'Overlays leave the meter by their share', 'true')],   # 测试副本一直以来的设置
    'drawn': [('Look', 'Colours as their authors saw them', '0')],     # 反照率 = 贴图原色（12-12 以前）
    'fog': [('Air', 'Light in the air (ray traced)', 'false')],
    'glare': [('Glare', 'Glare round bright light', 'false')],
    'grade': [('Look', 'Grade', 'false')],
    'agx': [('Unified lighting', 'Film curve', 'AgX')],          # 测试副本那 4 个键逐个改
    'facex': [('Look', 'Exposure for the face', 'true')],
    'subj2': [('Eye adaptation', 'Matrix: subject weight', '2')],
    'share2': [('Eye adaptation', 'Overlays leave the meter by their share', 'true')],
    'nogp': [('Performance', 'Debug image effects off', 'PostProcessLayer')],     # Graphics Port 的后处理层（调色、暗角）整层关
    'noadd': [('Performance', 'Debug image effects off', 'PostProcessLayer'), ('Air', 'Light in the air (ray traced)', 'false'),
              ('Glare', 'Glare round bright light', 'false'), ('Look', 'Grade: black level', '0')],   # 镜头上的加法项全关
    # 补丁项清单（2026-12-12：为好看或为抵消别处不准而加的常数）：一次去掉一项
    'black015': [('Look', 'Grade: black level', '0.015')],                          # 12-12 以前的默认
    'sat1': [('Look', 'Grade: saturation', '1')],
    'split0': [('Look', 'Grade: warm light and cool shade', '0')],
    'gain1': [('Unified lighting', 'Neutral look: exposure', '1')],
    'contrast1': [('Unified lighting', 'Neutral look: contrast', '1')],
    'rooms0': [('Eye adaptation', 'Rooms kept darker than daylight (stops)', '0')],
    'nights0': [('Eye adaptation', 'Nights kept darker than daylight (stops)', '0')],
    'contrast125': [('Unified lighting', 'Neutral look: contrast', '1.25')],      # 三个旧默认值，各自放回去一项
    'toe1': [('Unified lighting', 'Neutral look: toe', '1')],
    'rcontrast15': [('Style', 'Realistic film contrast', '1.5')],
    'cardao0': [('Unified shading', 'Occlusion maps of the cards', '0')],
    'keep0': [('Unified lighting', 'Film curve keeps colour', '0')],
    'flat0': [('Unified shading', 'Face: flatten shading', '0')],
    'fshadow0': [('Unified shading', 'Face: keep cast shadows off', '0')],
    'rim0': [('Unified shading', 'Rim light', '0')],
    'glint0': [('Unified shading', 'Eye catchlight', '0')],
    'ref': [('Debug', 'Reference path tracing', 'true'), ('Debug', 'Reference: bounces', '5')],      # 参考光追：脸暗是不是真的
    'rcontrast1': [('Style', 'Realistic film contrast', '1')],
    'rcontrast12': [('Style', 'Realistic film contrast', '1.2')],
    'toe0': [('Unified lighting', 'Neutral look: contrast', '1'), ('Unified lighting', 'Neutral look: toe', '0')],
    'toe025': [('Unified lighting', 'Neutral look: contrast', '1'), ('Unified lighting', 'Neutral look: toe', '0.25')],
    'toe05': [('Unified lighting', 'Neutral look: contrast', '1'), ('Unified lighting', 'Neutral look: toe', '0.5')],
    'night9': [('Eye adaptation', 'Nights from the limit of the eye', 'false')],      # 灯光房间当成七成黑夜（12-13 以前）
    'nobacklight': [('Photoreal', 'Meter the frame too against the light', 'false')],
    'flip': [('Unified lighting', 'Film curve', 'ACES')],      # 三种风格都切一次曲线：面板开关有没有接上
    'before': [('Look', 'Colours as their authors saw them', '0'), ('Look', 'Grade: black level', '0.015'), ('Unified lighting', 'Neutral look: contrast', '1.25'),
               ('Unified lighting', 'Neutral look: toe', '1'), ('Style', 'Realistic film contrast', '1.5'),
               ('Eye adaptation', 'Matrix: subject by the light on it', 'false'), ('Photoreal', 'Meter the frame too against the light', 'false'),
               ('Skin', 'Eyes lit as the face', 'false'), ('Unified shading', 'Occlusion maps of the cards', '0')],   # 修前的整套
    'c1s1': [('Unified lighting', 'Neutral look: contrast', '1'), ('Look', 'Grade: saturation', '1')],
    'aces': [('Unified lighting', 'Film curve', 'ACES')],
    'gamelut': [('Unified lighting', 'Turn off the game colour grading', 'false')],
    'wb': [('Unified lighting', 'White balance as the eye adapts', '0')],
}


SHARED = None      # 别的脚本已经开好的一局（look_final.py）：不另开、不关


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv and sys.argv.index(name) + 1 < len(sys.argv) else default


def tier_args(default='balanced'):
    """--tier：faithful 4K 原生（只给用户看的验收整图、逐像素对拍）；balanced 4K 输出加 FSR Quality；fast 1080p。12-12：没有强保真需求就开超分"""
    tier = arg('--tier', default)
    return dict(tier=tier, upscale='Fsr', upscale_quality='Quality') if tier in ('balanced', 'fastest') else dict(tier=tier, native=True)


def picks(name, table):
    return [x for x in arg(name, ','.join(table)).split(',') if x in table]


def shoot(bot, prefix, place, **more):
    return bot.shots(prefix, shots='bodyonly', portraits='', bodyviews='|'.join(views(place)[0]), holdeye=0, steady=8, settle=float(arg('--settle', '5')), **more)['pictures']


def run():
    tag = arg('--tag', 'gt')
    session = SHARED or Session(idle=900, install=False, load='light', any_copy=True, **tier_args()).start()
    try:
        with Bot(session=session, name='grey_terms', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            user_look.apply(bot)
            bot.set('Look', 'Depth of field', 'false')    # 两边都不要景深，块才对得上
            bot.set('Clouds', 'Shadows on the ground', 'false')
            for card in picks('--cards', {k: 1 for k in ('zhuang', 'vulpis')} if '--cards' not in sys.argv else CARDS):
                for place in picks('--places', PLACES):
                    bot.scene('%s_%s_%s' % (tag, card, place), member=[CARDS[card]], settle=8, **PLACES[place])
                    for n, style in enumerate(arg('--styles', 'Anime,Realistic,Photoreal').split(',')):
                        if n and place == 'street':
                            bot.cycle(PLACES[place]['cycle'])     # 时段重载：游戏时钟约 9 分钟就走到傍晚，太阳 50 度变 10 度
                        bot.set('Style', 'Rendering style', style)
                        bot.wait(4)
                        for look in (picks('--looks', LOOKS) if card != arg('--few') else ['now', 'copy']):
                            if ONLY.get(look, style) != style:
                                continue
                            before = [(s, k, bot.set(s, k, v)['before']) for s, k, v in LOOKS[look]]
                            name = '%s_%s_%s_%s_%s' % (tag, card, place, style[:3].lower(), look)
                            more = dict(debugshot='*', debugviews='1|4|14|15') if arg('--debug') and look == 'now' else {}
                            print(name, len(shoot(bot, name, place, **more)), flush=True)
                            for s, k, v in before:
                                bot.set(s, k, v or 'none')      # 空字符串机器人不收
    finally:
        if not SHARED:
            session.close()
    print('ours', session.folder, flush=True)


def vanilla():
    tag = arg('--tag', 'gt')
    os.environ.pop('KKSBOT_INSTANCE', None)     # 实例里装着桥：原版只能在共用测试副本上开
    session = Session(idle=900, install=False, load='light', vanilla=True, native=True).start()
    try:
        with Bot(session=session, name='grey_vanilla') as bot:
            for card in picks('--cards', {k: 1 for k in ('zhuang', 'vulpis')} if '--cards' not in sys.argv else CARDS):
                for place in picks('--places', PLACES):
                    bot.scene('%s_%s_%s' % (tag, card, place), member=[CARDS[card]], settle=8, **PLACES[place])
                    print(card, place, len(shoot(bot, '%s_%s_%s_game' % (tag, card, place), place)), flush=True)
    finally:
        session.close()
    print('vanilla', session.folder, flush=True)


def lab(path, size=(960, 540)):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB').resize(size, Image.BOX)).astype(np.float64) / 255.0
    lin = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    xyz = lin @ np.array([[0.4124, 0.2126, 0.0193], [0.3576, 0.7152, 0.1192], [0.1805, 0.0722, 0.9505]]) / np.array([0.95047, 1.0, 1.08883])
    f = np.where(xyz > 0.008856, np.cbrt(np.maximum(xyz, 1e-9)), 7.787 * xyz + 16 / 116)
    return np.stack([116 * f[..., 1] - 16, 500 * (f[..., 0] - f[..., 1]), 200 * (f[..., 1] - f[..., 2])], axis=-1)


def haze(path):
    """看不看得清（2026-12-12：画面像蒙了一层细腻的白雾，锐度没问题但看不清）：
    局部对比 = 24 像素小窗口里线性亮度的 (p95-p5)/(p95+p5) 的中位数：整幅变亮变暗它不变，叠一层光它就掉；
    中频对比 = L* 在 σ 2–12 像素之间的起伏（均方根）。"""
    import numpy as np
    from PIL import Image, ImageFilter
    im = Image.open(path).convert('RGB').resize((960, 540), Image.BOX)
    a = np.asarray(im).astype(np.float64) / 255.0
    y = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4) @ np.array([0.2126, 0.7152, 0.0722])
    n = 24
    w = y[:540 // n * n, :960 // n * n].reshape(540 // n, n, 960 // n, n).transpose(0, 2, 1, 3).reshape(-1, n * n)
    lo, hi = np.percentile(w, 5, axis=1), np.percentile(w, 95, axis=1)
    local = (hi - lo) / np.maximum(hi + lo, 1e-4)
    L = np.clip(116 * np.cbrt(np.maximum(y, 1e-9)) - 16, 0, 100)
    g = Image.fromarray((L * 2.55).astype(np.uint8))
    band = np.asarray(g.filter(ImageFilter.GaussianBlur(2))).astype(float) - np.asarray(g.filter(ImageFilter.GaussianBlur(12))).astype(float)
    return float(np.median(local)), float(band.std() / 2.55)


def blocks(im, n=8):
    h, w = im.shape[0] // n * n, im.shape[1] // n * n
    return im[:h, :w].reshape(h // n, n, w // n, n, 3).mean(axis=(1, 3))


BINS = ((0, 10), (10, 20), (20, 35), (35, 50), (50, 70), (70, 101))


def exposure_of(path):
    try:
        with open(os.path.splitext(path)[0] + '.json', encoding='utf-8') as f:
            t = f.read()
        key = '"cameraExposure":'
        return float(t[t.index(key) + len(key):].split(',')[0].split('}')[0]) if key in t else None
    except (OSError, ValueError):
        return None


def find(folder, prefix, view):
    hit = [p for p in sorted(glob.glob(os.path.join(folder, '%s_body_%s*.png' % (prefix, view)))) if '_dbg' not in p and 'debug' not in os.path.basename(p)]
    return hit[0] if hit else None


def report(ours, game):
    import numpy as np
    tag = arg('--tag', 'gt')
    rows, out = [], []
    for card in CARDS:
        for place in PLACES:
            for view, label in zip(views(place)[1], ('整幅', '中景') if place != 'beach' else ('逆光150', '逆光240')):
                g = find(game, '%s_%s_%s_game' % (arg('--gametag', 'gt'), card, place), view)
                if not g:
                    continue
                G = blocks(lab(g))
                head = '| %s %s %s | 曝光 | 最暗5%% L | 中位 L | 最亮5%% L | 对比(sd) | 局部对比 | 中频 | 彩度均值 | %s | a* 均 | b* 均 |' % (
                    card, {'street': '街上白天', 'room': '房间夜里', 'beach': '海滩傍晚', 'lobby': '酒店大堂', 'forest': '森林', 'hotelout': '酒店外'}[place], label, ' | '.join('原版L%d–%d→' % b for b in BINS))
                out += ['', head, '|' + '---|' * (head.count('|') - 1)]

                def line(name, M, ex, path):
                    L = M[..., 0]
                    cells = []
                    for lo, hi in BINS:
                        m = (G[..., 0] >= lo) & (G[..., 0] < hi)
                        cells.append('%.0f' % np.median(L[m]) if m.sum() >= 30 else '—')
                    return '| %s | %s | %.1f | %.1f | %.1f | %.1f | %.2f | %.1f | %.1f | %s | %+.1f | %+.1f |' % (
                        name, '%.2f' % ex if ex else '—', np.percentile(L, 5), np.median(L), np.percentile(L, 95), L.std(), *haze(path),
                        np.hypot(M[..., 1], M[..., 2]).mean(), ' | '.join(cells), M[..., 1].mean(), M[..., 2].mean())
                out.append(line('**原版**', G, None, g))
                for style in ('ani', 'rea', 'pho'):
                    for look in LOOKS:
                        p = find(ours, '%s_%s_%s_%s_%s' % (tag, card, place, style, look), view)
                        if p:
                            out.append(line('%s %s' % ({'ani': '动漫', 'rea': '写实', 'pho': '拟真'}[style], look), blocks(lab(p)), exposure_of(p), p))
                            rows.append((card, place, view, style, look, p, g))
    text = ['# 整幅发灰 / 发虚 / 偏亮的拆分（%s，原版 %s）' % (os.path.basename(ours), os.path.basename(game)), '',
            '以用户的画面设置为底，一次改一项。块 = 960×540 图上 8×8。"原版L0–10→"= 原版这一档亮度的块，在我们这里的中位 L*。'] + out
    with open(os.path.join(ours, 'grey_terms.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(text) + '\n')
    print('\n'.join(text))
    sheet(rows, arg('--out', os.path.join(ours, 'grey_terms.jpg')))


def sheet(rows, out):
    from PIL import Image, ImageDraw, ImageFont
    font = ImageFont.truetype('msyh.ttc', 18)
    groups = {}
    for card, place, view, style, look, p, g in rows:
        groups.setdefault((card, place, view, style), [('原版', g)]).append((look, p))
    if not groups:
        return
    w, h = 480, 270
    page = Image.new('RGB', (w * max(len(v) for v in groups.values()), h * len(groups)))
    for y, (key, cells) in enumerate(groups.items()):
        for x, (name, p) in enumerate(cells):
            page.paste(Image.open(p).convert('RGB').resize((w, h), Image.LANCZOS), (x * w, y * h))
            ImageDraw.Draw(page).text((x * w + 6, y * h + 3), '%s %s' % (key[3] if x else '', name), fill=(255, 255, 0), font=font)
    page.save(out, quality=88)
    print('sheet', out)


if __name__ == '__main__':
    mode = sys.argv[1] if len(sys.argv) > 1 else 'run'
    if mode == 'report':
        report(os.path.abspath(sys.argv[2]), os.path.abspath(sys.argv[3]))
    elif mode == 'vanilla':
        vanilla()
    else:
        run()
