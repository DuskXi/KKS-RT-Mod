"""The photoreal style before / after a change (2026-11-13: the photoreal look is frozen as the base -
its rendering of the intimate parts is the one to keep - so a change that reaches it comes with this A/B to approve).
One build per run (--root: another checkout's build installed, e.g. the main line's as the "before"); the same cards, the same
open-legged position held still, the same cameras, the eye held over a run's shots:
  the vulva's front along her body's axis, the bot's fitted view of it, the lying breast and the nipple close up, the face.
--camera base sets the camera as the base had it for the run (the settings put back after), so a change of the skin alone shows.
Then --sheet puts the runs side by side (before first), whole and at 1:1 crops round the picture's middle; with three or
more runs the crops alone.

    python tools/rtbot/scripts_h/photoreal_ab.py --tag before --root <checkouts>\\kks_bridge --install
    python tools/rtbot/scripts_h/photoreal_ab.py --tag after --install
    python tools/rtbot/scripts_h/photoreal_ab.py --sheet <before run> <after run> [<another after run>] [--labels ...]
--sweep 'Section|Key|a|b' shoots each view once more per value within the run (the eye and the pose as they are); --sheet then
takes a run as <folder>@<sweep tag> (e.g. run@_swGrades1.3) for those pictures.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--root', default='', help="the checkout whose kksbot and build are used (default: this one)")
p.add_argument('--tag', default='run')
p.add_argument('--install', action='store_true')
p.add_argument('--cards', nargs='+', default=['matsuri', 'p107537880'])
p.add_argument('--sheet', nargs='+', default=None, metavar='RUN', help='two or more run folders, before first')
p.add_argument('--labels', nargs='+', default=None, help='a label per --sheet run (default: 改前, 改后, ...)')
p.add_argument('--dirty', default='stop', choices=['stop', 'clean', 'warn'],
               help="the game's render settings left polluted by another run: stop (default), clean (put back, then shoot), warn")
p.add_argument('--sweep', default='', help="Section|Key|value|value...: each view shot once more per value (needs the config caps)")
p.add_argument('--camera', choices=['set', 'base'], default='set',
               help="base: the photoreal camera as the base had it ([Photoreal] Highlight protection 0, [Unified lighting] Exposure 1 - "
                    "the base left the overall brightness out), to show the skin unchanged apart from the camera; set: as the settings are")
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))  # this checkout's tools/rtbot
OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')  # this checkout's renders, whichever build is installed
FEMALE = kks_paths.card()
CARDS = {
    'matsuri': FEMALE + r'\2026-10新增\[carrotgeball] 祀 v1.2.png',  # SAC.kupaa
    'p107537880': FEMALE + r'\download\107537880_p7.png',  # 霍尔海雅, SAC.kupaa
    'schwarz': FEMALE + r'\download\Koikatu_F_20220303122358310_Schwarz.png',  # SAC.clit (closed)
}
OPEN = 'sonyu/1'
BODY = ['cf_j_kokan@fit0.5@-40@40', 'cf_s_bust02_L@fit0.5@-50@35', 'cf_j_bnip02_L@0.22@-50@40']


def front_view(h, dist=0.35, rise=40):
    """views= entry at the vulva's front: along her body's axis (the waist to the vulva's bone, level) past it, raised."""
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_waist01'])['bones']
    k, w = b['cf_j_kokan'], b['cf_j_waist01']
    d = [k[0] - w[0], k[2] - w[2]]
    n = math.hypot(d[0], d[1]) or 1.0
    up = math.radians(rise)
    f = (k[0] + d[0] / n * math.cos(up) * dist, k[1] + math.sin(up) * dist, k[2] + d[1] / n * math.cos(up) * dist)
    return 'front:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (f + tuple(k))


def render():
    sys.path.insert(0, os.path.join(a.root, 'tools', 'rtbot') if a.root else HERE)
    from kksbot import Session
    from kksbot.h import HBot
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_photoreal_ab_' + a.tag)
    session = Session(folder=folder, idle=300, install=a.install)
    print('photoreal A/B', a.tag, 'build from', a.root or 'this checkout', '->', folder, flush=True)
    session.start()
    try:
        with HBot(session=session, caps=['config'], name='photoreal_ab', dirty=a.dirty) as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            restore = []
            if a.camera == 'base':
                was = test_copy_setting('Exposure')
                h.set('Unified lighting', 'Exposure', 1.0)
                h.set('Photoreal', 'Highlight protection (stops)', 0.0)
                restore = [('Unified lighting', 'Exposure', was if was is not None else 1.0), ('Photoreal', 'Highlight protection (stops)', 1.0)]
                print('camera as the base: Exposure 1 (was %s), highlight protection 0' % was, flush=True)
            for tag in a.cards:
                try:
                    h.hscene('pab_%s' % tag, heroine=CARDS[tag], outfit=0, timezone=1, pose=OPEN, settle=20, ready=1)
                    h.nude(True)
                    info = h.pose(OPEN)
                    state = info.get('state') if isinstance(info, dict) else None
                    if state:
                        print('held', h.motion('%s@0' % state), flush=True)
                    h.nude(True)
                    h.wait(2)
                    more = {'sweep': a.sweep} if a.sweep else {}
                    print(tag, h.shots('pab_%s' % tag, shots='bodyonly', bodyviews='|'.join(BODY), views=front_view(h),
                                       faceviews='front', facedist=0.45, pershot=1, steady=12, holdeye=True, **more)['pictures'], flush=True)
                except Exception as ex:
                    print('card', tag, 'failed:', ex, flush=True)
            for section, key, value in restore:
                h.set(section, key, value)
            h.leave()
    finally:
        session.close()
    print(folder, flush=True)


def test_copy_setting(key):
    """a setting's value in the test copy's settings file now (the first line 'key = value'); None when not found"""
    try:
        with open(kks_paths.game(r'BepInEx\config\kks.rtbridge.cfg'), encoding='utf-8', errors='replace') as f:
            for line in f:
                if line.startswith(key + ' = '):
                    return float(line.split('=', 1)[1])
    except (OSError, ValueError):
        pass
    return None


def normalised(crops):
    import numpy as np
    from PIL import Image
    def lin(im):
        a = np.asarray(im).astype(np.float64) / 255.0
        return np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    def enc(x):
        x = np.clip(x, 0.0, 1.0)
        return Image.fromarray((np.where(x <= 0.0031308, 12.92 * x, 1.055 * x ** (1 / 2.4) - 0.055) * 255.0 + 0.5).astype(np.uint8))
    ls = [lin(c) for c in crops]
    meds = [float(np.median(l @ np.array([0.2126, 0.7152, 0.0722]))) for l in ls]
    return [enc(l * (meds[0] / max(m, 1e-6))) for l, m in zip(ls, meds)]


def sheet(runs, labels):
    from PIL import Image, ImageDraw, ImageFont
    font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 28)
    labels = labels or (['改前'] + ['改后' + ('' if len(runs) == 2 else ' %d' % k) for k in range(1, len(runs))])
    # a run is a folder, or <folder>@<sweep tag> for the pictures of one value of a --sweep run
    runs = [(r.split('@', 1) + [''])[:2] for r in runs]
    def path(run, n):
        return os.path.join(run[0], n[:-4] + run[1] + '.png')
    first = runs[0][0]
    names = sorted(n for n in os.listdir(first) if n.startswith('pab_') and n.endswith('.png') and '_sw' not in n
                   and all(os.path.exists(path(r, n)) for r in runs))
    tile = 1280 if len(runs) == 2 else 960
    rows = []
    for n in names:
        ims = [Image.open(path(r, n)).convert('RGB') for r in runs]
        w, h = ims[0].size
        kinds = [([im.resize((tile, int(h * tile / w)), Image.LANCZOS) for im in ims], '全图')] if len(runs) == 2 else []
        crops = [im.crop((w // 2 - tile // 2, h // 2 - 360, w // 2 + tile // 2, h // 2 + 360)) for im in ims]
        kinds.append((crops, '1:1'))
        if len(runs) > 2:
            # 2026-11-13 (the structure is compared on brightness-normalised crops, not raw means): each crop's linear
            # light scaled to the first run's median luminance, then shown again - the exposure taken out, detail and colour left
            kinds.append((normalised(crops), '1:1 亮度归一'))
        for pair, kind in kinds:
            row = Image.new('RGB', (tile * len(runs), pair[0].size[1]))
            for k, im in enumerate(pair):
                row.paste(im, (tile * k, 0))
                ImageDraw.Draw(row).text((tile * k + 10, 6), labels[k] + ' · ' + n[4:-4] + ' · ' + kind,
                                         fill=(255, 255, 255), font=font, stroke_width=3, stroke_fill=(0, 0, 0))
            rows.append(row)
    if not rows:
        print('no pictures in all runs')
        return
    out = os.path.join(runs[-1][0], '_photoreal_before_after.jpg')
    total = Image.new('RGB', (rows[0].size[0], sum(r.size[1] for r in rows)))
    y = 0
    for r in rows:
        total.paste(r, (0, y))
        y += r.size[1]
    total.save(out, quality=90)
    print(out)


if __name__ == '__main__':
    if a.sheet:
        sheet(a.sheet, a.labels)
    else:
        render()
