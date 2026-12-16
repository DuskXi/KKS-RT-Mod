"""玩家指南的近景配图：官方默认人物，日常衣服，看得清皮肤和明暗。

    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_close.py trial
        1080p 试片：三个人物 x 三种光 x 四个机位，不收敛，用来挑人物、光和机位
    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_close.py final 名字=人物/光/机位 ...
        4K 输出、DLSS 质量档、不开 MSAA（没有生效或中途崩溃的画面改用 FSR 质量档补拍）；光追半分辨率、每帧都发新光线；每个机位静止累积 30 秒再拍。
        不开收敛静帧：它开着时超分会暂停
    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_close.py draft 名字=人物/光/机位 ...
        同 final 的画面，1080p：先看构图（头顶要完整入画），再拍 final
    python tools/rtbot/scripts/guide_close.py vanilla 名字=人物/光/机位 ...
        同样的人物、光和机位，没有插件的原版画面（用共享测试拷贝，排渲染锁）
    都可加 --style Anime|Realistic|Photoreal

皮肤参数一律用默认值；液体模拟和景深关闭。
"""
import json, os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # noqa: E401

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

FEMALE = kks_paths.game('DefaultData', 'chara', 'female')
PEOPLE = {'tsuya': '艶やか.png', 'sunao': '素直クール.png', 'kachiki': '勝ち気.png',
          'seijitsu': '誠実.png', 'takabisha': '高飛車.png', 'kisaku': '気さく.png', 'junshin': '純真無垢.png'}
STREET = dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', staybefore=4)
# 光：场景参数，人物转多少度，往下放多少米（门口看不见的台阶碰撞体把人垫高 0.19 m）
LIGHTS = {'side': (dict(STREET, cycle='Daytime'), 90, 0.19), 'evening': (dict(STREET, cycle='Evening'), 180, 0.19),
          'side45': (dict(STREET, cycle='Daytime'), 135, 0.19),  # 比 side 再转 45 度：同一镜头位置下人物斜对镜头
          'lamp': (dict(map=18, mapmatch='', door='0', cycle='Night', staybefore=0), 0, 0.0)}
VIEWS = {'portrait': 'cf_j_head@1.15@15@0', 'portrait2': 'cf_j_head@1.15@50@0', 'bust': 'cf_s_neck@1.3@-15@0', 'waist': 'cf_s_neck@1.9@20@3',
         'waist2': 'cf_s_neck@1.9@60@3',  # 以上头顶完整入画；以下只用来查局部
         'face': 'cf_j_head@0.5@15@0', 'neck': 'cf_s_neck@0.6@-15@0', 'half': 'cf_j_spine02@1.3@20@5', 'arm': 'cf_s_forearm01_L@0.6@-55@15',
         'face2': 'cf_j_head@0.5@50@0', 'neck2': 'cf_s_neck@0.6@50@0', 'half2': 'cf_j_spine02@1.3@60@5', 'legs': 'cf_s_thigh02_L@1.0@25@5'}
QUALITY = {('Performance', 'Ray tracing resolution'): 'Half',
           ('Performance', 'Indirect light: new rays every other frame'): 'false'}


def final_session(mode, **more):  # 4K 输出，没有 MSAA
    return Session(idle=900, install=False, load='light', tier='balanced', upscale=mode, upscale_quality='Quality', **more).start()


