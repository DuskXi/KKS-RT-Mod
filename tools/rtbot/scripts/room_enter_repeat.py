"""The 2026-11-13 live test's device hangs, tried on purpose instead of waited for.

Five DXGI_ERROR_DEVICE_HUNG that session, every one stopped on a DispatchRays with no page fault, and every one within
about ten seconds of a scene load or the seventeen characters coming in (kp/reports/实机卡死_20261113.md, and the review
复查_20261113.md ⑦). No memory explanation has been shown for any of them. The primary lead: the user's config had
[General] Keep ray tracing across map changes = true - the setting 9c69a1d turned off by default after one hang in about
21 map changes - so the bridge was kept across each map change instead of starting afresh. #1 (one character in the
MinsyukuMyroom bedroom, just entered) is the cleanest case.

This enters and leaves that room over and over, with the setting set explicitly for the whole run (--keep on / off), so
the two can be compared run against run. Run it both ways.

With the pass recorder in the build, one reproduction names the ray dispatch it stopped on (with the caveat the log
prints: the name comes from the last frame recorded, usually one or two after the one that hung). Nothing in thirty
entries is informative too.

    python tools/rtbot/scripts/room_enter_repeat.py --keep on|off [--install] [--rounds 30] [--dlss] [--checkout <worktree>]

Watch for: "D3D12 device removed", and "it stopped on ray dispatch N of M ... was 'xxx'" beside it.
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, BotError, Session, bot_kwargs  # noqa: E402
from kksbot.losses import verdict  # noqa: E402

CARD = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def main():
    rounds = int(arg('--rounds', '30'))
    keep = arg('--keep', '')
    if keep not in ('on', 'off'):
        print('--keep on|off is required: the run is one half of an A/B on [General] Keep ray tracing across map changes')
        return 2
    # --checkout: another worktree's build and run_jobs.ps1 (2026-11-13: the keep-path bisect builds old commits there)
    session = Session(idle=900, install='--install' in sys.argv, native='--dlss' not in sys.argv,
                      dlss='--dlss' in sys.argv, checkout=arg('--checkout', None),
                      load='light').start()  # 2026-12-12: two characters, hangs counted, no timing (docs/bot/双实例.md)
    entered = 0
    try:
        with Bot(session=session, name='room_enter_repeat', caps=['config'], **bot_kwargs()) as bot:
            # set for the whole run, before the first map change; put back at bye like every other setting the script sets
            bot.set('General', 'Keep ray tracing across map changes', 'true' if keep == 'on' else 'false')
            print('Keep ray tracing across map changes = %s' % keep)
            # --set "Section|Key|value;...": more settings for the whole run (2026-11-14: the keep-path root cause, one
            # suspect switched off at a time)
            for item in [x for x in arg('--set', '').split(';') if x.strip()]:
                section, key, value = item.split('|')
                bot.set(section, key, value)
                print('%s / %s = %s' % (section, key, value))
            for i in range(rounds):
                # the room, then the street: each scene change rebuilds the geometry and re-decodes the card's textures,
                # which is the state hang #1 died in
                # no map= index: mapmatch decides (RtBot.cs:2161), and a wrong index beside it only misleads the reader
                bot.scene('rer_in', member=[(CARD, 1)], settle=6, mapmatch='MinsyukuMyroom', cycle='Daytime')
                entered += 1
                bot.scene('rer_out', member=[(CARD, 1)], settle=4, map=1, mapmatch='MinsyukuOutside',
                          spawn='1.61,0,-62.27', door='19|18', cycle='Daytime')
                state = bot.call('ping')
                print('round %d/%d entered, bridge %s' % (i + 1, rounds, state.get('rayTracing', state)))
    except BotError as e:
        print('stopped after %d entries: %s' % (entered, e))
    finally:
        session.close()

    log = os.path.join(session.folder, 'game.log')
    if not os.path.exists(log):
        print('no game log')
        return 1
    text = open(log, encoding='utf-8', errors='replace').read()
    losses = re.findall(r'D3D12 device removed, reason 0x([0-9A-Fa-f]+)', text)
    named = re.findall(r"it stopped on ray dispatch (\d+) of (\d+)[^\n]*was '([^']+)'", text)
    budget = re.findall(r'video memory as the device went: [^\n]+', text)
    print('keep across map changes %s: %d entries, %d device losses %s' % (keep, entered, len(losses), losses or ''))
    print(verdict(text))
    for n, (nth, total, name) in enumerate(named):
        print('  loss %d: ray dispatch %s of %s, pass %r' % (n + 1, nth, total, name))
    for line in budget:
        print('  ' + line.strip())
    if losses and not named:
        print('  (a loss with no named dispatch: it did not stop on DispatchRays)')
    return 0


if __name__ == '__main__':
    sys.exit(main())
