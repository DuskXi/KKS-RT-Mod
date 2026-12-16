"""The output layer's back buffer, read back (native HdrLayer.h Dump: width, height, 10:10:10:2 pixels), against what it should
hold. A screenshot cannot show HDR: these are the numbers that went to the display.

    python tools/hdr/check_layer.py pattern <dump>                    the test pattern ([HDR] Debug HDR picture = 1)
    python tools/hdr/check_layer.py picture <dump> <screenshot.png> --white 203    the SDR picture at the paper white
"""
import argparse
import sys

import numpy as np

from hdr_files import P3_TO_REC709, REC709_TO_2020, pq_decode, pq_encode

GREYS = [0, 0.1, 1, 5, 10, 26, 80, 100, 203, 296, 400, 600, 1000, 1200, 4000, 10000]


def read(path):
    w, h = np.fromfile(path, np.uint32, 2)
    p = np.fromfile(path, np.uint32, offset=8).reshape(h, w)
    return np.stack([p & 1023, (p >> 10) & 1023, (p >> 20) & 1023], -1).astype(np.int32)


def pattern(codes):
    h, w = codes.shape[:2]
    worst = 0.0
    for y in range(4):
        for x in range(8):
            cell = codes[int((y + 0.3) * h / 4):int((y + 0.7) * h / 4), int((x + 0.3) * w / 8):int((x + 0.7) * w / 8)].reshape(-1, 3)
            if y < 2:
                name, rgb = '%g 尼特' % GREYS[y * 8 + x], np.full(3, GREYS[y * 8 + x], float)
            else:
                rgb = np.array([(x >> 2) & 1, (x >> 1) & 1, x & 1], float)
                name = ('Rec.709 ' if y == 2 else 'P3 ') + '黑蓝绿青红品黄白'[x]
                rgb = 203 * (rgb if y == 2 else P3_TO_REC709 @ rgb)
            want = pq_encode(np.maximum(REC709_TO_2020 @ rgb, 0)) * 1023
            off = float(np.abs(cell - want).max())
            worst = max(worst, off)
            print('%-12s 读回 %-18s 应为 %-24s 最大差 %.2f%s' % (name, cell[0], want.round(1), off, '' if off <= 1 else '  <-- 不对'))
    print('测试图案：32 格，最大差 %.2f 个 10 位码值，%s' % (worst, '通过' if worst <= 1.0 else '不通过'))
    return worst <= 1.0


def picture(codes, shot, white):
    from PIL import Image
    s = np.asarray(Image.open(shot).convert('RGB'), np.float64) / 255
    if s.shape != codes.shape:
        sys.exit('大小不同：%s 和 %s' % (s.shape, codes.shape))
    linear = np.where(s <= 0.04045, s / 12.92, ((s + 0.055) / 1.055) ** 2.4)
    want = pq_encode(np.maximum(linear @ REC709_TO_2020.T, 0) * white) * 1023
    up, down = np.abs(codes - want), np.abs(codes[::-1] - want)
    print('和截图比（10 位码值）：同向 平均 %.2f，99%% %.1f；上下颠倒 平均 %.2f' % (up.mean(), np.percentile(up, 99), down.mean()))
    nits = pq_decode(codes / 1023.0)
    print('最亮 %.0f 尼特（纸白 %.0f）' % (nits.max(), white))
    return up.mean() < down.mean() and up.mean() < 3


if __name__ == '__main__':
    ap = argparse.ArgumentParser()
    ap.add_argument('what', choices=['pattern', 'picture'])
    ap.add_argument('dump')
    ap.add_argument('shot', nargs='?')
    ap.add_argument('--white', type=float, default=203)
    a = ap.parse_args()
    sys.exit(0 if (pattern(read(a.dump)) if a.what == 'pattern' else picture(read(a.dump), a.shot, a.white)) else 1)
