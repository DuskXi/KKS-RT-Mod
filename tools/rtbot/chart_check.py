# 色卡 / 灰球 / 镜面球校准测量（渲染插件 chart=1 的校准图）
#   python chart_check.py <渲染文件夹>
# 读 run.log 里每张图的 "chart <机位>: WxH | 24 个色块中心; 灰球 x,y,r; 镜面球 x,y,r"，在对应 PNG 上取样，写出：
#   chart_report.txt  中文报告（曝光、灰阶压缩 / 灰雾、白平衡、饱和度保留、灰球光比）
#   chart_sheet.jpg   每张图的色卡和两个球的裁图
# 理想值的算法：用 18% 灰块（第 22 块）反推这张图的曝光，再按桥接相机同一条曲线（Narkowicz ACES，逐通道）算其余灰块。
import math
import os
import re
import sys

from PIL import Image, ImageDraw

# X-Rite ColorChecker 24 色的公开 sRGB 值（第 1 块深肤色在左上，第 19–24 块是灰阶）
CHECKER = [
    (115, 82, 68), (194, 150, 130), (98, 122, 157), (87, 108, 67), (133, 128, 177), (103, 189, 170),
    (214, 126, 44), (80, 91, 166), (193, 90, 99), (94, 60, 108), (157, 188, 64), (224, 163, 46),
    (56, 61, 150), (70, 148, 73), (175, 54, 60), (231, 199, 31), (187, 86, 149), (8, 133, 161),
    (243, 243, 242), (200, 200, 200), (160, 160, 160), (122, 122, 121), (85, 85, 85), (52, 52, 52),
]
NAMES = ["深肤色", "浅肤色", "天蓝", "叶绿", "蓝花", "蓝绿", "橙", "紫蓝", "中红", "紫", "黄绿", "橙黄",
         "蓝", "绿", "红", "黄", "品红", "青", "白", "灰8", "灰6.5", "灰5(18%)", "灰3.5", "黑"]


def to_lin(v):
    v = v / 255.0
    return v / 12.92 if v <= 0.04045 else ((v + 0.055) / 1.055) ** 2.4


def aces(x):
    return max(0.0, min(1.0, (x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14)))


def aces_inv(y):
    lo, hi = 0.0, 100.0
    for _ in range(80):
        mid = (lo + hi) / 2
        if aces(mid) < y:
            lo = mid
        else:
            hi = mid
    return (lo + hi) / 2


def lum(rgb):
    return 0.2126 * rgb[0] + 0.7152 * rgb[1] + 0.0722 * rgb[2]


def lab(rgb_lin):
    r, g, b = rgb_lin
    x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047
    y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883

    def f(t):
        return t ** (1 / 3) if t > 0.008856 else 7.787 * t + 16 / 116

    L = 116 * f(y) - 16
    return L, 500 * (f(x) - f(y)), 200 * (f(y) - f(z))


def sample(px, w, h, cx, cy, r):
    s = [0.0, 0.0, 0.0]
    n = 0
    for y in range(max(0, int(cy - r)), min(h, int(cy + r) + 1)):
        for x in range(max(0, int(cx - r)), min(w, int(cx + r) + 1)):
            p = px[x, y]
            for i in range(3):
                s[i] += to_lin(p[i])
            n += 1
    return [v / max(n, 1) for v in s]


