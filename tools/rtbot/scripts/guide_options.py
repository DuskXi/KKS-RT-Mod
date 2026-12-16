"""玩家指南"让画面更好看"的选项对比图和首页的多场景近景：官方默认人物，日常衣服。

    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_options.py draft [组名 ...]
        1080p 草稿：看构图和差别
    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_options.py final [组名 ...]
        4K 输出、DLSS 质量档、不开 MSAA；DLSS 没有生效（以 game.log 为准）或崩溃的组用 FSR 质量档补拍
    python tools/rtbot/scripts/guide_options.py sheet <会话目录> [<会话目录> ...] <输出目录>
        从原图拼成 docs/玩家指南/img 用的左右并排对比图（JPEG，长边 <= 1920，图上写中文标签）

每组只改一项：同一场景、同一机位，在一次 shots 里用 sweep 依次设成各个值；holdeye=1 让曝光在这一组里固定不变，
所以差别只来自所改的那一项（"整体亮度"作用在固定的曝光之后，照样看得出）。拍完 bot 把值放回。
皮肤参数、曝光都用默认值；液体模拟关闭；景深除"景深"这一组外关闭；收敛静帧除"收敛静帧"这一组外关闭。
"""
import glob, json, os, sys  # noqa: E401
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
import guide_close as gc  # noqa: E402
from kksbot import Bot, Session  # noqa: E402

# 地点：场景参数，人物转多少度，往下放多少米（看不见的碰撞体把人垫高或陷下，见 guide_shots.py 的 DROP）
PLACES = dict(gc.LIGHTS)
def _map(n, cycle):
    return dict(map=n, mapmatch='', door='', cycle=cycle, staybefore=0)


PLACES.update({'lobby': (_map(0, 'Daytime'), 0, 0.0), 'forest': (_map(5, 'Daytime'), 0, 0.0),  # 酒店门口、林间空地
               'lighthouse': (_map(6, 'Daytime'), 0, 0.0), 'aquarium': (_map(7, 'Daytime'), 0, 0.0),  # 灯塔、水族馆门口
               'beach': (_map(9, 'Daytime'), 0, 0.0), 'beachdusk': (_map(9, 'Evening'), 0, 0.0),  # 海滩：白天、傍晚
               'shops': (_map(3, 'Night'), 0, 0.0),  # 商店街的夜晚
               'roomday': (dict(map=18, mapmatch='', door='0', cycle='Daytime', staybefore=0), 0, 0.0)})  # 民宿房间，白天  # 商店街的夜晚

