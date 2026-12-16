# Keyframe sheet for the semen experiments (the skin line, 2026-11-04; semen_tune.ps1). Per region a row per run (variant), the
# burst's keyframes across; each region's crop round where the semen lies in any run (frame differences against each run's first
# frame), the same box for every run of that region so they compare. The steady state's numbers (semen_steady.txt) under each row.
#   python semen_sheet.py <out.jpg> <region,region> <label=run dir[@text]> [...]
#   box:<region>=x0,y0,x1,y1 crops that region there instead of round the densest change
#   (@text keeps only the frames whose name holds it, where a run has several jobs per region, e.g. @_on_body)
import os
import sys

import numpy as np
from PIL import Image, ImageDraw

out, regions = sys.argv[1], sys.argv[2].split(",")
boxes = {a[4:].split("=", 1)[0]: tuple(int(v) for v in a[4:].split("=", 1)[1].split(",")) for a in sys.argv[3:] if a.startswith("box:")}
runs = [a.split("=", 1) for a in sys.argv[3:] if not a.startswith("box:")]
times = [0.2, 0.5, 1.0, 2.0, 3.0, 5.0, 10.0, 20.0]
T = 210


def frames(d, region):
    found = {}
    prefix = ""
    if "@" in d:
        d, prefix = d.rsplit("@", 1)
    for f in os.listdir(d):
        if prefix in f and "_" + region + "_" in f and "_burst_" in f and f.endswith(".png"):
            found[float(f.split("_burst_")[1][:-5])] = os.path.join(d, f)
    return found


def nearest(found, t):
    if not found:
        return None, None
    k = min(found, key=lambda x: abs(x - t))
    return found[k], k


def steady(d, region):
    d = d.rsplit("@", 1)[0]
    p = os.path.join(d, "semen_steady.txt")
    if not os.path.exists(p):
        return ""
    parts = []
    lines = list(open(p, encoding="utf-8"))
    # semen_test.py writes "Job=... T=... MeanHeightMm=..." lines; semen_test.ps1 a table
    keyed = [dict(t.split("=", 1) for t in l.split() if "=" in t) for l in lines if l.startswith("Job=")]
    if keyed:
        for r in keyed:
            if r.get("Job", "").endswith("_" + region):
                parts.append("%ss h%smm v%smm/s film%smL" % (r.get("T"), r.get("MeanHeightMm"), r.get("MeanSpeedMmS"), r.get("FilmsMl")))
        return "  |  ".join(parts)
    rows = [l.split() for l in lines if ("_" + region + " ") in l or l.rstrip().endswith("_" + region)]
    for r in rows:
        # Job T Particles Free OnSurfaces AtlasColumns MeanHeightMm MeanSpeedMmS FilmsMl ...
        if len(r) >= 9:
            parts.append("%ss h%smm v%smm/s film%smL" % (r[1], r[6], r[7], r[8]))
    return "  |  ".join(parts)


def arr(p):
    return np.asarray(Image.open(p).convert("RGB")).astype(np.float32)


blocks = []
for region in regions:
    diff = None
    for label, d in runs:
        found = frames(d, region)
        if not found:
            continue
        base = arr(found[min(found)])
        for t in (1.0, 3.0, 5.0, 20.0):
            p, _ = nearest(found, t)
            if p:
                dd = np.abs(arr(p) - base).mean(-1)
                diff = dd if diff is None else np.maximum(diff, dd)
    if diff is None:
        continue
    # centred on where the change is densest (the semen; the ray tracer's noise is spread thin), a fixed size
    from PIL import ImageFilter
    blurred = np.asarray(Image.fromarray(np.clip(diff, 0, 255).astype(np.uint8)).filter(ImageFilter.GaussianBlur(12))).astype(np.float32)
    h, w = diff.shape
    cy, cx = np.unravel_index(np.argmax(blurred), blurred.shape)
    half = 150
    cx = min(max(cx, half), w - half)
    cy = min(max(cy, half), h - half)
    box = boxes.get(region) or (int(cx - half), int(cy - half), int(cx + half), int(cy + half))
    for label, d in runs:
        found = frames(d, region)
        tiles = []
        for t in times:
            p, tt = nearest(found, t)
            im = Image.open(p).convert("RGB").crop(box).resize((T, T), Image.LANCZOS) if p else Image.new("RGB", (T, T))
            tiles.append((im, "%.2fs" % tt if tt is not None else "-"))
        blocks.append((region, label, tiles, steady(d, region)))

sheet = Image.new("RGB", (T * len(times) + 160, len(blocks) * (T + 34) + 10), (18, 18, 18))
dr = ImageDraw.Draw(sheet)
for k, (region, label, tiles, numbers) in enumerate(blocks):
    y = 10 + k * (T + 34)
    dr.text((6, y + T // 2 - 12), region, fill=(255, 255, 255))
    dr.text((6, y + T // 2 + 4), label, fill=(255, 220, 0))
    for j, (im, lab) in enumerate(tiles):
        sheet.paste(im, (160 + j * T, y))
        dr.text((160 + j * T + 4, y + 4), lab, fill=(255, 255, 255))
    dr.text((160, y + T + 4), numbers[:220], fill=(170, 170, 170))
sheet.save(out, quality=90)
print(out, sheet.size, len(blocks), "rows")
