"""VRAM line, the BC7 check (2026-11-13 evening): [Performance] Compress card textures off in one game
session and on in the next (one session cannot do both: Material Editor keeps a card's textures by their bytes and hands the
same ones out again), the same cards in one kept main-game scene. For each card: the time the member swap took (the load
time a player feels), face and body pictures at full size, the census after the load. Then per view off vs on: mean and
99th-percentile picture difference, and a side-by-side sheet to look at; the compression's own log lines and the
exceptions in each log.

What it does not measure: the VRAM a full group saves - that is vram_baseline.py --bc7 on|off with 17 characters, back to
back. This is the look and the load time per card.

    python tools/vram/bc7_check.py --install [--cards 6]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
# face close up, half body and full body from the front (bone@distance@yaw@pitch, as look_cards.py)
BODY = 'cf_j_spine03@1.0@0@5|cf_j_spine03@1.9@0@5'
OUTFIT = 4  # the route's outfit (vram_baseline.py), the one with the most card textures in it


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def difference(a, b):
    try:
        import numpy as np
        from PIL import Image
        x = np.asarray(Image.open(a).convert('RGB'), dtype=np.float32)
        y = np.asarray(Image.open(b).convert('RGB'), dtype=np.float32)
        if x.shape != y.shape:
            return None, 'sizes differ'
        d = np.abs(x - y)
        return (float(d.mean()), float(np.percentile(d, 99))), '%dx%d' % (x.shape[1], x.shape[0])
    except Exception as e:
        return None, str(e)


def run(cards, compress, install):
    """One session: (folder, [(card, swap seconds, [pictures])])."""
    session = Session(idle=900, install=install, native=True).start()
    out = []
    tag = 'on' if compress else 'off'
    try:
        with Bot(session=session, name='bc7_' + tag, caps=['config']) as bot:
            bot.set('Performance', 'Texture census interval (s)', '10')
            bot.set('Performance', 'Compress card textures', 'true' if compress else 'false')
            bot.scene('bc7', member=[(cards[0], OUTFIT)], settle=8, map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27',
                      door='19|18', cycle='Daytime')
            for i, card in enumerate(cards):
                seconds = None
                if i > 0:
                    try:
                        seconds = bot.member(0, card, outfit=OUTFIT).get('seconds')
                    except Exception as e:
                        print('%s: %s' % (os.path.basename(card), str(e)[:200]))
                bot.wait(12)  # a census after the load
                pictures = bot.shots('%s_c%d_face' % (tag, i), shots='', faceviews='front', facedist='0.45', portraits='',
                                     steady=6)['pictures']
                pictures += bot.shots('%s_c%d_body' % (tag, i), shots='bodyonly', bodyviews=BODY, portraits='',
                                      steady=4)['pictures']
                out.append((card, seconds, pictures))
            bot.restore()
    finally:
        session.close()
    print('== compression %s: %s' % (tag, session.folder))
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            lines = [l.rstrip() for l in f]
        for l in [l for l in lines if 'texture census' in l][-1:]:
            print(l[:900])
        for l in lines:
            if re.search(r'Card textures|texture compression', l):
                print(l[:700])
        errors = [l for l in lines if re.search(r'Exception|\[Error', l)]
        print('exceptions and errors: %d%s' % (len(errors), (' - first: ' + errors[0][:300]) if errors else ''))
    return session.folder, out


def main():
    count = int(arg('--cards', '6'))
    cards = CARDS[1:1 + count]  # the route's first members
    install = '--install' in sys.argv
    off_folder, off = run(cards, False, install)
    on_folder, on = run(cards, True, install)
    print('\n== off vs on, per card and view (difference 0-255 per channel; swap = the member load, seconds)')
    for (card, s_off, p_off), (_, s_on, p_on) in zip(off, on):
        name = os.path.basename(card)
        pairs = []
        for a, b in zip(p_off, p_on):
            pa, pb = os.path.join(off_folder, a), os.path.join(on_folder, b)
            pairs += [pa, pb]
            d, size = difference(pa, pb)
            print('  %-28s %-34s %s  swap off %s s, on %s s'
                  % (name[:28], os.path.basename(b)[:34], ('mean %.2f p99 %.1f (%s)' % (d[0], d[1], size)) if d else size,
                     s_off, s_on))
        if pairs:
            out = os.path.join(on_folder, 'sheet_%s_off_on.png' % os.path.splitext(name)[0][:20])
            sheet(pairs, out, columns=2)
            print('  sheet', out)


if __name__ == '__main__':
    main()
