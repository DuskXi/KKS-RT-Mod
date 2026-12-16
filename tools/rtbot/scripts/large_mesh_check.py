"""Which large map meshes (over 100 m) the rays hold (2026-11-13, the review of 20df6a1: managed/Geometry/LargeMeshes.cs), on
the maps that have them: the minshuku street (its ground is one 100 m plane: traced), the beach and the lighthouse (the sea's
bed under the water: not traced), the forest (its terrain, which the camera stands in the box of: traced) and the hotel lobby
(an interior; its polished floor, from the scene's own camera, with the bounce hits' specular lobe on / off / on and the
indirect light alone after each). Per map: a wide and a ground view (a body view's picture is labelled by bone and yaw only),
the indirect light alone on the street and in the forest, the street and the forest again in the Photoreal style, and the
frame times where the camera stands. Afterwards the bridge's "Large meshes" log lines and the frame times, per map.

    python tools/rtbot/scripts/large_mesh_check.py [--install] [--checkout <dir>] [--maps street,beach,lighthouse,forest,lobby]
        [--seconds 10] [--toggle] [--fast] [--folder <session folder>]
    python tools/rtbot/scripts/large_mesh_check.py --studio "Official\\koikatu_cs0004328.png|..." [--install] ...
        (CharaStudio: scene files whose maps have backdrops, cloud meshes and sky domes)
    python tools/rtbot/scripts/large_mesh_check.py --forest-ab [--install] ...
        (the forest's terrain in the rays or not at one held exposure, Anime and Photoreal: the light's own difference)
    python tools/rtbot/scripts/large_mesh_check.py --summary <session folder>   (the log lines again, no game)

--checkout: another checkout's (or a folder holding tools/rtbot and a bin/) build installed and run: the before of a change.
--toggle: in the forest, [Room lighting] Large meshes in the rays off / on / off / on with the frame times of each (the cost of
the large meshes in the rays, measured inside one game).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot import Bot, Session  # noqa: E402

CARD = (kks_paths.card(r'2026-10') + '\u65b0\u589e' + r'\Vulpisfoglia.png', 1)  # outfit 1: the bikini
WIDE = 'cf_j_spine01@3.6@-30@4'  # gi_ref_check's wide view
GROUND = 'cf_j_spine01@7@160@35'  # from behind and above: the ground round her and what lies beyond
MAPS = {
    'street': dict(map=1, mapmatch='MinsyukuOutside', spawn='1.61,0,-62.27', door='19|18', cycle='Daytime'),
    'beach': dict(map=4, mapmatch='Beach', door='', cycle='Daytime'),
    'lighthouse': dict(map=6, mapmatch='LightHouse', door='0', cycle='Daytime'),
    'forest': dict(map=5, mapmatch='', door='0', cycle='Daytime'),
    'lobby': dict(map=11, door='0', cycle='Night'),
}
# every switch these pictures depend on, set (another line's leftover config must not decide them); the bot puts them back
PIN = [('Debug', 'Reference path tracing', 'false'), ('Style', 'Rendering style', 'Anime'),
       ('Room lighting', 'Large meshes in the rays', 'true'), ('Indirect light', 'Bounce hits reflect with their highlight', 'true')]


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def shoot(bot, name, view, **extra):
    return bot.shots(name, shots='bodyonly', bodyviews=view, portraits='', holdeye=0, steady=10, **extra)['pictures']


def run_map(bot, tag, seconds, toggle):
    bot.scene(tag, member=[CARD], settle=12, **MAPS[tag])
    for s in PIN:
        bot.set(*s)
    bot.wait(seconds=4)
    pictures = []
    if tag == 'lobby':
        # the bounce hits' specular lobe (20df6a1) on the polished floor, on and off from the scene's own camera (shots=default:
        # the camera stays where the scene put it), one exposure, with the indirect light alone after each
        for v in ('true', 'false', 'true'):
            bot.set('Indirect light', 'Bounce hits reflect with their highlight', v)
            bot.wait(seconds=3)
            pictures += bot.shots('lobby_gloss_%s_%d' % (v, len(pictures)), shots='default', portraits='', holdeye=1, steady=12,
                                  debugshot='*', debugviews='1')['pictures']
        bot.set('Indirect light', 'Bounce hits reflect with their highlight', 'true')
    else:
        indirect = dict(debugshot='*', debugviews='1') if tag in ('street', 'forest') else {}
        pictures += shoot(bot, tag + '_wide', WIDE, **indirect)
        pictures += shoot(bot, tag + '_ground', GROUND)
    bot.shots(tag + '_ft', shots='', portraits='', frametimes=seconds)
    if toggle and tag == 'forest':
        for i, v in enumerate(('false', 'true', 'false', 'true')):
            bot.set('Room lighting', 'Large meshes in the rays', v)
            bot.wait(seconds=8)
            bot.shots('%s_ft_%d_%s' % (tag, i, v), shots='', portraits='', frametimes=seconds)
        bot.set('Room lighting', 'Large meshes in the rays', 'true')
    if tag in ('street', 'forest'):
        bot.set('Style', 'Rendering style', 'Photoreal')
        bot.wait(seconds=4)
        pictures += shoot(bot, tag + '_photoreal', WIDE)
        bot.set('Style', 'Rendering style', 'Anime')
    bot.leave()
    return pictures


def run_forest_ab(bot):
    """The forest's terrain in the rays or not, from one camera (the ground view), Anime and Photoreal: each a sweep of
    [Room lighting] Large meshes in the rays inside one shots call, so the eye is held at one exposure for both values and
    the difference is the light's own (8 s a value: the terrain comes back within a scan and the light settles)."""
    bot.scene('forest_ab', member=[CARD], settle=12, **MAPS['forest'])
    for s in PIN:
        bot.set(*s)
    bot.wait(seconds=4)
    pictures = shoot(bot, 'forest_ab_view', GROUND)
    for style in ('Anime', 'Photoreal'):
        bot.set('Style', 'Rendering style', style)
        bot.wait(seconds=6)
        for order in ('true|false', 'false|true'):
            pictures += bot.shots('forest_ab_%s_%s' % (style.lower(), order.replace('|', '_')), shots='default', portraits='',
                                  holdeye=1, steady=10, pershot=8,
                                  sweep='Room lighting|Large meshes in the rays|' + order)['pictures']
    bot.set('Style', 'Rendering style', 'Anime')
    bot.set('Room lighting', 'Large meshes in the rays', 'true')
    bot.leave()
    return pictures


