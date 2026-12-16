"""Studio scenes against the game's own picture, with every material of the scene written out (2026-12-12: the studio's
water surfaces are not recognised, and the props lost colours). Each scene from the camera it left, in this line's own instance:
ours with the bridge as installed, vanilla in a second instance without the bridge and the Graphics Port. Beside each picture
<scene>_materials.jsonl (Bot.scene_materials): the shader each renderer draws with, the one it had, every property.

    python tools/rtbot/scripts/studio_water.py ours|vanilla [--scenes "ill_ss_sample_00.png|Official/x.png"] [--folder <dir>]
        [--tier faithful|heavy|fast] [--set "Section|Key|Value"]... [--views 1,14] [--settle 25]
    python tools/rtbot/scripts/studio_water.py sheet <ours folder> <vanilla folder> <out.jpg> [<before folder>]
"""
import glob
import os
import shutil
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'standalone', 'kksr'))

SCENES = 'ill_ss_sample_00.png'


def arg(name, default=None):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def every(name):
    return [sys.argv[i + 1] for i, a in enumerate(sys.argv[:-1]) if a == name]


def tag_of(scene):
    return os.path.splitext(os.path.basename(scene.replace('\\', '/')))[0]


def vanilla_instance():
    """this checkout's second instance, the bridge and the Graphics Port taken out of it (run_jobs.ps1 -Vanilla holds the same
    two aside in the test copy): the game's own picture"""
    import instance
    name = 'line_' + os.path.basename(ROOT) + '_vanilla'
    path = os.path.join(instance.DEFAULT_ROOT, name)
    if not os.path.exists(os.path.join(path, 'instance.json')) or instance.needs_build(path, ROOT) or '--rebuild' in sys.argv:
        instance.build(name, mod=ROOT)
        instance.no_ui_translation(path)
    for plugin in ('KKS_RTBridge', 'KKS_GraphicsPort'):
        folder = os.path.join(path, 'BepInEx', 'plugins', plugin)
        if os.path.isdir(folder):
            shutil.rmtree(folder)
    return path


def shoot(side):
    import launch
    from kksbot import Bot
    scenes = [s for s in arg('--scenes', SCENES).split('|') if s]
    tier = arg('--tier', 'faithful')
    load = 'heavy' if tier == 'heavy' else 'light'
    folder = arg('--folder')
    if side == 'vanilla':
        session = launch.InstanceSession(vanilla_instance(), folder=folder, studio=True, load=load, tier=tier, idle=900)
    else:
        session = launch.InstanceSession.for_line(folder=folder, studio=True, load=load, tier=tier, idle=900, checkout=ROOT,
                                                  fast=tier == 'fast')
    session.start()
    try:
        with Bot(session=session, name='studio_water_' + side, caps=['config'], dirty='ignore' if side == 'vanilla' else 'clean') as bot:
            for one in every('--set') if side == 'ours' else []:
                section, key, value = one.split('|')
                bot.set(section, key, value)
            for scene in scenes:
                tag = tag_of(scene)
                try:
                    got = bot.studio_scene(scene, settle=float(arg('--settle', '25')))
                except Exception as e:
                    print('%s: NOT LOADED (%s)' % (scene, e), flush=True)
                    continue
                keys = dict(shots='default', portraits='', steady=12)
                if arg('--views') and side == 'ours':
                    keys.update(debugshot='*', debugviews=arg('--views'))
                pictures = bot.shots(tag, **keys)['pictures']
                counted = bot.scene_materials(tag + '_materials.jsonl')
                print('%s: %s characters, %s, %s materials on %s renderers' % (scene, got.get('characters'), pictures, counted.get('materials'),
                                                                               counted.get('renderers')), flush=True)
    finally:
        session.close()
    print(session.folder, flush=True)


def sheet():
    """a row a scene: (before |) ours | vanilla, whole frames"""
    from PIL import Image, ImageDraw
    ours, vanilla, out = sys.argv[2:5]
    sides = ([('before', sys.argv[5])] if len(sys.argv) > 5 else []) + [('ours', ours), ('vanilla', vanilla)]
    rows = []
    for p in sorted(glob.glob(os.path.join(ours, '*_default.png'))):
        row = []
        for label, folder in sides:
            q = os.path.join(folder, os.path.basename(p))
            im = Image.open(q).convert('RGB') if os.path.exists(q) else Image.new('RGB', (1600, 900))
            im = im.resize((1280, round(1280 * im.height / im.width)), Image.LANCZOS)
            ImageDraw.Draw(im).text((8, 8), label + '  ' + os.path.basename(p), fill=(255, 255, 0))
            row.append(im)
        rows.append(row)
    if not rows:
        raise SystemExit('no pictures in ' + ours)
    h = max(im.height for row in rows for im in row)
    canvas = Image.new('RGB', (1280 * len(sides), h * len(rows)))
    for y, row in enumerate(rows):
        for x, im in enumerate(row):
            canvas.paste(im, (x * 1280, y * h))
    canvas.save(out, quality=90)
    print(out)


if __name__ == '__main__':
    if len(sys.argv) < 2 or sys.argv[1] not in ('ours', 'vanilla', 'sheet'):
        raise SystemExit(__doc__)
    sheet() if sys.argv[1] == 'sheet' else shoot(sys.argv[1])
