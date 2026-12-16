# 对比图：同一场景、同一机位的几轮渲染并排（例：原版 | 伽马空间 | 线性空间 | 统一后），每格加标题
#   python compare_sheet.py <输出文件夹> <标题1>=<渲染文件夹1>[|备选文件夹...] <标题2>=<渲染文件夹2> ...
# 场景和机位的对应写在下面的 SHOTS 里：每行（对比图名，各列在各自文件夹里的文件名前缀候选）。一格在第一个文件夹里找不到，
# 就按顺序找备选文件夹；都找不到就留空。每格标题后自动加上那一轮的桥接版本（从 game.log 读；原版那轮没有桥接，不加）。
# 四列排成 2×2，其余并排一行。
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import os
import re
import sys

from PIL import Image, ImageDraw, ImageFont

# (对比图名, [各轮可能的文件名，按顺序找第一个存在的])
SHOTS = [
    ("民宿_白天_正面", ["c1_minshuku_cmp_Daytime_front", "03_minshuku_Daytime_front"]),
    ("民宿_白天_侧面", ["c1_minshuku_cmp_Daytime_left", "03_minshuku_Daytime_left"]),
    ("民宿_夜_正面", ["c1_minshuku_cmp_Night_front", "n1_minshuku_night_front", "89_minshuku_night_front", "03_minshuku_Night_front"]),
    ("民宿_夜_侧面", ["c1_minshuku_cmp_Night_left", "n1_minshuku_night_left", "89_minshuku_night_left", "03_minshuku_Night_left"]),
    ("泳池_白天_正面", ["c2_pool_cmp_Daytime_front", "04_pool_Daytime_front"]),
    ("泳池_白天_侧面", ["c2_pool_cmp_Daytime_left", "04_pool_Daytime_left"]),
    ("泳池_夜_正面", ["c2_pool_cmp_Night_front", "n2_pool_night_front", "88_pool_night_front", "04_pool_Night_front"]),
    ("泳池_夜_侧面", ["c2_pool_cmp_Night_left", "n2_pool_night_left", "88_pool_night_left", "04_pool_Night_left"]),
    ("自由H_中午_正面", ["c3_freeh_noon_cmp_default", "01b_freeh_vulpisfoglia_noon_default"]),
    ("自由H_中午_侧面", ["c3_freeh_noon_cmp_left", "c3_freeh_noon_cmp_ringL", "01b_freeh_vulpisfoglia_noon_ringL"]),
    ("自由H_夜_正面", ["c4_freeh_night_cmp_default", "01_freeh_vulpisfoglia_default"]),
    ("自由H_夜_侧面", ["c4_freeh_night_cmp_left", "c4_freeh_night_cmp_ringL", "01_freeh_vulpisfoglia_ringL"]),
]

W, H = 1280, 720
TITLE = 50


def font(size):
    for f in (kks_paths.font(r'msyh.ttc'), kks_paths.font(r'simhei.ttf')):
        if os.path.exists(f):
            return ImageFont.truetype(f, size)
    return ImageFont.load_default()


VERSIONS = {}


def version(folder):
    # the bridge version that run loaded (BepInEx: "Loading [KKS RT Bridge (test) 0.9.55]"); "" without the bridge
    if folder not in VERSIONS:
        v = ""
        log = os.path.join(folder, "game.log")
        if os.path.exists(log):
            with open(log, encoding="utf-8", errors="replace") as f:
                for line in f:
                    m = re.search(r"Loading \[KKS RT Bridge[^\]]*?(\d+\.\d+\.\d+)\]", line)
                    if m:
                        v = m.group(1)
                        break
        VERSIONS[folder] = v
    return VERSIONS[folder]


def find(folders, prefixes):
    for folder in folders:
        for p in prefixes:
            path = os.path.join(folder, p + ".png")
            if os.path.exists(path):
                return path, folder
    return None, None


def main(out, columns, full=False):
    # 2026-11-01: --full: each tile at the renders' own 3840 x 2160 (the composite as the original pictures); a title may
    # hold several lines (a line break in it: what each column changed)
    os.makedirs(out, exist_ok=True)
    w, h = (3840, 2160) if full else (W, H)
    s = w / W
    big, small = font(int(30 * s)), font(int(26 * s))
    line = int(40 * s)
    lines = max(len(t.split("\n")) for t, _ in columns)
    title_h = int(10 * s) + line * lines
    grid = len(columns) == 4
    made = 0
    for name, prefixes in SHOTS:
        tiles = []
        for title, folders in columns:
            path, folder = find(folders, prefixes)
            tile = Image.new("RGB", (w, h + title_h), (24, 24, 24))
            label = title.split("\n")
            if path:
                tile.paste(Image.open(path).convert("RGB").resize((w, h), Image.LANCZOS), (0, title_h))
                v = version(folder)
                if v:
                    label[0] += "  ·  " + v
            else:
                label[0] += "（这一轮没有这张）"
            d = ImageDraw.Draw(tile)
            for k, text in enumerate(label):
                d.text((int(14 * s), int(6 * s) + k * line), text, font=big, fill=(255, 255, 255))
            tiles.append((tile, path is not None))
        if not any(found for _, found in tiles):
            continue
        cols = 2 if grid else len(tiles)
        rows = (len(tiles) + cols - 1) // cols
        foot = int(44 * s)
        sheet = Image.new("RGB", (w * cols, (h + title_h) * rows + foot), (16, 16, 16))
        for i, (tile, _) in enumerate(tiles):
            sheet.paste(tile, ((i % cols) * w, (i // cols) * (h + title_h)))
        ImageDraw.Draw(sheet).text((int(14 * s), (h + title_h) * rows + int(6 * s)), name.replace("_", " "), font=small, fill=(200, 200, 200))
        if full:
            sheet.save(os.path.join(out, name + ".jpg"), quality=95, subsampling=0)
        else:
            sheet.save(os.path.join(out, name + ".jpg"), quality=88)
        made += 1
    print("sheets:", made, "->", out)


if __name__ == "__main__":
    args = [a for a in sys.argv[1:] if a != "--full"]
    cols = []
    for arg in args[1:]:
        title, folders = arg.split("=", 1)
        cols.append((title, [f for f in folders.split("|") if f]))
    main(args[0], cols, "--full" in sys.argv[1:])