PREPARED = {('Look', 'Depth of field'): 'false', ('Look', 'Converged still'): 'false'}  # gc.prepare() 设的值
V45 = 'cf_s_neck@1.9@45@3'  # 腰以上，人物约 45 度斜对镜头，头顶完整入画
VS = 'cf_s_neck@1.9@40@3|cf_s_neck@1.9@-40@3'  # 场景近景：左右两个 45 度上下的机位
# 组名：(人物, 地点, 机位, sweep 或 '', 这一组先设的值 {(节, 键): 值}[, 另加的 shots 键])
GROUPS = {
    'exposure': ('junshin', 'side', V45, 'Unified lighting|Exposure|0.4|0.6|1.2', {}),
    'curve': ('junshin', 'side', V45, 'Unified lighting|Film curve|Neutral|ACES|AgX', {}),
    'grade': ('junshin', 'side', V45, 'Look|Grade|true|false', {}),
    'softness': ('junshin', 'side', V45, 'Shadows|Shadow softness|0.25|1|4', {}),
    'sun': ('junshin', 'side', V45, 'Sun|Height by hand (degrees, -1 by the time of day)|-1|30|8', {}),
    'skin': ('kachiki', 'side', 'cf_j_head@1.15@30@0', 'Skin|Skin reflectance scale|0.6|0.9|1', {}),
    'sss': ('kachiki', 'side', 'cf_j_head@1.15@30@0', 'Skin|Subsurface scattering|true|false', {}),
    'oil': ('kachiki', 'side', 'cf_s_neck@1.3@30@0', 'Skin|Applied oil|0|0.8', {}),
    'veins': ('kachiki', 'side', 'cf_s_forearm01_L@0.6@-55@15', 'Skin|Visible veins|false|true', {}),
    'hair': ('tsuya', 'side', 'cf_j_head@1.0@30@0', 'Unified lighting|Hair strand enhancement|true|false', {}),
    'dof': ('tsuya', 'side', 'cf_j_head@1.15@30@0', 'Look|Depth of field|false|true', {}),
    'fnumber': ('tsuya', 'side', 'cf_j_head@1.15@30@0', 'Look|Depth of field: f-number|1.4|2.8|8', {('Look', 'Depth of field'): 'true'}),
    'glare': ('tsuya', 'lamp', 'cf_s_neck@1.9@20@3', 'Glare|Glare round bright light|true|false', {}),
    'air': ('tsuya', 'lamp', 'cf_s_neck@1.9@20@3', 'Air|Light in the air (ray traced)|true|false', {}),
    'reflect': ('tsuya', 'lamp', 'cf_s_neck@1.9@20@3', 'Reflections|Ray-traced reflections|true|false', {}),
    # 收敛静帧要攒够帧数：每个值前固定等 45 秒（显式 pershot）
    'still': ('tsuya', 'lamp', 'cf_s_neck@1.9@20@3', 'Look|Converged still|false|true', {}, dict(pershot=45)),
    'airwood': ('junshin', 'forest', 'cf_s_neck@3.0@30@-5', 'Air|Light in the air (ray traced)|true|false', {}),
    'reflobby': ('kachiki', 'lobby', 'cf_s_neck@2.4@15@4', 'Reflections|Ray-traced reflections|true|false', {}),
    # 首页：白天对比（原版用 guide_close.py vanilla 同一机位拍）和多场景近景。turns：人物依次再转这些角度各拍一次
    'day45': ('junshin', 'side', 'cf_s_neck@1.9@-45@3', '', {}),  # 人物约 45 度对着镜头，脸清楚，白衬衫不大片发白
    'beach': ('tsuya', 'beach', VS, '', {}, dict(turns=(0, 180))),
    'beachdusk': ('kachiki', 'beachdusk', VS, '', {}, dict(turns=(0, 180))),
    'lighthouse': ('kachiki', 'lighthouse', VS, '', {}, dict(turns=(0, 180))),
    'aquarium': ('junshin', 'aquarium', VS, '', {}, dict(turns=(0, 180))),
    'forest': ('tsuya', 'forest', VS, '', {}, dict(turns=(0, 180))),
    'shops': ('junshin', 'shops', VS, '', {}, dict(turns=(0, 180))),
    # 第二轮：草稿里看不出差别的几项换到看得出的地方
    'day45b': ('junshin', 'side', 'cf_s_neck@1.9@30@3|cf_s_neck@1.9@-30@3|cf_s_neck@1.9@-45@3', '', {}),
    'clouds': ('tsuya', 'beach', 'cf_s_neck@1.9@-40@3', 'Clouds|Coverage|0|0.3|0.7', {}, dict(turns=(180,))),
    # 太阳高度：曝光不固定（holdeye=0，每张前等眼睛稳定），和游戏里一样随场景适应；固定曝光时太阳一低整幅只是变黑
    'sunbeach': ('tsuya', 'beach', 'cf_s_neck@1.9@-40@3', 'Sun|Height by hand (degrees, -1 by the time of day)|-1|15|5', {}, dict(turns=(180,), holdeye=0)),
    'glarebeach': ('tsuya', 'beach', 'cf_s_neck@1.9@40@3', 'Glare|Glare round bright light|true|false', {}, dict(turns=(180,))),
    'glareshop': ('junshin', 'shops', 'cf_s_neck@1.9@-40@3', 'Glare|Glare round bright light|true|false', {}, dict(turns=(180,))),
    'stillshop': ('junshin', 'shops', 'cf_s_neck@1.9@-40@3', 'Look|Converged still|false|true', {}, dict(turns=(180,), pershot=45)),
    'airroom': ('tsuya', 'roomday', 'cf_s_neck@2.6@135@0|cf_s_neck@2.6@-135@0', 'Air|Light in the air (ray traced)|true|false', {}),
    'roomlook': ('tsuya', 'lamp', 'cf_s_neck@2.6@0@-20|cf_s_neck@2.6@90@0|cf_s_neck@2.6@180@0|cf_s_neck@2.6@-90@0', '', {}),
}


def stage(bot, person, place):
    where, turn, down = PLACES[place]
    bot.scene('opt_%s_%s' % (person, place), member=[(os.path.join(gc.FEMALE, gc.PEOPLE[person]), 0)], settle=10, **where)
    if turn or down:
        bot.move(0, dy=-down, turn=turn)
    bot.call('mesh_census', eyes=1)  # 眼睛全睁、不眨眼（草稿里几组正好拍到眨眼）
    bot.wait(40)  # 进场后曝光还要往下走二三十秒（同一机位 1.80 -> 1.14），等它停下再拍


