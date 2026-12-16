"""The code's defaults of the picture's settings as a look_bench --pin file (2026-11-13: the bench measures what
players get - the test copy's config drifts with every line's and the user's tests - so the ours side pins the picture groups
to the code's defaults for every run). The defaults are read from the plugin's source (every Config.Bind / config.Bind with a
literal default), not from docs/release/settings_layers.json, which can lag behind.

    python tools/rtbot/scripts/defaults_pin.py [--out <file>] [--keep-style]

The picture groups: [Look], [Look (trial)], [Glare], [Photoreal], [Eye adaptation], [Style] (but its rendering style: the bench
sets the style under test with --set) and [Unified lighting]'s curve and exposure keys (CURVE_KEYS).
"""
import glob
import json
import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
SECTIONS = ('Look', 'Look (trial)', 'Glare', 'Photoreal', 'Eye adaptation', 'Style')
CURVE_KEYS = ('Film curve', 'Film curve keeps colour', 'Exposure', 'Auto exposure (as a camera)', 'Auto exposure key',
              'Auto exposure highlight cap', 'Neutral look: exposure', 'Neutral look: contrast')
SKIP = {('Style', 'Rendering style')}
# 2026-11-13 (review): held at a fixed value for measuring, whatever their default - a pin is for comparing runs, and a
# switch that changes the work done by itself from second to second makes two arms trace different amounts
FORCED = {
    'Indirect light|Rays follow the budget': 'false',   # the rays per texel would follow each arm's own GPU time
}
BIND = re.compile(r'\.Bind\(\s*"([^"]+)"\s*,\s*"([^"]+)"\s*,\s*([^,()]+?)\s*,', re.S)


def literal(text):
    t = text.strip()
    if t in ('true', 'false'):
        return t
    m = re.fullmatch(r'-?\d+(\.\d+)?f?', t)
    if m:
        return t.rstrip('f')
    m = re.fullmatch(r'"([^"]*)"', t)
    if m:
        return m.group(1)
    m = re.fullmatch(r'[A-Za-z_][\w]*\.([A-Za-z_]\w*)', t)  # an enum's value
    if m:
        return m.group(1)
    return None


def defaults():
    out, unread = {}, []
    for path in glob.glob(os.path.join(ROOT, 'managed', '**', '*.cs'), recursive=True):
        with open(path, encoding='utf-8') as f:
            src = f.read()
        for section, key, value in BIND.findall(src):
            wanted = section in SECTIONS or (section == 'Unified lighting' and key in CURVE_KEYS)
            if not wanted or (section, key) in SKIP:
                continue
            v = literal(value)
            if v is None:
                unread.append('%s|%s = %s (%s)' % (section, key, value.strip(), os.path.relpath(path, ROOT)))
            else:
                out['%s|%s' % (section, key)] = v
    return out, unread


def main():
    out, unread = defaults()
    out.update(FORCED)
    if '--keep-style' not in sys.argv:
        out.pop('Style|Rendering style', None)
    path = sys.argv[sys.argv.index('--out') + 1] if '--out' in sys.argv else os.path.join(ROOT, 'tools', 'rtbot', 'pins', 'picture_defaults.json')
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, 'w', encoding='utf-8') as f:
        json.dump(dict(sorted(out.items())), f, ensure_ascii=False, indent=1)
    print('%d settings -> %s' % (len(out), path))
    for u in unread:
        print('  not a literal default, left out: ' + u)


if __name__ == '__main__':
    main()
