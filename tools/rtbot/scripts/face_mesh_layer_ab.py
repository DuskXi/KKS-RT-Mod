"""Layers on the face mesh taken over (2026-11-14: Angelina's eyeliner and brows white under unified
shading - her modded head draws them as another material of cf_O_face, a submesh of its own on Shader Forge/toon_eyew_lod0,
which the takeover left to the card; UnifiedShading.cs SwitchFaceMeshLayer, [Unified shading] Layers on the face mesh taken
over, off by default since the van2 triple). One build, one session: at each card, style and camera the switch off and on in turn, the eye held - the same
frame twice, so only the switch differs (a before / after across two runs differed run to run: the head's place, the
exposure, a card's load). Light: the eye's adaptation, clouds and the sun's motion off. The face close and at three
quarters, in each style (Anime, Realistic: the locked v1's, Photoreal: frozen - any change must be the intended one or
none), by day; Angelina and 祀 again at night (the white eyeliner was a night's). The cards: Angelina (the case), 黍 (KKUTS
face decals, the white mask of 0.5.2: none again), Vulpisfoglia (a Material Editor copy of her face on KKUTSalpha: Decide's
own way, unchanged), 祀 (the photoreal and realistic v1 refs' card). The game's log lines for layers on the face mesh are
printed; --sheet puts off / on / |diff| x8 side by side with the numbers.

    python tools/rtbot/scripts/face_mesh_layer_ab.py --tag ab1 --install
    python tools/rtbot/scripts/face_mesh_layer_ab.py --sheet <run>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import glob
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

NEW = kks_paths.card(r'2026-10新增') + chr(92)
CARDS = [('angelina', NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png', 1),
         ('shu', NEW + '\u9ecd\\\u9ecd_G\u6574\u5408\u5305.png', 4),
         ('vulpis', NEW + 'Vulpisfoglia.png', 1),
         ('matsuri', NEW + '[carrotgeball] \u7940 v1.2.png', 1)]
VIEWS = 'cf_J_Nose_tip@0.45@-20@0|cf_J_Nose_tip@0.45@-70@10'
STYLES = ['Anime', 'Realistic', 'Photoreal']
SWEEP = 'Unified shading|Layers on the face mesh taken over|false|true'
NIGHT = ('angelina', 'matsuri')
HELD = [('Liquid', 'Liquid simulation', 'false'),  # 2026-12-11: the liquid simulation stays off in every test
        ('Eye adaptation', 'Eye adaptation (as in games)', 'false'),
        ('Clouds', 'Coverage', '0'),
        ('Sun', 'Move the sun', 'false'),
        ('Look', 'Depth of field', 'false')]


def render(a):
    from kksbot import Bot, Session
    from kksbot.session import ROOT
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_face_mesh_layer_' + a.tag)
    session = Session(folder=folder, idle=600, install=a.install, load='heavy' if a.heavy else 'light', any_copy=not a.heavy).start()
    try:
        with Bot(session=session, caps=['config'], name='face_mesh_layer_ab') as bot:
            for section, key, value in HELD:
                bot.set(section, key, value)
            if a.marks:
                tag, card, outfit = CARDS[0]
                try:
                    bot.scene('fm_' + tag, member=[(card, outfit)], settle=8, mapmatch='MinsyukuOutside', cycle='Daytime')
                    bot.set('Style', 'Rendering style', 'Anime')
                    view = dict(shots='bodyonly', bodyviews='cf_J_Nose_tip@0.45@-20@0', portraits='', steady=6, holdeye=1)
                    pics = bot.shots('fm_%s_marks' % tag, sweep='Debug|Hide parts (name part)|zz_none|eyeline_low|eyeline|hitomi|namida|mayuge', **view)
                    print(tag, 'marks', pics['pictures'], flush=True)
                    # 2026-12-11: her head has no eyeline or brow renderers of its own (all on cf_O_face): the face's skin texture
                    # unlit (skin debug view 13), and the face's skin left on the game's shader
                    pics = bot.shots('fm_%s_marks_v13' % tag, sweep='Skin|Debug view|0|13|0', **view)
                    print(tag, 'marks view 13', pics['pictures'], flush=True)
                    pics = bot.shots('fm_%s_marks_skip' % tag, sweep='Debug|Takeover skips shaders|zz_none|main_skin|zz_none', **view)
                    print(tag, 'marks skip main_skin', pics['pictures'], flush=True)
                except Exception as e:
                    print(tag, 'marks failed:', e, flush=True)
            if a.cap:
                tag, card, outfit = CARDS[0]
                for place, scene in (('out', dict(mapmatch='MinsyukuOutside', cycle='Daytime')),
                                     ('day', dict(map=18, mapmatch='', door='0', cycle='Daytime')),
                                     ('nig', dict(map=18, mapmatch='', door='0', cycle='Night'))):
                    try:
                        bot.scene('fm_' + tag, member=[(card, outfit)], settle=8, **scene)
                        bot.set('Style', 'Rendering style', 'Anime')
                        view = dict(shots='bodyonly', bodyviews='cf_J_Nose_tip@0.45@-20@0|cf_j_spine03@1.0@-30@5', portraits='', steady=6,
                                    holdeye=1)
                        pics = bot.shots('fm_%s_cap_%s_orig' % (tag, place), sweep='Unified shading|Enabled|false|true', **view)
                        print(tag, place, 'original', pics['pictures'], flush=True)
                        pics = bot.shots('fm_%s_cap_%s_cap' % (tag, place), sweep='Debug|Leftovers keep their shadow colour|true|false', **view)
                        print(tag, place, 'cap', pics['pictures'], flush=True)
                    except Exception as e:
                        print(tag, place, 'failed:', e, flush=True)
            if a.suspects:
                tag, card, outfit = CARDS[0]
                try:
                    bot.scene('fm_' + tag, member=[(card, outfit)], settle=8, mapmatch='MinsyukuOutside', cycle='Daytime')
                    bot.set('Style', 'Rendering style', 'Anime')
                    view = dict(shots='bodyonly', bodyviews='cf_J_Nose_tip@0.45@-20@0', portraits='', steady=6, holdeye=1)
                    for name, sweep in (('orig', 'Unified shading|Enabled|false|true'),
                                        ('shadow', 'Shadows|Shadow mode|Mixed|GameOnly|None|Mixed'),
                                        ('unityscale', 'Debug|Leftovers at Unity own scale|false|true|false'),
                                        ('faceshadow', 'Unified shading|Face: keep cast shadows off|0.75|0|0.75')):
                        pics = bot.shots('fm_%s_sus_%s' % (tag, name), sweep=sweep, **view)
                        print(tag, 'suspect', name, pics['pictures'], flush=True)
                except Exception as e:
                    print(tag, 'suspects failed:', e, flush=True)
            if a.globals:
                tag, card, outfit = CARDS[0]
                for place, scene in (('out', dict(mapmatch='MinsyukuOutside', cycle='Daytime')),
                                     ('day', dict(map=18, mapmatch='', door='0', cycle='Daytime'))):
                    try:
                        bot.scene('fm_' + tag, member=[(card, outfit)], settle=8, **scene)
                        bot.set('Style', 'Rendering style', 'Anime')
                        for unified in ('false', 'true'):
                            bot.set('Unified shading', 'Enabled', unified)
                            bot.wait(8)
                            bot.set('Debug', 'Log what game shaders read', 'true')
                            bot.wait(2)
                            bot.set('Debug', 'Log what game shaders read', 'false')
                            pics = bot.shots('fm_%s_%s_glob_u%s' % (tag, place, unified), shots='bodyonly',
                                             bodyviews='cf_J_Nose_tip@0.45@-20@0', portraits='', steady=4, holdeye=1)
                            print(tag, place, 'unified', unified, pics['pictures'], flush=True)
                    except Exception as e:
                        print(tag, place, 'failed:', e, flush=True)
            if a.vanilla:  # Angelina alone: the H room by day and night, the minshuku's street by day (strong light)
                places = [('day', dict(map=18, mapmatch='', door='0', cycle='Daytime')),
                          ('nig', dict(map=18, mapmatch='', door='0', cycle='Night')),
                          ('out', dict(mapmatch='MinsyukuOutside', cycle='Daytime'))]
                tag, card, outfit = CARDS[0]
                for place, scene in places:
                    try:
                        bot.scene('fm_' + tag, member=[(card, outfit)], settle=8, **scene)
                        bot.set('Style', 'Rendering style', 'Anime')
                        pics = bot.shots('fm_%s_%s_vanilla' % (tag, place), shots='bodyonly', bodyviews=VIEWS, portraits='', steady=8,
                                         holdeye=1, sweep='Unified shading|Enabled|false|true')
                        print(tag, place, 'vanilla', pics['pictures'], flush=True)
                        # 2026-12-12: the route off / on in every style (the realistic A/B; photoreal against
                        # its locked base: the route is off by default, so photoreal changes only where it is switched on)
                        for style in (STYLES if a.styles else STYLES[:1]):
                            bot.set('Style', 'Rendering style', style)
                            pics = bot.shots('fm_%s_%s_%s' % (tag, place, style.lower()), shots='bodyonly', bodyviews=VIEWS, portraits='',
                                             steady=8, holdeye=1, sweep=SWEEP)
                            print(tag, place, style, pics['pictures'], flush=True)
                        bot.set('Style', 'Rendering style', 'Anime')
                    except Exception as e:
                        print(tag, place, 'failed:', e, flush=True)
            for cycle in ([] if a.vanilla or a.globals or a.suspects or a.cap or a.marks else ['Daytime', 'Night']):
                for tag, card, outfit in CARDS:
                    if cycle == 'Night' and tag not in NIGHT:
                        continue
                    try:
                        bot.scene('fm_' + tag, map=18, mapmatch='', door='0', cycle=cycle, member=[(card, outfit)], settle=8)
                        for style in STYLES:
                            bot.set('Style', 'Rendering style', style)
                            pics = bot.shots('fm_%s_%s_%s' % (tag, cycle.lower()[:3], style.lower()), shots='bodyonly', bodyviews=VIEWS,
                                             portraits='', steady=8, holdeye=1, sweep=SWEEP)
                            print(tag, cycle, style, pics['pictures'], flush=True)
                        bot.set('Style', 'Rendering style', 'Anime')
                    except Exception as e:  # one card's failure leaves the others
                        print(tag, cycle, 'failed:', e, flush=True)
            bot.leave()
    finally:
        session.close()
    log = os.path.join(folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'Pick parts' in line or 'Picked' in line or 'capped at a half' in line or 'Game shader inputs' in line or 'a layer on the face mesh' in line or 'a layer over the face mesh' in line or 'back on the card' in line or 'Face overlay on the card' in line or 'KKUTS layer over the face' in line:
                    print(line.rstrip())
    print(folder)


def sheet_runs(a):
    import numpy as np
    from PIL import Image, ImageDraw
    run = a.sheet[0]
    rows = []
    for f in sorted(glob.glob(os.path.join(run, 'fm_*_body_*_sw*false.png'))):
        g = f[:-len('false.png')] + 'true.png'
        if not os.path.exists(g):
            continue
        name = os.path.basename(f)[:-len('false.png')]
        x = np.asarray(Image.open(f).convert('RGB')).astype(np.float64)
        y = np.asarray(Image.open(g).convert('RGB')).astype(np.float64)
        h, w, _ = x.shape
        box = (int(w * 0.35), int(h * 0.15), int(w * 0.65), int(h * 0.75))
        cx, cy = x[box[1]:box[3], box[0]:box[2]], y[box[1]:box[3], box[0]:box[2]]
        d = np.abs(cx - cy).mean(-1)
        print('%-56s mean |diff| %.2f / 255, pixels > 8: %.2f %%' % (name, d.mean(), 100.0 * (d > 8).mean()))
        tiles = [Image.fromarray(cx.astype(np.uint8)), Image.fromarray(cy.astype(np.uint8)),
                 Image.fromarray(np.clip(d * 8, 0, 255).astype(np.uint8)).convert('RGB')]
        label = re.sub(r'^fm_|_body_cf_J_Nose_tip|_sw.*$', '', name)
        for t, what in zip(tiles, ('off', 'on', '|diff| x8')):
            t.thumbnail((480, 640))
            ImageDraw.Draw(t).text((4, 4), '%s %s' % (label, what), fill=(255, 255, 0))
        rows.append(tiles)
    if not rows:
        print('no pairs')
        return
    W, H = rows[0][0].size
    out = Image.new('RGB', (W * 3, H * len(rows)))
    for r, tiles in enumerate(rows):
        for i, t in enumerate(tiles):
            out.paste(t, (i * W, r * H))
    path = os.path.join(run, '_face_mesh_layer_ab.jpg')
    out.save(path, quality=88)
    print(path, out.size)


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--tag', default='run')
    p.add_argument('--install', action='store_true')
    p.add_argument('--vanilla', action='store_true',
                   help="Angelina alone, anime, day and night: the game's own drawing ([Unified shading] Enabled false) beside the switch "
                        "off and on - which of the two comes nearer the card as its author made it")
    p.add_argument('--globals', action='store_true',
                   help="2026-11-14: Angelina in the bright street and the H room by day, unified shading off and on at "
                        "the same camera, [Debug] Log what game shaders read at each (Diagnostics/GameShaderInputs): which of the "
                        "lights, the ambient and Illusion's globals the game's shaders read differ")
    p.add_argument('--suspects', action='store_true',
                   help="2026-11-14: Angelina in the bright street, unified shading on, each suspect switched in turn at one camera "
                        "(the shadow mask's mode, Leftovers at Unity's own scale, the face's cast shadows) beside the game's own drawing: "
                        "which one brings the liner back to the original's dark")
    p.add_argument('--cap', action='store_true',
                   help="2026-11-14: Angelina in the bright street and the H room by day and night: the game's own "
                        "drawing beside unified shading, and the shadow colour cap off / on ([Debug] Leftovers keep their shadow colour) "
                        "at the same camera - the face close and the half body (the other leftovers must not change)")
    p.add_argument('--heavy', action='store_true',
                   help="run alone (2026-11-14: a light run beside another failed at the game's start - the card conversion scene "
                        "met a card the other instance held open, the test copies share their card files)")
    p.add_argument('--styles', action='store_true', help='--vanilla: the route off / on in every style (anime, realistic, photoreal)')
    p.add_argument('--marks', action='store_true',
                   help="2026-12-11: Angelina in the bright street: which renderer draws the pale lower-lid marks - [Debug] Pick parts at "
                        "screen point would need the shot's camera, so instead each candidate hidden in turn at the face close-up "
                        "([Debug] Hide parts (name part); zz_none hides nothing: the bot refuses an empty value)")
    p.add_argument('--sheet', nargs=1, default=None, metavar='RUN', help='the run: its switch off / on pairs side by side')
    a = p.parse_args()
    if a.sheet:
        return sheet_runs(a)
    render(a)


if __name__ == '__main__':
    main()
