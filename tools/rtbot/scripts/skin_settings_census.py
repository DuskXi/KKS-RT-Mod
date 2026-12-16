"""Every [Skin] setting x rendering style x face / body: does it do anything, and does it still after the session went on (a
live test, 2026-12-12, RT2: many sliders do nothing, some work in some styles only, and some - the applied oil - end up moving the
face alone).

The settings come from the bridge's own config file (key, type, range, default), not from a list kept by hand. Each is shot at
its low and its high end in one shots() call (one held exposure, one pose) on the face and the belly; what it changes is
measured against what nothing changes (a null sweep: the idle animation, the rays' noise).

    python tools/rtbot/scripts/skin_settings_census.py [--styles Anime,Realistic,Photoreal] [--only <part of a key>,...] [--tag c1]
        one scene (the H room at night, Vulpisfoglia in the bikini): every setting
    python tools/rtbot/scripts/skin_settings_census.py --decay [--styles Anime] [--tag d1]
        a few settings again after each thing a session does: an outfit, the game's own re-dressing, the time of day, another
        card in her place and back, another scene and back, another style and back, sweat
    python tools/rtbot/scripts/skin_settings_census.py --sweep "Skin|Scattering distance scale|0|0.02|1" ["..." ...] [--place street] [--set "Skin|Drawn shade colour|1;..."]
        any settings over any values on the same three views (what a setting does, once the census shows it does something)
    python tools/rtbot/scripts/skin_settings_census.py --panel [--styles ...] [--place street] [--card <file>] [--outfit n] [--as-user <cfg>] [--tag p1]
        what the in-game panel offers in each style (2026-12-12: the styles' own sections), end to end, on the picture settings of
        the user's config; the fine ones 15 cm from the skin as well
    python tools/rtbot/scripts/skin_settings_census.py --panel --layers skin,eyes [--card ... --views 'bone@m@turn@tilt|...'] [...]
        every entry the settings panel lists in those categories (docs/release/settings_layers.json), in each of the styles, also
        those the file says do nothing there: what the file says against what the picture does
    python tools/rtbot/scripts/skin_settings_census.py report <run folder>
        the table again from the pictures (no game)

Settings that show on a nude body only (areolae, nipples, pubic hair, mucosa) and the H scene's liquids are not shot here: H is
kept apart (scripts_h). They are listed as such.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

FEMALE = kks_paths.card() + chr(92)
NEW = kks_paths.card(r'2026-10新增') + chr(92)
CARD, OUTFIT = NEW + 'Vulpisfoglia.png', 1
OTHER = NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png'
ROOM = dict(map=18, mapmatch='', door='0', cycle='Night')
STREET = dict(mapmatch='MinsyukuOutside', cycle='Daytime')
# the face near, the belly near, and the whole figure in the room (look_bench.yaml's wide view, about the distance the user plays
# at: 2026-12-12 - what looked good was always a line's close-up, the whole picture seldom; so a setting's answer is
# read there too)
FACE, BELLY, WIDE = 'cf_J_Nose_tip@0.45@-20@5', 'cf_j_spine01@0.6@-20@10', 'cf_j_spine01@3.6@-30@4'
# the measured part of each view (left, top, right, bottom of the picture), by bone and turn as the pictures are named: skin,
# clear of the background; the wide view: the figure
BOXES = {'cf_J_Nose_tip_-20': (0.40, 0.40, 0.60, 0.72), 'cf_j_spine01_-20': (0.40, 0.25, 0.60, 0.65),
         'cf_j_spine01_-30': (0.43, 0.08, 0.57, 0.95)}
NAMES = {'cf_J_Nose_tip_-20': 'face', 'cf_j_spine01_-20': 'belly', 'cf_j_spine01_-30': 'wide', 'cf_j_spine01_-21': 'near'}
DEFAULT_BOX = (0.40, 0.35, 0.60, 0.65)
NULL = 'Debug|Hide parts (name part)|zz_a|zz_b'

# not shot: the H scene's liquids and their tests, an export, the debug view itself
LIQUID = re.compile(r'^(Semen|Ejaculation|H liquids|Squirt|Urine|Export|Obi fluid|SkinEffects|Liquid|Debug view)')
# shown on a nude body only: H (scripts_h)
NUDE = re.compile(r'^(Areola|Nipple|Pubic|Mucosa|Breast and vulva|Labia|Arousal)')
# what must be on for a setting to have anything to act on
NEEDS = {
    'Skin highlight haze width': {'Skin highlight haze': '0.7'},
    'Skin surface film smoothness': {'Skin surface film': '1'},
    'Round silhouettes: most subdivisions': {'Round silhouettes (tessellation)': 'true'},
    'Constitution': {'Visible veins': 'true'},
    'Vein strength': {'Visible veins': 'true'},
    'Crease bounce counted once': {'Skin inter-reflection in creases': 'true'},
}
# and where it shows, besides the face and the belly
WHERE = {
    'Vein strength: hands': 'cf_j_hand_L@0.35@-20@30', 'Vein strength: arms': 'cf_j_forearm01_L@0.4@-20@20',
    'Vein strength: legs and feet': 'cf_j_foot_L@0.45@-20@30', 'Vein strength: neck and face': 'cf_j_neck@0.35@-20@5',
    'Skin inter-reflection in creases': 'cf_j_spine03@0.5@-20@10', 'Crease bounce counted once': 'cf_j_spine03@0.5@-20@10',
    'Light through thin skin': 'cf_j_hand_L@0.35@160@10', 'Round silhouettes (tessellation)': 'cf_j_spine03@0.5@-20@10',
}
# --decay: one or two of each way a setting reaches the skin (a global, the renderer's property block, the pre-pass, the colour
# measured per texture)
DECAY = ['Applied oil', 'Skin reflectance scale', 'Skin colour saturation', 'Visible veins', 'Subsurface scattering',
         'Peach fuzz']


# --panel: the skin section of the in-game panel (SkinScattering.PanelSection), low and high as its sliders go; LOOK lives in the
# style's own section
LOOK = [('Skin reflectance scale', 0.3, 1), ('Skin surface film', 0, 1), ('Skin surface film smoothness', 0.4, 0.95),
        ('Skin highlight haze', 0, 0.7), ('Skin highlight haze width', 1.5, 4), ('Peach fuzz', 0, 1), ('Scattering distance scale', 0, 3),
        ('Deep tissue scattering', 0, 4), ('Pore detail', 0, 1), ('Visible veins', 'false', 'true'), ('Vein strength', 0, 2)]
SHARED = [('Eyes lit as the face', 'false', 'true'), ('Applied oil', 0, 1), ('Vein strength: hands', 0, 2), ('Vein strength: arms', 0, 2),
          ('Vein strength: torso and breasts', 0, 2), ('Vein strength: legs and feet', 0, 2), ('Vein strength: neck and face', 0, 2),
          ('Constitution', -1, 1)]
ANIME = [('Anime face light colour even', 0, 1), ('Skin colour saturation', 0.5, 3), ('Skin colour hue shift', -80, 40), ('Drawn shade colour', 0, 3),
         ('Subsurface scattering', 'false', 'true'), ('Two-lobe specular', 'false', 'true'), ('Specular antialiasing', 'false', 'true'),
         ('Reflections with skin smoothness', 'false', 'true'), ('Light through thin skin', 'false', 'true'),
         ('Scatter the light around', 'false', 'true'), ('Gather rough skin reflection', 'false', 'true')]
SECTION = {'Anime': 'Skin', 'Realistic': 'Skin Realistic', 'Photoreal': 'Skin Photoreal'}
NEAR = 'cf_j_spine01@0.15@-21@10'  # one degree from BELLY: the pictures are named by bone and turn
FINE = ('Pore detail', 'Skin surface film', 'Skin highlight haze', 'Two-lobe', 'Specular anti', 'Peach', 'Gather rough', 'Scattering distance',
        'Deep tissue', 'Scatter the light', 'Subsurface', 'Reflections with')


def panel_settings(style):
    rows = [(SECTION[style],) + x for x in LOOK] + [('Skin',) + x for x in SHARED + (ANIME if style == 'Anime' else [])]
    return [dict(section=s, key=k, low=str(lo), high=str(hi), default='') for s, k, lo, hi in rows]


def layer_settings(style, categories):
    """The panel's entries of those categories with what the layer file says of the style ('in'); other styles' own sections left out."""
    with open(os.path.join(ROOT, 'docs', 'release', 'settings_layers.json'), encoding='utf-8-sig') as f:
        rows = json.load(f)
    out = []
    for r in rows:
        if r['layer'] == 'debug' or r.get('category') not in categories or r['section'] in SECTION.values() and r['section'] not in ('Skin', SECTION[style]):
            continue
        if LIQUID.match(r['key']) or NUDE.match(r['key']) or r['key'] in ('Enabled', 'Take back materials', 'Pre-pass size'):
            continue
        if r['type'] == 'bool':
            low, high = 'false', 'true'
        elif r.get('range'):
            low, high = (r['range']['min'], r['range']['max']) if isinstance(r['range'], dict) else (r['range'][0], r['range'][-1])
        else:
            continue
        out.append({'section': r['section'], 'key': r['key'], 'low': str(low), 'high': str(high), 'default': '', 'label': r.get('label_zh'),
                    'in': not r.get('styles') or style in r['styles']})
    return out


def arg(name, default=''):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def config_file():
    if arg('--cfg'):
        return arg('--cfg')
    name = 'line_' + os.path.basename(ROOT)
    return os.path.join(kks_paths.state(r'kksr_instances'), name, 'BepInEx', 'config', 'kks.rtbridge.cfg')


def settings(path):
    """[{key, type, default, low, high}] of the config's [Skin] section (BepInEx writes each entry's type and range above it)."""
    out, section, notes = [], '', []
    with open(path, encoding='utf-8') as f:
        for line in (x.rstrip('\n') for x in f):
            if line.startswith('['):
                section, notes = line.strip('[]'), []
            elif line.startswith('#'):
                notes.append(line)
            elif ' =' in line:
                key, value = line.split(' =', 1)
                text, notes = '\n'.join(notes), []
                if section != 'Skin':
                    continue
                kind = (re.search(r'Setting type: (\S+)', text) or [None, ''])[1]
                default = (re.search(r'Default value: (.*)', text) or [None, value])[1].strip()
                span = re.search(r'Acceptable value range: From (\S+) to (\S+)', text)
                names = re.search(r'Acceptable values: (.*)', text)
                if kind == 'Boolean':
                    low, high = 'false', 'true'
                elif span:
                    low, high = span[1], span[2]
                elif names:
                    values = [v.strip() for v in names[1].split(',')]
                    low, high = values[-1], values[min(1, len(values) - 1)]
                else:
                    continue
                out.append(dict(key=key, type=kind, default=default, value=value.strip(), low=low, high=high,
                                retired='Retired' in text))
    return out


def slug(text):
    return re.sub(r'[^A-Za-z0-9]+', '', text)[:28]


def shoot(bot, name, key, low, high, views, section='Skin'):
    sweep = NULL if key is None else '%s|%s|%s|%s' % (section, key, low, high)
    return bot.shots(name, shots='bodyonly', portraits='', bodyviews='|'.join(views), holdeye=1, steady=6, pershot=1,
                     sweep=sweep)['pictures']


def one(bot, style, s, rows, prefix):
    """One setting in the style set: its two ends, what it needs switched on for the call and put back after."""
    need = {}
    for part, held in NEEDS.items():
        if s['key'].startswith(part) and s['key'] not in held:
            need.update(held)
    section = s.get('section', 'Skin')
    before = {}
    for k, v in need.items():
        where = section if any(k == x[0] for x in LOOK) else 'Skin'
        before[where, k] = bot.set(where, k, v)['before']
    views = arg('--views').split('|') if arg('--views') else [FACE, BELLY, WIDE]
    views = views + ([WHERE[s['key']]] if s['key'] in WHERE else [])
    if 'section' in s and s['key'].startswith(FINE):
        views.append(NEAR)
    name = '%s_%s_%s' % (prefix, style[:3].lower(), slug(s['key']))
    try:
        shot = shoot(bot, name, s['key'], s['low'], s['high'], views, section)
        rows.append(dict(name=name, style=style, key=s['key'], low=s['low'], high=s['high'], default=s['default'],
                         needs=need, stage=prefix, pictures=shot, label=s.get('label'), listed=s.get('in')))
        print(style, '|', s['key'], len(shot), flush=True)
    except Exception as e:
        rows.append(dict(name=name, style=style, key=s['key'], stage=prefix, error=str(e)[:200], pictures=[]))
        print(style, '|', s['key'], 'FAILED', str(e)[:160], flush=True)
    for (where, k), v in before.items():
        bot.set(where, k, v)


def null(bot, style, rows, prefix, views=(FACE, BELLY, WIDE)):
    name = '%s_%s_null%d' % (prefix, style[:3].lower(), sum(1 for r in rows if r['key'] is None and r['style'] == style))
    rows.append(dict(name=name, style=style, key=None, stage=prefix, pictures=shoot(bot, name, None, '', '', list(views))))


ALL = []


def setup(bot):
    bot.set('Liquid', 'Liquid simulation', 'false')  # 2026-12-11: the MPM stays off in every test
    bot.set('Look', 'Depth of field', 'false')


def run(decay):
    ALL.extend(settings(config_file()))
    only = [x.strip().lower() for x in arg('--only').split(',') if x.strip()]
    chosen = [s for s in ALL if not LIQUID.match(s['key']) and not NUDE.match(s['key']) and not s['retired']]
    if decay:
        chosen = [s for k in DECAY for s in ALL if s['key'] == k]
    if only:
        chosen = [s for s in chosen if any(x in s['key'].lower() for x in only)]
    tag = arg('--tag', 'd1' if decay else 'c1')
    styles = arg('--styles', 'Anime' if decay else 'Anime,Realistic,Photoreal').split(',')
    session = Session(idle=900, install=False, load='light', any_copy=True, fast=True).start()
    rows = []

    def save():
        with open(os.path.join(session.folder, 'census.json'), 'w', encoding='utf-8') as f:
            json.dump(dict(tag=tag, settings=ALL, rows=rows), f, ensure_ascii=False, indent=1)
    try:
        with Bot(session=session, name='skin_census', caps=['config']) as bot:
            setup(bot)

            def every(style, prefix):
                null(bot, style, rows, prefix)
                for s in chosen:
                    one(bot, style, s, rows, prefix)
                    save()

            bot.scene('skin_' + tag, member=[(CARD, OUTFIT)], settle=8, **ROOM)
            if not decay:
                for style in styles:
                    bot.set('Style', 'Rendering style', style)
                    bot.wait(3)
                    every(style, tag)
                    null(bot, style, rows, tag)
            else:
                for style in styles:
                    def stage(label, act):
                        print('==', style, label, flush=True)
                        try:
                            act()
                        except Exception as e:
                            print('   stage failed:', str(e)[:200], flush=True)
                            rows.append(dict(name=label, style=style, key=None, stage=label, error=str(e)[:200], pictures=[]))
                            return
                        bot.wait(3)
                        every(style, '%s_%s' % (tag, label))

                    def again():
                        bot.member(0, OTHER, 1)
                        bot.wait(2)
                        bot.member(0, CARD, OUTFIT)

                    def away():
                        bot.scene('skin_away', member=[(OTHER, 1)], settle=5, **STREET)
                        bot.scene('skin_back', member=[(CARD, OUTFIT)], settle=8, **ROOM)

                    def styles_round():
                        for other in ('Realistic', 'Photoreal', style):
                            bot.set('Style', 'Rendering style', other)
                            bot.wait(4)

                    bot.set('Style', 'Rendering style', style)
                    bot.wait(3)
                    stage('0fresh', lambda: None)
                    stage('1outfit', lambda: (bot.outfit(4), bot.wait(2), bot.outfit(OUTFIT)))
                    stage('2gameway', lambda: (bot.outfit(4, gameway=True), bot.wait(2), bot.outfit(OUTFIT, gameway=True)))
                    stage('3cycle', lambda: (bot.cycle('Daytime'), bot.cycle('Night')))
                    stage('4member', again)
                    stage('5scene', away)
                    stage('6style', styles_round)
                    stage('7sweat', lambda: bot.scene('skin_sweat', member=[(CARD, OUTFIT)], settle=8, sweat=1, **ROOM))
            bot.set('Look', 'Depth of field', 'true')
    finally:
        save()
        session.close()
    print(session.folder, flush=True)
    report(session.folder)


def panel():
    """What the panel offers in each style, under the user's picture settings (--as-user, whole_frame_ab.py)."""
    card = FEMALE + arg('--card').replace('/', '\\') if arg('--card') else CARD
    tag, street = arg('--tag', 'p1'), arg('--place') == 'street'
    only = [x.strip().lower() for x in arg('--only').split(',') if x.strip()]
    session = Session(idle=900, install=False, load='light', any_copy=True, fast=True).start()
    rows = []

    def save():
        with open(os.path.join(session.folder, 'census.json'), 'w', encoding='utf-8') as f:
            json.dump(dict(tag=tag, settings=[], rows=rows), f, ensure_ascii=False, indent=1)
    try:
        with Bot(session=session, name='skin_panel_census', caps=['config']) as bot:
            setup(bot)
            if arg('--as-user'):
                from whole_frame_ab import as_user
                as_user(bot)
            for held in arg('--set').split(';'):
                if held.count('|') == 2:
                    bot.set(*held.split('|'))
            bot.scene('skin_' + tag, member=[(card, int(arg('--outfit', OUTFIT)))], settle=10, **(STREET if street else ROOM))
            for style in arg('--styles', 'Anime,Realistic,Photoreal').split(','):
                bot.set('Style', 'Rendering style', style)
                bot.wait(4)
                shoot(bot, '%s_%s_warm' % (tag, style[:3].lower()), None, '', '', [FACE])  # the sun or the lamp settled first
                null(bot, style, rows, tag, arg('--views').split('|') if arg('--views') else (FACE, BELLY, WIDE, NEAR))
                for s in layer_settings(style, arg('--layers').split(',')) if arg('--layers') else panel_settings(style):
                    if not only or any(x in s['key'].lower() for x in only):
                        one(bot, style, s, rows, tag)
                        save()
                null(bot, style, rows, tag, arg('--views').split('|') if arg('--views') else (FACE, BELLY, WIDE, NEAR))
    finally:
        save()
        session.close()
    print(session.folder, flush=True)
    report(session.folder)


