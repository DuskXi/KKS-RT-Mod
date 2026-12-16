"""玩家指南（docs/玩家指南）的配图：同一官方人物、同一原版地图、同一机位。

人物只用游戏安装自带的默认人物卡 <测试副本>/DefaultData/chara/female（性格预设角色，卡头 KoiKatuCharaSun，
不含 KKEx 扩展数据）；衣服 0（日常）。地图：主线大世界民宿外街道（MinsyukuOutside），白天和夜晚；
另有场景组（海滩、灯塔、酒店大堂、民宿室内）。只拍站立、穿日常衣服的画面，不拍 H 内容。
存档带入的隐藏女主不显示（BodyTop 关闭），不入镜。

    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_shots.py ours
        实例里：三种风格 x 白天 / 夜晚；白天二次元下的曝光三档、超分开关；设置面板（总览、性能栏）截屏
    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/guide_shots.py gallery
        只补拍场景组
    python tools/rtbot/scripts/guide_shots.py vanilla
        原版对照：桥和 Graphics Port 移开的一局。只能在共用测试副本上跑（实例里装着桥），要渲染锁
    python tools/rtbot/scripts/guide_shots.py sheet <ours 目录> <vanilla 目录或 ""> <输出目录>
        从两局的原图生成 docs/玩家指南/img 用的 JPEG / PNG（长边 <= 1600）

液体模拟全程关闭；景深关闭（整幅清晰）。不安装、不编译：用测试副本里现有的构建。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # noqa: E401
import glob

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARD = kks_paths.game('DefaultData', 'chara', 'female', '正統派ヒロイン.png')  # 官方默认人物（性格：正统派女主角）
OUTFIT = 0  # 日常服装
STREET = dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27')
PLACES = {'day': dict(STREET, cycle='Daytime'), 'night': dict(STREET, cycle='Night'),
          'room': dict(map=18, mapmatch='', door='', cycle='Daytime'),
          'beach': dict(map=4, mapmatch='Beach', door='', cycle='Daytime'),
          'lighthouse': dict(map=6, mapmatch='LightHouse', door='0', cycle='Daytime'),
          'lobby': dict(map=0, mapmatch='HotelLobby', door='', cycle='Daytime')}
# 场景组：换人物（都是官方默认人物）
GALLERY = {'room': '大和撫子.png', 'beach': '気さく.png', 'lighthouse': '文学少女.png', 'lobby': 'お嬢様.png'}
# 看不见的碰撞体（民宿门口的台阶等）与看得见的地面高度不同：人物放到看得见的地面上，单位米，正数为往下
DROP = {'day': 0.19, 'night': 0.19, 'room': -0.37, 'lighthouse': 0.05, 'lobby': 0.10}
# 全身（4.2 m，偏 -30 度）和半身（1.6 m）两个机位，相对人物骨骼，换局后位置相同
VIEWS = 'cf_j_hips@4.2@-30@4|cf_j_spine02@1.6@-25@5'
STYLES = ('Anime', 'Realistic', 'Photoreal')


def check_card():
    """人物卡必须在 DefaultData 下（游戏安装自带），不接受 UserData 里的卡"""
    if not os.path.exists(CARD):
        raise SystemExit('没有找到官方人物卡：' + CARD)
    if 'DefaultData' not in CARD:
        raise SystemExit('人物卡不在 DefaultData 下：' + CARD)


def scene(bot, tag, place):
    card = os.path.join(os.path.dirname(CARD), GALLERY[place]) if place in GALLERY else CARD
    bot.scene('%s_%s' % (tag, place), member=[(card, OUTFIT)], settle=10, staybefore=0, **PLACES[place])
    if place in DROP:
        bot.move(0, dy=-DROP[place])
        bot.wait(2)


def gallery(bot):
    for place in GALLERY:
        try:
            scene(bot, 'guide', place)
            r = bot.shots('guide_%s_ani' % place, shots='bodyonly', portraits='', bodyviews=VIEWS, steady=12)
            print(place, r['pictures'], flush=True)
        except Exception as e:  # 一个场景拍不成，不影响其余
            print('场景失败：', place, e, flush=True)


def again():
    """只补拍场景组"""
    check_card()
    session = Session(idle=900, install=False, load='light', tier='faithful', native=True).start()
    try:
        with Bot(session=session, name='guide_shots', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            gallery(bot)
            bot.leave()
    finally:
        session.close()
    print('gallery', session.folder, flush=True)


def ours():
    check_card()
    session = Session(idle=900, install=False, load='light', tier='faithful', native=True).start()
    try:
        with Bot(session=session, name='guide_shots', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            gallery(bot)
            for place in ('day', 'night'):
                scene(bot, 'guide', place)
                for style in STYLES:
                    bot.set('Style', 'Rendering style', style)
                    bot.wait(3)
                    r = bot.shots('guide_%s_%s' % (place, style[:3].lower()), shots='bodyonly', portraits='',
                                  bodyviews=VIEWS, steady=12)
                    print(place, style, r['pictures'], flush=True)
                if place != 'day':
                    continue
                bot.set('Style', 'Rendering style', 'Anime')
                bot.wait(3)
                # 曝光与镜头 -> 整体亮度：0.4 / 默认（设置值 0.6，二次元按 0.8 显示）/ 1.4（同一机位、各自等眼睛稳定）
                r = bot.shots('guide_exposure', shots='bodyonly', portraits='', bodyviews=VIEWS.split('|')[0], steady=12,
                              sweep='Unified lighting|Exposure|0.4|0.6|1.4')
                print('exposure', r['pictures'], flush=True)
                # 超分：关（原生）/ FSR 性能档，半身机位，供局部放大对比
                bot.set('Performance', 'Super resolution quality', 'Performance')  # 脚本结束时由 bot 放回
                r = bot.shots('guide_sr', shots='bodyonly', portraits='', bodyviews=VIEWS.split('|')[1], steady=12,
                              sweep='Performance|Super resolution|Off|Fsr')
                print('super resolution', r['pictures'], flush=True)
                # 设置面板（F7）截屏：着色器栏（总览）、性能栏。debugviews=1 只多拍一张调试视图（不用于指南）
                for tab in ('shading', 'performance'):
                    r = bot.shots('guide_panel_%s' % tab, shots='bodyonly', portraits='', bodyviews=VIEWS.split('|')[0],
                                  steady=8, debugshot='*', debugviews='1', panel='ui:' + tab)
                    print('panel', tab, r['pictures'], flush=True)
            bot.set('Look', 'Depth of field', 'true')
            bot.leave()
    finally:
        session.close()
    print('ours', session.folder, flush=True)


def vanilla():
    check_card()
    held = os.environ.pop('KKSBOT_INSTANCE', None)  # 原版只能在共用测试副本上开（实例里装着桥）
    try:
        session = Session(idle=900, install=False, load='light', vanilla=True, native=True).start()
        try:
            with Bot(session=session, name='guide_vanilla') as bot:
                for place in ('day', 'night', 'room'):
                    scene(bot, 'guide', place)
                    r = bot.shots('guide_%s_game' % place, shots='bodyonly', portraits='', bodyviews=VIEWS, steady=8)
                    print(place, r['pictures'], flush=True)
                bot.leave()
        finally:
            session.close()
    finally:
        if held is not None:
            os.environ['KKSBOT_INSTANCE'] = held
    print('vanilla', session.folder, flush=True)


def one(folder, pattern):
    found = sorted(glob.glob(os.path.join(folder, pattern)))
    return found[0] if found else None


def sheet(ours_dir, game_dir, out):
    """左右并排（或三联）加标签，长边 <= 1600，JPEG 质量 85；面板截图存 PNG"""
    from PIL import Image, ImageDraw, ImageFont
    os.makedirs(out, exist_ok=True)
    try:
        font = ImageFont.truetype('msyh.ttc', 30)
    except OSError:
        font = ImageFont.load_default()
    wide = 'cf_j_hips_-30'

    def row(files, labels, name, crop=None):
        if not all(files):
            print('缺图，跳过', name, files)
            return
        ims = [Image.open(f).convert('RGB') for f in files]
        if crop:
            W, H = ims[0].size
            box = tuple(int(v * s) for v, s in zip(crop, (W, H, W, H)))
            ims = [im.crop(box) for im in ims]
        w = 1600 // len(ims)
        h = round(ims[0].height * w / ims[0].width)
        page = Image.new('RGB', (w * len(ims), h))
        draw = ImageDraw.Draw(page)
        for i, (im, label) in enumerate(zip(ims, labels)):
            page.paste(im.resize((w, h), Image.LANCZOS), (i * w, 0))
            if not label:
                continue
            draw.rectangle((i * w, 0, i * w + 14 + 32 * len(label), 46), fill=(0, 0, 0))
            draw.text((i * w + 8, 4), label, fill=(255, 255, 255), font=font)
        path = os.path.join(out, name + '.jpg')
        page.save(path, quality=85, optimize=True)
        print(path, page.size, os.path.getsize(path) // 1024, 'KB')

    for place, tag in (('day', 'daytime'), ('night', 'night')):
        if game_dir:
            row([one(game_dir, 'guide_%s_game_body_%s*.png' % (place, wide)), one(ours_dir, 'guide_%s_ani_body_%s*.png' % (place, wide))],
                ['原版', '开启后'], 'compare-vanilla-%s' % tag)
        row([one(ours_dir, 'guide_%s_%s_body_%s*.png' % (place, s, wide)) for s in ('ani', 'rea', 'pho')],
            ['二次元', '写实', '拟真'], 'styles-%s' % tag, crop=(0.2, 0.0, 0.75, 1.0))
    if game_dir:
        row([one(game_dir, 'guide_room_game_body_%s*.png' % wide), one(ours_dir, 'guide_room_ani_body_%s*.png' % wide)], ['原版', '开启后'], 'compare-vanilla-room')
    for place in GALLERY:
        shot = 'guide_beach_ani_default.png' if place == 'beach' else 'guide_%s_ani_body_%s*.png' % (place, wide)  # 海滩：面向大海
        row([one(ours_dir, shot)], [''], 'scene-%s' % place)
    row([one(ours_dir, 'guide_exposure_body_%s*Exposure0.4*.png' % wide) or one(ours_dir, 'guide_exposure*0.4.png'),
         one(ours_dir, 'guide_exposure*0.6.png'), one(ours_dir, 'guide_exposure*1.4.png')],
        ['整体亮度 0.4', '默认', '1.4'], 'exposure-compare')
    # 超分：脸和上身的局部（画面中间偏上的一块），放大看清晰度
    row([one(ours_dir, 'guide_sr*Off.png'), one(ours_dir, 'guide_sr*Fsr.png')], ['超分 关', 'FSR 性能档'], 'super-resolution-zoom',
        crop=(0.35, 0.05, 0.65, 0.55))
    for tab, name in (('shading', 'panel-overview'), ('performance', 'panel-performance')):
        f = one(ours_dir, 'guide_panel_%s*_ui.png' % tab)
        if not f:
            print('缺面板截图', tab)
            continue
        im = Image.open(f).convert('RGB')
        W, H = im.size
        im = im.crop((int(W * 0.5825), int(H * 0.1835), int(W * 0.98), int(H * 0.8155)))  # 只留面板
        im = im.resize((1200, round(im.height * 1200 / im.width)), Image.LANCZOS)
        path = os.path.join(out, name + '.jpg')
        im.save(path, quality=88, optimize=True)
        print(path, im.size, os.path.getsize(path) // 1024, 'KB')


if __name__ == '__main__':
    what = sys.argv[1] if len(sys.argv) > 1 else ''
    if what == 'ours':
        ours()
    elif what == 'gallery':
        again()
    elif what == 'vanilla':
        vanilla()
    elif what == 'sheet' and len(sys.argv) > 4:
        sheet(sys.argv[2], sys.argv[3], sys.argv[4])
    else:
        print(__doc__)
