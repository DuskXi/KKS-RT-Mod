"""The realistic style on six cards, its views (2026-11-12: the body, the torso, clothed, the vulva, the breasts, close-ups):
the H room by day (a window's soft light, the nearest to the reference's), each card in her plain outfit (the whole body, the
torso), then fully undressed standing (the whole body, the torso, the breasts, the vulva, the face, the waist and the thigh up
close), then lying on her back (the vulva, the breasts, the nipple up close). A sheet per kind of view, a row per card.

    python tools/rtbot/scripts_h/realistic_body_set.py [--install] [--fast] [--cards 0 1 ...] [--style Realistic] [--zone 1]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

FEMALE = kks_paths.card()
CARDS = [
    ('matsuri', FEMALE + r'\2026-10新增\[carrotgeball] 祀 v1.2.png'),
    ('vulpisfoglia', FEMALE + r'\2026-10新增\Vulpisfoglia.png'),
    ('zhuangfangyi', FEMALE + r'\2026-10新增\庄方宜\庄方宜01[F].png'),
    ('shu', FEMALE + r'\2026-10新增\黍\Shu(1.5)_PITB[F].png'),
    ('p107537880', FEMALE + r'\download\107537880_p7.png'),
    ('schwarz', FEMALE + r'\download\Koikatu_F_20220303122358310_Schwarz.png'),
]
STANDING, LYING, OPEN = 'aibu/0/kha_f_00', 'aibu/1/kha_f_01', 'sonyu/1'
# kind: (the shots group, its bodyviews in order); the face views come after a group's body views
BODY = 'cf_j_spine01@3.6@-20@0'  # the body views' 30 degrees: 1.9 m of height
TORSO = 'cf_j_spine02@1.0@-20@5'
CLOTHED = [('clothed_body', BODY), ('clothed_torso', TORSO)]
STAND = [('body', BODY), ('torso', TORSO), ('chest', 'cf_s_bust02_L@fit0.55@-25@10'), ('close_waist', 'cf_j_waist02@0.4@-35@-5'),
         ('close_thigh', 'cf_j_thigh00_R@0.5@-40@0')]
FACES = ['front', 'left']
LIE = [('chest_lying', 'cf_s_bust02_L@fit0.5@-50@35'), ('close_nipple', 'cf_j_bnip02_L@0.22@-50@40')]
# the vulva open-legged, from the front (2026-11-12): the camera between her knees, 35 degrees
# up, looking at the vulva's bone (the custom views' 45 degrees: 0.35 m frames about 29 cm); the bot's fitted view beside them
OPEN_FIT = [('private_fit', 'cf_j_kokan@fit0.5@-40@40')]
OPEN_VIEWS = [('private_close', 0.35, 40), ('private_high', 0.35, 60), ('private_mid', 0.75, 40)]
# the redo (2026-11-12, v2): the whole body at 3.6 m stood outside the H room's wall (a third of the picture black) - from her
# height, at the custom views' 45 degrees, 1.15 of it framed; the thigh's middle from the front side (the hip view's twin before)
REDO = [('close_thigh', 'cf_s_thigh01_R@0.45@-30@0')]


def body_view(h):
    """views= entry: her whole height framed from 20 degrees off her front, at the custom views' 45 degrees."""
    from kksbot import Bot
    loc = h.locate(0, bones=['cf_j_head'])
    root, head = loc['root'], loc['bones']['cf_j_head']
    height = head[1] + 0.12 - root[1]
    centre = [root[0], root[1] + height / 2, root[2]]
    return Bot.view('body_full', centre, loc['forward'], 1.15 * height / 0.828, -20, 0.0)
SHEETS = [
    ('身体', ['body']),
    ('躯干', ['torso']),
    ('带衣服', ['clothed_body', 'clothed_torso']),
    ('私处', ['private_close', 'private_high', 'private_mid', 'private_fit']),
    ('胸部', ['chest', 'chest_lying']),
    ('特写', ['close_face_front', 'close_face_left', 'close_waist', 'close_thigh', 'close_nipple']),
    ('鼻子_写实与动漫', ['close_face_front', 'anime_face_front']),
]


