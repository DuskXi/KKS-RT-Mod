"""H: the semen experiment suite (the skin line, 2026-11-04). Our semen is still far from the references
(kp/reports/semen_refs: raised glossy globs, white where thick and clear at the edges, strings, sitting on fabric before it
soaks); polish it again and again against them, finding bugs with ejaculation experiments at awkward angles and in different
physical settings. Each scene is its own fresh Free H scene, the liquid fired by the liquid line's test jet (or the game's own
finish), shot as a burst from the moment it starts (high speed, then the steady state), with the liquid's statistics per frame.

Scenes (--scenes picks some):
  lying      lying on her back, still: 2 mL from 15 cm above onto the belly (globs should hold, 1 - 3 mm high)
  motion     open-legged missionary moving (WLoop): 2 mL onto the belly (carried with the skin, not smeared thin)
  standing   standing: 2 mL straight at the belly from 25 cm in front, 3 m/s (run-off on vertical skin, the yield hold)
  cleavage   lying: 2 mL between the breasts (a crease holds more than flat skin)
  vulva      lying: 2 mL onto the vulva and the pubic hair (folds and hair hold it)
  clothes    lying, dressed in her own clothes: 2 mL onto the chest (sits on the fabric, then soaks)
  flight     standing, side view: 2 mL from 30 cm in front at 3 m/s, aimed at the belly (the stream in the air: coherent,
             strings). Exit speeds: no reliable measurement, 2 - 5 m/s from the 30 - 60 cm range observed (docs/skin/体液物性.md)
  finish     open-legged missionary: the game's own outside finish twice (the game's amount)
Pictures, records and statistics in renders/<time>_semen_suite_<tag>; a contact sheet per scene.
--probe: after each burst the steady state taken apart from a closer view (the probe's): the liquid surface's terms one by
one (Liquid|Surface terms: where it lies, its thickness, its normals, its body, its reflection, its highlights, the picture
behind), the skin's films alone (Liquid|Liquid surface off) and skin debug views 13 (the skin's colour), 15 (our liquid in
flat colours) and 16 (the skin's colour as the liquid on it reads it: should match 13), to tell which layer draws what.
--orbit: after each burst, stills of the steady state from all round (every 45 degrees, from 25 and 55 degrees above): where
the lights' highlights show on the liquid and whether they follow its shape.

    python tools/rtbot/scripts_h/semen_suite.py
    python tools/rtbot/scripts_h/semen_suite.py --scenes standing flight --tag after_fix
"""
import argparse
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from kksbot.session import ROOT  # noqa: E402
from kksbot.sheets import sheet  # noqa: E402
from semen_test import default_heroine, game_folder, stats_from_log, stats_from_records  # noqa: E402

LYING, STANDING, MISSIONARY = 'aibu/1/kha_f_01', 'aibu/0/kha_f_00', 'sonyu/1'
# scene: pose, outfit (None: nude), the jet (bone, space, offset, direction, speed m/s) or 'finish', the camera (bodyviews)
SCENES = {
    'lying': dict(pose=LYING, jet=('cf_j_spine01', 'WorldAxes', '0 0.15 0', '0 -1 0', 1.5), view='cf_j_spine01@0.35@-30@65'),
    'motion': dict(pose=MISSIONARY, motion='WLoop@0.6', jet=('cf_j_spine01', 'WorldAxes', '0 0.15 0', '0 -1 0', 1.5),
                   view='cf_j_spine01@0.45@-60@40', male=True),
    'standing': dict(pose=STANDING, jet=('cf_j_spine01', 'Local', '0 0.03 0.25', '0 0 -1', 3.0), view='cf_j_spine01@0.6@-15@5'),
    'cleavage': dict(pose=LYING, jet=('cf_j_spine03', 'WorldAxes', '0 0.15 0', '0 -1 0', 1.5), view='cf_j_spine03@0.35@-30@60'),
    'vulva': dict(pose=LYING, jet=('cf_j_kokan', 'WorldAxes', '0 0.15 0', '0 -1 0', 1.5), view='cf_j_kokan@0.3@-30@60'),
    'clothes': dict(pose=LYING, outfit=0, jet=('cf_j_spine02', 'WorldAxes', '0 0.15 0', '0 -1 0', 1.5), view='cf_j_spine02@0.35@-30@60'),
    'flight': dict(pose=STANDING, jet=('cf_j_spine01', 'Local', '0 0 0.3', '0 0 -1', 3.0), view='cf_j_spine01@0.7@-90@0',
                   probe='cf_j_spine01@0.5@-60@0'),
    'finish': dict(pose=MISSIONARY, finish=2, view='cf_j_spine01@0.6@-60@35', male=True),
}
TIMES = '0.1-0.5/0.1,0.75,1,1.5,2,3,5,10,20'


