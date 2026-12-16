"""Pictures for judging HDR by eye: one linear picture in nits (Rec.709 primaries; colours outside them go negative) written as a
pair - an HDR JPEG XR (scRGB half floats, 1.0 = 80 nits: what Windows' HDR screenshots are, Photos shows its real brightness) and
an SDR PNG (clipped at the white given, sRGB). An automated check sees both only as plain RGB: the verdict is the eye's, on an HDR display.

    python tools/hdr/hdr_files.py card [--white 203] [--peak 455] [--out renders/hdr_review/00_测试卡]
    python tools/hdr/hdr_files.py peak       find the display's real peak by eye
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import os
import subprocess
import tempfile

import numpy as np
from PIL import Image, ImageDraw, ImageFont

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
JXR = os.path.join(ROOT, 'obj', 'hdr', 'jxr.exe')

# ITU-R BT.2087 (Rec.709 to Rec.2020, linear light); Display P3 to Rec.709 from the primaries (SMPTE EG 432-1, D65)
REC709_TO_2020 = np.array([[0.6274, 0.3293, 0.0433], [0.0691, 0.9195, 0.0114], [0.0164, 0.0880, 0.8956]])
P3_TO_REC709 = np.array([[1.2249, -0.2247, 0.0], [-0.0420, 1.0419, 0.0], [-0.0197, -0.0786, 1.0979]])


def pq_encode(nits):
    """SMPTE ST 2084's inverse EOTF: nits to the 0..1 signal"""
    m1, m2, c1, c2, c3 = 2610 / 16384, 2523 / 32, 3424 / 4096, 2413 / 128, 2392 / 128
    y = np.clip(np.asarray(nits, np.float64) / 10000.0, 0, 1) ** m1
    return ((c1 + c2 * y) / (1 + c3 * y)) ** m2


def pq_decode(signal):
    m1, m2, c1, c2, c3 = 2610 / 16384, 2523 / 32, 3424 / 4096, 2413 / 128, 2392 / 128
    e = np.clip(np.asarray(signal, np.float64), 0, 1) ** (1 / m2)
    return 10000.0 * (np.maximum(e - c1, 0) / (c2 - c3 * e)) ** (1 / m1)


def srgb_encode(x):
    x = np.clip(x, 0, 1)
    return np.where(x <= 0.0031308, 12.92 * x, 1.055 * np.maximum(x, 1e-12) ** (1 / 2.4) - 0.055)


def _raw(path, half):
    with open(path, 'wb') as f:
        np.array([half.shape[1], half.shape[0]], np.uint32).tofile(f)
        half.tofile(f)


def write_jxr(nits, path):
    """the HDR picture; read back and compared (raises when a value came back changed)"""
    h, w = nits.shape[:2]
    half = np.ones((h, w, 4), np.float16)
    half[..., :3] = nits / 80.0
    with tempfile.TemporaryDirectory() as d:
        a, b = os.path.join(d, 'a.raw'), os.path.join(d, 'b.raw')
        _raw(a, half)
        subprocess.check_call([JXR, 'write', a, path])
        subprocess.check_call([JXR, 'read', path, b])
        back = np.fromfile(b, np.float16, offset=8).reshape(h, w, 4)
    worst = float(np.abs(back[..., :3].astype(np.float64) - half[..., :3]).max() * 80)
    if worst > 0.5:
        raise RuntimeError('the JPEG XR changed the picture by up to %.2f nits' % worst)
    return worst


def write_png(nits, path, white):
    Image.fromarray((srgb_encode(nits / white) * 255 + 0.5).astype(np.uint8)).save(path)


def write_pair(nits, stem, white):
    os.makedirs(os.path.dirname(stem), exist_ok=True)
    worst = write_jxr(nits, stem + '_HDR.jxr')
    write_png(nits, stem + '_SDR.png', white)
    return worst


