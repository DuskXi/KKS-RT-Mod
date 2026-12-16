"""WP5, L3 (docs/standalone/开发任务书.md): does a setting changed in the renderer change the picture as it does in the game?
Five settings (named 2026-11-17), each shot off and on in one start, the same sequence in the game (test copy)
and in an instance; the change (on - off) compared, against the floor of the change between two game starts.

    python tools/standalone/kksr/l3.py run game            # one game start (the render lock, light; this checkout's bin)
    python tools/standalone/kksr/l3.py run <state root>\\kksr_instances\\t1
    python tools/standalone/kksr/l3.py judge <game run 1> <game run 2> <instance run>

Each start: the free-H reference scene (Vulpisfoglia, outfit 1, MinsyukuMyroom, daytime), held (KKSR Stage); per setting the
style it is checked in, then off and on: settled 1200 frames after the change, per view the camera placed (the bot's
bodyviews; 'default' = the camera as the previous shot left it: the H camera only until the first placed view - a
'default' after a placed view of another setting is that view, and the off and on of a setting with a placed view before
'default' differ in camera: give such a setting placed views only), settled 300 frames, the converged still (256 frames), the picture. The exposure is
forced (bot exposure 3.4) except for the exposure compensation, which only acts through the eye (forced, it is overridden).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import glob
import json
import os
import sys
import time

import numpy as np
from PIL import Image

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(HERE)))
sys.path.insert(0, os.path.join(ROOT, 'tools', 'rtbot'))
sys.path.insert(0, HERE)
from kksbot import Session  # noqa: E402
from kksbot.h import HBot  # noqa: E402
from reference import CARD, pin_settings, request  # noqa: E402

PIN = os.path.join(HERE, 'pins', 'freeh_vulpi_20261117.json')
# (name, style, (section, key), (off, on), views, exposure forced)
SETTINGS = [
    ('gi_hidden', 'Photoreal', ('Debug', 'Indirect reuse: hidden neighbours'), ('0', '1'), ['cf_j_head@0.4@0@40'], True),
    ('crease', 'Photoreal', ('Skin', 'Skin inter-reflection in creases'), ('false', 'true'),
     ['cf_j_kokan@fit0.5@-40@40', 'cf_s_bust02_L@fit0.6@-30@25'], True),
    ('relief', 'Anime', ('Debug', 'Room micro relief as before'), ('false', 'true'), ['default'], True),
    ('ev', 'Photoreal', ('Photoreal', 'Exposure compensation (EV)'), ('0', '0.7'), ['default'], False),
    ('sr', 'Photoreal', ('Performance', 'Super resolution'), ('Off', 'Fsr'), ['default'], True),
]
EXPOSURE = 3.4


class Shooter:
    def __init__(self, h, folder):
        self.h, self.folder, self.n = h, folder, 0

    def req(self, payload, timeout=1800):
        self.n += 1
        payload['id'] = '%s%d' % (payload.pop('kind'), self.n)
        return request(self.folder, 'stage', payload, timeout)

    def settle(self, frames):
        return self.req({'kind': 'settle', 'waitFrames': frames})

    def picture(self, name, view, frames=256):
        h = self.h
        if view != 'default':
            h.shots(name + '_place', shots='bodyonly', bodyviews=view, portraits='', steady=1)  # places the camera
        self.settle(300)
        h.set('Look', 'Converged still: frames', str(frames))
        h.set('Look', 'Converged still', 'true')
        try:
            summed = self.req({'kind': 'still', 'waitStill': frames, 'timeout': 300})
            shot = h.shots(name, shots='default', portraits='', holdeye=1, steady=2)
        finally:
            h.set('Look', 'Converged still', 'false')
        pics = [p for p in shot.get('pictures', []) if p.endswith('.png')]
        return {'picture': pics[0] if pics else None, 'summed': summed.get('summed')}


def run(where, only=None, frames=256, views=None):
    stamp = time.strftime('%Y%m%d_%H%M%S')
    base = os.path.join(ROOT, 'renders', 'kksr_l3')
    os.makedirs(base, exist_ok=True)
    if where == 'game':
        folder = os.path.join(base, stamp + '_game')
        session = Session(folder=folder, game=kks_paths.game(), load='light', native=True, install=True, checkout=ROOT, idle=900).start()
    else:
        from launch import InstanceSession
        folder = os.path.join(base, stamp + '_' + os.path.basename(where.rstrip('\\/')))
        session = InstanceSession(where, folder=folder, idle=900).start()
    folder = session.folder
    record = {'where': where, 'shots': [], 'only': only, 'frames': frames, 'views': views}
    try:
        with HBot(session=session, name='kksr_l3', caps=['config']) as h:
            h.set('Style', 'Rendering style', 'Photoreal')
            record['pinned'] = pin_settings(h, folder, PIN)
            h.hscene('l3', heroine=CARD, outfit=1, mapmatch='MinsyukuMyroom', timezone=1, settle=10)
            s = Shooter(h, folder)
            s.req({'kind': 'hold', 'hold': True, 'time': 0.3, 'eyes': 0, 'mouth': 0, 'eyebrow': 0})
            for name, style, (section, key), values, views_, forced in _settings(only, views):
                h.set('Style', 'Rendering style', style)
                h.call('exposure', value=EXPOSURE if forced else 0)
                for k, value in enumerate(values):
                    h.set(section, key, value)
                    s.settle(300)  # WP8 8b: 300 frames settle as well as 1200 (settle_curve.py)
                    for v, view in enumerate(views_):
                        got = s.picture('%s_%s_v%d' % (name, 'on' if k else 'off', v), view, frames)
                        got.update(setting=name, value=value, view=view, state='on' if k else 'off')
                        record['shots'].append(got)
                        print(json.dumps(got, ensure_ascii=False), flush=True)
                h.set(section, key, values[0])
            h.call('exposure', value=0)
            s.req({'kind': 'hold', 'hold': False})
    finally:
        with open(os.path.join(folder, 'l3.json'), 'w', encoding='utf-8') as f:
            json.dump(record, f, indent=1, ensure_ascii=False)
        session.close()
    print(folder)


def _settings(only=None, views=None):
    """SETTINGS, only the named ones (a list), views replaced per setting ({name: [views]})"""
    out = []
    for row in SETTINGS:
        if only and row[0] not in only:
            continue
        if views and row[0] in views:
            row = row[:4] + (views[row[0]],) + row[5:]
        out.append(row)
    return out


def _record(folder):
    with open(os.path.join(folder, 'l3.json'), encoding='utf-8') as f:
        return json.load(f)


def _pictures(folder):
    with open(os.path.join(folder, 'l3.json'), encoding='utf-8') as f:
        shots = json.load(f)['shots']
    out = {}
    for s in shots:
        out[(s['setting'], s['view'], s['state'])] = os.path.join(folder, s['picture'])
    return out


def _load(p):
    return np.asarray(Image.open(p).convert('RGB')).astype(np.float32)


def _stats(d):
    a = np.abs(d).max(axis=2)
    return {'mean': round(float(a.mean()), 3), 'p99': round(float(np.percentile(a, 99)), 2)}


def judge(game1, game2, inst):
    g1, g2, ins = _pictures(game1), _pictures(game2), _pictures(inst)
    rows = []
    passed_all = True
    rec = _record(inst)
    for name, style, (section, key), values, views, forced in _settings(rec.get('only'), rec.get('views')):
        for view in views:
            k_off, k_on = (name, view, 'off'), (name, view, 'on')
            dg1 = _load(g1[k_on]) - _load(g1[k_off])
            dg2 = _load(g2[k_on]) - _load(g2[k_off])
            di = _load(ins[k_on]) - _load(ins[k_off])
            change = _stats(dg1)
            floor = _stats(dg1 - dg2)
            test = _stats(di - dg1)
            marks = {m: max(1.5 * floor[m], 0.5 if m == 'mean' else 2.0) for m in ('mean', 'p99')}
            ok = all(test[m] <= marks[m] for m in marks)
            passed_all &= ok
            # the change's direction: the instance's change against the game's (cosine over the pixels)
            a, b = di.ravel(), dg1.ravel()
            cos = float(a @ b / max(np.linalg.norm(a) * np.linalg.norm(b), 1e-9))
            row = dict(setting=name, key='%s|%s' % (section, key), view=view, change_in_game=change, floor=floor, instance_vs_game=test,
                       marks=marks, cosine=round(cos, 4), passed=ok)
            rows.append(row)
            print('%-10s %-28s change %s floor %s inst-game %s cos %.3f -> %s' % (
                name, view, change, floor, test, cos, 'PASS' if ok else 'FAIL'), flush=True)
    out = os.path.join(ROOT, 'renders', 'kksr_l3', time.strftime('%Y%m%d_%H%M%S') + '_judge.json')
    with open(out, 'w', encoding='utf-8') as f:
        json.dump({'game': [game1, game2], 'instance': inst, 'rows': rows, 'passed': passed_all}, f, indent=1, ensure_ascii=False)
    print('passed' if passed_all else 'FAILED', out)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest='cmd', required=True)
    r = sub.add_parser('run')
    r.add_argument('where', help='game, or an instance folder')
    r.add_argument('--only', help='settings by name, comma separated (default all)')
    r.add_argument('--frames', type=int, default=256, help='frames of each converged still')
    r.add_argument('--views', action='append', default=[], help='name=view|view: the views of one setting')
    j = sub.add_parser('judge')
    j.add_argument('game1')
    j.add_argument('game2')
    j.add_argument('instance')
    a = ap.parse_args()
    if a.cmd == 'run':
        views = {v.split('=', 1)[0]: v.split('=', 1)[1].split('|') for v in a.views}
        run(a.where, a.only.split(',') if a.only else None, a.frames, views or None)
    else:
        judge(a.game1, a.game2, a.instance)


if __name__ == '__main__':
    main()
