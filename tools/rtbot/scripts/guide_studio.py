"""玩家指南的 Studio 配图：民宿院子里用脚本搭的场景，官方默认人物，日常衣服，官方道具。

    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_studio.py trial [画面名 ...]    1080p 试片
    KKSBOT_INSTANCE=1 KKSBOT_PRIORITY=low python tools/rtbot/scripts/guide_studio.py final [画面名 ...]    4K 输出，DLSS 质量档（不行就 FSR）

皮肤参数一律用默认值；液体模拟和景深关闭。
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # noqa: E401

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from guide_close import FEMALE, PEOPLE, QUALITY, finals  # noqa: E402

CARD = {k: os.path.join(FEMALE, v) for k, v in PEOPLE.items()}
BENCH = '-6.85,0,-7.55,90'  # 院子里的长椅
DAY, DUSK = '25,30,1.0,1,0.96,0.90', '12,-70,0.45,1,0.62,0.38'
LAMPS = ';'.join(('1|-6.3,2.0,-4.3|0,0|1.5|1,0.70,0.40|6', '1|-1.6,1.9,-7.2|0,0|1.5|1,0.78,0.50|6',  # 凉棚、廊下的暖灯
                  '2|-7.5,3.0,-7.5|35,50|2.5|0.8,0.9,1|10|50'))  # 后上方的冷色聚光
PLAIN = 'enableBloom=true;bloomIntensity=0.4;enableVignette=false'
MORE = ';'.join(('%s|0|0/0/7|0.3|-2.6,0,-5.6,60' % CARD['tsuya'], '%s|0|0/0/12|0.3|-4.5,0,-3.5,80' % CARD['kachiki']))
# 官方道具：组、类、号、位置、转角
ITEMS = ((2, 87, 1233, '-5.6,0,-3.0', ''), (2, 87, 1232, '-5.4,0,-6.4', '0,60,0'), (2, 87, 1236, '-4.9,0,-7.4', ''),  # 遮阳伞、沙滩椅、木桌
         (3, 18, 186, '-5.9,0,-5.2', ''), (3, 18, 188, '-1.4,0,-7.2', ''), (3, 105, 1481, '-4.9,0,-5.6', ''),  # 观叶植物、落地灯
         (5, 84, 1208, '-6.0,1.9,-3.9', ''), (5, 84, 1208, '-2.0,1.9,-7.3', ''))  # 灯笼
SCENES = {
    'bench_face': dict(card=CARD['junshin'], pose='0/6/16', map=51, place=BENCH, light=DAY, effects=PLAIN,
                       bone='cf_J_Nose_tip', offset='0,-0.03', camera='1.15,15,2,0,28'),
    'bench_half': dict(card=CARD['tsuya'], pose='0/6/0', map=51, place=BENCH, light='20,-15,1.0,1,0.98,0.94', effects=PLAIN,
                       bone='cf_j_spine03', offset='0,0.16', camera='1.65,20,4,0,30'),
    'dusk_half': dict(card=CARD['kachiki'], pose='0/0/7', posetime=0.3, map=51, place='-3.6,0,-4.6,60', light=DUSK, lights=LAMPS, effects=PLAIN,
                      bone='cf_j_spine03', offset='0,0.1', camera='2.1,15,3,0,30'),
    'dusk_group': dict(card=CARD['junshin'], pose='0/0/5', posetime=0.3, map=51, place='-3.6,0,-4.6,60', light=DUSK, lights=LAMPS, more=MORE, effects=PLAIN,
                       bone='cf_j_spine02', offset='0,0', camera='3.4,5,6,0,40')}


def shoot(session, names, still=True):
    with Bot(session=session, name='guide_studio', caps=['config']) as bot:
        for (section, key), value in {**QUALITY, ('Liquid', 'Liquid simulation'): 'false', ('Look', 'Depth of field'): 'false', ('Look', 'Converged still'): 'false',
                                      ('Style', 'Rendering style'): 'Anime'}.items():
            bot.set(section, key, value)
        for name in names:
            try:
                made = bot.call('studiobuild', outfit=0, **SCENES[name])['file']
                bot.studio_scene(made, settle=12)
                if name == 'dusk_group':
                    for g, c, n, pos, rot in ITEMS:
                        try:
                            bot.call('studioitem', group=g, category=c, no=n, pos=pos, **(dict(rot=rot) if rot else {}))
                        except Exception as e:
                            print('道具失败', g, c, n, str(e)[:120], flush=True)
                bot.shots(('pre_' if still else 's_') + name, shots='default', steady=10, settle=8)
                if still:
                    bot.shots('c_' + name, shots='default', steady=30, settle=5)
                print(name, 'ok', flush=True)
            except Exception as e:
                print('失败', name, str(e)[:300], flush=True)


def main():
    if len(sys.argv) < 2 or sys.argv[1] not in ('trial', 'final'):
        raise SystemExit(__doc__)
    names = sys.argv[2:] or list(SCENES)
    if sys.argv[1] == 'final':
        return finals(names, shoot, studio=True)
    session = Session(idle=900, install=False, studio=True, load='light', fast=True).start()
    try:
        shoot(session, names, still=False)
    finally:
        session.close()
    print('文件夹', session.folder, flush=True)


if __name__ == '__main__':
    main()