def sweeps():
    chosen = [x for x in sys.argv[sys.argv.index('--sweep') + 1:] if x.count('|') >= 2 and x != arg('--set')]
    place = STREET if arg('--place') == 'street' else ROOM
    session = Session(idle=900, install=False, load='light', any_copy=True, fast='--full' not in sys.argv).start()
    try:
        with Bot(session=session, name='skin_sweeps', caps=['config']) as bot:
            setup(bot)
            for held in sys.argv[sys.argv.index('--set') + 1].split(';') if '--set' in sys.argv else []:
                bot.set(*held.split('|'))  # section|key|value;... held for the whole run (a set of looks together)
            bot.scene('skin_sweeps', member=[(CARD, OUTFIT)], settle=8, **place)
            for style in arg('--styles', 'Anime').split(','):
                bot.set('Style', 'Rendering style', style)
                bot.wait(3)
                for n, sweep in enumerate(chosen):
                    name = 's%d_%s' % (n, style[:3].lower())
                    print(style, sweep, bot.shots(name, shots='bodyonly', portraits='', bodyviews=arg('--views', '|'.join((FACE, BELLY, WIDE))), holdeye=1,
                                                  steady=6, pershot=1, sweep=sweep)['pictures'], flush=True)
            bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
    print(session.folder, flush=True)


