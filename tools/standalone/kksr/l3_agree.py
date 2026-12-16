"""L3 agreement at several scales: is the instance's change (on - off) as close to the game's as a second game start's is?
cos(change in game 1, change in game 2) is what the game agrees with itself; cos(game 1, instance) and cos(game 2, instance)
should be as high. Block means (1, 4, 16 px) take the noise down and leave the setting's own change (the change below the
floor at full size shows at the coarser scales or not at all: then the view cannot judge that setting).

    python tools/standalone/kksr/l3_agree.py <game run 1> <game run 2> <instance run>
"""
import json
import os
import sys

import numpy as np

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from l3 import _load, _pictures, _record, _settings  # noqa: E402


def blocks(a, n):
    if n == 1:
        return a
    h, w = a.shape[0] // n * n, a.shape[1] // n * n
    return a[:h, :w].reshape(h // n, n, w // n, n, 3).mean(axis=(1, 3))


def cos(a, b):
    a, b = a.ravel(), b.ravel()
    return float(a @ b / max(np.linalg.norm(a) * np.linalg.norm(b), 1e-9))


def main():
    g1, g2, ins = (_pictures(p) for p in sys.argv[1:4])
    rows = []
    rec = _record(sys.argv[3])
    for name, style, (section, key), values, views, forced in _settings(rec.get('only'), rec.get('views')):
        for view in views:
            d = {}
            for tag, pics in (('g1', g1), ('g2', g2), ('i', ins)):
                d[tag] = _load(pics[(name, view, 'on')]) - _load(pics[(name, view, 'off')])
            row = {'setting': name, 'view': view}
            for n in (1, 4, 16):
                b = {k: blocks(v, n) for k, v in d.items()}
                row['x%d' % n] = {'game_game': round(cos(b['g1'], b['g2']), 3), 'game1_inst': round(cos(b['g1'], b['i']), 3),
                                  'game2_inst': round(cos(b['g2'], b['i']), 3),
                                  'change_rms': round(float(np.sqrt((b['g1'] ** 2).mean())), 3)}
            rows.append(row)
            print(name, view, json.dumps({k: v for k, v in row.items() if k.startswith('x')}), flush=True)
    print(json.dumps(rows, ensure_ascii=False))


if __name__ == '__main__':
    main()