GROUPS = [('dressed', CLOTHED, ()), ('nude', STAND, FACES), ('lying', LIE, ()), ('open', OPEN_FIT, ())]


def open_views(h):
    """views= entries from the front of the vulva: along her body's axis (the waist to the vulva's bone, level) past the vulva,
    raised (read at the frame's end, after the pose has settled). The knees' middle was the first try: sonyu/1 raises one knee
    and stretches the other leg, their middle lies to her side - the camera stood low at her hip, the thigh before the vulva."""
    import math
    h.wait(2)
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_waist01'])['bones']
    k, w = b['cf_j_kokan'], b['cf_j_waist01']
    d = [k[0] - w[0], 0.0, k[2] - w[2]]
    n = math.hypot(d[0], d[2]) or 1.0
    out = []
    for name, dist, rise in OPEN_VIEWS:
        up = math.radians(rise)
        f = (k[0] + d[0] / n * math.cos(up) * dist, k[1] + math.sin(up) * dist, k[2] + d[2] / n * math.cos(up) * dist)
        out.append('%s:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % ((name,) + f + tuple(k)))
    return '|'.join(out)


def group(h, name, kinds, faces=(), **keys):
    """One shots group (the pictures come back sorted by name, not in the views' order: collect() finds them by name)."""
    extra = dict(faceviews='|'.join(faces), facedist=0.45) if faces else {}
    print(name, h.shots(name, shots='bodyonly', bodyviews='|'.join(v for _, v in kinds), pershot=1, steady=12, **extra, **keys)['pictures'])


def collect(folder):
    """{card tag: {kind: picture}} from the folder: rb_<tag>_<group>_body_<bone>_<yaw>.png, rb_<tag>_nude_face_<side>.png."""
    names = set(os.listdir(folder))
    made = {}
    for tag, _ in CARDS:
        pics = {}
        for g, views, faces in GROUPS:
            for kind, view in views:
                parts = view.split('@')
                name = 'rb_%s_%s_body_%s_%s.png' % (tag, g, parts[0], parts[2])
                if name in names:
                    pics[kind] = name
            for side in faces:
                name = 'rb_%s_%s_face_%s.png' % (tag, g, side)
                if name in names:
                    pics['close_face_' + side] = name
        for kind, _, _ in OPEN_VIEWS:
            name = 'rb_%s_open_view_%s.png' % (tag, kind)
            if name in names:
                pics[kind] = name
        if 'rb_%s_redo_view_body_full.png' % tag in names:
            pics['body'] = 'rb_%s_redo_view_body_full.png' % tag
        for thigh in ('rb_%s_redo_body_cf_j_thigh01_R_-30.png' % tag, 'rb_%s_redo_body_cf_s_thigh01_R_-30.png' % tag):
            if thigh in names:
                pics['close_thigh'] = thigh
        if 'rb_%s_anime_face_front.png' % tag in names:
            pics['anime_face_front'] = 'rb_%s_anime_face_front.png' % tag
        if pics:
            made[tag] = pics
    return made


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--fast', action='store_true')
    p.add_argument('--cards', nargs='+', type=int, default=list(range(len(CARDS))))
    p.add_argument('--style', default='Realistic')
    p.add_argument('--zone', type=int, default=1, help='timezone: 0 morning, 1 noon, 2 evening, 3 night')
    p.add_argument('--tag', default='')
    p.add_argument('--sheets', default='', help='only the sheets again, from this run folder')
    p.add_argument('--open-only', action='store_true', help='with --redo: the open-legged views alone')
    p.add_argument('--redo', default='', help='the whole body, the thigh and the open-legged views again (a run of their own), copied '
                                              'into this run folder, its sheets again')
    a = p.parse_args()
    if a.sheets:
        sheets(a.sheets, collect(a.sheets))
        return
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_realistic_body' + ('_' + a.tag if a.tag else ''))
    session = Session(folder=folder, idle=300, install=a.install, fast=a.fast)
    print('realistic body set ->', folder)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='realistic_body_set') as h:
            h.set('Style', 'Rendering style', a.style)
            for i in a.cards:
                tag, card = CARDS[i]
                try:
                    if a.redo:
                        h.hscene('rb_%s_r' % tag, heroine=card, outfit=0, timezone=a.zone, pose=OPEN if a.open_only else STANDING,
                                 settle=20, ready=1)
                        h.nude(True)
                        if not a.open_only:
                            group(h, 'rb_%s_redo' % tag, REDO, views=body_view(h))
                        h.pose(OPEN)
                        h.nude(True)
                        group(h, 'rb_%s_open' % tag, OPEN_FIT, views=open_views(h))
                        continue
                    h.hscene('rb_%s' % tag, heroine=card, outfit=0, timezone=a.zone, pose=STANDING, settle=20, ready=1)
                    try:  # the nose line's texture (its alpha: what FaceOverlayPlus blends by)
                        print('nose texture', h.export_texture('_MainTex', renderer='nose', file='nose_%s.png' % tag))
                    except Exception as ex:
                        print('nose texture of', tag, 'not exported:', ex)
                    group(h, 'rb_%s_dressed' % tag, CLOTHED)
                    h.nude(True)
                    group(h, 'rb_%s_nude' % tag, STAND, faces=FACES)
                    # the face in the anime style at the same camera (the nose line: a solid block in the realistic one)
                    h.set('Style', 'Rendering style', 'Anime')
                    print(h.shots('rb_%s_anime' % tag, shots='bodyonly', bodyviews='', faceviews='front', facedist=0.45, pershot=1,
                                  steady=12)['pictures'])
                    h.set('Style', 'Rendering style', a.style)
                    h.pose(LYING)
                    h.nude(True)
                    group(h, 'rb_%s_lying' % tag, LIE)
                    h.pose(OPEN)
                    h.nude(True)
                    group(h, 'rb_%s_open' % tag, OPEN_FIT, views=open_views(h))
                except Exception as ex:  # one card's trouble leaves the others
                    print('card', tag, 'failed:', ex)
            h.leave()
    finally:
        session.close()
    if a.redo:
        import shutil
        for name in os.listdir(folder):
            if name.startswith('rb_') and ('_open_' in name or '_redo_' in name):
                shutil.copy2(os.path.join(folder, name), os.path.join(a.redo, name))
        folder = a.redo
    sheets(folder, collect(folder))
    print(folder)


def sheets(folder, made):
    from PIL import Image, ImageDraw
    width = 1280  # a cell: a third of the 4K picture across (640 looked soft, 2026-11-12)
    for title, kinds in SHEETS:
        rows = [(tag, [made[tag].get(k) for k in kinds]) for tag in made]
        rows = [(tag, pics) for tag, pics in rows if any(pics)]
        if not rows:
            continue
        cell = (width, width * 9 // 16)
        canvas = Image.new('RGB', (cell[0] * len(kinds), cell[1] * len(rows)), (16, 16, 16))
        draw = ImageDraw.Draw(canvas)
        for r, (tag, pics) in enumerate(rows):
            for c, pic in enumerate(pics):
                at = (c * cell[0], r * cell[1])
                if pic:
                    canvas.paste(Image.open(os.path.join(folder, pic)).convert('RGB').resize(cell, Image.LANCZOS), at)
                draw.text((at[0] + 4, at[1] + 3), '%s  %s' % (tag, kinds[c]), fill=(255, 220, 0))
        out = os.path.join(folder, '_sheet_%s.jpg' % title)
        canvas.save(out, quality=90)
        print('sheet', out)


if __name__ == '__main__':
    main()
