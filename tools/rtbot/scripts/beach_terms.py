"""Which term makes the photoreal beach pale and low in contrast (2026-11-14, after the live test's fixes:
milky white-grey sand and sky after the rays settle, against the clear blue of the game's own frame before them). One
session on the beach by day, one card, two views (the game's camera on the player, and the group from the front), each
term switched off or moved on its own from the code's defaults: the air (its light, its outdoor haze), the glare (the
anime glare and the photoreal lens glare), the highlight protection, the exposure compensation, the matrix reflected meter.

The report: per variant and view the picture's mean L*, its contrast (L* standard deviation, 2nd - 98th percentile), its
mean chroma, and the top third's (sky) and bottom third's (sand) mean L* and chroma; a sheet of the pictures.

    python tools/rtbot/scripts/beach_terms.py [--install] [--build <checkout>] [--card <file under chara/female>]
    python tools/rtbot/scripts/beach_terms.py report <session folder>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402

CHARA = kks_paths.card()
PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
VARIANTS = [
    ('base', []),
    ('air_off', [('Air', 'Light in the air (ray traced)', 'false')]),
    ('haze_0', [('Air', 'Haze outdoors (per metre)', '0')]),
    ('glare_off', [('Glare', 'Glare round bright light', 'false'), ('Photoreal', 'Lens glare share', '0')]),
    ('highlights_0', [('Photoreal', 'Highlight protection (stops)', '0')]),
    ('exposure_-1', [('Photoreal', 'Exposure compensation (EV)', '-1')]),
    ('matrix_reflected_off', [('Eye adaptation', 'Photoreal camera: reflected meter by the matrix', 'false')]),
    ('air_glare_off', [('Air', 'Light in the air (ray traced)', 'false'), ('Glare', 'Glare round bright light', 'false'),
                       ('Photoreal', 'Lens glare share', '0')]),
    ('base_end', []),   # the base again: the light's drift over the run (the game's clock runs on)
]
# --sea (2026-11-14): the sea rough by the wind (Cox-Munk, [Look] Water: rough by the wind) off / on, alternating twice (the
# game's clock drifts the light: each pair is compared with itself)
SEA = [('sea_flat', [('Look', 'Water: rough by the wind', 'false')]), ('sea_rough', [('Look', 'Water: rough by the wind', 'true')]),
       ('sea_flat2', [('Look', 'Water: rough by the wind', 'false')]), ('sea_rough2', [('Look', 'Water: rough by the wind', 'true')])]
if '--sea' in sys.argv:
    VARIANTS = SEA
# only the game's own camera on the player, looking out to sea (the first run's group view turned the camera inland and
# every later picture kept it: the sea's milky look was then in one picture only)
VIEWS = (('game', dict(shots='default')),)


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    card = os.path.join(CHARA, arg('--card', r'2026-10新增\Vulpisfoglia.png'))
    build = arg('--build', '')
    machine_before = load_now()
    # light (docs/bot/双实例.md: one card, look metrics, no timing); on the shared test copy only - the way in from the title
    # passes the save's map (the minshuku room), which crashes on RT2 with the game's own depth of field on
    session = Session(idle=1800, install='--install' in sys.argv, native=True, load='light',
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    shots = []
    try:
        with Bot(session=session, name='beach_terms', caps=['config'], dirty='clean') as bot:
            try:
                for k, v in pins.items():
                    section, key = k.split('|', 1)
                    bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                bot.set('Style', 'Rendering style', 'Photoreal')
                bot.scene('bt', member=[(card, 1)], settle=12, staybefore=2, mapmatch='Beach', cycle='Daytime')
                for name, settings in VARIANTS:
                    for section, key, value in settings:
                        bot.set(section, key, value)
                    bot.wait(seconds=4)
                    for view, keys in VIEWS:
                        r = bot.shots('bt_%s_%s' % (name, view), portraits='', holdeye=0, steady=4, **keys)
                        pics = [p for p in r.get('pictures', []) if p.endswith('.png')]
                        shots.append(dict(variant=name, view=view, picture=pics[0] if pics else None))
                    bot.restore()
                    for k, v in pins.items():
                        section, key = k.split('|', 1)
                        bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                    bot.set('Style', 'Rendering style', 'Photoreal')
                    print(name, flush=True)
                bot.leave()
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'beach_shots.json'), 'w', encoding='utf-8') as f:
            json.dump(shots, f, ensure_ascii=False, indent=1)
    report(session.folder, load_line(machine_before, load_now()))


def measure(path):
    import numpy as np
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64) / 255.0
    lin = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    X = lin @ np.array([0.4124, 0.3576, 0.1805]) / 0.95047
    Y = lin @ np.array([0.2126, 0.7152, 0.0722])
    Z = lin @ np.array([0.0193, 0.1192, 0.9505]) / 1.08883

    def f(t):
        return np.where(t > 0.008856, np.cbrt(t), 7.787 * t + 16 / 116)
    L = 116 * f(Y) - 16
    C = np.hypot(500 * (f(X) - f(Y)), 200 * (f(Y) - f(Z)))
    h = L.shape[0]
    top, bottom = slice(0, h // 3), slice(2 * h // 3, h)
    return dict(L=float(L.mean()), sd=float(L.std()), p2=float(np.percentile(L, 2)), p98=float(np.percentile(L, 98)),
                C=float(C.mean()), skyL=float(L[top].mean()), skyC=float(C[top].mean()),
                sandL=float(L[bottom].mean()), sandC=float(C[bottom].mean()))


def report(folder, machine_line):
    from PIL import Image, ImageDraw
    with open(os.path.join(folder, 'beach_shots.json'), encoding='utf-8') as f:
        shots = json.load(f)
    rows = []
    for s in shots:
        if s.get('picture') and os.path.exists(os.path.join(folder, s['picture'])):
            m = measure(os.path.join(folder, s['picture']))
            try:
                with open(os.path.join(folder, os.path.splitext(s['picture'])[0] + '.json'), encoding='utf-8') as fh:
                    m['exposure'] = json.load(fh).get('exposure')
            except (OSError, ValueError):
                m['exposure'] = None
            rows.append(dict(s, **m))
    lines = ['# 拟真海滩发白发灰：逐项（%s）' % os.path.basename(folder), '', machine_line, '',
             'L* 平均 / 标准差（对比度）/ 2–98 分位；C* 平均彩度；天空 = 上三分之一，沙滩 = 下三分之一。', '',
             '| 变体 | 机位 | 曝光 | L* | 对比 sd | p2–p98 | C* | 天空 L* / C* | 沙滩 L* / C* |', '|---|---|---|---|---|---|---|---|---|']
    for r in rows:
        lines.append('| %s | %s | %s | %.1f | %.1f | %.0f–%.0f | %.1f | %.1f / %.1f | %.1f / %.1f |' % (
            r['variant'], r['view'], '%.4g' % r['exposure'] if r['exposure'] else '—', r['L'], r['sd'], r['p2'], r['p98'],
            r['C'], r['skyL'], r['skyC'], r['sandL'], r['sandC']))
    with open(os.path.join(folder, 'beach_terms.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    w, h = 480, 270
    variants = []
    for r in rows:
        if r['variant'] not in variants:
            variants.append(r['variant'])
    sheet = Image.new('RGB', (2 * (w + 10) + 10, ((len(variants) + 1) // 2) * (h + 18) + 6), (20, 20, 20))
    d = ImageDraw.Draw(sheet)
    for n, v in enumerate(variants):
        i, j = n // 2, n % 2
        for view in ('game',):
            r = next((x for x in rows if x['variant'] == v and x['view'] == view), None)
            if not r:
                continue
            im = Image.open(os.path.join(folder, r['picture'])).convert('RGB').resize((w, h))
            x, y = 10 + j * (w + 10), 4 + i * (h + 18) + 14
            sheet.paste(im, (x, y))
            d.text((x, y - 12), '%s %s  L* %.0f sd %.0f C* %.0f' % (v, view, r['L'], r['sd'], r['C']), fill=(255, 255, 0))
    sheet.save(os.path.join(folder, 'beach_terms.jpg'), quality=85)
    print(os.path.join(folder, 'beach_terms.md'))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        report(os.path.abspath(sys.argv[2]), '（离线重算）')
    else:
        main()
