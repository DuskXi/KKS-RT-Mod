"""The photoreal white balance's tint share on the look line's scenes (2026-11-14, with the realistic / photoreal line: how
much of the light's green / magenta tint to take away besides its colour temperature; their tatami room's skin wants some,
the beach's sky and sand went pink with all of it). The beach, the forest and HotelOutside by day, the game's camera on the
player (one card), [Eye adaptation] White balance tint share 0 / 0.3 / 0.5, then 0.5 with a tolerance of 0.05, then 0 again
(the game's clock drifts the light). Light load. Build: the realistic line's checkout (--build).

The report: per place and setting the mid tones' mean a* / b*, the sky's (top third) and the ground's (bottom third).
Threshold (agreed): sky and mid tones within a* +-2.

    python tools/rtbot/scripts/wb_tint_check.py --install --build <checkout>
    python tools/rtbot/scripts/wb_tint_check.py report <session folder>
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
from kksbot.machine import load_line, load_now  # noqa: E402

CHARA = kks_paths.card()
PINS = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))), 'pins', 'picture_defaults.json')
PLACES = ['Beach', 'Forest', 'HotelOutside']
SETTINGS = [('share0', '0', '0'), ('share0.3', '0.3', '0'), ('share0.5', '0.5', '0'), ('share0.5_tol0.05', '0.5', '0.05'), ('share0_end', '0', '0')]
# 2026-11-14 (realistic / photoreal line): the look line's proposal - share 0.5 with a tolerance of
# 0.08 - 0.1 - on the same scenes: --tolerances runs these instead
if '--tolerances' in sys.argv:
    SETTINGS = [('share0', '0', '0'), ('share0.5_tol0.08', '0.5', '0.08'), ('share0.5_tol0.1', '0.5', '0.1'), ('share0_end', '0', '0')]
# 2026-11-17: the tint taken only where the whole frame shares it ([Eye adaptation] White balance
# tint by the frame) - a fourth field per setting, the switch; --byframe runs these. Tried and not taken (the beach's frame is
# green-tinted too, sky a* +3.6; the FreeH skin lost a* 0.6 - 1.3): the switch is not in the plugin - the patch is in the shared
# notes (写实线_色调按整幅_试验补丁_20261117.patch); --byframe needs it applied
FRAME = {}
if '--byframe' in sys.argv:
    SETTINGS = [('share0', '0', '0'), ('share0.5', '0.5', '0'), ('share0.5_frame', '0.5', '0'), ('share1_frame', '1', '0'),
                ('share0_end', '0', '0')]
    FRAME = {'share0.5_frame': 'true', 'share1_frame': 'true'}


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    card = os.path.join(CHARA, arg('--card', r'2026-10新增\Vulpisfoglia.png'))
    build = arg('--build', '')
    machine_before = load_now()
    session = Session(idle=1800, install='--install' in sys.argv, native=True, load='light',
                      checkout=os.path.abspath(build) if build else None).start()
    pins = {}
    if os.path.exists(PINS):
        with open(PINS, encoding='utf-8') as f:
            pins = json.load(f)
    shots = []
    try:
        with Bot(session=session, name='wb_tint_check', caps=['config'], dirty='clean') as bot:
            try:
                for place in PLACES:
                    for k, v in pins.items():
                        section, key = k.split('|', 1)
                        try:   # a key the build under test does not have yet (the pins follow this checkout's code)
                            bot.set(section, key, str(v).lower() if isinstance(v, bool) else str(v))
                        except Exception as e:
                            print('pin skipped:', k, e, flush=True)
                    bot.set('Style', 'Rendering style', 'Photoreal')
                    bot.scene('wt_' + place, member=[(card, 1)], settle=12, staybefore=2, mapmatch=place, cycle='Daytime')
                    for name, share, tol in SETTINGS:
                        bot.set('Eye adaptation', 'White balance green magenta share', share)
                        bot.set('Eye adaptation', 'White balance tint tolerance', tol)
                        if '--byframe' in sys.argv:
                            bot.set('Eye adaptation', 'White balance tint by the frame', FRAME.get(name, 'false'))
                        bot.wait(seconds=4)
                        r = bot.shots('wt_%s_%s' % (place, name), shots='default', portraits='', holdeye=0, steady=4)
                        pics = [p for p in r.get('pictures', []) if p.endswith('.png')]
                        shots.append(dict(place=place, setting=name, picture=pics[0] if pics else None))
                        print(place, name, flush=True)
                    bot.leave()
            finally:
                bot.restore()
    finally:
        session.close()
        with open(os.path.join(session.folder, 'wb_tint_shots.json'), 'w', encoding='utf-8') as f:
            json.dump(shots, f, ensure_ascii=False, indent=1)
    report(session.folder, load_line(machine_before, load_now()))


def lab_regions(path):
    import numpy as np
    from beach_terms import measure  # noqa: F401 (the same L*a*b* as the beach check)
    from PIL import Image
    a = np.asarray(Image.open(path).convert('RGB')).astype(np.float64) / 255.0
    lin = np.where(a <= 0.04045, a / 12.92, ((a + 0.055) / 1.055) ** 2.4)
    X = lin @ np.array([0.4124, 0.3576, 0.1805]) / 0.95047
    Y = lin @ np.array([0.2126, 0.7152, 0.0722])
    Z = lin @ np.array([0.0193, 0.1192, 0.9505]) / 1.08883

    def f(t):
        return np.where(t > 0.008856, np.cbrt(t), 7.787 * t + 16 / 116)
    L = 116 * f(Y) - 16
    A = 500 * (f(X) - f(Y))
    B = 200 * (f(Y) - f(Z))
    h = L.shape[0]
    out = {}
    for name, rows in (('mid', slice(0, h)), ('sky', slice(0, h // 3)), ('ground', slice(2 * h // 3, h))):
        m = (L[rows] > 20) & (L[rows] < 90)
        out[name] = (float(A[rows][m].mean()), float(B[rows][m].mean())) if m.any() else (0.0, 0.0)
    return out


def report(folder, machine_line):
    with open(os.path.join(folder, 'wb_tint_shots.json'), encoding='utf-8') as f:
        shots = json.load(f)
    lines = ['# 拟真白平衡色调比例（%s）' % os.path.basename(folder), '', machine_line, '',
             '中间调 = 整幅 L* 20–90；天空 = 上三分之一；地面 = 下三分之一。门槛：天空和中间调 a* 在 ±2 以内。', '',
             '| 地点 | 设置 | 中间调 a* / b* | 天空 a* / b* | 地面 a* / b* |', '|---|---|---|---|---|']
    for s in shots:
        if not s.get('picture') or not os.path.exists(os.path.join(folder, s['picture'])):
            continue
        r = lab_regions(os.path.join(folder, s['picture']))
        lines.append('| %s | %s | %+.1f / %+.1f | %+.1f / %+.1f | %+.1f / %+.1f |' % (
            s['place'], s['setting'], r['mid'][0], r['mid'][1], r['sky'][0], r['sky'][1], r['ground'][0], r['ground'][1]))
    with open(os.path.join(folder, 'wb_tint_check.md'), 'w', encoding='utf-8') as f:
        f.write('\n'.join(lines) + '\n')
    print(os.path.join(folder, 'wb_tint_check.md'))


if __name__ == '__main__':
    if len(sys.argv) > 2 and sys.argv[1] == 'report':
        report(os.path.abspath(sys.argv[2]), '（离线重算）')
    else:
        main()
