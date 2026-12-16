"""The photoreal FreeH full body, bisected (2026-11-14: the current FreeH full-body picture looked uneasy and lower in
quality, without the tenderness it had before). One build per run (--root: another checkout's build and bot, e.g. the frozen photoreal base); the same
cards, the same open-legged position held still, the game's own FreeH camera plus a full-body camera from the feet and the face.
--sweep shoots each view once more per value of each setting, within the run, the setting put back after each (the switches of
the day's changes: metering, the crease series, the near key light, the grade's saturation, super resolution). The eye is not
held: the metering switches act through it (--pershot gives it time to settle after each switch).

    python tools/rtbot/scripts_h/freeh_ab.py --tag head --install --sweep "Eye adaptation|...|false|true;..."
    python tools/rtbot/scripts_h/freeh_ab.py --tag base --root <checkouts>\\kks_bridge_base --install
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import math
import os
import sys
import time

p = argparse.ArgumentParser(description=__doc__.split('\n')[0])
p.add_argument('--root', default='', help="the checkout whose kksbot and build are used (default: this one)")
p.add_argument('--tag', default='run')
p.add_argument('--install', action='store_true')
p.add_argument('--cards', nargs='+', default=['vulpisfoglia', 'p107537880'])
p.add_argument('--sweep', default='')
p.add_argument('--debugviews', default='', help="the bridge's debug views after the full-body shot, e.g. 1,14 (1 the light around, 14 the diffuse colour)")
p.add_argument('--bodyviews', default='', help="the bot's fitted body views too, e.g. cf_j_kokan@fit0.5@-40@40|cf_s_bust02_L@fit0.5@-50@35")
p.add_argument('--views', dest='only_views', default='', help="body / face / body|face (default both)")
p.add_argument('--set', dest='sets', default='', help="Section|Key|value;...: set for the whole run, after the head's settings")
p.add_argument('--pershot', type=float, default=5.0, help='s after each switch before its picture (the eye settles)')
p.add_argument('--dirty', default='clean', choices=['stop', 'clean', 'warn'])
p.add_argument('--style', default='Photoreal')
a = p.parse_args()

HERE = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT = os.path.join(os.path.dirname(os.path.dirname(HERE)), 'renders')
FEMALE = kks_paths.card()
CARDS = {
    'vulpisfoglia': FEMALE + r'\2026-10新增\Vulpisfoglia.png',  # the card the user plays
    'p107537880': FEMALE + r'\download\107537880_p7.png',  # 霍尔海雅
    'matsuri': FEMALE + r'\2026-10新增\[carrotgeball] 祀 v1.2.png',
}
OPEN = 'sonyu/1'


def body_views(h, dist=1.45, rise=40, face=0.5):
    """views= entries: the whole body from her feet's side, raised, aimed between the vulva and the neck; the face from
    above and a little from her feet's side (lying on her back the face looks up: the bot's faceviews='front' met the wall)"""
    b = h.locate(0, bones=['cf_j_kokan', 'cf_j_neck', 'cf_j_head'])['bones']
    k, n, hd = b['cf_j_kokan'], b['cf_j_neck'], b['cf_j_head']
    d = [k[0] - n[0], k[2] - n[2]]
    ln = math.hypot(d[0], d[1]) or 1.0
    m = [(k[i] + n[i]) / 2 for i in range(3)]
    up = math.radians(rise)
    c = (m[0] + d[0] / ln * math.cos(up) * dist, m[1] + math.sin(up) * dist, m[2] + d[1] / ln * math.cos(up) * dist)
    f = (hd[0] + d[0] / ln * face * 0.35, hd[1] + face, hd[2] + d[1] / ln * face * 0.35)
    return 'body:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f|face:%.4f,%.4f,%.4f>%.4f,%.4f,%.4f' % (c + tuple(m) + f + tuple(hd))


def pick(views):
    """--views: only the named entries of body_views' 'name:...|name:...'"""
    if not a.only_views:
        return views
    want = set(a.only_views.split('|'))
    return '|'.join(v for v in views.split('|') if v.split(':', 1)[0] in want)


