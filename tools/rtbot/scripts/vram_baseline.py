"""VRAM line, the measuring route (docs/vram/测量计划_20261113.md). One session over a fixed timeline with the render-texture
ledger on:

    title (settles) -> map 1 with N characters -> stands -> map 2 -> ... -> back on map 1 -> swaps every outfit and back
    -> leaves to the title -> stands

What it can show, and what it cannot (the review of 2026-11-13, <notes>/reports/复查_20261113.md section 5):
  - bot.scene() goes back through the title and loads the characters again on every map. So each hop is a CHARACTER
    LOAD as well as a map change. The leak the first run found grows about 2.47 GB a hop, about 130 MB per character per
    load, and leaving a map released 9.2-11.4 GB each time. This route measures the per-load leak; it does not show what
    free roam without reloads does.
  - Each visit is its own row. The first run merged seven visits to MinsyukuOutside into one row and hid the growth.
  - The outfit swap and swap back exercises Material Editor's cache, which reuses card textures across outfits and
    reloads. Pictures before and after are put side by side, so a texture that comes back white is seen, not inferred.
  - --unified off runs it all with unified shading off. Unified shading keeps strong, Material-keyed dictionaries
    (UnifiedShading._swaps, Leftovers.Materials, ExtraParams.Applied) that are pruned only when a material is destroyed;
    if the per-load growth goes away with it off, they are the cause.

Compare two runs (back to back, both --install, same arguments) at the same visit: vram_used_mb, process_private_mb,
process_working_set_mb, managed_mb, and the map entry times. The census MB rank and attribute; they are counted from
sizes, not read from the driver, so they do not say what a change saved.

    python tools/rtbot/scripts/vram_baseline.py --install [--characters 17] [--stay 30] [--seconds 15]
        [--unified on|off] [--bc7 on|off] [--route MinsyukuOutside,HotelOutside,Beach,MinsyukuOutside] [--swap 1] [--swapstay 60]
        [--cycles 6 --cycleoutfits 0,1,2,4 --cyclestay 8 [--cycleunload] [--gameway]]   (outfit rounds on the last map, characters kept)
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv
import glob
import io
import os
import re
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
_TOOLS = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))  # tools/rtbot/scripts -> tools
sys.path.insert(0, os.path.join(_TOOLS, 'vram'))
from kksbot import Bot, Session  # noqa: E402
from kksbot.load import LoadMonitor  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
import long_frames  # noqa: E402  (tools/vram)

CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\*.png')))
ALL_CARDS = sorted(glob.glob(kks_paths.card(r'2026-10新增\**\*.png'), recursive=True))

DEFAULT_ROUTE = 'MinsyukuOutside,HotelOutside,Beach,MinsyukuOutside'
# where a map needs a spawn to put the group somewhere sensible (perf_m1.py's keys)
PLACES = {
    'MinsyukuOutside': dict(spawn='1.61,0,-62.27', door='19|18'),
    'HotelOutside': dict(spawn='-53.95,0,-74.61', door=''),
}
OUTFIT = 4

INTERESTING = re.compile(r'RT ledger|texture census|frametimes \[|Plugin cameras:|Card textures:|video memory up to|'
                         r'compressed|Material dictionaries|Unload test|Character holders|Texture holders|let go this session|Composite orphans')


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def number(row, column):
    try:
        return float(row.get(column) or 0)
    except (ValueError, TypeError):
        return 0.0


GAME = kks_paths.game()


def trigger_dump(note):
    """Asks the bridge's web controller for a manual performance dump, the way the page's button does. The address and its
    token are in the game's log ("Web control: http://127.0.0.1:<port>/?t=<token>"); localhost only."""
    import json
    import urllib.request
    found = None
    for path in (os.path.join(GAME, 'BepInEx', 'LogOutput.log'), os.path.join(GAME, 'output_log.txt')):
        try:
            with io.open(path, encoding='utf-8', errors='replace') as f:
                for line in f:
                    m = re.search(r'Web control: (http://127\.0\.0\.1:\d+)/\?t=([0-9a-f]+)', line)
                    if m:
                        found = m.groups()  # the last one: this session's
        except OSError:
            continue
        if found:
            break
    if not found:
        return 'not asked: no web control address in the log'
    request = urllib.request.Request(found[0] + '/api/dumps/perf', data=json.dumps({'note': note}).encode('utf-8'),
                                     headers={'X-KKSRT-Token': found[1], 'Content-Type': 'application/json'}, method='POST')
    try:
        with urllib.request.urlopen(request, timeout=30) as reply:
            return reply.read().decode('utf-8', 'replace')[:300]
    except Exception as e:
        return 'failed: %s' % e