def running(folder, picture):
    """拍这张图时真正在跑的超分（'Dlss' / 'Fsr' / None），以会话目录的 game.log 为准：图旁 json 的
    superResolution.mode 和拍图那一行写的都是设置值，插件在 DLSS 不可用（例如 Studio 里 DLSS 暂停）时
    自己换成 FSR，设置值仍是 Dlss。取这张图的拍摄行之前最后一条 "DLSS running (" / "FSR running (" """
    last = None
    try:
        with open(os.path.join(folder, 'game.log'), encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'DLSS running (' in line:
                    last = 'Dlss'
                elif 'FSR running (' in line:
                    last = 'Fsr'
                elif '-> ' + picture in line:
                    return last
    except OSError:
        pass
    return None


def upscaled(session, name, mode):
    found = [f for f in os.listdir(session.folder) if f.startswith('c_' + name + '_') and f.endswith('.json')]
    if not found:
        return False
    with open(os.path.join(session.folder, found[0]), encoding='utf-8') as f:
        state = json.load(f).get('superResolution', {})
    really = running(session.folder, found[0][:-5] + '.png')
    print(name, '超分设置', state, 'game.log 里实际在跑', really, flush=True)
    return bool(state.get('running')) and really == mode


def finals(names, shoot, **more):
    """shoot(session, 画面名列表)：先用 DLSS 拍，缺的和没有生效的再用 FSR 拍。Studio 里 DLSS 停用，直接用 FSR"""
    left = list(names)
    for mode in (('Fsr',) if more.get('studio') else ('Dlss', 'Fsr')):
        session = None
        try:
            session = final_session(mode, **more)
            shoot(session, left)
        except Exception as e:  # 游戏崩溃或启动失败：已拍成的保留，其余换下一种
            print('失败', mode, str(e)[:300], flush=True)
        finally:
            if session is not None:
                try:
                    session.close()
                except Exception as e:
                    print('关闭时出错', str(e)[:200], flush=True)
        if session is not None:
            print('文件夹', mode, session.folder, flush=True)
            left = [n for n in left if not upscaled(session, n, mode)]
        if not left:
            break
    print('没拍成', left, flush=True)


def prepare(bot):
    style = sys.argv[sys.argv.index('--style') + 1] if '--style' in sys.argv else 'Anime'
    for (section, key), value in {**QUALITY, ('Liquid', 'Liquid simulation'): 'false', ('Look', 'Depth of field'): 'false',
                                  ('Look', 'Converged still'): 'false', ('Style', 'Rendering style'): style}.items():
        bot.set(section, key, value)


def stage(bot, person, light):
    place, turn, down = LIGHTS[light]
    bot.scene('close_%s_%s' % (person, light), member=[(os.path.join(FEMALE, PEOPLE[person]), 0)], settle=10, **place)
    if turn or down:
        bot.move(0, dy=-down, turn=turn)
    bot.wait(12)


def trial(bot):
    for light in LIGHTS:
        for person in PEOPLE:
            try:
                stage(bot, person, light)
                views = ['face', 'neck', 'half', 'arm'] + (['face2', 'half2'] if light == 'side' else [])
                for v in views:
                    bot.shots('t_%s_%s_%s' % (light, person, v), shots='bodyonly', portraits='', bodyviews=VIEWS[v], steady=3, holdeye=1)
                print(light, person, 'ok', flush=True)
            except Exception as e:  # 一组拍不成，不影响其余
                print('失败', light, person, str(e)[:300], flush=True)


def final(bot, items, still=True):
    last = None
    for item in items:
        name, spec = item.split('=')
        person, light, view = spec.split('/')
        try:
            if last != (person, light):
                stage(bot, person, light)
                last = (person, light)
            bot.shots('pre_' + name, shots='bodyonly', portraits='', bodyviews=VIEWS.get(view, view), steady=8, holdeye=1)  # 曝光先稳定
            if not still:
                print(name, 'ok', flush=True)
                continue
            r = bot.shots('c_' + name, shots='bodyonly', portraits='', bodyviews=VIEWS.get(view, view), steady=30, settle=5, holdeye=1)
            print(name, r['pictures'], flush=True)
        except Exception as e:
            print('失败', name, str(e)[:300], flush=True)


def main():
    if len(sys.argv) < 2 or sys.argv[1] not in ('trial', 'draft', 'final', 'vanilla'):
        raise SystemExit(__doc__)
    for card in PEOPLE.values():
        if not os.path.exists(os.path.join(FEMALE, card)):
            raise SystemExit('没有找到官方人物卡：' + card)
    items = {a.split('=')[0]: a for a in sys.argv[2:] if '=' in a}
    if sys.argv[1] == 'vanilla':
        session = Session(idle=900, install=False, load='light', vanilla=True, native=True).start()
        try:
            with Bot(session=session, name='guide_vanilla') as bot:
                final(bot, items.values(), False)
                bot.leave()
        finally:
            session.close()
        return print('文件夹', session.folder, flush=True)
    if sys.argv[1] == 'final':
        def shoot(session, names):
            with Bot(session=session, name='guide_close', caps=['config']) as bot:
                prepare(bot)
                final(bot, [items[n] for n in names])
                bot.leave()
        return finals(items, shoot)
    session = Session(idle=900, install=False, load='light', fast=True).start()
    try:
        with Bot(session=session, name='guide_close', caps=['config']) as bot:
            prepare(bot)
            trial(bot) if sys.argv[1] == 'trial' else final(bot, items.values(), False)
            bot.leave()
    finally:
        session.close()
    print('文件夹', session.folder, flush=True)


if __name__ == '__main__':
    main()
