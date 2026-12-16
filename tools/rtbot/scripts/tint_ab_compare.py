"""Same-base A/B of the colour multiplier (_KKSU_BaseTint, creator tools): pictures of the same look bench views from three runs -
the base build (A), the multiplier's build (B) and that build again (B2: the noise floor, what one build gives twice) - compared
pixel by pixel. Nothing is tinted in any run, so B against A must stay at the noise floor (B against B2).

Three numbers per pair, each 0 - 255:
  full  - mean absolute difference at full size. Idle animation, hair physics and blinks move edges between any two runs, so this
          one is mostly motion; it is the strict check that nothing else changed beyond what one build gives twice.
  small - the same on pictures shrunk 16 times: small moves average out, a changed colour over a region stays.
  shift - largest signed mean change of one channel over the whole picture: a wrong multiplier tints or darkens everything the
          same way, motion moves both ways and cancels.
Each picture's record holds the bridge settings it was taken with; a setting that is not the same in all three runs is printed
first (the test copy is shared, another line may have left one changed).

    python tools/rtbot/scripts/tint_ab_compare.py <run A> <run B> <run B2>
"""
import glob
import json
import os
import sys

import numpy as np
from PIL import Image


def load(path, shrink=1):
    im = Image.open(path).convert('RGB')
    if shrink > 1:
        im = im.resize((max(1, im.width // shrink), max(1, im.height // shrink)), Image.BOX)
    return np.asarray(im, dtype=np.float32)


def diff(a, b):
    full = np.abs(load(a) - load(b)).max(axis=2).mean()
    small = np.abs(load(a, 16) - load(b, 16)).max(axis=2).mean()
    shift = (load(b) - load(a)).reshape(-1, 3).mean(axis=0)
    return full, small, shift[np.argmax(np.abs(shift))]


def settings(run, name):
    """The bridge settings the picture was taken with (its record's snapshot), {} when it has none."""
    try:
        with open(os.path.join(run, os.path.splitext(name)[0] + '.json'), encoding='utf-8') as f:
            return json.load(f).get('settings') or {}
    except (OSError, ValueError):
        return {}


def main():
    run_a, run_b, run_b2 = sys.argv[1:4]
    names = sorted(os.path.relpath(p, run_a) for p in glob.glob(os.path.join(run_a, 'ours_*', '*.png')))
    # the test copy is shared: another line may leave a setting changed (say super resolution on) between the runs, and then the
    # pictures differ for that reason; any setting not the same in all three runs is listed, and the comparison does not count
    unequal = {}
    for name in names:
        sa, sb, sb2 = settings(run_a, name), settings(run_b, name), settings(run_b2, name)
        if not (sa and sb and sb2):  # a view missing in a run is reported below
            continue
        for k in set(sa) | set(sb) | set(sb2):
            if k not in unequal and not (sa.get(k) == sb.get(k) == sb2.get(k)):
                unequal[k] = (name, sa.get(k), sb.get(k), sb2.get(k))
    for k, (name, a, b, b2) in sorted(unequal.items()):
        print('SETTING DIFFERS %s (%s): A %s, B %s, B2 %s' % (k, name, a, b, b2))
    if unequal:
        print('the runs were not taken with the same settings: shoot again before reading the numbers below')
    # the bot is not in the settings and its version string did not change with its flow (0.7.0 before and after the 2026-11-12
    # watchdog / ready wait): the tools' commit each run was shot with, and the fields its pictures' records carry (a bot of
    # another flow writes others)
    tools, pinned = {}, {}
    for label, run in (('A', run_a), ('B', run_b), ('B2', run_b2)):
        try:
            with open(os.path.join(run, 'run.json'), encoding='utf-8') as f:
                info = json.load(f)
        except (OSError, ValueError):
            info = {}
        tools[label] = (info.get('tools') or {}).get('commit')
        pinned[label] = json.dumps(info.get('pinned') or {}, sort_keys=True)  # look_bench --pin (2026-11-13)
    if len(set(tools.values())) > 1:
        print('TOOLS DIFFER (look bench / bot checkout per run): %s' % tools)
    if len(set(pinned.values())) > 1:
        print('PINNED SETTINGS DIFFER (look_bench --pin): %s' % pinned)
    else:
        print('pinned in every run: %s' % pinned['A'])
    fields = {}
    for label, run in (('A', run_a), ('B', run_b), ('B2', run_b2)):
        for p in glob.glob(os.path.join(run, 'ours_*', '*.json')):
            try:
                with open(p, encoding='utf-8') as f:
                    d = json.load(f)
            except (OSError, ValueError):
                continue
            if isinstance(d, dict) and 'picture' in d:
                fields[label] = frozenset(d)
                break
    if len(set(fields.values())) > 1:
        every = frozenset.intersection(*fields.values())
        print('RECORD FIELDS DIFFER (another bot?): %s' % {k: sorted(v - every) for k, v in fields.items()})
    print('%-52s %26s   %26s' % ('view', 'noise B2-B full/small/shift', 'effect B-A full/small/shift'))
    noise, effect = [], []
    for name in names:
        b, b2 = os.path.join(run_b, name), os.path.join(run_b2, name)
        if not (os.path.exists(b) and os.path.exists(b2)):
            print('%-52s missing in B or B2' % name[-52:])
            continue
        n = diff(b, b2)
        e = diff(os.path.join(run_a, name), b)
        noise.append(n)
        effect.append(e)
        print('%-52s %7.2f %7.2f %+7.2f    %7.2f %7.2f %+7.2f' % (name[-52:], n[0], n[1], n[2], e[0], e[1], e[2]))
    if not noise:
        return
    noise, effect = np.abs(np.array(noise)), np.abs(np.array(effect))
    for i, what in enumerate(('full', 'small', '|shift|')):
        print('%-8s noise mean %.2f max %.2f   effect mean %.2f max %.2f' % (
            what, noise[:, i].mean(), noise[:, i].max(), effect[:, i].mean(), effect[:, i].max()))


if __name__ == '__main__':
    main()