def ball(px, w, h, cx, cy, r):
    values = []
    for y in range(max(0, int(cy - r)), min(h, int(cy + r) + 1)):
        for x in range(max(0, int(cx - r)), min(w, int(cx + r) + 1)):
            if (x - cx) ** 2 + (y - cy) ** 2 <= (0.8 * r) ** 2:
                p = px[x, y]
                values.append(lum([to_lin(p[0]), to_lin(p[1]), to_lin(p[2])]))
    values.sort()
    if len(values) < 10:
        return None
    return values[len(values) * 5 // 100], values[len(values) // 2], values[len(values) * 95 // 100]


def ball_rgb(px, w, h, cx, cy, r):
    s = [0.0, 0.0, 0.0]
    n = 0
    for y in range(max(0, int(cy - r)), min(h, int(cy + r) + 1)):
        for x in range(max(0, int(cx - r)), min(w, int(cx + r) + 1)):
            if (x - cx) ** 2 + (y - cy) ** 2 <= (0.8 * r) ** 2:
                p = px[x, y]
                for i in range(3):
                    s[i] += to_lin(p[i])
                n += 1
    return [v / max(n, 1) for v in s]


TWINS = {}


def twin_check(out, px, w, h, pts):
    # the twin (the characters' shader) against the room's grey ball: one light field, the same grey; differences in stops
    # the room grey ball beside the twin (index 28, render bot 0.6.12) where there is one, else the first grey ball
    ref = 28 if len(pts) > 28 and pts[28] is not None and pts[28][2] > 2 else 24
    if len(pts) < 28 or pts[ref] is None or pts[27] is None or pts[ref][2] <= 2 or pts[27][2] <= 2:
        return
    a, b = ball(px, w, h, *pts[ref]), ball(px, w, h, *pts[27])
    if not a or not b:
        return
    ca, cb = ball_rgb(px, w, h, *pts[ref]), ball_rgb(px, w, h, *pts[27])
    d = [math.log2(max(b[i], 1e-5) / max(a[i], 1e-5)) for i in range(3)]
    out.append(f"孪生灰球（人物着色器 / 房间着色器，同一光场同一灰度，单位：档；正 = 人物更亮）：暗面 {d[0]:+.2f}  中位 {d[1]:+.2f}  亮面 {d[2]:+.2f}")
    ra, rb = ca[0] / max(ca[1], 1e-5), cb[0] / max(cb[1], 1e-5)
    ba, bb = ca[2] / max(ca[1], 1e-5), cb[2] / max(cb[1], 1e-5)
    out.append(f"  颜色（R/G、B/G）：房间 {ra:.3f} / {ba:.3f}，人物 {rb:.3f} / {bb:.3f}")
    return d


def balls_only(out, crops, im, px, w, h, pts, job, label):
    balls = [p for p in pts[24:29] if p is not None and p[2] > 2][:4]
    if len(pts) > 24 and pts[24] is not None and pts[24][2] > 2:
        b = ball(px, w, h, *pts[24])
        if b:
            out.append(f"灰球：暗面 {b[0]:.3f} / 中位 {b[1]:.3f} / 亮面 {b[2]:.3f}，光比 {math.log2(max(b[2], 1e-5) / max(b[0], 1e-5)):.2f} 档")
    TWINS[(job, label)] = twin_check(out, px, w, h, pts)
    if not balls:
        out.append("球都不在画面里")
        return
    # the balls side by side (grey, chrome, glossy, twin), each enlarged to 120 px
    tile = Image.new("RGB", (480, 520), (30, 30, 30))
    for i, (cx, cy, r) in enumerate(balls):
        box = (int(max(0, cx - 1.3 * r)), int(max(0, cy - 1.3 * r)), int(min(w, cx + 1.3 * r)), int(min(h, cy + 1.3 * r)))
        tile.paste(im.crop(box).resize((120, 120), Image.LANCZOS), (i * 120, 0))
    ImageDraw.Draw(tile).text((6, 500), f"{job}_{label} (grey, chrome, glossy, twin)", fill=(255, 255, 255))
    crops.append(tile)


def main(folder, log=None, rename=None):
    # log: another run's log for the patch positions (the same camera pose); rename "old=new": its job name as in this folder
    log = log or os.path.join(folder, "run.log")
    pattern = re.compile(r"\] (\S+): chart (\S+): (\d+)x(\d+) \| (.*)$")
    shots = []
    with open(log, encoding="utf-8", errors="replace") as f:
        for line in f:
            m = pattern.search(line.strip())
            if m:
                g = list(m.groups())
                if rename:
                    old, new = rename.split("=", 1)
                    if g[0] == old:
                        g[0] = new
                shots.append(tuple(g))
    out = []
    crops = []
    # the diagnosis pictures (the render bot's diagnose=1: the same view with one camera effect off each) are measured with
    # the front view's patch positions
    extra = []
    for job, label, w0, h0, rest in shots:
        if label == "front":
            for name in sorted(os.listdir(folder)):
                if name.startswith(job + "_without_") and name.endswith(".png"):
                    extra.append((job, name[len(job) + 1:-4], w0, h0, rest))
    shots = shots + extra
    for job, label, w0, h0, rest in shots:
        path = os.path.join(folder, job + "_" + label + ".png")
        if not os.path.exists(path):
            out.append(f"{job}_{label}: 没有图片")
            continue
        im = Image.open(path).convert("RGB")
        w, h = im.size
        sx, sy = w / float(w0), h / float(h0)
        parts = [p.strip() for p in rest.split(";")]
        pts = []
        for p in parts:
            if p == "-":
                pts.append(None)
            else:
                v = [float(t) for t in p.split(",")]
                pts.append((v[0] * sx, v[1] * sy, v[2] * sx if len(v) > 2 else 0.0))
        out.append(f"==== {job}_{label}")
        px = im.load()
        if any(p is None for p in pts[:24]):
            out.append("色卡不在画面里（只量球）")
            balls_only(out, crops, im, px, w, h, pts, job, label)
            continue
        spacing = math.hypot(pts[1][0] - pts[0][0], pts[1][1] - pts[0][1])
        r = max(2.0, spacing * 0.25)
        meas = [sample(px, w, h, p[0], p[1], r) for p in pts[:24]]
        ref = [[to_lin(c) for c in rgb] for rgb in CHECKER]
        # 曝光：18% 灰块（第 22 块）的显示亮度反推场景曝光 k（显示 = ACES(k × 反照率)）
        g18 = lum(meas[21])
        k = aces_inv(g18) / lum(ref[21])
        out.append(f"18% 灰块显示为 sRGB {round(255 * (g18 ** (1 / 2.2)))}（中灰约 118–141）；等效曝光 k = {k:.2f}"
                   f"（k = 1 时 18% 灰落在 ACES 的 0.18 输入）")
        # 灰阶：实测 / 理想（同一曲线）以档计
        out.append("灰阶（实测比按同一曲线算的理想值，单位：档；正 = 更亮）：")
        for i in range(18, 24):
            pred = aces(k * lum(ref[i]))
            dev = math.log2(max(lum(meas[i]), 1e-5) / max(pred, 1e-5))
            out.append(f"  {NAMES[i]:<8} 实测 {lum(meas[i]):.3f}  理想 {pred:.3f}  偏差 {dev:+.2f}")
        white, black = lum(meas[18]), lum(meas[23])
        out.append(f"白 / 黑显示比 {math.log2(max(white, 1e-5) / max(black, 1e-5)):.2f} 档（色卡本身 {math.log2(lum(ref[18]) / lum(ref[23])):.2f} 档；"
                   f"理想曲线下 {math.log2(aces(k * lum(ref[18])) / max(aces(k * lum(ref[23])), 1e-5)):.2f} 档）")
        # 白平衡：灰块的 R/G、B/G
        rg = sum(meas[i][0] / max(meas[i][1], 1e-5) for i in range(19, 23)) / 4
        bg = sum(meas[i][2] / max(meas[i][1], 1e-5) for i in range(19, 23)) / 4
        cast = "偏暖（黄 / 橙）" if rg > 1.03 and bg < 0.97 else "偏冷（蓝）" if bg > 1.03 and rg < 0.97 else \
            "偏绿 / 橄榄" if rg < 0.97 and bg < 0.97 else "偏品红" if rg > 1.03 and bg > 1.03 else "接近中性"
        out.append(f"白平衡（灰块平均，线性）：R/G {rg:.3f}  B/G {bg:.3f} → {cast}")
        # 饱和度：彩色块的 Lab 彩度，实测 / 色卡
        ratios, hues = [], []
        for i in range(18):
            L1, a1, b1 = lab(meas[i])
            L0, a0, b0 = lab(ref[i])
            c1, c0 = math.hypot(a1, b1), math.hypot(a0, b0)
            if c0 > 10:
                ratios.append(c1 / c0)
                d = math.degrees(math.atan2(b1, a1) - math.atan2(b0, a0))
                hues.append(abs((d + 180) % 360 - 180))
        out.append(f"彩色块彩度保留（实测 / 色卡，Lab C*）：平均 {sum(ratios) / len(ratios):.2f}，最低 {min(ratios):.2f}，最高 {max(ratios):.2f}；"
                   f"色相平均偏 {sum(hues) / len(hues):.1f}°")
        # 灰球：亮面 / 暗面（光比）
        if len(pts) > 24 and pts[24] is not None and pts[24][2] > 3:
            b = ball(px, w, h, *pts[24])
            if b:
                out.append(f"灰球：暗面 {b[0]:.3f} / 中位 {b[1]:.3f} / 亮面 {b[2]:.3f}，光比 {math.log2(max(b[2], 1e-5) / max(b[0], 1e-5)):.2f} 档")
        TWINS[(job, label)] = twin_check(out, px, w, h, pts)
        # 裁图
        xs = [p[0] for p in pts if p] + [p[0] + p[2] for p in pts[24:] if p] + [p[0] - p[2] for p in pts[24:] if p]
        ys = [p[1] for p in pts if p] + [p[1] + p[2] for p in pts[24:] if p] + [p[1] - p[2] for p in pts[24:] if p]
        box = (int(max(0, min(xs) - spacing)), int(max(0, min(ys) - spacing)), int(min(w, max(xs) + spacing)), int(min(h, max(ys) + spacing)))
        crop = im.crop(box)
        crop.thumbnail((480, 480))
        tile = Image.new("RGB", (480, 520), (30, 30, 30))
        tile.paste(crop, (0, 0))
        ImageDraw.Draw(tile).text((6, 500), f"{job}_{label}", fill=(255, 255, 255))
        crops.append(tile)
    # render bot 0.6.17: a job and its twinswap=1 copy (name + "_swap"): the twin and the room grey change places, so the
    # light of the place cancels in the mean and what is left is the shaders' own difference
    for (job, label), d in sorted(TWINS.items()):
        e = TWINS.get((job + "_swap", label))
        if d and e:
            m = [(d[i] + e[i]) / 2 for i in range(3)]
            p = [(d[i] - e[i]) / 2 for i in range(3)]
            out.append(f"==== {job}_{label} 与互换对照平均（位置光场抵消后，只剩着色器差，单位：档）：暗面 {m[0]:+.2f}  中位 {m[1]:+.2f}  亮面 {m[2]:+.2f}"
                       f"；位置本身的光场差 {p[1]:+.2f}")
    report = os.path.join(folder, "chart_report.txt")
    with open(report, "w", encoding="utf-8") as f:
        f.write("\n".join(out) + "\n")
    print("\n".join(out))
    if crops:
        cols = min(4, len(crops))
        rows = (len(crops) + cols - 1) // cols
        sheet = Image.new("RGB", (480 * cols, 520 * rows), (20, 20, 20))
        for i, t in enumerate(crops):
            sheet.paste(t, ((i % cols) * 480, (i // cols) * 520))
        sheet.save(os.path.join(folder, "chart_sheet.jpg"), quality=90)
    print("report:", report)


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2] if len(sys.argv) > 2 else None, sys.argv[3] if len(sys.argv) > 3 else None)
