"""Pictures compared and laid out (no game needed): side by side with their difference, contact sheets, the region two
frames differ in. Each picture's record (<picture>.json, bot 0.7.0) says what differs between two pictures' settings.

    from kksbot.sheets import compare, sheet, changed_region
    r = compare('a.png', 'b.png', 'a_vs_b.png')       # r['mean'], r['p99'], r['settings'] (what differs)
"""
import json
import os

import numpy as np
from PIL import Image, ImageDraw

from . import fingerprint


def record(picture):
    """A picture's record (<picture>.json), or {} when it has none."""
    path = os.path.splitext(picture)[0] + '.json'
    try:
        with open(path, encoding='utf-8') as f:
            return json.load(f)
    except (OSError, ValueError):
        return {}


def settings_apart(a, b):
    """The bridge settings two pictures were taken with that differ: {'Section|Key': (a's, b's)}."""
    sa, sb = record(a).get('settings', {}), record(b).get('settings', {})
    return {k: (sa.get(k), sb.get(k)) for k in sorted(set(sa) | set(sb)) if sa.get(k) != sb.get(k)}


def _flat(value, prefix=''):
    if isinstance(value, dict):
        out = {}
        for k, v in value.items():
            out.update(_flat(v, prefix + '.' + str(k) if prefix else str(k)))
        return out
    if isinstance(value, list) and value and all(isinstance(x, (dict, list)) for x in value):
        out = {}
        for i, v in enumerate(value):
            out.update(_flat(v, '%s[%d]' % (prefix, i)))
        return out
    return {prefix: value}


def _close(x, y, tolerance):
    if isinstance(x, (int, float)) and isinstance(y, (int, float)) and not isinstance(x, bool):
        return abs(x - y) <= tolerance * max(abs(x), abs(y), 1e-9)
    if isinstance(x, list) and isinstance(y, list) and len(x) == len(y):
        return all(_close(a, b, tolerance) for a, b in zip(x, y))
    return x == y


def lighting_apart(a, b, tolerance=0.02):
    """What lit two pictures differently, from their records' 'lighting' part (bot 0.7.0: the bridge's shader values for its
    lights, sky, glow and meter; Unity's lights on; the render settings): {'name': (a's, b's)} for each value apart by more
    than tolerance (relative)."""
    la, lb = _flat(record(a).get('lighting', {})), _flat(record(b).get('lighting', {}))
    return {k: (la.get(k), lb.get(k)) for k in sorted(set(la) | set(lb)) if not _close(la.get(k), lb.get(k), tolerance)}


def _load(picture, box=None):
    image = Image.open(picture).convert('RGB')
    return image.crop(box) if box else image


def changed_region(a, b, threshold=12, pad=0.05):
    """The box (left, top, right, bottom) where two frames differ by more than threshold (0-255, any channel), grown by pad
    of the picture's size; None when they do not differ."""
    x = np.asarray(_load(a), np.int16)
    y = np.asarray(_load(b), np.int16)
    moved = np.abs(x - y).max(axis=2) > threshold
    if not moved.any():
        return None
    rows, cols = np.where(moved.any(axis=1))[0], np.where(moved.any(axis=0))[0]
    h, w = moved.shape
    px, py = int(w * pad), int(h * pad)
    return (int(max(0, cols[0] - px)), int(max(0, rows[0] - py)), int(min(w, cols[-1] + 1 + px)), int(min(h, rows[-1] + 1 + py)))


def compare(a, b, out=None, box=None, width=1280, gain=4.0):
    """a | b | |a - b| x gain, one row, each scaled to width / 3; box crops both first (e.g. changed_region). Returns the
    mean and 99th-percentile difference (0-255), the share of pixels apart by more than 24, the differing settings, out."""
    fingerprint.warn([a, b])  # 2026-12-12: not taken under the same conditions: said loudly
    x, y = _load(a, box), _load(b, box)
    if x.size != y.size:
        y = y.resize(x.size, Image.LANCZOS)
    xa, ya = np.asarray(x, np.float32), np.asarray(y, np.float32)
    d = np.abs(xa - ya).mean(axis=2)
    result = {'mean': float(d.mean()), 'p99': float(np.percentile(d, 99)), 'apart': float((d > 24).mean()),
              'settings': settings_apart(a, b), 'out': out}
    if out:
        cell = (width // 3, max(1, int(x.size[1] * (width // 3) / x.size[0])))
        diff = Image.fromarray(np.clip(np.abs(xa - ya) * gain, 0, 255).astype(np.uint8))
        canvas = Image.new('RGB', (cell[0] * 3, cell[1] + 18), (16, 16, 16))
        for i, im in enumerate((x, y, diff)):
            canvas.paste(im.resize(cell, Image.LANCZOS), (i * cell[0], 18))
        draw = ImageDraw.Draw(canvas)
        changed = ', '.join('%s %s->%s' % (k.split('|')[-1], v[0], v[1]) for k, v in result['settings'].items())
        draw.text((4, 3), '%s | %s | diff x%g  mean %.2f p99 %.1f  %s' % (os.path.basename(a), os.path.basename(b), gain, result['mean'],
                                                                            result['p99'], changed[:160]), fill=(255, 220, 0))
        canvas.save(out)
    return result


def sheet(pictures, out, columns=2, width=480, labels=None):
    """The pictures in a grid, columns wide, each width pixels, labelled (default: their file names)."""
    pictures = list(pictures)
    fingerprint.warn(pictures, quiet_notes=True)  # 2026-12-12
    first = _load(pictures[0])
    cell = (width, max(1, int(first.size[1] * width / first.size[0])))
    rows = (len(pictures) + columns - 1) // columns
    canvas = Image.new('RGB', (cell[0] * columns, cell[1] * rows), (16, 16, 16))
    draw = ImageDraw.Draw(canvas)
    for i, p in enumerate(pictures):
        at = ((i % columns) * cell[0], (i // columns) * cell[1])
        canvas.paste(_load(p).resize(cell, Image.LANCZOS), at)
        draw.text((at[0] + 4, at[1] + 3), (labels[i] if labels else os.path.basename(p))[:60], fill=(255, 220, 0))
    canvas.save(out)
    return out
