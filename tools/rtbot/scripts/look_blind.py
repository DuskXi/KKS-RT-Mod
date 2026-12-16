"""Blind pairs for the defaults the look outline leaves to the user (2026-11-13, the look line; docs/release/Mod体验优化路线.md
part two, step 5: the user picks between pairs without knowing which is which). The near key light, the glare, the grade's
saturation and its warm light / cool shade, the depth of field: each against the current defaults, in the anime and the
photoreal style, by day and by night on the minshuku's street, a face close-up and a half-body view of one card.

    python tools/rtbot/scripts/look_blind.py shoot [--install] [--build <checkout>] [--card <file under chara/female>] [--outfit 1]
        [--only grade]   (just these options against the base, in a session of their own; sheets adds them to the key)
    python tools/rtbot/scripts/look_blind.py sheets <session folder> [--out <folder>] [--seed 1113]

shoot: one game start; every picture has its .json (the settings at the shot). sheets: per option one sheet of A / B pairs,
left and right drawn at random (the seed), the answer key apart (key.json, key.md) - show the user only the sheets.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import random
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CHARA = kks_paths.card()
VIEWS = {'face': 'cf_J_Nose_tip@0.45@-20@5', 'half': 'cf_j_spine03@1.7@-30@8'}
STYLES = ('Anime', 'Photoreal')
CYCLES = ('Daytime', 'Night')
# the code's defaults, set explicitly (the test copy's config is whatever the last session left: depth of field was off there,
# the film curve AgX): the picture groups' pins (tools/rtbot/pins/picture_defaults.json, defaults_pin.py: read from the source),
# the same the look bench pins
PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
with open(PINS, encoding='utf-8') as _f:
    BASE = [tuple(k.split('|', 1)) + (v,) for k, v in json.load(_f).items()]
BASE_MAP = {(s, k): v for s, k, v in BASE}
# each option: the alternative to the default, and the view it is judged on; the glare toward the references' glow (a share
# 2.5 times the default in both styles)
OPTIONS = {
    'key': dict(name='近处主光（像相机旁的大反光板）', view='face',
                set=[('Look (trial)', 'Near key light', 'true')]),
    'glare': dict(name='光晕更强（参考视频那种柔光）', view='half',
                  set=[('Glare', 'Share scattered', '0.15'), ('Photoreal', 'Lens glare share', '0.05')]),
    'sat': dict(name='饱和度（调色 1.3 对 1.0）', view='half',
                set=[('Look', 'Grade: saturation', '1.0')]),
    'split': dict(name='暖亮冷暗（调色 0.6 对 0）', view='half',
                  set=[('Look', 'Grade: warm light and cool shade', '0')]),
    'dof': dict(name='景深（f/2.8 对焦眼睛 对 全清晰）', view='half',
                set=[('Look', 'Depth of field', 'false')]),
    # 2026-11-13: the default exposure 1 against the user's own 0.6 (RT2 and the test copy); the anime style
    # only (the photoreal camera has its own meter)
    'exp': dict(name='整体曝光（1 对 0.6）', view='half', styles=('Anime',),
                set=[('Unified lighting', 'Exposure', '0.6')]),
    # 2026-11-13 (from the realistic line's measurement: the grade raises skin a* and b* by about 4 each):
    # the whole grade (saturation, warm light / cool shade, black level) on against off
    'grade': dict(name='调色整体（开 对 关）', view='half',
                  set=[('Look', 'Grade', 'false')]),
}
STYLE_NAMES = {'Anime': '二次元', 'Photoreal': '拟真'}
CYCLE_NAMES = {'Daytime': '白天', 'Night': '夜晚'}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def shoot():
    card = os.path.join(CHARA, arg('--card', r'2026-10新增\Vulpisfoglia.png'))
    outfit = int(arg('--outfit', '1'))
    build = arg('--build')  # whose bin is installed (the main checkout's is the current build; a tools-only worktree has none)
    session = Session(idle=900, install='--install' in sys.argv, fast=True, native=True,
                      checkout=os.path.abspath(build) if build else None).start()
    shots = []
    try:
        with Bot(session=session, name='look_blind', caps=['config'], dirty='clean') as bot:  # 2026-11-13 (review): clean first, then the pins
            try:
                first = True
                for cycle in CYCLES:
                    if first:
                        bot.scene('blind', member=[(card, outfit)], settle=8, map=1, mapmatch='MinsyukuOutside',
                                  spawn='1.61,0,-62.27', door='19|18', cycle=cycle)
                        first = False
                        for section, key, value in BASE:  # once: the picture groups at the code's defaults
                            bot.set(section, key, value)
                    else:
                        bot.cycle(cycle)
                    for style in STYLES:
                        bot.set('Style', 'Rendering style', style)
                        only = [o for o in (arg('--only') or '').split(',') if o]  # 2026-11-13: --only grade (a later pair)
                        for variant in ['base'] + [o for o in OPTIONS if style in OPTIONS[o].get('styles', STYLES) and (not only or o in only)]:
                            changed = OPTIONS[variant]['set'] if variant != 'base' else []
                            for section, key, value in changed:
                                bot.set(section, key, value)
                            views = list(VIEWS) if variant == 'base' else [OPTIONS[variant]['view']]
                            for view in views:
                                tag = '%s_%s_%s_%s' % (cycle, style, variant, view)
                                r = bot.shots(tag, shots='bodyonly', bodyviews=VIEWS[view], portraits='', holdeye=0, steady=10)
                                pics = [p for p in r.get('pictures', []) if p.endswith('.png')]
                                shots.append(dict(cycle=cycle, style=style, variant=variant, view=view,
                                                  picture=pics[0] if pics else None))
                                print(tag, pics[:1], flush=True)
                            for section, key, _ in changed:  # back to the base for the next variant
                                bot.set(section, key, BASE_MAP.get((section, key), ''))
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'blind_shots.json'), 'w', encoding='utf-8') as f:
            json.dump(shots, f, ensure_ascii=False, indent=1)
    print(session.folder)


def sheets(folder):
    from PIL import Image, ImageDraw, ImageFont
    shots = json.load(open(os.path.join(folder, 'blind_shots.json'), encoding='utf-8'))
    out = os.path.abspath(arg('--out') or os.path.join(folder, 'blind'))
    os.makedirs(out, exist_ok=True)
    rnd = random.Random(int(arg('--seed', '1113')))
    find = {(s['cycle'], s['style'], s['variant'], s['view']): s.get('picture') for s in shots}
    try:
        font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 40)
        small = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 28)
    except OSError:
        font = small = ImageFont.load_default()
    key = {}
    try:  # 2026-11-13: a later --only run adds its groups to the same folder's key
        with open(os.path.join(out, 'key.json'), encoding='utf-8') as f:
            key = json.load(f)
    except (OSError, ValueError):
        key = {}
    w, h, gap = 960, 540, 12
    for n, (ok, opt) in enumerate(OPTIONS.items(), 1):
        pairs = []
        for style in STYLES:
            for cycle in CYCLES:
                a = find.get((cycle, style, 'base', opt['view']))
                b = find.get((cycle, style, ok, opt['view']))
                if a and b:
                    pairs.append((style, cycle, a, b))
        if not pairs:
            continue
        sheet = Image.new('RGB', (2 * w + 3 * gap, len(pairs) * (h + 60) + 70), (24, 24, 24))
        d = ImageDraw.Draw(sheet)
        d.text((gap, 10), '第 %d 组：每一对选更好看的一张（A 或 B）' % n, fill=(235, 235, 235), font=font)
        for i, (style, cycle, base, alt) in enumerate(pairs):
            left_is_default = rnd.random() < 0.5
            left, right = (base, alt) if left_is_default else (alt, base)
            y = 70 + i * (h + 60)
            d.text((gap, y + 8), '%d.%d  %s · %s' % (n, i + 1, STYLE_NAMES[style], CYCLE_NAMES[cycle]), fill=(200, 200, 200), font=small)
            for j, (pic, label) in enumerate(((left, 'A'), (right, 'B'))):
                im = Image.open(os.path.join(folder, pic)).convert('RGB').resize((w, h), Image.LANCZOS)
                x = gap + j * (w + gap)
                sheet.paste(im, (x, y + 50))
                d.text((x + 14, y + 56), label, fill=(255, 255, 255), font=font, stroke_width=3, stroke_fill=(0, 0, 0))
            key['%d.%d' % (n, i + 1)] = dict(option=ok, name=opt['name'], style=style, cycle=cycle,
                                            default='A' if left_is_default else 'B', alternative='B' if left_is_default else 'A',
                                            alternative_set=['|'.join(s) for s in opt['set']])
        path = os.path.join(out, '盲选_%d.jpg' % n)
        sheet.save(path, quality=92)
        print(path)
    with open(os.path.join(out, 'key.json'), 'w', encoding='utf-8') as f:
        json.dump(key, f, ensure_ascii=False, indent=1)
    lines = ['# 盲选答案（别给用户看）', '', '| 对 | 选项 | 风格 | 时段 | 默认是 | 替代是 | 替代的设置 |', '|---|---|---|---|---|---|---|']
    for k, v in key.items():
        lines.append('| %s | %s | %s | %s | %s | %s | %s |' % (k, v['name'], STYLE_NAMES[v['style']], CYCLE_NAMES[v['cycle']],
                                                          v['default'], v['alternative'], '; '.join(v['alternative_set'])))
    with open(os.path.join(out, 'key.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print(out)


if __name__ == '__main__':
    if len(sys.argv) > 1 and sys.argv[1] == 'sheets':
        sheets(os.path.abspath(sys.argv[2]))
    else:
        shoot()