def picture_difference(a, b):
    """Mean and 99th-percentile absolute difference of two pictures, 0-255 per channel; or why it could not be told."""
    try:
        import numpy as np
        from PIL import Image
        x = np.asarray(Image.open(a).convert('RGB'), dtype=np.float32)
        y = np.asarray(Image.open(b).convert('RGB'), dtype=np.float32)
        if x.shape != y.shape:
            return 'sizes differ'
        d = np.abs(x - y)
        return 'mean %.2f, p99 %.1f (0-255)' % (float(d.mean()), float(np.percentile(d, 99)))
    except Exception as e:
        return 'not compared (%s)' % e


def newest_memory_json():
    """The newest dump's memory.json, summarised; None if the dump has none."""
    import json
    dumps = sorted(glob.glob(os.path.join(GAME, 'BepInEx', 'KKS_RTBridge_dumps', 'perf_*')), key=os.path.getmtime)
    if not dumps:
        return None
    path = os.path.join(dumps[-1], 'memory.json')
    if not os.path.exists(path):
        return '%s has no memory.json' % os.path.basename(dumps[-1])
    with io.open(path, encoding='utf-8') as f:
        d = json.load(f)
    rt = d.get('renderTextures', {})
    holds = d.get('materialDictionaries', [])
    return ('%s: render textures %s MB (used %s, idle-user %s, no-user-found %s); managed %s MB, live %s MB; private %s MB; '
            'card %s MB; dictionaries %s; snapshot %s ms'
            % (os.path.basename(dumps[-1]), rt.get('allMb'), rt.get('used', {}).get('mb'), rt.get('idle-user', {}).get('mb'),
               rt.get('no-user-found', {}).get('mb'), d.get('managedMb'), d.get('managedLiveAfterCollectMb'),
               d.get('process', {}).get('privateMb'), d.get('card', {}).get('usedMb'),
               '; '.join('%s %s on no renderer -> %s MB' % (h.get('name'), h.get('onNoRenderer'), h.get('renderTexturesReachedMb'))
                         for h in holds) if isinstance(holds, list) else holds, d.get('snapshotMs')))


def visits(rows):
    """Contiguous stretches of one scene, numbered: the same map entered twice is two visits, not one row."""
    out, current = [], None
    for r in rows:
        scene = (r.get('scene') or '').strip()
        if current is None or current[0] != scene:
            current = (scene, [])
            out.append(current)
        current[1].append(r)
    return out


