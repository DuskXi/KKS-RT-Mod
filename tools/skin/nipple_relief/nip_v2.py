# nip_v2.py outprefix dir [ids...]: the current relief against v2 for every nipple_<id>_*.png: per overlay the overlay, current
# lit from the left and the right, v2 lit from the left and the right. v2 (general, per overlay):
#   1 the colour as the game shows it: masked overlays (_tex1mask: the game's own, cw_t_nip_*) R x tint, G their gloss mask (glint)
#   2 alpha is how much it paints, not depth: luminance unpremultiplied, filled under no paint (normalised convolution); holes in
#     the paint narrower than ~2.5 mm (Montgomery's tubercles) up by a white top-hat of (1 - alpha), as the current reads them
#   3 painted glints (paint whiter than its ring's median) filled from around
#   4 on the nipple itself the painter's light (its first harmonic round the centre, along one axis) removed
#   5 dark = down against the mean around (0.03 / 0.06 of its coordinates), the mean over painted, unglinted texels only
import sys, glob, os, numpy as np
from PIL import Image, ImageDraw
from scipy import ndimage
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from nip_relief import load, shader_height, shade, to_img

LUM = np.array([0.2126, 0.7152, 0.0722])
TINT = np.array([0.934, 0.682, 0.682])

def normconv(x, w, sig):
    return ndimage.gaussian_filter(x * w, sig) / np.maximum(ndimage.gaussian_filter(w, sig), 1e-5)

def disk(rpx):
    r = int(np.ceil(rpx)); y, x = np.mgrid[-r:r + 1, -r:r + 1]
    return (x * x + y * y) <= rpx * rpx

def v2(rgb, alpha, masked, size):
    yy, xx = (np.mgrid[0:size, 0:size] + 0.5) / size - 0.5
    r = np.hypot(xx, yy); th = np.arctan2(yy, xx)
    head = 1.0 - np.clip((r - 0.05) / 0.04, 0, 1)
    if masked:
        # as the game shows it with _tex1mask 1 (the body material's, every type): R x the colour; G is how much the gloss
        # slider whitens it - a glint where G stands out above its ring's usual G for that R (a grey overlay has G = R everywhere)
        c = rgb[..., 0:1] * TINT
        ratio = rgb[..., 1] / np.maximum(rgb[..., 0], 0.05)
        nb = 64; rb0 = np.clip((np.hypot(*((np.mgrid[0:size, 0:size] + 0.5) / size - 0.5)) / 0.5 * nb).astype(int), 0, nb - 1)
        pm = alpha > 0.3
        med = np.array([np.median(ratio[(rb0 == b) & pm]) if ((rb0 == b) & pm).sum() > 8 else 1.0 for b in range(nb)])
        med = ndimage.gaussian_filter1d(med, 1.5)
        glint0 = np.clip((ratio - med[rb0] * 1.25 - 0.05) / 0.2, 0, 1) * np.clip((rgb[..., 1] - 0.15) / 0.2, 0, 1)
    else:
        c = rgb * TINT; glint0 = np.zeros_like(alpha)
    L = c @ LUM
    L = ndimage.gaussian_filter(L, 0.5 * size / 512)  # compression blocks (a 512 source)
    paint = np.clip((alpha - 0.05) / 0.25, 0, 1)
    Lf = paint * L + (1 - paint) * normconv(L, paint, size * 0.01)
    # 3: glints: paint brighter than its ring's median by a quarter or more (white or coloured: a yellow glint on pink is no whiter
    #    by its least channel), or whiter by its least channel; masked overlays: their gloss mask (G) only
    nb = 64; rb = np.clip((r / 0.5 * nb).astype(int), 0, nb - 1)
    white = c.min(-1)
    medL = np.zeros(nb); medW = np.zeros(nb)
    for b in range(nb):
        m = (rb == b) & (paint > 0.5)
        if m.sum() > 8:
            medL[b] = np.median(L[m]); medW[b] = np.median(white[m])
    medL = ndimage.gaussian_filter1d(medL, 1.5); medW = ndimage.gaussian_filter1d(medW, 1.5)
    bright = np.clip((L / np.maximum(medL[rb], 1e-3) - 1.25) / 0.15, 0, 1)
    whiter = np.clip((white - medW[rb] - 0.04) / 0.08, 0, 1)
    glint = glint0 if masked else np.maximum(bright, whiter) * (paint > 0.3)
    glint = ndimage.grey_dilation(glint, footprint=disk(size * 0.006))
    keep = paint * (1 - glint) + 1e-4
    Lg = (1 - glint) * Lf + glint * normconv(Lf, keep, size * 0.012)
    # 4: the painter's light on the nipple: its first harmonic, one axis for the whole nipple, per ring smoothed
    hb = 24; inner = r < 0.11; rbh = np.clip((r / 0.11 * hb).astype(int), 0, hb - 1)
    w = keep * inner
    c1 = (w * Lg * np.cos(th)).sum(); s1 = (w * Lg * np.sin(th)).sum(); phi = np.arctan2(s1, c1)
    ck = np.cos(th - phi)
    num = ndimage.sum(w * Lg * ck, rbh, range(hb)); den = ndimage.sum(w * ck * ck, rbh, range(hb))
    a1 = ndimage.gaussian_filter1d(num / np.maximum(den, 1e-6), 2.0)
    Lh = Lg  # step 4 (the painter's light) left out: swirls and rings, little light left in R
    # 5: dark = down against the mean around
    mean = np.where(head > 0.5, normconv(Lh, keep, size * 0.06 * 0.5), normconv(Lh, keep, size * 0.03 * 0.5))
    h = (Lh - mean)  # bright up, dark down (luminance, not ink)
    # 2: holes in the paint (tubercles): up
    holes = (1 - alpha) - ndimage.grey_opening(1 - alpha, footprint=disk(size * 0.012))
    h += holes * (1 - np.clip(normconv(L, paint, size * 0.03), 0, 1)) * (paint > 0.0)
    # 6: none along the paint's outer edge: an outline or a shadow painted round the areola's border is no groove (holes
    #    closed first: a tubercle is inside the areola, not its edge)
    closed = ndimage.grey_closing(paint, footprint=disk(size * 0.015))
    interior = np.clip((ndimage.gaussian_filter(closed, size * 0.008) - 0.55) / 0.35, 0, 1)
    return calibrate(h * interior, r, paint) * np.clip(alpha * 1.5, 0, 1)

