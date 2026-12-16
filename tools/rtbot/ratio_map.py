# Where the hybrid's picture is brighter or darker than the reference path tracer's (0.10.28), same view and exposure:
#   python -I ratio_map.py <hybrid.png> <reference.png> <out.jpg> [width]
# Both blurred (the reference's grain out), then log2 of their luminance ratio drawn over the hybrid in grey: red the hybrid
# brighter, blue darker, full colour at one stop. The characters always differ (the rays' materials, not their toon
# shading): read the room. Prints the share of the picture more than half a stop off each way and the median ratio.
import sys
import numpy as np
from PIL import Image, ImageFilter

hyb_path, ref_path, out_path = sys.argv[1:4]
width = int(sys.argv[4]) if len(sys.argv) > 4 else 1280
h_img, r_img = Image.open(hyb_path).convert('RGB'), Image.open(ref_path).convert('RGB')


def luma(im, blur):
    a = np.asarray(im.filter(ImageFilter.GaussianBlur(blur)), dtype=np.float32)
    return a @ np.array([0.2126, 0.7152, 0.0722], dtype=np.float32)


blur = max(h_img.width / 640.0, 2.0)
lh, lr = luma(h_img, blur), luma(r_img, blur)
ratio = np.log2((lh + 3.0) / (lr + 3.0))
valid = (lh > 4) | (lr > 4)  # not both black
grey = np.asarray(h_img.convert('L'), dtype=np.float32) / 255.0 * 0.6 + 0.2
t = np.clip(ratio, -1.0, 1.0)
rgb = np.stack([grey, grey, grey], axis=-1)
red = np.clip(t, 0, 1)[..., None] * (np.array([1.0, 0.15, 0.1]) - rgb)
blue = np.clip(-t, 0, 1)[..., None] * (np.array([0.1, 0.35, 1.0]) - rgb)
rgb = np.where(valid[..., None], rgb + red + blue, rgb)
heat = Image.fromarray((np.clip(rgb, 0, 1) * 255).astype(np.uint8))
tiles = [im.resize((width, int(im.height * width / im.width)), Image.LANCZOS) for im in (h_img, r_img, heat)]
sheet = Image.new('RGB', (width * 3 + 16, tiles[0].height), (255, 255, 255))
for k, im in enumerate(tiles):
    sheet.paste(im, (k * (width + 8), 0))
sheet.save(out_path, quality=90)
v = ratio[valid]
print('%s: median %+.2f stops, hybrid brighter >0.5 stop %.0f %%, darker >0.5 stop %.0f %%' %
      (out_path.split('/')[-1], float(np.median(v)), float((v > 0.5).mean() * 100), float((v < -0.5).mean() * 100)))