# ---- the pictures measured ------------------------------------------------------------------------------------------------

def stats(path, box):
    import numpy as np
    from PIL import Image
    im = np.asarray(Image.open(path).convert('RGB'), dtype=np.float64)
    h, w, _ = im.shape
    c = im[int(h * box[1]):int(h * box[3]), int(w * box[0]):int(w * box[2])]
    lum = c @ np.array([0.2126, 0.7152, 0.0722])
    n = 16  # blocks n pixels a side: their mean colours, so a pose's sub-block drift hardly counts
    H, W = c.shape[0] // n * n, c.shape[1] // n * n
    blocks = c[:H, :W].reshape(H // n, n, W // n, n, 3).mean(axis=(1, 3))
    fine = lum[:H, :W].reshape(H // n, n, W // n, n).std(axis=(1, 3))  # the grain and detail inside a block
    return dict(mean=c.mean(axis=(0, 1)), p=np.percentile(lum, (2, 50, 98, 99.8)), blocks=blocks, fine=fine)


def change(a, b):
    """How far two measured crops are apart, in 8-bit levels: the larger of the mean colour's, the luminance percentiles'
    (shadow, middle, highlight), the blocks' (95th percentile) and the detail's inside them."""
    import numpy as np

    def nearest(x, y):
        # each block of x against the closest of y's nine round it: a breath, a blink or a strand of hair moves the picture by
        # less than a block, and is not the setting's doing (smoke: 47 levels on the face with nothing changed, block for block)
        best = np.full(x.shape[:2], 1e9)
        pad = np.pad(y, ((1, 1), (1, 1), (0, 0)), mode='edge')
        for dy in range(3):
            for dx in range(3):
                best = np.minimum(best, np.abs(x - pad[dy:dy + x.shape[0], dx:dx + x.shape[1]]).max(axis=2))
        return best
    blocks = np.concatenate([nearest(a['blocks'], b['blocks']).ravel(), nearest(b['blocks'], a['blocks']).ravel()])
    return dict(mean=float(np.abs(a['mean'] - b['mean']).max()), tone=float(np.abs(a['p'] - b['p']).max() / 2),
                blocks=float(np.percentile(blocks, 95)), fine=float(abs(a['fine'].mean() - b['fine'].mean()) * 4))


def report(folder):
    with open(os.path.join(folder, 'census.json'), encoding='utf-8') as f:
        data = json.load(f)
    measured = {}

    def pair(row):
        """{view bone: change between the two swept ends}"""
        out = {}
        for bone in sorted({m[1] for p in row['pictures'] for m in [re.match(re.escape(row['name']) + r'_body_(.+?_-?\d+)_sw', p)] if m}):
            ends = [p for p in row['pictures'] if '_body_%s_sw' % bone in p]
            if len(ends) != 2:
                continue
            s = []
            for p in ends:
                if p not in measured:
                    measured[p] = stats(os.path.join(folder, p), BOXES.get(bone, DEFAULT_BOX))
                s.append(measured[p])
            out[bone] = change(*s)
        return out

    floor = {}
    for r in data['rows']:
        if r['key'] is None:
            for bone, c in pair(r).items():
                f = floor.setdefault((r['style'], bone), dict.fromkeys(c, 0.0))
                for k in c:
                    f[k] = max(f[k], c[k])
    print('\u5e95\u566a\uff088 \u4f4d\u4eae\u5ea6\u7ea7\uff0c\u4ec0\u4e48\u90fd\u4e0d\u6539\u65f6\u4e24\u5f20\u4e4b\u95f4\u7684\u5dee\uff09')
    for k, f in sorted(floor.items()):
        print('  %s %s %s' % (k[0], k[1], {a: round(b, 2) for a, b in f.items()}))
    lines, results = [], []
    for r in data['rows']:
        if r['key'] is None:
            continue
        cells = {}
        for bone, c in pair(r).items():
            f = floor.get((r['style'], bone)) or next((v for (st, _), v in floor.items() if st == r['style']), dict.fromkeys(c, 1.0))
            # how many times the floor, by the measure that shows it best; nothing under one level counts
            score = max((c[k] / max(f[k], 0.5) if c[k] >= 1.0 else 0.0) for k in c)
            cells[bone] = dict(score=round(score, 1), **{k: round(v, 1) for k, v in c.items()})
        results.append(dict(stage=r['stage'], style=r['style'], key=r['key'], low=r.get('low'), high=r.get('high'), cells=cells,
                            error=r.get('error'), label=r.get('label'), listed=r.get('listed')))
        lines.append('%-16s %-10s %-46s %s%s' % (r['stage'], r['style'], r['key'], '  '.join(
            '%s %5.1fx (%.1f)' % (NAMES.get(b, b.replace('cf_j_', '')), c['score'], max(c['mean'], c['tone'], c['blocks'], c['fine']))
            for b, c in cells.items()), '  ERROR ' + r['error'] if r.get('error') else ''))
    with open(os.path.join(folder, 'census_result.json'), 'w', encoding='utf-8') as f:
        json.dump(results, f, ensure_ascii=False, indent=1)
    print('\u6bcf\u6761\u8bbe\u7f6e\u4f4e\u503c\u5bf9\u9ad8\u503c\uff1a\u662f\u5e95\u566a\u7684\u51e0\u500d\uff08\u62ec\u53f7\u91cc\u662f 8 \u4f4d\u7ea7\u5dee\uff09')
    print('\n'.join(lines))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        report(sys.argv[2])
    elif '--sweep' in sys.argv:
        sweeps()
    elif '--panel' in sys.argv:
        panel()
    else:
        run('--decay' in sys.argv)
