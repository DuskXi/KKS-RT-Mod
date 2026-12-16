"""Where the face's red-orange comes from (2026-11-13: the look line measured cheeks at hue 45-46 in a studio
desk-lamp scene with [Look] Grade off, against the card authors' own pictures at about 89). The anime path only. One scene, one
view, the exposure held at the first picture's, and each term that can redden the skin switched off in turn:
by-region blood, the light through thin skin, and the subsurface scattering itself. Plus skin debug view 20 - the drawn skin
colour at half value with the camera's white balance taken out - which says what the card's own texture holds there, so a term
that is physically right can be told from a texture drawn for flat anime light.

    python tools/rtbot/scripts/face_hue_ab.py [--install] [--scene Official/koikatu_cs0005956.png] [--tag h1]
    python tools/rtbot/scripts/face_hue_ab.py --static [--tag s1]

--static (2026-12-11): the studio scene's characters move, so a fixed cheek box read a different face in each picture (h2).
Instead a main-game scene with one standing character (the H room by day and by night), the same face close-up, and beside
the terms: skin debug view 13 (the colour the skin shades with, unlit) and the card's drawn shade colour taken in full.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import record, sheet  # noqa: E402


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


# ('name', {'Section|Key': 'value', ...}) over the defaults below
VARIANTS = [
    ('all', {}),
    ('noblood', {'Skin|Blood colour by region': 'false'}),
    ('nothrough', {'Skin|Light through thin skin': 'false'}),
    ('nosss', {'Skin|Subsurface scattering': 'false'}),
    ('none', {'Skin|Blood colour by region': 'false', 'Skin|Light through thin skin': 'false',
              'Skin|Subsurface scattering': 'false'}),
    ('drawn', {'Skin|Debug view': '20'}),  # the card's own drawn skin colour, white balance out
]
DEFAULTS = {'Skin|Blood colour by region': 'true', 'Skin|Light through thin skin': 'true',
            'Skin|Subsurface scattering': 'true', 'Skin|Debug view': '0'}
VIEW = 'cf_J_Nose_tip@0.45@-20@5'  # the look line's face close-up

NEW = kks_paths.card(r'2026-10新增') + chr(92)
STATIC_CARDS = [('angelina', NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png', 1),
                ('vulpis', NEW + 'Vulpisfoglia.png', 1),
                # the look bench's (tools/rtbot/look_bench.yaml): their hair only in outfit 4, which covers the chest
                ('shu', NEW + '黍\\黍_G整合包.png', 4),
                ('zhuang', NEW + '庄方宜\\庄方宜01.png', 4)]
STATIC_PLACES = [('day', dict(map=18, mapmatch='', door='0', cycle='Daytime')),
                 ('nig', dict(map=18, mapmatch='', door='0', cycle='Night'))]
# s1 (12-11): each shots() call lets the eye adapt anew (holdeye holds it within a call), and the first call of a scene still
# had the wide view's exposure and an unsettled picture: a warm-up first, then each term off in turn (hue compared, not L*)
STATIC_VARIANTS = [('warmup', {})] + VARIANTS + [
    ('shade1', {'Skin|Drawn shade colour': '1'})]     # the card's own drawn shade colour in full (default 0)
STATIC_DEFAULTS = dict(DEFAULTS, **{'Skin|Drawn shade colour': '0'})


def static():
    """One standing character per scene, each variant shot at the same view (the exposure held at the first)."""
    tag = arg('--tag', 's1')
    session = Session(idle=900, install='--install' in sys.argv, load='light', any_copy=True).start()
    pictures = []
    try:
        with Bot(session=session, name='face_hue_ab', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')  # the MPM line is paused (12-11): never on in a test
            bot.set('Look', 'Grade', 'false')
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            cards = [c for c in STATIC_CARDS if c[0] in arg('--cards', 'angelina,vulpis').split(',')]
            for who, card, outfit in cards:
                for place, scene in STATIC_PLACES:
                    bot.scene('fh_%s_%s' % (who, place), member=[(card, outfit)], settle=8, **scene)
                    for name, keys in STATIC_VARIANTS:
                        for k, v in dict(STATIC_DEFAULTS, **keys).items():
                            section, key = k.split('|')
                            bot.set(section, key, v)
                        shot = bot.shots('%s_%s_%s_%s' % (tag, who, place, name), shots='bodyonly', portraits='',
                                         bodyviews=VIEW, holdeye=1, steady=12 if name == 'warmup' else 6)['pictures']
                        print(who, place, name, shot, flush=True)
                        pictures += shot
            for k, v in STATIC_DEFAULTS.items():
                section, key = k.split('|')
                bot.set(section, key, v)
            bot.set('Look', 'Grade', 'true')
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder)


FB_PLACES = STATIC_PLACES + [('out', dict(mapmatch='MinsyukuOutside', cycle='Daytime'))]
FB_VIEWS = 'cf_J_Nose_tip@0.45@-20@5|cf_j_spine03@1.7@-30@8'  # the face near, the half body (the face and the chest in one)


def face_body():
    """--facebody (2026-12-12; seen 11-14: the face always looks darker, as if it took the light and shadow differently
    from the body): the face against the chest in the same picture (a ratio, so the exposure drops out), in the bikini, by
    day, at night and in the sunlit street; the hair hidden (its ray-traced shadow on the face), and the game's own shading."""
    tag = arg('--tag', 'fb1')
    session = Session(idle=900, install='--install' in sys.argv, load='light', any_copy=True).start()
    try:
        with Bot(session=session, name='face_hue_ab', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')  # the MPM line is paused (12-11): never on in a test
            bot.set('Look', 'Depth of field', 'false')
            bot.set('Style', 'Rendering style', 'Anime')
            places = [p for p in FB_PLACES if p[0] in arg('--places', 'day,nig,out').split(',')]
            for who, card, outfit in [c for c in STATIC_CARDS if c[0] in arg('--cards', 'angelina').split(',')]:
                for place, scene in places:
                    bot.scene('fb_%s_%s' % (who, place), member=[(card, outfit)], settle=8, **scene)
                    bot.shots('%s_%s_%s_warmup' % (tag, who, place), shots='bodyonly', portraits='',
                              bodyviews=FB_VIEWS.split('|')[1], holdeye=1, steady=12)
                    sweeps = (('hair', 'Debug|Hide parts (name part)|zz_none|hair'), ('game', 'Unified shading|Enabled|true|false'))
                    if '--views' in sys.argv:  # fb2: the light alone (1), the drawn colour (20), the highlight alone (11)
                        sweeps = (('views', 'Skin|Debug view|0|1|20|11'),)
                    if '--match' in sys.argv:  # 2026-12-12: [Skin] Face drawn as light as the body on / off, and the game's own
                        sweeps = (('match', 'Skin|Face drawn as light as the body|true|false'),
                                  ('game', 'Unified shading|Enabled|true|false'))
                    for name, sweep in sweeps:
                        shot = bot.shots('%s_%s_%s_%s' % (tag, who, place, name), shots='bodyonly', portraits='',
                                         bodyviews=FB_VIEWS, holdeye=1, steady=6, sweep=sweep)['pictures']
                        print(who, place, name, shot, flush=True)
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder, flush=True)


