"""Before | after | the game's own picture, whole frames: what a change to the picture is judged on (2026-12-12: what
looked good was always a line's close-up, the whole picture seldom - so a change is shown at the distance the game is played
at first, the near view only to say why).

    python tools/rtbot/scripts/whole_frame_ab.py --tag axis --ab "Debug|Skin pre-pass old normal axis|true|false"
        [--styles Anime,Realistic,Photoreal] [--places street,room] [--no-vanilla]
    python tools/rtbot/scripts/whole_frame_ab.py --tag tone --looks "now=;cand=Skin|Skin reflectance scale|0.9,Skin|Drawn shade colour|1"
        sets of settings side by side (each from the defaults in the instance's config), beside the game's own picture
    python tools/rtbot/scripts/whole_frame_ab.py sheet <our run> <vanilla run or ""> <tag> <out.jpg>
    --card <path under the test copy's chara/female> [--outfit 1]: another character
    --face: the face near as well
    --as-user <kks.rtbridge.cfg>: every picture setting as that config has it (read only), set for the run - 2026-12-12: a day's
        comparisons were shot with a film curve, a meter and a face exposure the user did not have; what differed is printed

--ab: section|key|before|after, both shot in one call (one pose, one held exposure). The vanilla run is a game of its own with the
bridge and the Graphics port set aside: on the shared test copy (an instance is made with the bridge in it), under the lock.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

# the street first: as a session's first scene the room's paper lamp sometimes stayed a bare point light (type 2.25 in a picture's
# json, _KKSU_LightPos[2].w; 3.25 once the bridge has seen the fixture over it): black shadows, the exposure nearly double
PLACES = {'room': dict(map=18, mapmatch='', door='0', cycle='Night'), 'street': dict(mapmatch='MinsyukuOutside', cycle='Daytime')}
BASE_CARD, OUTFIT = kks_paths.card(r'2026-10新增\Vulpisfoglia.png'), 1
# the figure in the room (look_bench.yaml's wide view), nearer (the waist up and the hips: how a conversation or H is seen), near
VIEWS = ('cf_j_spine01@3.6@-30@4', 'cf_j_spine02@1.6@-25@5', 'cf_j_spine01@0.6@-20@10')
VIEW_KEYS = ('cf_j_spine01_-30', 'cf_j_spine02_-25', 'cf_j_spine01_-20')
VIEW_NAMES = ('整幅', '中景', '近景')
if '--face' in sys.argv:  # the face near too (2026-12-12: the eyes)
    VIEWS, VIEW_KEYS, VIEW_NAMES = VIEWS + ('cf_J_Nose_tip@0.45@-20@5',), VIEW_KEYS + ('cf_J_Nose_tip_-20',), VIEW_NAMES + ('脸',)


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv and sys.argv.index(name) + 1 < len(sys.argv) else default


FEMALE = kks_paths.card() + chr(92)
CARD = FEMALE + arg('--card').replace('/', '\\') if arg('--card') else BASE_CARD
OUTFIT = int(arg('--outfit', OUTFIT))


def looks():
    """[(name, [(section, key, value)])] from --looks"""
    out = []
    for part in (arg('--looks') or '').split(';'):
        if '=' in part:
            name, rest = part.split('=', 1)
            out.append((name.strip(), [tuple(x.split('|')) for x in rest.split(',') if x.count('|') == 2]))
    return out


# the sections that make the picture; [Skin] too, without its liquids
PICTURE = ('Look', 'Unified lighting', 'Eye adaptation', 'Photoreal', 'Glare', 'Air', 'Clouds', 'Sky', 'Ambient occlusion', 'Reflections',
           'Global illumination', 'Indirect light', 'Shadows', 'Room lighting', 'Unified shading', 'Skin', 'Skin Realistic', 'Skin Photoreal')
NOT_PICTURE = re.compile('Depth of field|Converged|emen|iquid|jaculation|Export|test|Debug view|settings version|Arousal', re.I)


def as_user(bot):
    """The run's picture settings as the user's own config has them."""
    def load(path):
        values, section = {}, None
        for line in open(path, encoding='utf-8-sig', errors='replace'):
            line = line.rstrip('\n')
            head = re.match(r'\[(.+)\]$', line)
            if head:
                section = head[1]
            elif line and not line.startswith('#') and ' = ' in line:
                key, value = line.split(' = ', 1)
                values[section, key] = value.strip()
        return values
    changed = []
    for (section, key), value in load(arg('--as-user')).items():
        if section not in PICTURE or NOT_PICTURE.search(key):
            continue
        try:
            before = bot.set(section, key, value)['before']
        except Exception as e:  # a key this build no longer has
            changed.append('%s|%s: %s' % (section, key, str(e)[:40]))
            continue
        try:
            same = abs(float(before) - float(value)) < 1e-4
        except ValueError:
            same = str(before).lower() == value.lower()
        if not same:
            changed.append('%s|%s %s -> %s' % (section, key, before, value))
    print('as the user:', '; '.join(changed) or 'nothing differed', flush=True)


def scenes(bot, tag, shoot):
    for place in arg('--places', 'street,room').split(','):
        bot.scene('%s_%s' % (tag, place), member=[(CARD, OUTFIT)], settle=8, **PLACES[place])
        shoot(place)


def run(tag):
    ab = arg('--ab')
    styles = arg('--styles', 'Anime,Realistic,Photoreal').split(',')
    # 1080p for tuning; --faithful: 4K native with MSAA, for the pictures of a merge request
    tier = {'tier': 'faithful', 'native': True} if '--faithful' in sys.argv else {'fast': True}
    session = Session(idle=900, install=False, load='light', any_copy=True, **tier).start()
    try:
        with Bot(session=session, name='whole_frame_ab', caps=['config']) as bot:
            bot.set('Liquid', 'Liquid simulation', 'false')
            bot.set('Look', 'Depth of field', 'false')
            if arg('--as-user'):
                as_user(bot)
            for held in arg('--set', '').split(';') if arg('--set') else []:
                bot.set(*held.split('|'))  # section|key|value;... for the whole run

            def ours(place):
                for style in styles:
                    bot.set('Style', 'Rendering style', style)
                    bot.wait(3)
                    if looks():
                        for name, settings in looks():
                            before = {}
                            for section, key, value in settings:
                                before[section, key] = bot.set(section, key, value)['before']
                            shot = bot.shots('%s_%s_%s_%s' % (tag, place, style[:3].lower(), name), shots='bodyonly', portraits='',
                                             bodyviews='|'.join(VIEWS), holdeye=1, steady=6, pershot=1)
                            print(place, style, name, len(shot['pictures']), flush=True)
                            for (section, key), value in before.items():
                                bot.set(section, key, value)
                        continue
                    shot = bot.shots('%s_%s_%s' % (tag, place, style[:3].lower()), shots='bodyonly', portraits='',
                                     bodyviews='|'.join(VIEWS), holdeye=1, steady=6, pershot=1, sweep=ab)
                    print(place, style, len(shot['pictures']), flush=True)
            scenes(bot, tag, ours)
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print('ours', session.folder, flush=True)
    return session.folder


def vanilla(tag):
    held = os.environ.pop('KKSBOT_INSTANCE', None)
    try:
        session = Session(idle=900, install=False, load='light', vanilla=True, native=True).start()
        try:
            with Bot(session=session, name='whole_frame_vanilla') as bot:
                def game(place):
                    print(place, len(bot.shots('%s_%s_game' % (tag, place), shots='bodyonly', portraits='',
                                               bodyviews='|'.join(VIEWS), steady=6, pershot=1)['pictures']), flush=True)
                scenes(bot, tag, game)
        finally:
            session.close()
    finally:
        if held is not None:
            os.environ['KKSBOT_INSTANCE'] = held
    print('vanilla', session.folder, flush=True)
    return session.folder


def looks_sheet(ours, game, tag, out):
    """A row per place and view: the game | each look, the figure's part of the whole frame."""
    from PIL import Image, ImageDraw, ImageFont
    font = ImageFont.truetype('msyh.ttc', 18)
    rows = []
    for place in ('room', 'street'):
        for view, label in zip(VIEW_KEYS[:2], VIEW_NAMES):
            row = [('\u539f\u7248', f) for f in glob.glob(os.path.join(game, '%s_%s_game_body_%s*.png' % (tag, place, view)))[:1]] if game else []
            for style in arg('--styles', 'Anime').split(','):
                for name, _ in looks():
                    row += [(name, f) for f in glob.glob(os.path.join(ours, '%s_%s_%s_%s_body_%s.png' % (tag, place, style[:3].lower(), name, view)))[:1]]
            if row:
                rows.append((place, label, row))
    w, h = 400, 440
    page = Image.new('RGB', (w * max(len(r[2]) for r in rows), h * len(rows)))
    for y, (place, label, row) in enumerate(rows):
        for x, (name, f) in enumerate(row):
            im = Image.open(f).convert('RGB')
            W, H = im.size
            page.paste(im.crop((int(W * 0.244), 0, int(W * 0.756), H)).resize((w, h), Image.LANCZOS), (x * w, y * h))
            ImageDraw.Draw(page).text((x * w + 6, y * h + 4), '%s %s' % (name, label), fill=(255, 255, 0), font=font)
    page.save(out, quality=91)
    print('sheet', out, len(rows), 'rows')