def card(white, peak):
    w, h = 2560, 1440
    img = np.full((h, w, 3), 2.0)
    labels = []
    steps = [80, 203, 296, 400, 455, 600, 1000]
    for i, n in enumerate(steps):
        x = 80 + i * 345
        img[110:380, x:x + 310] = n
        labels.append((x, 390, '%d 尼特' % n))
    ramp = pq_decode(np.linspace(pq_encode(1.0), pq_encode(1000.0), w - 160))
    img[500:640, 80:w - 80] = ramp[None, :, None]
    for n in (10, 100, white, peak):
        x = 80 + int((pq_encode(n) - pq_encode(1.0)) / (pq_encode(1000.0) - pq_encode(1.0)) * (w - 160))
        img[640:665, x - 2:x + 2] = 200
        labels.append((x - 40, 668, '%d' % n))
    prim = np.array([[1, 0, 0], [0, 1, 0], [0, 0, 1], [0, 1, 1], [1, 0, 1], [1, 1, 0]], float)
    for i, p in enumerate(prim):
        x = 80 + i * 400
        img[790:900, x:x + 360] = p * white
        img[900:1010, x:x + 360] = (P3_TO_REC709 @ p) * white
    # small lights on black: each disc the same size, the left half at the SDR white, the right half at the display's peak
    yy, xx = np.mgrid[0:h, 0:w]
    img[1110:1400, 80:w - 80] = 0.02
    for i in range(8):
        cx = 260 + i * 290
        disc = (xx - cx) ** 2 + (yy - 1255) ** 2 < 70 ** 2
        img[disc & (xx < cx - 4)] = white
        img[disc & (xx > cx + 4)] = peak
    text = Image.new('L', (w, h), 0)
    draw = ImageDraw.Draw(text)
    font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 30)
    labels += [(80, 50, '1 亮度台阶：HDR 图里每一块都应比前一块亮，直到显示器峰值（约 %d）为止；SDR 图里到 %d 以后全一样' % (peak, white)),
               (80, 450, '2 连续亮度 1 → 1000 尼特（下方刻度为尼特）'),
               (80, 740, '3 颜色：每格上半 Rec.709（SDR 的最鲜艳），下半 P3；HDR 图里下半应更鲜艳，SDR 图里上下一样'),
               (80, 1060, '4 小光点：左半 = SDR 白 %d，右半 = 峰值 %d；HDR 图里右半明显更亮，SDR 图里左右一样' % (white, peak))]
    for x, y, s in labels:
        draw.text((x, y), s, font=font, fill=255)
    a = np.asarray(text, np.float64)[..., None] / 255
    return img * (1 - a) + 120.0 * a


def peak_card():
    """find the display's real peak (what it reports is its EDID's word): each cell a 10000-nit square with a smaller one of
    the level named inside. The lowest level whose inner square cannot be told from its surround is the peak: above it the
    display clips. Small bright area in all (an OLED dims as more of the screen lights up). HDR only: no SDR pair"""
    w, h = 2560, 1440
    img = np.zeros((h, w, 3))
    text = Image.new('L', (w, h), 0)
    draw = ImageDraw.Draw(text)
    font = ImageFont.truetype(kks_paths.font(r'msyh.ttc'), 30)
    draw.text((80, 50), '找真实峰值：每格是一个很亮的方块，中间藏着一个标注亮度的小方块。\n'
                        '从左上往右下看，第一个“看不出中间有小方块”的数字，就是这台显示器在当前模式下的峰值。', font=font, fill=255)
    for i, n in enumerate([300, 400, 450, 500, 600, 700, 800, 900, 1000, 1100, 1200, 1300, 1500, 2000, 4000]):
        x, y = 260 + (i % 5) * 460, 300 + (i // 5) * 360
        img[y:y + 140, x:x + 140] = 10000.0
        img[y + 40:y + 100, x + 40:x + 100] = n
        draw.text((x + 25, y + 160), str(n), font=font, fill=255)
    a = np.asarray(text, np.float64)[..., None] / 255
    return img * (1 - a) + 80.0 * a


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('what', choices=['card', 'peak'])
    ap.add_argument('--white', type=float, default=203)
    ap.add_argument('--peak', type=float, default=455)
    ap.add_argument('--out', default=os.path.join(ROOT, 'renders', 'hdr_review', '00_测试卡'))
    a = ap.parse_args()
    if a.what == 'peak':
        path = os.path.join(ROOT, 'renders', 'hdr_review', '01_找真实峰值_HDR.jxr')
        os.makedirs(os.path.dirname(path), exist_ok=True)
        print('读回最大误差 %.4f 尼特：%s' % (write_jxr(peak_card(), path), path))
        raise SystemExit
    print('读回最大误差 %.4f 尼特：%s_HDR.jxr / _SDR.png' % (write_pair(card(a.white, a.peak), a.out, a.white), a.out))