def along_the_route(folder):
    """Each visit at its census rows: what the card holds, what the process has committed, what the census counts."""
    files = sorted(glob.glob(os.path.join(folder, '**', 'perf_*.csv'), recursive=True))
    if not files:
        files = sorted(glob.glob(kks_paths.game(r'BepInEx\KKS_RTBridge_perf\perf_*.csv')))[-1:]
    if not files:
        return
    with io.open(files[-1], encoding='utf-8-sig', newline='') as f:
        raw = list(csv.DictReader(f))
    print('\n== along the route (%s)' % os.path.basename(files[-1]))
    print('The census columns only change when the census runs; between runs they repeat. Each visit is shown at its last')
    print('census row, so the texture and memory figures in a row were read together.')
    print('%3s %-26s %3s %5s | %8s %8s | %9s %9s %8s | %8s %8s'
          % ('#', 'scene', 'ch', 's', 'resident', 'budget', 'private', 'work set', 'managed', 'RT cens', 'tex cens'))
    for n, (scene, rs) in enumerate(visits(raw), 1):
        if not scene or scene in ('Init', 'Logo', 'ConvertChaFileScene'):
            continue
        seconds = number(rs[-1], 'seconds') - number(rs[0], 'seconds')
        # the last row whose census value differs from the row before it: a census that ran inside this visit
        last = None
        for i in range(1, len(rs)):
            if number(rs[i], 'render_textures_mb') != number(rs[i - 1], 'render_textures_mb'):
                last = rs[i]
        if last is None:
            continue  # no census ran inside this visit: its texture columns belong to an earlier one
        print('%3d %-26s %3d %5.0f | %8.0f %8.0f | %9.0f %9.0f %8.0f | %8.0f %8.0f'
              % (n, scene[:26], int(number(last, 'characters')), seconds,
                 number(last, 'vram_used_mb'), number(last, 'vram_budget_mb'),
                 number(last, 'process_private_mb'), number(last, 'process_working_set_mb'), number(last, 'managed_mb'),
                 number(last, 'render_textures_mb'), number(last, 'unity_textures_mb')))
    peak = max(raw, key=lambda r: number(r, 'vram_used_mb'))
    print('resident peak %.0f MB (%s %s); private bytes peak %.0f MB; managed heap peak %.0f MB; non-local peak %.0f MB'
          % (number(peak, 'vram_used_mb'), peak.get('time'), peak.get('scene'),
             max(number(r, 'process_private_mb') for r in raw), max(number(r, 'managed_mb') for r in raw),
             max(number(r, 'system_used_mb') for r in raw)))
    print()
    long_frames.report(files[-1], rows=raw, prefix='  ')