def run_studio(bot, scene, seconds):
    """A studio scene file (its map's backdrops and sky: the shapes rule 2 keeps out), from the camera the scene left."""
    tag = 'studio_' + os.path.splitext(os.path.basename(scene))[0]
    bot.studio_scene(scene, settle=20)
    for s in PIN:
        bot.set(*s)
    bot.wait(seconds=6)
    pictures = bot.shots(tag, shots='default', portraits='', holdeye=0, steady=10, frametimes=seconds)['pictures']
    return pictures


def summary(folder):
    """The bridge's large-mesh lines per map (game.log, split at the bot's "map N loaded") and the frame times (run.log)."""
    game = os.path.join(folder, 'game.log')
    if os.path.exists(game):
        section, seen = 'start', set()
        with open(game, encoding='utf-8', errors='replace') as f:
            for line in f:
                m = re.search(r'render bot: map (\d+) loaded', line)
                if m:
                    section = 'map ' + m.group(1)
                    print('== ' + section)
                    seen.clear()
                    continue
                if 'Large mesh' in line or 'Water by the rays' in line:
                    text = line.strip()
                    if text not in seen:
                        seen.add(text)
                        print('  ' + text)
    run = os.path.join(folder, 'run.log')
    if os.path.exists(run):
        with open(run, encoding='utf-8', errors='replace') as f:
            for line in f:
                if 'frametimes [' in line:
                    print(re.sub(r'^.*?frametimes', 'frametimes', line.strip()))


def main():
    if '--summary' in sys.argv:
        summary(arg('--summary', '.'))
        return
    checkout = arg('--checkout', '')
    folder = arg('--folder', '')
    studio = [s for s in arg('--studio', '').split('|') if s]
    session = Session(idle=900, install='--install' in sys.argv, fast='--fast' in sys.argv, studio=bool(studio),
                      checkout=os.path.abspath(checkout) if checkout else None, folder=folder or None).start()
    seconds = int(arg('--seconds', '10'))
    try:
        with Bot(session=session, name='large_mesh_check', caps=['config']) as bot:
            for scene in studio:
                for p in run_studio(bot, scene, seconds):
                    print(p)
            if '--forest-ab' in sys.argv:
                for p in run_forest_ab(bot):
                    print(p)
            for tag in [] if studio or '--forest-ab' in sys.argv else [t for t in arg('--maps', 'street,beach,lighthouse,forest,lobby').split(',') if t]:
                for p in run_map(bot, tag, seconds, '--toggle' in sys.argv):
                    print(p)
    finally:
        session.close()
    summary(session.folder)
    print(session.folder)


if __name__ == '__main__':
    main()
