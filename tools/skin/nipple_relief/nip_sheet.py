# nip_sheet.py outprefix dir: contact sheets of every nipple_<id>_*.png in dir: per overlay the overlay over grey (centre 0.4 of it),
# the current relief (KKSU_NippleRelief as nip_relief.py) lit from the left and from the right. Painted light shows as relief
# that does not mirror between the two
import sys, glob, os, numpy as np
from PIL import Image, ImageDraw
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from nip_relief import load, shader_height, shade, to_img
out, folder = sys.argv[1], sys.argv[2]
files = sorted(glob.glob(os.path.join(folder, "nipple_*.png")), key=lambda f: int(os.path.basename(f).split("_")[1]))
T = 170; per_page = 24; cols = 4; size = 384
def crop(img, half):
    a = int((0.5 - half) * size); b = int((0.5 + half) * size)
    return img.crop((a, a, b, b)).resize((T, T), Image.LANCZOS)
pages = [files[i:i + per_page] for i in range(0, len(files), per_page)]
for p, page in enumerate(pages):
    rows = (len(page) + cols - 1) // cols
    sheet = Image.new("RGB", (cols * 3 * T, rows * (T + 14)), (25, 25, 25)); d = ImageDraw.Draw(sheet)
    for k, f in enumerate(page):
        rgb, alpha = load(f, size)
        _, _, h, _ = shader_height(rgb, alpha, size)
        over = (np.clip(rgb ** (1 / 2.2), 0, 1) * alpha[..., None] + 0.5 * (1 - alpha[..., None]))
        g = np.hypot(*np.gradient(h)); scale = 0.8 / max(np.percentile(g, 99), 1e-6)
        tiles = [Image.fromarray((over * 255).astype(np.uint8)), to_img(shade(h, size, (-1, 0, 1), scale), 0, 1), to_img(shade(h, size, (1, 0, 1), scale), 0, 1)]
        x, y = (k % cols) * 3 * T, (k // cols) * (T + 14)
        for j, t in enumerate(tiles):
            sheet.paste(crop(t, 0.22).convert("RGB"), (x + j * T, y + 14))
        d.text((x + 2, y + 1), os.path.basename(f)[7:42], fill=(255, 255, 0))
    sheet.save("%s_%02d.jpg" % (out, p), quality=88)
print(len(files), "overlays,", len(pages), "pages")