def main():
    if '--static' in sys.argv:
        return static()
    if '--facebody' in sys.argv:
        return face_body()
    scene = arg('--scene', 'Official/koikatu_cs0005956.png')
    tag = arg('--tag', 'h1')
    session = Session(idle=900, install='--install' in sys.argv, studio=True, load='light', any_copy=True).start()
    pictures = []
    # 2026-12-12 (h3): the studio's characters move; the close-up follows the nose bone every picture, and each variant is
    # taken this many times so the cheek's colour can be read as a median over the poses
    repeats = int(arg('--repeats', '1'))
    variants = [v for v in VARIANTS if v[0] in arg('--variants', ','.join(n for n, _ in VARIANTS)).split(',')]
    try:
        with Bot(session=session, name='face_hue_ab', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')  # 2026-12-11: the MPM stays off in every test
            bot.set('Look', 'Grade', 'false')          # the look line measured with the grade off
            bot.set('Look', 'Depth of field', 'false')  # skin detail: no blur
            bot.set('Style', 'Rendering style', 'Anime')
            loaded = bot.studio_scene(scene, settle=30)
            print('scene', loaded, flush=True)
            for r in range(repeats):
                for name, keys in variants:
                    for k, v in dict(DEFAULTS, **keys).items():
                        section, key = k.split('|')
                        bot.set(section, key, v)
                    shot = bot.shots('%s_%s%s' % (tag, name, '_r%d' % r if repeats > 1 else ''), shots='bodyonly', portraits='',
                                     bodyviews=VIEW, holdeye=1, steady=12)['pictures']
                    print(name, r, shot, flush=True)
                    pictures += shot
            for k, v in DEFAULTS.items():
                section, key = k.split('|')
                bot.set(section, key, v)
            bot.set('Look', 'Grade', 'true')
    finally:
        session.close()
    if pictures:
        sheet([os.path.join(session.folder, p) for p in pictures], os.path.join(session.folder, '_face_hue.png'),
              columns=3, width=900)
    for p in pictures:
        print(p, 'exposure', record(os.path.join(session.folder, p)).get('exposure'))
    print(session.folder)


if __name__ == '__main__':
    main()
