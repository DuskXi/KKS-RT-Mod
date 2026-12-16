"""VRAM line, the evidence for the outfit-change fixes (2026-11-14, the conditions for merging them):
  A = the Graphics port's let-go ([Character lighting] Let go of materials no character uses, KKSCharaLightingLetGo.cs)
  B = the bridge's release of dropped clothes composites ([Performance] Release dropped clothes composites, DroppedComposites.cs)

One game session per configuration, back to back, the same timeline in each:
  17 characters on MinsyukuOutside -> a portrait of every one (3840x2160) -> rounds of outfit changes the way the main game
  re-dresses NPCs (bot outfit gameway=1) -> back to the first outfit -> 90 s (a let-go round, B's delay) -> a portrait of every
  one again -> frame times -> Unity's unload test -> the title.
Printed per session: the census at the end of the map (idle-user render textures), what the unload frees, the fixes' own
log lines, errors and exceptions, the frame-time line; then per character the before/after picture difference. The session
with neither fix is the noise floor of that difference (animation, blinks, light): B is judged against it, and every
character's pair is to be looked at for white, black or missing overlays.

    python tools/vram/composite_fix_check.py --install [--configs none,A,AB] [--rounds 3]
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
OUTFIT, COUNT = 4, 17
ROUND = (0, 1, 2, 4)
LETGO = ('Character lighting', 'Let go of materials no character uses')
RELEASE = ('Performance', 'Release composites the game drops')
LINES = re.compile(r'RT ledger \(|Unload test|Let go: |Dropped composites:|frametimes \[')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def difference(a, b):
    try:
        import numpy as np
        from PIL import Image
        x = np.asarray(Image.open(a).convert('RGB'), dtype=np.float32)
        y = np.asarray(Image.open(b).convert('RGB'), dtype=np.float32)
        d = np.abs(x - y)
        # white / black that appeared: pixels near-white or near-black after that were not before
        white = float(((y.min(axis=2) > 245) & (x.min(axis=2) <= 245)).mean() * 100)
        black = float(((y.max(axis=2) < 10) & (x.max(axis=2) >= 10)).mean() * 100)
        return 'mean %5.2f p99 %5.1f, new white %.2f %%, new black %.2f %%' % (float(d.mean()), float(np.percentile(d, 99)), white, black)
    except Exception as e:
        return 'not compared (%s)' % e


def run(config, rounds, install):
    session = Session(idle=1800, install=install, native=True).start()
    before, after = [], []
    portraits = '|'.join(str(i) for i in range(COUNT))
    try:
        with Bot(session=session, name='composite_fix_' + config, caps=['config']) as bot:
            for key, value in (('Record performance', 'true'), ('Texture census interval (s)', '20'), ('Render texture ledger', 'true')):
                bot.set('Performance', key, value)
            bot.set(*LETGO, 'true' if 'A' in config else 'false')
            bot.set(*RELEASE, 'true' if 'B' in config else 'false')
            members = [(CARDS[(1 + i) % len(CARDS)], OUTFIT) for i in range(COUNT)]
            bot.scene('fix_' + config, member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(30)
            before = bot.shots('before_' + config, shots='group', groupviews='front', portraits=portraits, steady=5)['pictures']
            for r in range(rounds):
                for o in ROUND:
                    try:
                        bot.call('outfit', outfit=o, who=-1, gameway=1)
                    except Exception as e:
                        print('round %d outfit %d: %s' % (r + 1, o, str(e)[:160]))
                    bot.wait(8)
            try:
                bot.call('outfit', outfit=OUTFIT, who=-1, gameway=1)
            except Exception as e:
                print('back to %d: %s' % (OUTFIT, str(e)[:160]))
            bot.wait(90)  # a let-go round (60 s unseen) and B's delay (10 s), a census or more
            after = bot.shots('after_' + config, shots='group', groupviews='front', portraits=portraits, steady=5)['pictures']
            bot.shots('frames_' + config, shots='group', groupviews='front', portraits='', steady=5, frametimes=15)
            bot.set('Performance', 'Unload unused assets now', 'true')
            bot.wait(30)
            # the title: the scene change runs the game's own unload - where A's let-go shows (nothing unloads during a stay)
            bot.set('Performance', 'Unload unused assets now', 'false')
            bot.leave()
            bot.wait(45)
            bot.set('Performance', 'Unload unused assets now', 'true')
            bot.wait(30)
            bot.restore()
    finally:
        session.close()
    folder = session.folder
    print('\n== %s: %s' % (config, folder))
    log = os.path.join(folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            lines = [l.rstrip() for l in f]
        picked = [l for l in lines if LINES.search(l)]
        ledger = [l for l in picked if 'RT ledger (' in l]
        for l in ledger[-6:]:
            print(l[:400])
        for l in picked:
            if 'RT ledger (' not in l:
                print(l[:500])
        errors = [l for l in lines if re.search(r'Exception|\[Error', l)]
        ours = [l for l in errors if re.search(r'KKS RT Bridge|Graphics|KKS_GraphicsPort|DroppedComposites|LetGo', l)]
        print('errors and exceptions: %d (lines naming us: %d%s)' % (len(errors), len(ours), (' - ' + ours[0][:300]) if ours else ''))
    pairs = []
    for i, (a, b) in enumerate(zip(before, after)):
        pa, pb = os.path.join(folder, a), os.path.join(folder, b)
        pairs += [pa, pb]
        print('  %-34s %s' % (os.path.basename(b)[:34], difference(pa, pb)))
    if pairs:
        out = os.path.join(folder, 'sheet_before_after_%s.png' % config)
        sheet(pairs, out, columns=4, width=480)
        print('  sheet', out)


def main():
    configs = [c.strip() for c in arg('--configs', 'none,A,AB').split(',') if c.strip()]
    rounds = int(arg('--rounds', '3'))
    for c in configs:
        run(c, rounds, '--install' in sys.argv)


if __name__ == '__main__':
    main()
