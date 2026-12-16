"""VRAM line, 2026-11-14 (seen: private bytes about 3 GB higher after every bridge restart on the route). The route
restarts the bridge AND reloads every character through the title on each hop, so the two are confounded there. This holds
one scene - 17 characters on MinsyukuOutside, never reloaded - and restarts only the bridge, N times ([Performance] Restart
the bridge now: the scene change's own shutdown and fresh start), a census with a full collection after each. Printed: the
process's private bytes, working set and the managed heap's live size before the first restart and after each one.

    python tools/vram/restart_check.py --install [--restarts 6] [--gap 45]
    python tools/vram/restart_check.py --install --reloads 3   (the characters reloaded in place instead: the other half of a hop)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import glob
import os
import re
import sys

_HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(os.path.dirname(_HERE), 'rtbot'))
from kksbot import Bot, Session  # noqa: E402

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    restarts, gap = int(arg('--restarts', '6')), int(arg('--gap', '45'))
    reloads = int(arg('--reloads', '0'))  # instead of restarts: rounds of reloading all 17 characters in place
    session = Session(idle=1800, install='--install' in sys.argv).start()
    try:
        with Bot(session=session, name='restart_check', caps=['config']) as bot:
            for key, value in (('Record performance', 'true'), ('Texture census interval (s)', '20'), ('Render texture ledger', 'true'),
                               ('Census collects garbage first', 'true')):
                bot.set('Performance', key, value)
            members = [(CARDS[(1 + i) % len(CARDS)], 4) for i in range(17)]
            bot.scene('restarts', member=members, settle=12, staybefore=4, mapmatch='MinsyukuOutside', cycle='Daytime',
                      spawn='1.61,0,-62.27', door='19|18')
            bot.wait(60)
            if reloads:
                # the other half of a route hop: every character destroyed and loaded again, the scene and the bridge kept
                for r in range(reloads):
                    for i, (card, outfit) in enumerate(members):
                        try:
                            bot.member(i, card, outfit=outfit)
                        except Exception as e:
                            print('reload %d member %d: %s' % (r + 1, i, str(e)[:120]))
                    print('reload round %d of %d done' % (r + 1, reloads))
                    bot.wait(gap)
                bot.set('Performance', 'Find holders of destroyed characters', 'true')
                bot.wait(15)
            else:
                for i in range(restarts):
                    bot.set('Performance', 'Restart the bridge now', 'true')
                    bot.wait(gap)
            bot.restore()
    finally:
        session.close()
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    with open(log, encoding='utf-8', errors='replace') as f:
        for line in f:
            if re.search(r'Character holders|reload round|Restart the bridge now|RT ledger \(|Scene change: the native bridge starting again|bridge ready|Native bridge', line):
                line = re.sub(r'\[Info   :KKS RT Bridge \(test\)\] ', '', line.rstrip())
                m = re.search(r'managed heap (\d+) MB \((\d+) live\).*private (\d+) MB, working set (\d+) MB', line)
                if m:
                    print('  census: managed %s MB (%s live), private %s MB, working set %s MB' % m.groups())
                else:
                    print(line[:200])


if __name__ == '__main__':
    main()