def sheet(ours, game, tag, out, before, after):
    """A row per place, style and view: before | after | the game."""
    from PIL import Image, ImageDraw, ImageFont
    try:
        font = ImageFont.truetype('msyh.ttc', 18)
    except OSError:
        font = ImageFont.load_default()
    names = {'ani': '动漫', 'rea': '写实', 'pho': '拟真', 'room': '房间夜里', 'street': '街上白天'}
    rows = []
    for place in ('room', 'street'):
        for style in ('ani', 'rea', 'pho'):
            for view, label in zip(VIEW_KEYS, VIEW_NAMES):
                pair = []
                for value in (before, after):
                    found = [f for f in glob.glob(os.path.join(ours, '%s_%s_%s_body_%s_sw*.png' % (tag, place, style, view)))
                             if re.search('[A-Za-z(]' + re.escape(value) + r'\.png$', f)]
                    pair.append(found[0] if found else None)
                if not all(pair):
                    continue
                own = glob.glob(os.path.join(game, '%s_%s_game_body_%s*.png' % (tag, place, view))) if game else []
                rows.append(('%s %s %s' % (names[place], names[style], label), pair + own[:1]))
    if not rows:
        print('no pictures for', tag)
        return
    w, h = 640, 360
    page = Image.new('RGB', (w * 3, h * len(rows)))
    for y, (title, files) in enumerate(rows):
        for x, (file, side) in enumerate(zip(files, ('修前', '修后', '原版'))):
            page.paste(Image.open(file).convert('RGB').resize((w, h), Image.LANCZOS), (x * w, y * h))
            ImageDraw.Draw(page).text((x * w + 6, y * h + 4), '%s %s' % (title, side), fill=(255, 255, 0), font=font)
    page.save(out, quality=90)
    print('sheet', out, len(rows), 'rows')


if __name__ == '__main__':
    values = arg('--ab', 'x|x|true|false').split('|')[2:4]
    if len(sys.argv) > 5 and sys.argv[1] == 'sheet':
        sheet(sys.argv[2], sys.argv[3], sys.argv[4], sys.argv[5], *values)
    else:
        tag_ = arg('--tag', 'ab')
        folder = run(tag_)
        game_ = '' if '--no-vanilla' in sys.argv else vanilla(tag_)
        if looks():
            looks_sheet(folder, game_, tag_, os.path.join(folder, tag_ + '_sheet.jpg'))
        else:
            sheet(folder, game_, tag_, os.path.join(folder, tag_ + '_sheet.jpg'), *values)