def main():
    count = int(arg('--characters', '17'))
    seconds = int(arg('--seconds', '15'))
    stay = int(arg('--stay', '30'))
    unified = arg('--unified', '')
    swap = int(arg('--swap', '1'))
    swapstay = int(arg('--swapstay', '60'))
    # the prune's evidence runs (2026-11-13): --letgo on|off, the unified off/on check, longer stays so a round can finish
    letgo = arg('--letgo', '')
    bc7 = arg('--bc7', '')  # on|off: [Performance] Compress card textures from the start
    offon = '--offon' in sys.argv
    laststay = int(arg('--laststay', '0'))
    titlestay = int(arg('--titlestay', '60'))
    offon_pictures = []
    # the orphan measurement (2026-11-13 evening): outfit rounds on the last map, characters kept
    cycles = int(arg('--cycles', '0'))
    cycle_outfits = [int(o) for o in arg('--cycleoutfits', '0,1,2,4').split(',') if o.strip()]
    cyclestay = int(arg('--cyclestay', '8'))
    cycleunload = '--cycleunload' in sys.argv  # the unload test on the map after the rounds
    gameway = '--gameway' in sys.argv  # the rounds as the main game re-dresses NPCs
    route = [m.strip() for m in arg('--route', DEFAULT_ROUTE).split(',') if m.strip()]
    cards = CARDS if count <= len(CARDS) else ALL_CARDS
    if not cards:
        sys.exit('no cards found')
    members = [(cards[(1 + i) % len(cards)], OUTFIT) for i in range(count)]
    # native, not DLSS: this is about memory, and the upscaler changes the sizes of the bridge's own buffers
    session = Session(idle=1800, install='--install' in sys.argv, fast='--fast' in sys.argv, native=True).start()
    loads, entries, swap_pictures = [], [], []
    try:
        with Bot(session=session, name='vram_route' + ('_unified_' + unified if unified else ''), caps=['config']) as bot:
            bot.set('Performance', 'Record performance', 'true')
            bot.set('Performance', 'Record texture makers', 'true')
            bot.set('Performance', 'Census finds texture users', 'true')
            bot.set('Performance', 'Texture census interval (s)', '20')
            bot.set('Performance', 'Render texture ledger', 'true')
            # the managed heap's live size at every census (a full collection: test runs only, never in someone's play)
            bot.set('Performance', 'Census collects garbage first', 'true')
            if unified:  # before any character loads: unified shading takes materials over as they come
                bot.set('Unified shading', 'Enabled', 'true' if unified == 'on' else 'false')
            if bc7:  # before any character loads: Material Editor's card textures compressed to BC7 as they come (2026-11-13)
                bot.set('Performance', 'Compress card textures', 'true' if bc7 == 'on' else 'false')
            if letgo:  # the prune under test (UnifiedShading PlanPrune / PruneSome)
                bot.set('Unified shading', 'Let go of materials no character uses', 'true' if letgo == 'on' else 'false')
            bot.wait(40)  # the title, two censuses: what the game holds before any map

            for i, place in enumerate(route):
                keys = dict(PLACES.get(place, {}))
                started = time.monotonic()
                bot.scene('vram_%d_%s' % (i, place), member=members, settle=12, staybefore=4,
                          mapmatch=place, cycle='Daytime', **keys)
                entries.append((place, time.monotonic() - started))
                bot.wait(stay)  # at least one census inside this visit
                if i == len(route) - 1 and laststay > stay:
                    bot.wait(laststay - stay)  # long enough for the earlier maps' materials to be let go before the checks
                if i in (0, len(route) - 1):  # frame times on the first map and the last
                    with LoadMonitor('vram_%d_%s' % (i, place)) as load:
                        bot.shots('vram_%d_%s' % (i, place), shots='group', groupviews='front', portraits='',
                                  steady=5, frametimes=seconds)
                    loads.append(load.summary())
                if i == len(route) - 1 and offon:
                    # unified shading off and on again after a prune has run: everything restored, then taken over again as it
                    # was - the same view before, off and on again
                    offon_pictures += bot.shots('offon_before', shots='group', groupviews='front', portraits='', steady=5)['pictures']
                    bot.set('Unified shading', 'Enabled', 'false')
                    bot.wait(6)
                    offon_pictures += bot.shots('offon_off', shots='group', groupviews='front', portraits='', steady=5)['pictures']
                    bot.set('Unified shading', 'Enabled', 'true')
                    bot.wait(12)
                    offon_pictures += bot.shots('offon_on_again', shots='group', groupviews='front', portraits='', steady=5)['pictures']

            # Free roam (2026-11-13 live test): the characters are loaded once and kept across maps, and their
            # outfits reload on location changes. --cycles N changes every member's outfit N times through --cycleoutfits on
            # the last map, a census between rounds, so the orphaned composites (Perf/CompositeOrphans.cs) pile up the way
            # they did in his play instead of being released with a reload.
            # --gameway: the way the main game re-dresses an NPC on a location change (NPC.SynchroCoordinate), with the reload's
            # unload switched off around it; without it the bot's Dress, which leaves the game's flag as it is
            for c in range(cycles):
                for o in cycle_outfits:
                    try:
                        result = bot.call('outfit', outfit=o, who=-1, **({'gameway': 1} if gameway else {}))
                        if c == 0 and o == cycle_outfits[0]:
                            print('outfit rounds %s; the reload unload flag as found: %s'
                                  % ('the game way' if gameway else "through the bot's Dress", result.get('unloadOnReload')))
                    except Exception as e:
                        print('cycle %d outfit %d: %s' % (c + 1, o, str(e)[:200]))
                    bot.wait(cyclestay)
                print('outfit cycle %d of %d done' % (c + 1, cycles))
            if cycles:
                try:
                    bot.call('outfit', outfit=OUTFIT, who=-1, **({'gameway': 1} if gameway else {}))
                except Exception as e:
                    print('back to outfit %d: %s' % (OUTFIT, str(e)[:200]))
                bot.wait(25)  # a census after the last change
                print('manual dump after the cycles: %s' % trigger_dump('vram route: after %d outfit cycles' % cycles))
                bot.wait(10)
                if cycleunload:
                    # still on the map, characters kept: a prune round first (materials unseen for 60 s are let go), then
                    # Unity's unload of what nothing references with a full collection, figures before and after. What comes
                    # back was referenced by nothing - only never unloaded during a stay; what stays is still held.
                    bot.wait(90)
                    bot.set('Performance', 'Unload unused assets now', 'true')
                    bot.wait(40)
                    # who still reaches what the unload could not take (Perf/TextureHolders.cs), on the map, characters kept
                    bot.set('Performance', 'Find holders of idle render textures', 'true')
                    bot.wait(30)

            # Material Editor's cache reuses a card's textures across outfits: swap every outfit away for longer than any
            # grace period a reclaim might use, then back, and look. Same view before and after.
            try:
                swap_pictures += bot.shots('swap_before', shots='group', groupviews='front', portraits='', steady=5)['pictures']
                bot.outfit(swap)
                bot.wait(swapstay)
                bot.outfit(OUTFIT)
                bot.wait(15)
                swap_pictures += bot.shots('swap_after', shots='group', groupviews='front', portraits='', steady=5)['pictures']
            except Exception as e:  # an outfit that leaves someone naked raises: report it, keep the run
                print('outfit swap not done: %s' % e)

            bot.leave()
            bot.wait(max(stay, titlestay))  # back at the title: what the maps left behind, with censuses to settle it
            # A manual performance dump through the web controller, as the user would press it: checks that memory.json
            # comes out, and records the title's leftovers with the heap's live size, before the unload test changes them.
            print('manual dump: %s' % trigger_dump('vram route: title after the walk, before the unload test'))
            bot.wait(25)
            # The unload test: Unity's unload of what nothing references, a full collection, the figures before and after
            # (RenderTextureLedger). What comes back was referenced by nothing - the game simply never unloaded it; what stays
            # is still held by something, ours or another's.
            bot.set('Performance', 'Unload unused assets now', 'true')
            bot.wait(30)
            # who still holds characters that are gone (Perf/CharacterHolders.cs): the unload test says what is still
            # referenced; this says by what
            bot.set('Performance', 'Find holders of destroyed characters', 'true')
            bot.wait(15)
            if cycleunload:  # and at the title, no character left: who reaches what stays (switched off first, so it runs again)
                bot.set('Performance', 'Find holders of idle render textures', 'false')
                bot.wait(2)
                bot.set('Performance', 'Find holders of idle render textures', 'true')
                bot.wait(30)
            # every setting this script changed back as it was - unified shading above all: the test copy is shared, and a
            # run that leaves it off would quietly change every other line's next measurement
            bot.restore()
    finally:
        session.close()
    print(session.folder)
    log = os.path.join(session.folder, 'game.log')
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                if INTERESTING.search(line):
                    print(line.rstrip()[:900])
    for line in loads:
        print(line)
    print('\nmap entry (scene loaded and settled; each one reloads the characters), in the order walked:')
    for i, (place, secs) in enumerate(entries):
        print('  %d. %-22s %6.1f s' % (i + 1, place, secs))
    if len(swap_pictures) == 2:
        out = os.path.join(session.folder, 'sheet_outfit_swap_before_after.png')
        sheet([os.path.join(session.folder, p) for p in swap_pictures], out, columns=2, width=960,
              labels=['before the swap', 'after %d s in outfit %d and back' % (swapstay, swap)])
        print('outfit swap: look at %s - a texture that came back white or wrong shows there' % out)
    if len(offon_pictures) == 3:
        paths = [os.path.join(session.folder, p) for p in offon_pictures]
        out = os.path.join(session.folder, 'sheet_unified_off_on.png')
        sheet(paths, out, columns=3, width=640, labels=['before', 'unified off', 'unified on again'])
        print('unified off / on again after a prune: %s; before vs on again: %s' % (out, picture_difference(paths[0], paths[2])))
    if os.path.exists(log):
        with open(log, encoding='utf-8', errors='replace') as f:
            errors = [l.rstrip() for l in f if re.search(r'Exception|\[Error', l)]
        print('exceptions and errors in the game log: %d%s' % (len(errors), (' - first: ' + errors[0][:300]) if errors else ''))
    memory = newest_memory_json()
    print('the manual dump: %s' % (memory or 'no performance dump found'))
    along_the_route(session.folder)


if __name__ == '__main__':
    main()