def main():
    p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
    p.add_argument('--scenes', nargs='+', choices=list(SCENES), default=list(SCENES))
    p.add_argument('--liquid', default='semen')
    p.add_argument('--ml', type=float, default=2.0, help='the test jet\'s volume (mL, over 0.5 s)')
    p.add_argument('--spread', type=float, default=0.0,
                   help='the test jet\'s spread (degrees; 0 a coherent jet as the game\'s spurts: BodyFluids.cs, any spread is a spray)')
    p.add_argument('--times', default=TIMES)
    p.add_argument('--heroine', default='')
    p.add_argument('--set', default='', help='more settings, "Section|Key|value ; ..."')
    p.add_argument('--tag', default='test')
    p.add_argument('--probe', action='store_true', help='the steady state taken apart after each burst (see above)')
    p.add_argument('--probe-times', default='0.4,0.8', help='with --probe: a second burst of the surface terms while it flies '
                   '(s after the jet starts; empty: none)')
    p.add_argument('--orbit', action='store_true', help='the steady state from all round (see above)')
    p.add_argument('--orbit-distance', type=float, default=0.3)
    p.add_argument('--foreground', action='store_true')
    a = p.parse_args()

    heroine = a.heroine or default_heroine(game_folder())
    folder = os.path.join(ROOT, 'renders', time.strftime('%Y%m%d_%H%M%S') + '_semen_suite_' + a.tag)
    session = Session(folder=folder, foreground=a.foreground, idle=300)
    print('semen suite:', ' '.join(a.scenes), '->', folder)
    session.start()
    made = {}
    try:
        with HBot(session=session, caps=['config', 'fluids'], name='semen_suite') as h:
            for name in a.scenes:
                s = SCENES[name]
                job = 'suite_%s_%s' % (a.tag, name)
                keys = dict(heroine=heroine, timezone=3, pose=s['pose'], settle=8)
                if s.get('outfit') is None:
                    keys.update(outfit=1, nude=True)
                else:
                    keys.update(outfit=s['outfit'])
                if s.get('male'):
                    keys['malesilhouette'] = 0.69
                h.hscene(job, **keys)
                h.set('Skin', 'Debug view', '0')
                h.set('Liquid', 'Statistics every (s)', '0.5')
                for one in [x.strip() for x in a.set.split(';') if x.strip()]:
                    section, key, value = [x.strip() for x in one.split('|', 2)]
                    try:
                        h.set_fluid(section, key, value)
                    except Exception:
                        h.set(section, key, value)
                if s.get('motion'):
                    h.motion(s['motion'])
                    h.wait(3)
                pictures = []
                if s.get('finish'):
                    for k in range(s['finish']):
                        r = h.shots('%s_%d' % (job, k + 1), shots='bodyonly', bodyviews=s['view'], holdeye=True, pershot=1,
                                    sweepburst=True, burstonly=True, burstsize='1920x1080', bursttimes=a.times,
                                    sweep='Skin|H liquids test finish|true')
                        pictures += r['pictures']
                        h.motion('WLoop@0.6')
                        h.wait(3)
                else:
                    bone, space, offset, direction, speed = s['jet']
                    for key, value in (('Test emitter', 'false'), ('Test emitter bone', bone), ('Test emitter space', space),
                                       ('Test emitter offset', offset), ('Test emitter direction', direction),
                                       ('Test emitter rate (litres per second)', '%g' % (a.ml / 1000.0 / 0.5)),
                                       ('Test emitter speed (m per s)', '%g' % speed), ('Test emitter spread (degrees)', '%g' % a.spread),
                                       ('Test emitter liquid', a.liquid), ('Test emitter duration (s)', '0.5')):
                        h.set_fluid('Liquid', key, value)
                    r = h.shots(job, shots='bodyonly', bodyviews=s['view'], holdeye=True, pershot=1, sweepburst=True, burstonly=True,
                                burstsize='1920x1080', bursttimes=a.times, sweep='Liquid|Test emitter|true')
                    pictures += r['pictures']
                if a.probe:
                    view = s.get('probe', s['view'])
                    for suffix, keys2 in (('terms', dict(sweep='Liquid|Surface terms|LiesOn|Thickness|Normals|BodyOnly|SurroundingsOnly|'
                                                                 'HighlightsOnly|Behind')),
                                          ('films', dict(sweep='Liquid|Liquid surface|false')),
                                          ('dv', dict(sweep='Skin|Debug view|11|12|13|14|15|16'))):
                        r = h.shots('%s_probe_%s' % (job, suffix), shots='bodyonly', bodyviews=view, holdeye=True, pershot=1, **keys2)
                        print(name, 'probe', suffix, len([x for x in r['pictures'] if x.endswith('.png')]), 'pictures')
                    # while it flies: the jet again, the surface's terms one at a time (adds the jet's volume each time)
                    if a.probe_times and not s.get('finish'):
                        # the surface's terms, then the light it takes (skin debug views 17 - 19: lights 0 - 3 facing the eye,
                        # the light around, lights 0 - 3 on its far side)
                        for section, key, value, label in (('Liquid', 'Surface terms', 'LiesOn', 'LiesOn'),
                                                           ('Liquid', 'Surface terms', 'BodyOnly', 'BodyOnly'),
                                                           ('Liquid', 'Surface terms', 'Thickness', 'Thickness'),
                                                           ('Skin', 'Debug view', '17', 'Lights'),
                                                           ('Skin', 'Debug view', '18', 'Around'),
                                                           ('Skin', 'Debug view', '19', 'Back')):
                            h.set(section, key, value)
                            r = h.shots('%s_probe_fly%s' % (job, label), shots='bodyonly', bodyviews=s['view'], holdeye=True,
                                        pershot=1, sweepburst=True, burstonly=True, burstsize='1920x1080',
                                        bursttimes=a.probe_times, sweep='Liquid|Test emitter|true')
                            h.set(section, key, 'All' if section == 'Liquid' else '0')
                if a.orbit:
                    bone = (s.get('probe') or s['view']).split('@')[0]
                    # one call per height: the pictures are named by the bone and the yaw only
                    for pitch in (25, 55):
                        views = '|'.join('%s@%g@%d@%d' % (bone, a.orbit_distance, yaw, pitch) for yaw in range(-180, 180, 45))
                        r = h.shots('%s_orbit%d' % (job, pitch), shots='bodyonly', bodyviews=views, holdeye=True, pershot=1)
                        print(name, 'orbit', pitch, len([x for x in r['pictures'] if x.endswith('.png')]), 'pictures')
                made[name] = [x for x in pictures if x.endswith('.png')]
                print(name, len(made[name]), 'frames')
                h.restore()
    finally:
        session.close()
    # a contact sheet per scene (the keyframes) and the statistics
    for name, pictures in made.items():
        files = [os.path.join(folder, x) for x in sorted(pictures)]
        files = [f for f in files if os.path.exists(f)]
        if files:
            pick = [files[i] for i in sorted({int(round(i * (len(files) - 1) / 7.0)) for i in range(8)})]
            sheet(pick, os.path.join(folder, 'sheet_%s.jpg' % name), columns=4, width=480,
                  labels=[os.path.basename(f).split('_burst_')[-1] for f in pick])
    rows = []
    by_record = stats_from_records(folder)
    if by_record:
        for job, frames in sorted(by_record.items()):
            rows += [dict({'Job': job, 'T': t}, **numbers) for t, numbers in frames]
    elif os.path.exists(os.path.join(folder, 'game.log')):
        rows = stats_from_log(os.path.join(folder, 'game.log'))
    with open(os.path.join(folder, 'suite_steady.txt'), 'w', encoding='utf-8') as f:
        for job in sorted({r['Job'] for r in rows}):
            mine = [r for r in rows if r['Job'] == job]
            for t in (1, 3, 5, 10, 20):
                best = min(mine, key=lambda r: abs(r['T'] - t))
                if abs(best['T'] - t) < 0.6:
                    f.write('%s T=%.1f particles=%s on=%s free=%s height=%smm speed=%smm/s films=%smL left=%s emitted=%smL '
                            'inparticles=%smL\n' % (
                                job, best['T'], best.get('Particles'), best.get('OnSurfaces'), best.get('Free'),
                                best.get('MeanHeightMm'), best.get('MeanSpeedMmS'), best.get('FilmsMl'), best.get('LeftSurfaces'),
                                best.get('EmittedMl'), best.get('ParticlesMl')))
    print(open(os.path.join(folder, 'suite_steady.txt'), encoding='utf-8').read())
    return 0


if __name__ == '__main__':
    sys.exit(main())
