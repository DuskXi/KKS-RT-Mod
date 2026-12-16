# nip_relief.py out.png overlay1.png [overlay2.png ...]
# Offline look at the nipple relief algorithm (KKPNormals.cginc KKSU_NippleRelief, NippleContrast.cs) on dumped overlays:
# per overlay a row: the overlay, the ink as the shader reads it (alpha x (1 - min(lum, most))), the height it makes (ink high-passed
# against its mean 0.03 / 0.06 around), and that height lit from four sides (left, right, top, bottom; 45 deg up). Painted light
# shows as relief that turns with the painter's light, not with ours: the same bump lit from opposite sides should mirror.
import sys, numpy as np
from PIL import Image, ImageDraw
from scipy import ndimage

def srgb_to_linear(c):
    return np.where(c <= 0.04045, c / 12.92, ((c + 0.055) / 1.055) ** 2.4)

def load(path, size=512):
    im = Image.open(path).convert("RGBA").resize((size, size), Image.LANCZOS)
    a = np.asarray(im).astype(np.float32) / 255.0
    rgb = srgb_to_linear(a[..., :3]); alpha = a[..., 3]
    return rgb, alpha

def box_mean(img, w, radius_uv, size):
    # the shader's mip-level box mean at a distance: here a Gaussian of that scale, alpha-weighted
    sig = radius_uv * size * 0.5
    num = ndimage.gaussian_filter(img * w, sig); den = ndimage.gaussian_filter(w, sig)
    return num / np.maximum(den, 1e-4)

def shader_height(rgb, alpha, size):
    lum = rgb @ np.array([0.2126, 0.7152, 0.0722])
    yy, xx = np.mgrid[0:size, 0:size] / size - 0.5
    r = np.hypot(xx, yy)
    head = 1.0 - np.clip((r - 0.05) / 0.04, 0, 1)
    most = box_mean(lum, alpha, 0.03, size) + 0.02
    ink = alpha * (1.0 - np.minimum(lum, most))
    around = np.where(head > 0.5, box_mean(ink, np.ones_like(ink), 0.06, size), box_mean(ink, np.ones_like(ink), 0.03, size))
    hp = ink - around
    depth = np.where(head > 0.5, 1.0, 0.3)  # relative: nipple vs areola weight (NippleContrast normalises each)
    return lum, ink, -hp * depth, r

def shade(h, size, light, scale):
    gy, gx = np.gradient(h * scale)
    n = np.stack([-gx, -gy, np.ones_like(h)], -1); n /= np.linalg.norm(n, axis=-1, keepdims=True)
    l = np.array(light, np.float32); l /= np.linalg.norm(l)
    return np.clip(n @ l, 0, 1)

def to_img(x, lo=None, hi=None):
    lo = np.percentile(x, 1) if lo is None else lo; hi = np.percentile(x, 99) if hi is None else hi
    return Image.fromarray((np.clip((x - lo) / max(hi - lo, 1e-6), 0, 1) * 255).astype(np.uint8))

def crop(img, size, half=0.2):
    a = int((0.5 - half) * size); b = int((0.5 + half) * size)
    return img.crop((a, a, b, b)).resize((300, 300), Image.LANCZOS)

if __name__ == "__main__":
    out = sys.argv[1]; files = sys.argv[2:]; size = 512
    rows = []
    for f in files:
        rgb, alpha = load(f, size)
        lum, ink, h, r = shader_height(rgb, alpha, size)
        tiles = [Image.fromarray((np.clip(rgb ** (1 / 2.2), 0, 1) * 255).astype(np.uint8)), to_img(ink), to_img(h)]
        scale = 40.0 / max(np.percentile(np.abs(np.gradient(h)[0]), 99), 1e-6) * 0.02
        for L in [(-1, 0, 1), (1, 0, 1), (0, -1, 1), (0, 1, 1)]:
            tiles.append(to_img(shade(h, size, L, scale), 0, 1))
        rows.append((f.replace("\\", "/").split("/")[-1], [crop(t, size) for t in tiles]))
    W = 300 * 7; sheet = Image.new("RGB", (W, len(rows) * 318), (20, 20, 20)); d = ImageDraw.Draw(sheet)
    for k, (name, tiles) in enumerate(rows):
        for j, t in enumerate(tiles):
            sheet.paste(t.convert("RGB"), (j * 300, k * 318 + 18))
        d.text((4, k * 318 + 3), name + "   | overlay | ink | height | lit from left | right | top | bottom", fill=(255, 255, 0))
    sheet.save(out); print(out, sheet.size)

