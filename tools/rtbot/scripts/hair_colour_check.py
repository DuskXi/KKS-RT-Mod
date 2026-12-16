"""Hair colour lost (2026-11-13, the look line's photoreal bench: 庄方宜's dark blue-black hair came out light grey-green,
安洁莉娜's blonde grey-olive; the anime bench of 11-12 too). Each card in one kept main-game scene by day, its face and upper
body, a setting swept at the very same camera, eye held; the takeover's log lines for the hair printed.

    python tools/rtbot/scripts/hair_colour_check.py --install
    python tools/rtbot/scripts/hair_colour_check.py --install --sweep "Unified shading|Enabled|true|false" --dump

--dump (2026-11-13): every renderer and material of each card written out (the bot's materials command) with unified shading
on, off and on again, and the main textures of the materials on hair-like shaders saved, to compare what the materials hold.
--pre "Section|Key|value" (repeatable): settings put before the shots; --cards zhuang,angelina,regular: which cards.
--plan FILE (2026-11-13): a JSON read once the game is up (so it can be changed while the run waits for the render lock):
{"cards": "...", "pre": [...], "sweeps": [...], "dump": bool, "views": "...", "debugviews": "14"}; its keys replace the options.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402
from kksbot.session import ROOT  # noqa: E402

FEMALE = kks_paths.card() + chr(92)
NEW = FEMALE + '2026-10\u65b0\u589e\\'
CARDS = [('zhuang', NEW + '\u5e84\u65b9\u5b9c\\\u5e84\u65b9\u5b9c01.png', 4),
         ('angelina', NEW + 'Koikatu_F_20260222124051149_\u5b89\u6d01\u8389\u5a1c.png', 1),
         ('regular', FEMALE + 'download\\107537880_p7.png', 1)]  # 2026-11-13: a regular card, to show a fix leaves it alone
DEFAULT_CARDS = 'zhuang,angelina'
VIEWS = 'cf_J_Nose_tip@0.45@-20@5|cf_j_spine03@1.7@-30@8'
SWEEP = 'Unified shading|Hide gloss layers on hair|true|false'


def dump(bot, tag, state):
    """The character's materials as they are now; returns the file's path."""
    r = bot.call('materials', who=0, file='hc_%s_materials_%s.txt' % (tag, state))
    return os.path.join(bot.folder, r['file'])


def export_hair_textures(bot, tag, path):
    """The main texture of every material on a hair-like shader (by the dump), once per renderer and slot."""
    renderer, done = None, set()
    with open(path, encoding='utf-8') as f:
        for line in f:
            m = re.match(r"renderer '(.*)' ", line)
            if m:
                renderer = m.group(1)
                continue
            m = re.match(r"\s+\[(\d+)\] '(.*)' #-?\d+ shader '(.*)' queue", line)
            if m and renderer and re.search(r'hair|Hair|EyePlus|main_eye', m.group(3)) and (renderer, m.group(1)) not in done:
                done.add((renderer, m.group(1)))
                try:
                    r = bot.call('export_texture', property='_MainTex', renderer=renderer, slot=int(m.group(1)),
                                 file='hc_%s_tex_%s_%s.png' % (tag, re.sub(r'\W', '_', renderer), m.group(1)))
                    print('  texture', renderer, m.group(1), m.group(3), r.get('texture'), r.get('size'), flush=True)
                except Exception as e:
                    print('  texture', renderer, m.group(1), 'failed:', e, flush=True)


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--install', action='store_true')
    p.add_argument('--sweep', default=SWEEP, help='Section|Key|value|value (2026-11-13: the hide-gloss switch was not it; '
                                                  '"Unified shading|Enabled|true|false" splits the takeover from the rest)')
    p.add_argument('--sweep2', default=None, help='a second sweep after the first, its first value put back after it')
    p.add_argument('--pre', action='append', default=[], help='Section|Key|value set before the shots')
    p.add_argument('--cards', default=DEFAULT_CARDS)
    p.add_argument('--views', default=VIEWS)
    p.add_argument('--dump', action='store_true')
    p.add_argument('--plan', default=None)
    a = p.parse_args()
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_hair_colour')
    session = Session(folder=folder, idle=600, install=a.install).start()
    sweeps = [s for s in (a.sweep, a.sweep2) if s]
    debugviews = None
    if a.plan:
        import json
        with open(a.plan, encoding='utf-8') as f:
            plan = json.load(f)
        print('plan', plan, flush=True)
        a.cards = plan.get('cards', a.cards)
        a.pre = plan.get('pre', a.pre)
        a.dump = plan.get('dump', a.dump)
        a.views = plan.get('views', a.views)
        sweeps = plan.get('sweeps', sweeps)
        debugviews = plan.get('debugviews')
    wanted = a.cards.split(',')
    try:
        with Bot(session=session, caps=['config'], name='hair_colour') as bot:
            bot.set('Style', 'Rendering style', 'Anime')
            for pre in a.pre:
                bot.set(*pre.split('|', 2))
            for tag, card, outfit in CARDS:
                if tag not in wanted:
                    continue
                try:
                    bot.scene('hc_' + tag, mapmatch='MinsyukuOutside', cycle='Daytime', member=[(card, outfit)], settle=8)
                    if a.dump:
                        path = dump(bot, tag, 'on')
                        export_hair_textures(bot, tag, path)
                    for sweep in sweeps:
                        extra = {'debugshot': '*', 'debugviews': debugviews} if debugviews else {}
                        print(tag, bot.shots('hc_' + tag, shots='bodyonly', bodyviews=a.views, sweep=sweep, holdeye=True,
                                             pershot=1, **extra)['pictures'], flush=True)
                        section, key, first = sweep.split('|')[:3]
                        if a.dump:
                            dump(bot, tag, 'after_' + re.sub(r'\W', '', key)[:12])
                        bot.set(section, key, first)
                    if a.dump:
                        bot.set('Unified shading', 'Enabled', 'false')
                        bot.wait(4)
                        dump(bot, tag, 'off')
                        bot.set('Unified shading', 'Enabled', 'true')
                        bot.wait(4)
                        dump(bot, tag, 'on_again')
                except Exception as e:
                    print('card', tag, 'failed:', e, flush=True)
            bot.leave()
    finally:
        session.close()
    log = os.path.join(folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if re.search(r'gloss layer|hid \d+ gloss|Hair|hair', line) and 'KKS RT Bridge' in line:
                    print(line.rstrip()[:260])
    print(folder)


if __name__ == '__main__':
    main()
