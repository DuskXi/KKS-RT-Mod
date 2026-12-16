"""同条件对比作者图（12-13：原版 + 作者用的着色器，同姿势、相近场景）。

    python tools/rtbot/scripts/author_repro.py poses [--match 文字]        列 Studio 的姿势（原版、共用测试副本）
    python tools/rtbot/scripts/author_repro.py build [--pictures shu_p0]   原版 Studio 里搭场景、存盘、拍一张
    python tools/rtbot/scripts/author_repro.py ours [--pictures ...]       同一个场景文件，我们的三种风格（用户的 cfg，实例）
    python tools/rtbot/scripts/author_repro.py sheet                       作者图 | 原版复现 | 我们三种

卡里留着作者的着色器（kp/reports/author_repro_20261213/README.md），所以"原版加载这张卡"就是作者的着色器；
布光、后期、姿势、机位是照着作者图配的，每张图配到哪一步写在 PICTURES 的说明里。"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)
from grey_terms import arg, tier_args  # noqa: E402

OUT = kks_paths.notes(r'reports\author_repro_20261213')
USER_CFG = kks_paths.notes(r'reports\user_test_20261213\kks.rtbridge.cfg')
PIXIV = kks_paths.home(r'Downloads\pixiv')
VULPIS, SHU = r'2026-10新增\Vulpisfoglia.png', r'2026-10新增\黍\黍_G整合包.png'
# 主光 light = 俯仰、偏航（相对相机）、强度、RGB；camera = 距离、绕人的角、俯角、滚转、视场
PICTURES = {
    # 2026-12-13 (the skin line; the vanilla side did not come near enough): in the studio's own maps, seated on their
    # furniture (studiofind gives where it is; the chair poses' root lies 0.45 m before the hips), no flat background
    # 黍, bust from the front: the inn's bench. In the plain game her face turns the shadow colour as a whole in the nature park (55)
    # and the hotel room (60) - any pose, any key direction, face shadow off or on; Vulpisfoglia does not - and is right in 51 and 35
    'shu_p0': dict(ref='148896914_p0.png', size='1324x1228', scene=dict(
        card=SHU, outfit=4, pose='0/6/0', map=51, place='-6.85,0,-7.55,90', light='20,-15,1.0,1,0.98,0.94',
        effects='enableBloom=true;bloomIntensity=0.6;enableVignette=false', bone='cf_J_Nose_tip', offset='0,0.03', camera='0.75,5,4,0,23')),
    # Vulpisfoglia, the face close, the camera rolled about 35 degrees, the key from the front side: on the inn's bench
    'vulpis_p0': dict(ref='147037264_p0.png', size='1080x1080', scene=dict(
        card=VULPIS, outfit=4, pose='0/6/16', map=51, place='-6.85,0,-7.55,90', light='25,30,1.0,1,0.96,0.90',
        effects='enableBloom=true;bloomIntensity=0.4;enableVignette=false', bone='cf_J_Nose_tip', offset='0,0', camera='0.6,15,0,-35,23')),
    # Vulpisfoglia, bikini on a bench before a wooden wall, a warm key from the front left: the inn's bench outside
    'vulpis_p8': dict(ref='147037264_p8.png', size='1920x1080', scene=dict(
        card=VULPIS, outfit=5, pose='17/1/25', posetime=0.5, map=51, place='-6.85,0,-7.55,90', light='25,-25,1.0,1,0.95,0.86',
        effects='enableBloom=true;bloomIntensity=0.4;enableVignette=false', bone='cf_j_spine02', offset='0,0.05', camera='1.9,8,4,0,26')),
    # Vulpisfoglia in the card's own kimono (outfit 4; the red coat of p8 is outfit 5), legs crossed, a hand at the chin: the red
    # armchair of the love hotel's dark red room (the nearest the studio's own maps have to the author's red sofa)
    'vulpis_p4': dict(ref='147037264_p4.png', size='1920x1080', scene=dict(
        card=VULPIS, outfit=4, pose='17/1/26', posetime=0.5, map=35, place='5.62,0,-0.04,122', light='15,20,0.9,1,0.93,0.85',
        effects='enableBloom=true;bloomIntensity=0.4;enableVignette=false', bone='cf_j_spine02', offset='0,-0.05', camera='2.2,-8,5,0,26')),
}


def pictures():
    return [p for p in arg('--pictures', ','.join(PICTURES)).split(',')]


def studio(vanilla):
    from kksbot import Session
    if vanilla:
        os.environ.pop('KKSBOT_INSTANCE', None)
        return Session(idle=900, install=True, studio=True, vanilla=True, native=True).start()
    return Session(idle=900, install=False, studio=True, any_copy=True, **tier_args('balanced')).start()


def state():
    f = os.path.join(OUT, 'scenes.json')
    return json.load(open(f, encoding='utf-8')) if os.path.exists(f) else {}


def keep(**more):
    s = state()
    s.update(more)
    with open(os.path.join(OUT, 'scenes.json'), 'w', encoding='utf-8') as f:
        json.dump(s, f, ensure_ascii=False, indent=1)


def poses():
    from kksbot import Bot
    session = studio(True)
    try:
        with Bot(session=session, name='author_poses') as bot:
            for word in arg('--match', '立ち,座,普通').split(','):
                print('== ' + word)
                print('\n'.join(bot.call('studioposes', match=word)['poses']))
    finally:
        session.close()


def build():
    from kksbot import Bot
    session = studio(True)
    try:
        with Bot(session=session, name='author_build') as bot:
            for name in pictures():
                p = PICTURES[name]
                made = bot.call('studiobuild', **p['scene'])['file']
                bot.studio_scene(made, settle=8)
                shot = bot.shots('ar_%s_game' % name, shots='default', steady=8, settle=3)['pictures'][0]
                keep(**{name: dict(scene=made, game=os.path.join(session.folder, os.path.basename(shot)))})
                print(name, made, shot, flush=True)
    finally:
        session.close()


def ours():
    from kksbot import Bot, user_look
    session = studio(False)
    try:
        with Bot(session=session, name='author_ours', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            user_look.apply(bot, path=USER_CFG)
            for name in pictures():
                s = state()[name]
                for style in ('Anime', 'Realistic', 'Photoreal'):
                    bot.set('Style', 'Rendering style', style)
                    bot.studio_scene(s['scene'], settle=20)
                    shot = bot.shots('ar_%s_%s' % (name, style[:3].lower()), shots='default', steady=8, settle=5)['pictures'][0]
                    s[style] = os.path.join(session.folder, os.path.basename(shot))
                    print(name, style, shot, flush=True)
                keep(**{name: s})
    finally:
        session.close()


def sheet():
    from PIL import Image, ImageDraw, ImageFont
    font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 26)
    for name in pictures():
        s, p = state().get(name, {}), PICTURES[name]
        cells = [('作者图', os.path.join(PIXIV, p['ref'])), ('原版复现', s.get('game')), ('动漫', s.get('Anime')), ('写实', s.get('Realistic')), ('拟真', s.get('Photoreal'))]
        cells = [(t, f) for t, f in cells if f and os.path.exists(f)]
        out = Image.new('RGB', (640 * len(cells), 680), (20, 20, 20))
        for i, (t, f) in enumerate(cells):
            im = Image.open(f).convert('RGB')
            im.thumbnail((636, 640))
            out.paste(im, (640 * i, 40))
            ImageDraw.Draw(out).text((640 * i + 8, 4), t, font=font, fill=(240, 240, 240))
        out.save(os.path.join(OUT, name + '.jpg'), quality=92)
        print(os.path.join(OUT, name + '.jpg'))


if __name__ == '__main__':
    {'poses': poses, 'build': build, 'ours': ours, 'sheet': sheet}[sys.argv[1]]()
