"""A live test (2026-11-11): in Free H the face looks darker and flat next to the thigh, as if our ray-traced shading
were taken off the head. The skin line's suite of 2026-11-04 (renders\\20261104_195107_semen_suite_tc10 in the skin_liquid
worktree, RT2) is the reference: the same card (Vulpisfoglia), the same standing pose and time of day, nude, the game's H
camera. Three rounds in one scene:
  1. the game's H camera once per variant (only that view: the camera stays where the game put it), settings set one after
     another from the game's own (h.restore() between);
  2. the bridge's debug views at that camera with the settings as the game has them (which lighting term draws what);
  3. close views of the face, the chest, the vulva and the belly (the belly from the reference's own camera) per variant.
Per picture: mean brightness and contrast (the spread of the brightness) of its middle, and of the face, chest, belly and
thigh boxes of the H camera's view. H keys only through HBot (docs/bot_h).

    python tools/rtbot/scripts_h/face_ab.py [--install] [--variants "asis:;half:Performance|Ray tracing resolution|Half"]
        [--close asis,rt2] [--debugviews 1,2,3,17]
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
from kksbot.h import HBot  # noqa: E402
from kksbot import Session  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402

HEROINE = kks_paths.card(r'2026-10新增\Vulpisfoglia.png')
REFERENCE = kks_paths.sibling(r'kks_bridge_skin_liquid\renders\20261104_195107_semen_suite_tc10\suite_tc10_standing_default.png')
STANDING = 'aibu/0/kha_f_00'
VIEWS = 'cf_J_Nose_tip@0.4@-15@5|cf_j_spine03@0.6@-15@5|cf_j_kokan@0.45@-15@5|cf_j_spine01@0.6@-15@5'
# the boxes of the H camera's view (3840 x 2160, the reference's framing)
BOXES = {'face': (1700, 330, 2140, 760), 'chest': (1580, 700, 2380, 1300), 'belly': (1640, 1300, 2340, 2000),
         'thigh': (1500, 1700, 2600, 2160)}
# what RT2 (the user's install, the reference's settings) has where the test copy differs, and today's new switches off
RT2 = ('Shadows|Shadow strength|1,Skin|Scatter the light around|true,Skin|Gather rough skin reflection|false,'
       'Skin|Pore detail|0.5024038,Skin|Peach fuzz|0.2716346,Skin|Pubic hair strands|false,'
       'Ambient occlusion|Radius|0.35,Ambient occlusion|Room distance|100,Reflections|Least smoothness|0.2,'
       'Reflections|Frames for rough reflections|12,'
       'Performance|Ray tracing resolution|Half,Shadows|Characters out of the game shadow maps|false')
# label: settings (Section|Key|value, comma between); each variant starts from the settings as the game had them
VARIANTS = ('asis:;'
            'strength1:Shadows|Shadow strength|1;'
            'half:Shadows|Shadow strength|1,Performance|Ray tracing resolution|Half;'
            'casters:Shadows|Shadow strength|1,Shadows|Characters out of the game shadow maps|false;'
            'gather:Shadows|Shadow strength|1,Skin|Gather rough skin reflection|false;'
            'scatter:Shadows|Shadow strength|1,Skin|Scatter the light around|true;'
            'rt2:' + RT2)


def arg(name, default):
    return sys.argv[sys.argv.index(name) + 1] if name in sys.argv else default


def numbers(image, box=None):
    import numpy as np
    a = np.asarray((image.crop(box) if box else image).convert('L')).astype(float)
    if box is None:
        h, w = a.shape
        a = a[h // 4:3 * h // 4, w // 4:3 * w // 4]
    return a.mean(), a.std()


def main():
    variants = []
    for one in [x.strip() for x in arg('--variants', VARIANTS).split(';') if x.strip()]:
        label, _, keys = one.partition(':')
        variants.append((label.strip(), [k.split('|', 2) for k in keys.split(',') if k.strip()]))
    close = arg('--close', 'asis,rt2').split(',')
    # --camview <bodyviews>: rounds 1 and 2 from these views instead of the game's H camera (a position whose H camera
    # does not frame her: sonyu/1 looks at the wall when the bot loads it)
    camera_keys = dict(shots='bodyonly', bodyviews=arg('--camview', '')) if '--camview' in sys.argv else dict(shots='default')
    session = Session(idle=900, install='--install' in sys.argv).start()
    camera, debug, closeups = [], [], []
    try:
        with HBot(session=session, name='face_ab', caps=['config']) as h:
            # --outfit N: her own clothes (default: nude); --male: the male drawn (an insertion position); --clothes
            # top=1,bra=1,...: pieces in a state (0 on, 1 half, 2 off) as the game's buttons
            scene = dict(heroine=arg('--heroine', HEROINE), timezone=3, pose=arg('--pose', STANDING), settle=10)
            if '--outfit' in sys.argv:
                scene['outfit'] = int(arg('--outfit', '0'))
            else:
                scene.update(outfit=1, nude=True)
            if '--male' in sys.argv:
                scene['malesilhouette'] = 0.69
            h.hscene('fa', **scene)
            if '--clothes' in sys.argv:
                h.clothes(**{k: int(v) for k, v in (x.split('=') for x in arg('--clothes', '').split(','))})
                h.wait(2)
            for label, keys in variants:
                h.restore()
                for section, key, value in keys:
                    h.set(section, key, value)
                got = h.shots('cam_' + label, portraits='', holdeye=True, steady=12, **camera_keys)
                camera += [(label, p) for p in got['pictures'] if p.endswith('.png')]
            h.restore()
            got = h.shots('dbg', portraits='', holdeye=True, steady=8, debugshot='*', **camera_keys,
                          debugviews=arg('--debugviews', '1,2,3,14,15,17,18'))
            debug += [p for p in got['pictures'] if p.endswith('.png')]
            for label, keys in variants:
                if label not in close:
                    continue
                h.restore()
                for section, key, value in keys:
                    h.set(section, key, value)
                got = h.shots('close_' + label, shots='bodyonly', bodyviews=arg('--views', VIEWS), portraits='', holdeye=True, steady=12)
                closeups += [(label, p) for p in got['pictures'] if p.endswith('.png')]
            h.restore()
            h.leave()
    finally:
        session.close()
    folder = session.folder
    print(folder)
    from PIL import Image
    # round 1: the reference first, then each variant, the H camera's view; per box mean and contrast
    # the reference only for its own scene (the standing pose); another pose: the variants alone
    ref = '--pose' not in sys.argv
    paths = ([REFERENCE] if ref else []) + [os.path.join(folder, p) for _, p in camera]
    labels = (['11-04 reference (RT2)'] if ref else []) + [l for l, _ in camera]
    sheet(paths, os.path.join(folder, '_camera.jpg'), columns=3, width=960, labels=labels)
    boxes = BOXES if ref else {'whole': None}
    print('%-24s' % 'H camera' + ''.join('%18s' % b for b in boxes))
    for p, l in zip(paths, labels):
        im = Image.open(p)
        print('%-24s' % l + ''.join('   %5.1f / %5.1f  ' % numbers(im, b) for b in boxes.values()))
    # the boxes side by side, reference against each variant
    for name, box in (BOXES.items() if ref else []):
        crops = [Image.open(p).convert('RGB').crop(box) for p in paths]
        sheet_paths = []
        for i, c in enumerate(crops):
            q = os.path.join(folder, '_box_%s_%d.png' % (name, i))
            c.save(q)
            sheet_paths.append(q)
        sheet(sheet_paths, os.path.join(folder, '_box_%s.jpg' % name), columns=3, width=600, labels=labels)
        for q in sheet_paths:
            os.remove(q)
    if debug:
        sheet([os.path.join(folder, p) for p in sorted(debug)], os.path.join(folder, '_debug.jpg'), columns=3, width=960,
              labels=[p.replace('dbg_default_', '').replace('.png', '') for p in sorted(debug)])
    if closeups:
        cp = [os.path.join(folder, p) for _, p in closeups]
        sheet(cp, os.path.join(folder, '_close.jpg'), columns=4, width=720, labels=[os.path.basename(p)[6:-4] for p in cp])
        for p in cp:
            print('%-50s mean %5.1f contrast %5.1f' % (os.path.basename(p), *numbers(Image.open(p))))


if __name__ == '__main__':
    main()
