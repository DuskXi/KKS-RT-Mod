# KKS RT Bridge, 2026-11-13: test images for the card image decoder (native/ImageDecode.h), checked by
#   python test/image_cases.py obj/image_cases
#   bin/test/BridgeTest.exe bin/KKS_RTBridge/KKS_RTBridgeNative.dll --image obj/image_cases [threads] [repeats]
# Every PNG kind a card may hold (RGBA, RGB, grey, grey + alpha, palette with and without alpha, 1 - 16 bits, Adam7
# interlaced, every row filter), JPEGs, and images the decoder must refuse (WebP, CMYK JPEG, a colour key, broken files).
# Next to each image <name>.ref: "KKIR", width, height, tolerance (uint32 little-endian), then the reference pixels as RGBA8
# rows bottom-up (Texture2D.LoadRawTextureData's order): PIL's decode, or for 16-bit PNGs (PIL keeps 16-bit grey as I;16)
# the written values scaled to 8 bits. <name>.expect: the negative result the decoder must give instead ("negative": any).
import os
import struct
import sys
import zlib

import numpy as np
from PIL import Image

out = sys.argv[1] if len(sys.argv) > 1 else os.path.join(os.path.dirname(__file__), "..", "obj", "image_cases")
os.makedirs(out, exist_ok=True)
rng = np.random.default_rng(20261113)


def natural(w, h, channels):
    """Smooth shapes with fine noise, like a painted card texture (pure noise would not compress like one)."""
    y, x = np.mgrid[0:h, 0:w].astype(np.float32)
    planes = []
    for c in range(channels):
        f1, f2, ph = rng.uniform(2, 9), rng.uniform(2, 9), rng.uniform(0, 6.3)
        v = 0.5 + 0.25 * np.sin(x / w * f1 * 6.283 + ph) * np.cos(y / h * f2 * 6.283) + 0.2 * (x + y) / (w + h) - 0.1
        v += rng.normal(0, 0.02, (h, w)).astype(np.float32)
        planes.append(np.clip(v, 0, 1))
    return np.stack(planes, axis=-1)


def write_ref(name, rgba8, tolerance=0):
    h, w = rgba8.shape[:2]
    with open(os.path.join(out, name + ".ref"), "wb") as f:
        f.write(b"KKIR" + struct.pack("<III", w, h, tolerance))
        f.write(np.ascontiguousarray(rgba8[::-1]).astype(np.uint8).tobytes())


def write_expect(name, code):
    with open(os.path.join(out, name + ".expect"), "w") as f:
        f.write(str(code))


def pil_ref(path):
    return np.asarray(Image.open(path).convert("RGBA"))


# ---- a PNG writer of our own: every colour type and bit depth, Adam7, all five row filters (PIL writes none of 16-bit
# RGB, interlacing or chosen filters)
def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = np.abs(p - a), np.abs(p - b), np.abs(p - c)
    return np.where((pa <= pb) & (pa <= pc), a, np.where(pb <= pc, b, c))


def filter_rows(raw, bpp):
    """raw: (rows, bytes) uint8 -> each row with its filter byte, filters 0 - 4 in turn."""
    rows = []
    prev = np.zeros(raw.shape[1], np.int32)
    for i, row in enumerate(raw.astype(np.int32)):
        kind = i % 5
        left = np.concatenate([np.zeros(bpp, np.int32), row[:-bpp]])
        upleft = np.concatenate([np.zeros(bpp, np.int32), prev[:-bpp]])
        if kind == 0:
            f = row
        elif kind == 1:
            f = row - left
        elif kind == 2:
            f = row - prev
        elif kind == 3:
            f = row - (left + prev) // 2
        else:
            f = row - paeth(left, prev, upleft)
        rows.append(bytes([kind]) + (f & 0xFF).astype(np.uint8).tobytes())
        prev = row
    return b"".join(rows)


