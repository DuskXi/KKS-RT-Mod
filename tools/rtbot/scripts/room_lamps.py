"""What the maps' own lamps send, and how the picture comes out of it (2026-12-13, a live test in Free H: either dim or blown out).
A clothed figure in each place, the whole figure, the other way across the room, and the game's camera; per picture: the light
that falls on the figure (lux, the bridge's probe there), the exposure, the lamps as sent, the picture's average, its brightest
fiftieth and the share burnt white / lost in black. Settings side by side (--looks, as whole_frame_ab.py); the user's own picture
settings with --as-user. Non-H scenes only; light.

    KKSBOT_INSTANCE=1 python tools/rtbot/scripts/room_lamps.py [--places "inn:18:Night:;inn_day:18:Daytime:;street::Night:MinsyukuOutside"]
        [--styles Realistic,Photoreal,Anime] [--looks "before=S|K|v,S|K|v;after="] [--as-user <cfg>] [--card ...] [--outfit 1]
        [--tag rl] [--vanilla]   (--vanilla: the game's own picture at the same cameras instead, on the shared test copy)
    python tools/rtbot/scripts/room_lamps.py table <session folder>      the table again from a session's pictures
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from kksbot import Bot, Session  # noqa: E402
import whole_frame_ab as wf  # noqa: E402  (its --as-user, --looks)

FEMALE = kks_paths.card() + chr(92)
VIEWS = 'cf_j_spine01@3.6@-30@4|cf_j_spine01@3.2@150@-12'  # the figure; past the figure, up at the ceiling and its lamp
DEFAULT_PLACES = 'inn:18:Night:'


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv and sys.argv.index(name) + 1 < len(sys.argv) else default


def places():
    for part in arg('--places', DEFAULT_PLACES).split(';'):
        if part.strip():
            name, number, cycle, match = (part.split(':') + ['', '', ''])[:4]
            keys = dict(cycle=cycle or 'Night', mapmatch=match)
            if number:
                keys['map'] = int(number)
                keys['door'] = '0'
            yield name.strip(), keys


def table(folder):
    import numpy as np
    from PIL import Image
    print('%-46s %7s %7s  %5s %5s %6s %6s  %s' % ('\u56fe', '\u5165\u5c04lx', '\u66dd\u5149\u6863', '\u5747\u503c', '\u6700\u4eae2%', '\u70e7\u767d%', '\u6b7b\u9ed1%', '\u706f\uff08\u574e\u5fb7\u62c9\uff09'))
    for path in sorted(glob.glob(os.path.join(folder, '*.json'))):
        picture = path[:-5] + '.png'
        if not os.path.exists(picture):
            continue
        with open(path, encoding='utf-8') as f:
            data = json.load(f)

        def find(node, key):
            if isinstance(node, dict):
                if key in node:
                    return node[key]
                for value in node.values():
                    got = find(value, key)
                    if got is not None:
                        return got
            return None
        lux, exposure, sent = find(data, 'incidentLux'), data.get('exposure'), find(data, 'lamps')
        im = Image.open(picture).convert('RGB')
        im.thumbnail((960, 960))
        a = np.asarray(im).astype(float) / 255.0
        luma = a @ np.array([0.2126, 0.7152, 0.0722])
        lamps = '; '.join('%s %s' % (k, str(v)[:60]) for k, v in sent.items()) if isinstance(sent, dict) else ''
        print('%-46s %7s %7s  %.2f  %.2f  %5.1f  %5.1f  %s' % (
            os.path.basename(picture)[:-4][-46:], '%.1f' % lux if isinstance(lux, (int, float)) else '-', '%.4f' % exposure if isinstance(exposure, (int, float)) else '-',
            luma.mean(), np.sort(luma.ravel())[-max(1, luma.size // 50):].mean(), 100.0 * (a.min(2) > 0.97).mean(), 100.0 * (luma < 0.03).mean(), lamps[:150]))


def main():
    if len(sys.argv) > 2 and sys.argv[1] == 'table':
        table(sys.argv[2])
        return
    card = FEMALE + arg('--card', '2026-10\u65b0\u589e/Virtuosa/\u56fe\u56fe\u59d0\u662f\u597d\u5973\u5b69\u5417.png').replace('/', '\\')
    outfit, tag, vanilla = int(arg('--outfit', '1')), arg('--tag', 'rl'), '--vanilla' in sys.argv
    held = os.environ.pop('KKSBOT_INSTANCE', None) if vanilla else None
    session = Session(idle=900, install=False, load='light', any_copy=not vanilla, vanilla=vanilla, fast=True).start()
    try:
        with Bot(session=session, name='room_lamps', caps=[] if vanilla else ['config']) as bot:
            if not vanilla:
                bot.set('Liquid', 'Liquid simulation', 'false')
                bot.set('Look', 'Depth of field', 'false')
                if arg('--as-user'):
                    wf.as_user(bot)
                bot.set('Clouds', 'Shadows on the ground', 'false')  # they drift between two pictures
            for name, keys in places():
                try:
                    bot.scene('%s_%s' % (tag, name), member=[(card, outfit)], settle=10, **keys)
                except Exception as e:  # one map that does not load must not end the round
                    print(name, '\u8f7d\u5165\u5931\u8d25', str(e)[:200], flush=True)
                    continue
                if vanilla:
                    bot.shots('%s_%s_game' % (tag, name), shots='bodyonly', portraits='', bodyviews=VIEWS, steady=6, pershot=1)
                    print(name, flush=True)
                    continue
                for style in arg('--styles', 'Realistic,Photoreal,Anime').split(','):
                    bot.set('Style', 'Rendering style', style)
                    bot.wait(3)
                    for look, settings in (wf.looks() or [('now', [])]):
                        before = {}
                        for section, key, value in settings:
                            before[section, key] = bot.set(section, key, value)['before']
                        bot.wait(float(arg('--lookwait', '4')))
                        bot.shots('%s_%s_%s_%s' % (tag, name, style[:3].lower(), look), shots='bodyonly', portraits='', bodyviews=VIEWS, steady=8, pershot=2)
                        for (section, key), value in before.items():
                            bot.set(section, key, value)
                print(name, flush=True)
            if not vanilla:
                bot.set('Look', 'Depth of field', 'true')
    finally:
        session.close()
        if held is not None:
            os.environ['KKSBOT_INSTANCE'] = held
    print('vanilla' if vanilla else 'ours', session.folder, flush=True)
    table(session.folder)


if __name__ == '__main__':
    main()