def run(bot, names):
    gc.prepare(bot)
    last = None
    for name in names:
        person, place, view, sweep, extra = GROUPS[name][:5]
        more = GROUPS[name][5] if len(GROUPS[name]) > 5 else {}
        try:
            if last != (person, place):
                stage(bot, person, place)
                last = (person, place)
            for (section, key), value in extra.items():
                bot.set(section, key, value)
            keys = dict(shots='bodyonly', portraits='', bodyviews=view, steady=8, holdeye=1)
            if sweep:
                keys['sweep'] = sweep
            turns = more.get('turns')
            keys.update({k: v for k, v in more.items() if k != 'turns'})
            if not turns:
                r = bot.shots('c_' + name, **keys)
                print(name, r['pictures'], flush=True)
            for i, turn in enumerate(turns or ()):
                if turn:
                    bot.move(0, turn=turn)
                    bot.wait(4)
                r = bot.shots('c_%s_t%d' % (name, i), **keys)
                print(name, turn, r['pictures'], flush=True)
            if turns:
                last = None  # 人物转过了，下一组重新进场
        except Exception as e:  # 一组拍不成，不影响其余
            print('失败', name, str(e)[:300], flush=True)
        try:
            for (section, key) in extra:  # 放回 prepare() 里的值
                if (section, key) in PREPARED:
                    bot.set(section, key, PREPARED[(section, key)])
        except Exception as e:
            print('放回设置失败', name, str(e)[:300], flush=True)


def main():
    if len(sys.argv) < 2 or sys.argv[1] not in ('draft', 'final', 'sheet'):
        raise SystemExit(__doc__)
    if sys.argv[1] == 'sheet':
        return sheet(sys.argv[2:-1], sys.argv[-1])
    names = sys.argv[2:] or list(GROUPS)
    unknown = [n for n in names if n not in GROUPS]
    if unknown:
        raise SystemExit('没有这些组：%s' % unknown)
    if sys.argv[1] == 'final':
        def shoot(session, left):
            with Bot(session=session, name='guide_options', caps=['config']) as bot:
                run(bot, left)
                bot.leave()
        return gc.finals(names, shoot)
    session = Session(idle=900, install=False, load='light', fast=True).start()
    try:
        with Bot(session=session, name='guide_options', caps=['config']) as bot:
            run(bot, names)
            bot.leave()
    finally:
        session.close()
    print('文件夹', session.folder, flush=True)