def render():
    sys.path.insert(0, os.path.join(a.root, 'tools', 'rtbot') if a.root else HERE)
    from kksbot import Session
    from kksbot.h import HBot
    folder = os.path.join(OUT, time.strftime('%Y%m%d_%H%M%S') + '_freeh_ab_' + a.tag)
    # light, on the shared test copy only (not any_copy: the user's own copy keeps the user's install). An older checkout's
    # bot (--root at an old checkout) knows no load declaration nor the render-settings check: it runs as heavy, and its
    # run_jobs.ps1 takes no queue ticket - so for an old build, --root a folder with this checkout's tools/rtbot and the old bin
    import inspect
    modern = 'load' in inspect.signature(Session.__init__).parameters
    session = Session(folder=folder, idle=300, install=a.install, load='light') if modern else \
        Session(folder=folder, idle=300, install=a.install)
    print('FreeH A/B', a.tag, 'build from', a.root or 'this checkout', '->', folder, flush=True)
    session.start()
    try:
        extra = {'dirty': a.dirty} if modern else {}
        with HBot(session=session, caps=['config'], name='freeh_ab', **extra) as h:
            h.set('Style', 'Rendering style', a.style)
            if a.root:
                # an older bot has no render-settings check: the settings a killed run may have left, put to a clean game's
                for section, key, value in (('Unified lighting', 'Film curve', 'Neutral'), ('Look', 'Grade', True),
                                            ('Debug', 'Reference path tracing', False)):
                    try:
                        h.set(section, key, value)
                    except Exception as ex:
                        print('set', section, key, 'failed:', ex, flush=True)
            if not a.root:
                # 2026-11-14: every switch the comparison toggles set explicitly in the session, so the copies'
                # leftovers cannot bias it - the head as the user has it (the near key light off: the 11-13 decision; super
                # resolution as the session's, native); the sweep puts each back to this after its values
                for section, key, value in (('Unified lighting', 'Film curve', 'Neutral'), ('Unified lighting', 'Exposure', 0.6),
                                            ('Look', 'Grade', True), ('Look', 'Grade: saturation', 1.3),
                                            ('Look (trial)', 'Near key light', False),
                                            ('Skin', 'Skin inter-reflection in creases', True),
                                            ('Eye adaptation', 'Photoreal camera: reflected meter by the matrix', True),
                                            ('Eye adaptation', 'White balance along the colour temperature line', True),
                                            ('Performance', 'Super resolution', 'Off')):
                    h.set(section, key, value)
            for one in [x for x in a.sets.split(';') if x.strip()]:
                section, key, value = [x.strip() for x in one.split('|')]
                print('set', section, key, value, h.set(section, key, value), flush=True)
            for tag in a.cards:
                try:
                    h.hscene('fh_%s' % tag, heroine=CARDS[tag], outfit=0, timezone=1, pose=OPEN, settle=20, ready=1)
                    h.nude(True)
                    info = h.pose(OPEN)
                    state = info.get('state') if isinstance(info, dict) else None
                    if state:
                        print('held', h.motion('%s@0' % state), flush=True)
                    h.nude(True)
                    h.wait(3)
                    more = {'sweep': a.sweep} if a.sweep else {}
                    if a.debugviews:
                        more.update(debugshot='view_body', debugviews=a.debugviews)
                    print(tag, h.shots('fh_%s' % tag, shots='bodyonly', bodyviews=a.bodyviews, views=pick(body_views(h)), pershot=a.pershot, steady=12, **more)['pictures'], flush=True)
                except Exception as ex:
                    print('card', tag, 'failed:', ex, flush=True)
            h.leave()
    finally:
        session.close()
    print(folder, flush=True)


if __name__ == '__main__':
    render()
