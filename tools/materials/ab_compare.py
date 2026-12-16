# Pixel comparison of render-bot shots for A/B tests: the same scene and camera in two runs (or two variants in one run).
#   python tools/materials/ab_compare.py <run A> <prefix A> <run B> <prefix B> [<run C> <prefix C> ...]
# e.g.  python ab_compare.py renders/X legacy_ renders/X legacy2_ renders/Y builtin_ renders/Y folders_
# Shots are matched by the file name after the prefix ("legacy_c1_minshuku_cmp_Daytime_front.png" ~ "builtin_c1_...").
# The first pair (A, B) is the noise floor when both are the same build; every other run is compared with A.
# Per shot: mean luminance (both), mean |difference| per pixel (0-255 sRGB), 99.9th percentile of |difference|, share of
# pixels differing by more than 8, the worst 32x32 block's mean |difference|.
# --exposure: B is first scaled in linear light to A's mean (the camera's eye adaptation settles at its own pace: a shot
# taken right after a camera move can differ in exposure alone); "gain" is that scale. What remains is a difference in
# the picture itself.
import os
import sys

import numpy as np
from PIL import Image


def load(path):
    img = np.asarray(Image.open(path).convert("RGB"), dtype=np.float32)
    return img


def to_linear(c):
    c = c / 255.0
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)


def to_srgb(c):
    c = np.clip(c, 0, 1)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * c ** (1 / 2.4) - 0.055) * 255.0


def match_exposure(a, b):
    la, lb = to_linear(a), to_linear(b)
    gain = la.mean() / max(lb.mean(), 1e-9)
    return to_srgb(lb * gain), gain


def stats(a, b):
    d = np.abs(a - b)
    lum_a = (0.2126 * a[..., 0] + 0.7152 * a[..., 1] + 0.0722 * a[..., 2]).mean()
    lum_b = (0.2126 * b[..., 0] + 0.7152 * b[..., 1] + 0.0722 * b[..., 2]).mean()
    per_pixel = d.max(axis=2)
    h, w = per_pixel.shape
    bh, bw = h // 32 * 32, w // 32 * 32
    blocks = per_pixel[:bh, :bw].reshape(bh // 32, 32, bw // 32, 32).mean(axis=(1, 3))
    return dict(lum_a=lum_a, lum_b=lum_b, mean=d.mean(), p999=np.percentile(per_pixel, 99.9), over8=(per_pixel > 8).mean() * 100,
                block=blocks.max())


def shots(run, prefix):
    result = {}
    for f in os.listdir(run):
        if f.startswith(prefix) and f.endswith(".png"):
            result[f[len(prefix):]] = os.path.join(run, f)
    return result


EXPOSURE = False


def main():
    global EXPOSURE
    args = sys.argv[1:]
    if "--exposure" in args:
        args.remove("--exposure")
        EXPOSURE = True
    pairs = [(args[i], args[i + 1]) for i in range(0, len(args), 2)]
    base = shots(*pairs[0])
    print("%-44s %-10s %8s %8s %8s %8s %8s %8s %6s" % ("shot", "vs", "lumA", "lumB", "mean|d|", "p99.9", ">8 %", "block", "gain"))
    worst = {}
    for run, prefix in pairs[1:]:
        other = shots(run, prefix)
        label = prefix.rstrip("_") or os.path.basename(run)
        for name in sorted(base):
            if name not in other:
                print("%-44s %-10s missing" % (name[:44], label))
                continue
            a, b = load(base[name]), load(other[name])
            gain = 1.0
            if EXPOSURE:
                b, gain = match_exposure(a, b)
            s = stats(a, b)
            print("%-44s %-10s %8.2f %8.2f %8.3f %8.1f %8.3f %8.2f %6.3f" % (name[:44].replace(".png", ""), label, s["lum_a"], s["lum_b"], s["mean"], s["p999"], s["over8"], s["block"], gain))
            w = worst.setdefault(label, dict(mean=0, dlum=0, block=0, over8=0))
            w["mean"] = max(w["mean"], s["mean"])
            w["dlum"] = max(w["dlum"], abs(s["lum_a"] - s["lum_b"]))
            w["block"] = max(w["block"], s["block"])
            w["over8"] = max(w["over8"], s["over8"])
    print()
    for label, w in worst.items():
        print("%-10s worst shot: mean|d| %.3f, |Δ mean luminance| %.3f, >8: %.3f %%, worst block %.2f" % (label, w["mean"], w["dlum"], w["over8"], w["block"]))


if __name__ == "__main__":
    main()