def sheet(folders, out):
    """SHEETS 里每一项：输出名，[(原图文件名的通配, 图上的标签)]，裁切框（占原图宽高的比例）。
    几个会话目录里都找，同名取最后一个目录里的。每张拼图打印每格的曝光和实际在跑的超分（game.log）"""
    from PIL import Image, ImageDraw, ImageFont
    os.makedirs(out, exist_ok=True)
    font = ImageFont.truetype('msyh.ttc', 34)
    for name, panels, crop in SHEETS:
        files = []
        for pattern, _ in panels:
            hits = []
            for folder in folders:
                hits += sorted(glob.glob(os.path.join(folder, pattern)))
            files.append(hits[-1] if hits else None)
        if not all(files):
            print('缺图，跳过', name, files)
            continue
        ims = [Image.open(f).convert('RGB') for f in files]
        W, H = ims[0].size
        box = tuple(int(v * s) for v, s in zip(crop, (W, H, W, H)))
        ims = [im.crop(box) for im in ims]
        gap = 6 if len(ims) > 1 else 0
        w = min((1920 - gap * (len(ims) - 1)) // len(ims), ims[0].width)
        h = round(ims[0].height * w / ims[0].width)
        page = Image.new('RGB', (w * len(ims) + gap * (len(ims) - 1), h), (255, 255, 255))
        draw = ImageDraw.Draw(page)
        for i, (im, (_, label)) in enumerate(zip(ims, panels)):
            x = i * (w + gap)
            page.paste(im.resize((w, h), Image.LANCZOS), (x, 0))
            if label:
                tw = draw.textlength(label, font=font)
                draw.rectangle((x, 0, x + tw + 20, 50), fill=(0, 0, 0))
                draw.text((x + 10, 3), label, fill=(255, 255, 255), font=font)
        path = os.path.join(out, name + '.jpg')
        quality = 88
        while True:
            page.save(path, quality=quality, optimize=True)
            if os.path.getsize(path) < 500 * 1024 or quality <= 60:
                break
            quality -= 4
        notes = []
        for f in files:
            try:
                with open(f[:-4] + '.json', encoding='utf-8') as j:
                    exposure = round(json.load(j).get('exposure', 0), 3)
            except OSError:
                exposure = None
            notes.append((os.path.basename(f), '曝光', exposure, '超分', gc.running(os.path.dirname(f), os.path.basename(f))))
        print(path, page.size, os.path.getsize(path) // 1024, 'KB', '质量', quality, notes, flush=True)


def _sw(group, key, value):  # sweep 拍出的图名：RtBot.cs SweepShots 的 "_sw" + Letters(键, 6) + 值
    return 'c_%s_*body_*_sw%s%s.png' % (group, ''.join(c for c in key if c.isalnum())[:6], value)


def _row(group, key, values):
    return [(_sw(group, key, v), label) for v, label in values]


MID = (0.2, 0, 0.8, 1)  # 只裁左右，头顶不动
SHEETS = [
    ('opt-exposure', _row('exposure', 'Exposure', [('0.4', '整体亮度 0.4'), ('0.6', '默认（二次元按 0.8）'), ('1.2', '1.2')]), MID),
    ('opt-curve', _row('curve', 'Film curve', [('Neutral', 'Neutral（默认）'), ('ACES', 'ACES'), ('AgX', 'AgX')]), MID),
    ('opt-grade', _row('grade', 'Grade', [('true', '调色 开（默认）'), ('false', '调色 关')]), (0.1, 0, 0.9, 1)),
    ('opt-softness', _row('softness', 'Shadow softness', [('0.25', '阴影柔和度 0.25'), ('1', '1（默认）'), ('4', '4')]), (0, 0.55, 0.4, 1)),
    ('opt-sun', _row('sunbeach', 'Height by hand', [('-1', '按时段（默认）'), ('15', '手动 15 度'), ('5', '手动 5 度')]), MID),
    ('opt-clouds', _row('clouds', 'Coverage', [('0', '积云 0'), ('0.3', '0.3（默认）'), ('0.7', '0.7')]), MID),
    ('opt-reflect', _row('reflobby', 'Ray-traced reflections', [('true', '光追反射 开（默认）'), ('false', '关')]), (0, 0, 1, 1)),
    ('opt-glare', _row('glareshop', 'Glare round bright light', [('true', '眩光 开（默认）'), ('false', '关')]), (0, 0, 1, 1)),
    ('opt-air', _row('airroom', 'Light in the air', [('true', '空气光 开（默认）'), ('false', '关')]), (0, 0, 1, 1)),
    ('opt-skin', _row('skin', 'Skin reflectance scale', [('0.6', '皮肤反射率 0.6'), ('0.9', '0.9（默认）'), ('1', '1')]), (0.25, 0, 0.75, 1)),
    ('opt-sss', _row('sss', 'Subsurface scattering', [('true', '次表面散射 开（默认）'), ('false', '关')]), (0.38, 0.05, 0.62, 0.6)),  # 头部局部，头顶在框内
    ('opt-oil', _row('oil', 'Applied oil', [('0', '涂油 0（默认）'), ('0.8', '0.8')]), MID),
    ('opt-veins', _row('veins', 'Visible veins', [('false', '皮下静脉 关（默认）'), ('true', '开')]), MID),
    ('opt-hair', _row('hair', 'Hair strand enhancement', [('true', '发丝增强 开（默认）'), ('false', '关')]), (0.3, 0, 0.7, 0.6)),
    ('opt-fnumber', _row('fnumber', 'Depth of field: f-number', [('8', '景深光圈 8'), ('2.8', '2.8（默认）'), ('1.4', '1.4')]), MID),
    ('opt-still', _row('stillshop', 'Converged still', [('false', '收敛静帧 关'), ('true', '开')]), (0.38, 0.18, 0.62, 0.62)),  # 原图 1:1 的局部，头顶在框内
    # 首页白天对比：左边原版（guide_close.py vanilla day45=junshin/side/cf_s_neck@1.9@-45@3 拍的 pre_ 图），右边开启后
    ('compare-vanilla-daytime', [('pre_day45_body_cf_s_neck_-45.png', '原版'), ('c_day45_body_cf_s_neck_-45.png', '开启后')], (0.25, 0, 0.75, 1)),
    ('scene-beach', [('c_beach_t1_body_cf_s_neck_40.png', '')], (0, 0, 1, 1)),
    ('scene-lighthouse', [('c_lighthouse_t0_body_cf_s_neck_-40.png', '')], (0, 0, 1, 1)),
    ('scene-aquarium', [('c_aquarium_t1_body_cf_s_neck_-40.png', '')], (0, 0, 1, 1)),
    ('scene-forest', [('c_forest_t1_body_cf_s_neck_40.png', '')], (0, 0, 1, 1)),
    ('scene-shops-night', [('c_shops_t1_body_cf_s_neck_-40.png', '')], (0, 0, 1, 1)),
]


if __name__ == '__main__':
    main()