def calibrate(h, r, paint):
    hd = np.abs(h[(r < 0.07)]); ar = np.abs(h[(r > 0.09) & (r < 0.35) & (paint > 0.5)])
    kh = 0.0010 / max(np.percentile(hd, 95), 1e-6) if hd.size else 0.0
    ka = 0.00008 / max(np.percentile(ar, 95), 1e-6) if ar.size else 0.0
    w = np.clip((0.09 - r) / 0.04, 0, 1)
    return h * (w * kh + (1 - w) * ka)

if __name__ == "__main__":
    out, folder = sys.argv[1], sys.argv[2]; want = set(sys.argv[3:])
    files = sorted(glob.glob(os.path.join(folder, "nipple_*.png")), key=lambda f: int(os.path.basename(f).split("_")[1]))
    if want:
        files = [f for f in files if os.path.basename(f).split("_")[1] in want]
    T = 230; size = 512; cols = 2; per = 8
    def crop(img, half=0.22):
        a = int((0.5 - half) * size); b = int((0.5 + half) * size)
        return img.crop((a, a, b, b)).resize((T, T), Image.LANCZOS)
    for p in range(0, len(files), per):
        page = files[p:p + per]; rows = (len(page) + cols - 1) // cols
        sheet = Image.new("RGB", (cols * 5 * T + 10, rows * (T + 14)), (25, 25, 25)); d = ImageDraw.Draw(sheet)
        for k, f in enumerate(page):
            rgb, alpha = load(f, size)
            masked = True  # _tex1mask 1 on the body material (the game shows R only, every type)
            _, _, h0, rr = shader_height(rgb, alpha, size)
            h0 = calibrate(h0, rr, np.clip((alpha - 0.05) / 0.25, 0, 1))
            h1 = v2(rgb, alpha, masked, size)
            over = np.clip(rgb ** (1 / 2.2), 0, 1) * alpha[..., None] + 0.5 * (1 - alpha[..., None])
            tiles = [Image.fromarray((over * 255).astype(np.uint8))]
            for h in (h0, h1):
                sc = size / 0.13  # height (m) per texel (m)
                tiles += [to_img(shade(h, size, (-1, 0, 1), sc), 0, 1), to_img(shade(h, size, (1, 0, 1), sc), 0, 1)]
            x, y = (k % cols) * (5 * T + 10), (k // cols) * (T + 14)
            for j, t in enumerate(tiles):
                sheet.paste(crop(t).convert("RGB"), (x + j * T, y + 14))
            d.text((x + 2, y + 1), os.path.basename(f)[7:40] + "   now L | R   v2 L | R", fill=(255, 255, 0))
        sheet.save("%s_%02d.jpg" % (out, p // per), quality=88)
    print(len(files))