def pack(samples, depth):
    """samples: (h, w * channels) ints -> (h, bytes) for the bit depth (big-endian 16-bit, packed 1/2/4-bit)."""
    if depth == 16:
        return samples.astype(">u2").view(np.uint8).reshape(samples.shape[0], -1)
    if depth == 8:
        return samples.astype(np.uint8)
    per = 8 // depth
    h, n = samples.shape
    padded = np.zeros((h, (n + per - 1) // per * per), np.uint8)
    padded[:, :n] = samples
    padded = padded.reshape(h, -1, per)
    byte = np.zeros(padded.shape[:2], np.uint8)
    for k in range(per):
        byte |= (padded[:, :, k] << (8 - depth * (k + 1))).astype(np.uint8)
    return byte


def write_png(path, samples, colour_type, depth, interlace=False, palette=None, trns=None):
    """samples: (h, w, channels) ints in the bit depth's range."""
    h, w, ch = samples.shape
    bits_per_pixel = ch * depth
    bpp = max(1, bits_per_pixel // 8)

    def scan(img):
        if img.shape[0] == 0 or img.shape[1] == 0:
            return b""
        return filter_rows(pack(img.reshape(img.shape[0], -1), depth), bpp)

    if not interlace:
        data = scan(samples)
    else:
        passes = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
        data = b"".join(scan(samples[y0::dy, x0::dx]) for x0, y0, dx, dy in passes)

    def chunk(kind, body):
        return struct.pack(">I", len(body)) + kind + body + struct.pack(">I", zlib.crc32(kind + body) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, depth, colour_type, 0, 0, 1 if interlace else 0))
    if palette is not None:
        png += chunk(b"PLTE", bytes(np.asarray(palette, np.uint8).reshape(-1)))
    if trns is not None:
        png += chunk(b"tRNS", trns)
    png += chunk(b"IDAT", zlib.compress(data, 6)) + chunk(b"IEND", b"")
    with open(path, "wb") as f:
        f.write(png)


def case_png(name, samples, colour_type, depth, interlace=False, palette=None, trns=None, ref=None, tolerance=0):
    path = os.path.join(out, name + ".png")
    write_png(path, samples, colour_type, depth, interlace, palette, trns)
    pil = pil_ref(path)
    if ref is None:
        ref = pil
    write_ref(name, ref, tolerance)
    return path


W, H = 2048, 2048
small = (333, 217)  # odd sizes: partial Adam7 blocks, packed rows that end mid-byte

# 8-bit kinds at full size (the timing set) and small
for size, tag in (((W, H), ""), (small, "_small")):
    w, h = size
    rgba = (natural(w, h, 4) * 255 + 0.5).astype(np.uint8)
    rgba[..., 3] = np.where(rgba[..., 3] > 128, 255, rgba[..., 3])  # alpha: much of it opaque, some soft
    for il in (False, True):
        s = tag + ("_interlaced" if il else "")
        case_png("rgba8" + s, rgba, 6, 8, il)
        case_png("rgb8" + s, rgba[..., :3], 2, 8, il)
        case_png("grey8" + s, rgba[..., :1], 0, 8, il)
        case_png("greyalpha8" + s, rgba[..., [0, 3]], 4, 8, il)
    # a palette of 200 colours (and per-entry alpha), and low bit depths
    pal = rng.integers(0, 256, (200, 3))
    idx = (natural(w, h, 1)[..., 0] * 199).astype(np.int32)
    case_png("palette8" + tag, idx[..., None], 3, 8, palette=pal)
    case_png("palette8_alpha" + tag, idx[..., None], 3, 8, palette=pal, trns=bytes(rng.integers(0, 256, 150).astype(np.uint8)))
    case_png("palette8_alpha_interlaced" + tag, idx[..., None], 3, 8, True, palette=pal, trns=bytes(rng.integers(0, 256, 150).astype(np.uint8)))
    for depth in (1, 2, 4):
        n = 1 << depth
        case_png("palette%d%s" % (depth, tag), (idx[..., None] % n), 3, depth, palette=pal[:n])
        case_png("grey%d%s" % (depth, tag), (idx[..., None] % n), 0, depth)
    # 16-bit: reference scaled from the written values (round(v / 257); a decoder that takes the high byte is within 1)
    v16 = (natural(w, h, 4) * 65535 + 0.5).astype(np.uint16)
    def to8(a):
        return ((a.astype(np.uint32) * 255 + 32767) // 65535).astype(np.uint8)
    full = np.concatenate([to8(v16[..., :3]), to8(v16[..., 3:4])], axis=-1)
    case_png("rgba16" + tag, v16, 6, 16, ref=full, tolerance=1)
    opaque = full.copy(); opaque[..., 3] = 255
    case_png("rgb16" + tag, v16[..., :3], 2, 16, ref=opaque, tolerance=1)
    case_png("rgb16_interlaced" + tag, v16[..., :3], 2, 16, True, ref=opaque, tolerance=1)
    g = np.repeat(to8(v16[..., :1]), 3, axis=-1)
    case_png("grey16" + tag, v16[..., :1], 0, 16, ref=np.concatenate([g, np.full((h, w, 1), 255, np.uint8)], axis=-1), tolerance=1)
    ga = np.concatenate([g, to8(v16[..., 3:4])], axis=-1)
    case_png("greyalpha16" + tag, v16[..., [0, 3]], 4, 16, ref=ga, tolerance=1)

    # PIL's own PNG writer (its filters and compression), RGBA and RGB
    Image.fromarray(rgba).save(os.path.join(out, "pil_rgba" + tag + ".png"))
    write_ref("pil_rgba" + tag, pil_ref(os.path.join(out, "pil_rgba" + tag + ".png")))

    # JPEGs: another decoder's rounding and chroma upsampling: compared with a tolerance, the differences reported
    for sub, q, prog, name in ((2, 92, False, "jpeg420"), (0, 95, False, "jpeg444"), (2, 90, True, "jpeg_progressive")):
        p = os.path.join(out, name + tag + ".jpg")
        Image.fromarray(rgba[..., :3]).save(p, quality=q, subsampling=sub, progressive=prog)
        write_ref(name + tag, pil_ref(p), tolerance=16)
    p = os.path.join(out, "jpeg_grey" + tag + ".jpg")
    Image.fromarray(rgba[..., 0]).save(p, quality=92)
    write_ref("jpeg_grey" + tag, pil_ref(p), tolerance=16)

# what the decoder leaves to Material Editor (ImageDecode.h Result)
w, h = small
rgba = (natural(w, h, 4) * 255 + 0.5).astype(np.uint8)
Image.fromarray(rgba).save(os.path.join(out, "refuse_webp.webp"), lossless=True); write_expect("refuse_webp", -5)
Image.fromarray(rgba[..., :3]).convert("CMYK").save(os.path.join(out, "refuse_cmyk.jpg"), quality=92); write_expect("refuse_cmyk", -6)
write_png(os.path.join(out, "refuse_key_rgb.png"), rgba[..., :3], 2, 8, trns=struct.pack(">HHH", *[int(c) for c in rgba[5, 7, :3]]))
write_expect("refuse_key_rgb", -6)
write_png(os.path.join(out, "refuse_key_grey.png"), rgba[..., :1], 0, 8, trns=struct.pack(">H", int(rgba[5, 7, 0])))
write_expect("refuse_key_grey", -6)
Image.fromarray(rgba).save(os.path.join(out, "refuse_bmp.bmp")); write_expect("refuse_bmp", -5)
good = open(os.path.join(out, "rgba8_small.png"), "rb").read()
jpg = open(os.path.join(out, "jpeg420_small.jpg"), "rb").read()
bad = bytearray(good)
bad[200:4000] = bytes(rng.integers(0, 256, 3800).astype(np.uint8))
# broken PNGs: any negative result will do (ImageDecode.h's CheckPng or WIC finds the damage), only no crash
for name, data in (("broken_truncated_png.png", good[: len(good) // 2]), ("broken_garbage_png.png", bytes(bad)),
                   ("broken_header_png.png", good[:40]), ("broken_signature_only.png", good[:8])):
    with open(os.path.join(out, name), "wb") as f:
        f.write(data)
    write_expect(os.path.splitext(name)[0], "negative")
# a cut-off JPEG is only a warning to libjpeg (the rest of the picture grey): WIC does the same, compared with PIL's
# libjpeg-turbo decode of it
from PIL import ImageFile
ImageFile.LOAD_TRUNCATED_IMAGES = True
with open(os.path.join(out, "broken_truncated_jpg.jpg"), "wb") as f:
    f.write(jpg[: len(jpg) // 3])
write_ref("broken_truncated_jpg", pil_ref(os.path.join(out, "broken_truncated_jpg.jpg")), tolerance=16)
print("cases in", os.path.abspath(out), len([n for n in os.listdir(out) if n.endswith((".ref", ".expect"))]))
