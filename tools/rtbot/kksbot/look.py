"""Look metrics of a picture (no game needed): the numbers the look bench (scripts/look_bench.py, docs/bot/观感基准集.md) puts
side by side for our render, the game's own picture (vanilla), the card author's pictures and the reference videos.

    from kksbot.look import measure, METRICS
    m = measure('a.png')                                     # the whole picture's metrics
    m = measure('a.png', record=rec, locate=loc)             # + subject vs background and face / body skin, placed by the bot's
                                                             #   camera (the picture's record) and the character's bones (bot.locate)
    m = measure('ref.png', face_box=(x0, y0, x1, y1))        # + face skin inside a box (0 - 1 of the picture), for pictures the
                                                             #   bot did not take (an author's render, a video frame)

Definitions (2026-11-12, from the wallpaper comparison's statistics, docs/release/观感对比_壁纸视频.md, now reusable): the whole
picture is measured 960 pixels wide on its display values (sRGB 0 - 1); luma = Rec. 709 weights on the display values, luminance
Y = the same weights on linear values; Lab is CIE L*a*b* (D65) from sRGB. Faces and skin are measured at full size.
"""
import json
import math
import os

import numpy as np
from PIL import Image, ImageDraw

WIDTH = 960
# what docs/bot/API.md lists (gen_api.py)
PUBLIC = ('measure', 'whole_picture', 'skin_stats', 'subject_mask', 'face_patches', 'skin_patches', 'camera_of', 'project', 'overlay',
          'distance', 'verdict', 'percentiles')

# key: name (Chinese, as the reports show it), unit, format, tol = a change below it is noise (a re-render of the same scene
# moves by about this much), what it measures. The order is the report's.
METRICS = {
    'subject_bg': dict(name='主体−背景', unit='档', fmt='%+.2f', tol=0.2,
                       desc='log2(主体平均亮度 / 背景平均亮度)，线性亮度；主体 = 骨骼胶囊投影的人物轮廓，背景 = 轮廓外扩 4 % 画高以外。'
                            '需要 bot 的相机和骨骼，作者图和视频帧没有'),
    'centre_surround': dict(name='中心−四周', unit='档', fmt='%+.2f', tol=0.2,
                            desc='log2(中心椭圆平均亮度 / 外圈平均亮度)：中心 = 半轴为画宽、画高一半的椭圆内 1/4（d<0.25），外圈 = d>0.81。'
                                 '壁纸对比里的“中心比四周亮”，任何图都能算'),
    'p5': dict(name='亮度 5 %', unit='', fmt='%.3f', tol=0.01, desc='显示亮度（luma）的 5 % 分位'),
    'p50': dict(name='亮度中位数', unit='', fmt='%.3f', tol=0.03, desc='显示亮度的中位数'),
    'p95': dict(name='亮度 95 %', unit='', fmt='%.3f', tol=0.03, desc='显示亮度的 95 % 分位'),
    'black': dict(name='黑位', unit='', fmt='%.3f', tol=0.008, desc='显示亮度的 1 % 分位（死黑 = 0；光晕、雾把它抬起）'),
    'dr': dict(name='动态范围', unit='档', fmt='%.1f', tol=0.5, desc='log2(线性亮度 99 % 分位 / 1 % 分位)，下限 1e-4'),
    'sat': dict(name='饱和度', unit='', fmt='%.3f', tol=0.02, desc='HSV 饱和度 (max−min)/max 的平均，只算 max>0.15 的像素'),
    'warm_cool': dict(name='冷暖分离', unit='b*', fmt='%+.1f', tol=1.5, desc='亮部（L*>70）平均 b* 减暗部（L*<30）平均 b*：正 = 暖亮冷暗'),
    'hi_area': dict(name='高光面积', unit='', fmt='%.4f', tol=0.005, desc='显示亮度 > 0.9 的像素占比'),
    'hi_sharp': dict(name='高光锐度', unit='', fmt='%.3f', tol=0.01,
                     desc='高光区（亮度>0.9，至少 20 个像素）边缘一圈像素的亮度梯度中位数（Sobel/8，每像素）：大 = 边缘锐利，小 = 柔和、有光晕'),
    'defocus': dict(name='失焦占比', unit='', fmt='%.2f', tol=0.05,
                    desc='32 像素方块里几乎没有细节（|亮度 − 高斯模糊 σ=1| 平均 < 0.004）的方块占比：景深虚化，也含大片平涂'),
    'face_L': dict(name='脸 L*', unit='', fmt='%.1f', tol=2.0, desc='两块脸颊里全部像素的 L* 中位数（脸没打亮就是暗的）'),
    'face_hue': dict(name='脸 色相', unit='°', fmt='%.1f', tol=2.0,
                     desc='脸颊里像皮肤的像素的 Lab 色相角 atan2(b*, a*) 中位数（越小越红，越大越黄）；像皮肤的不到 30 % 时不给'),
    'face_b': dict(name='脸 b*', unit='', fmt='%.1f', tol=1.5, desc='脸颊里像皮肤的像素的 b* 中位数（黄蓝）；同上'),
    'face_C': dict(name='脸 彩度', unit='', fmt='%.1f', tol=1.5, desc='脸颊里像皮肤的像素的 C*ab 中位数（低 = 发灰）；同上'),
    'skin_L': dict(name='身体皮肤 L*', unit='', fmt='%.1f', tol=2.0, desc='腹部、大腿中段（6×6 cm）全部像素的 L* 中位数'),
    'skin_hue': dict(name='身体皮肤 色相', unit='°', fmt='%.1f', tol=2.0, desc='同上，像皮肤的像素的色相角中位数；不到 30 % 时不给'),
    'skin_b': dict(name='身体皮肤 b*', unit='', fmt='%.1f', tol=1.5, desc='同上，像皮肤的像素的 b* 中位数'),
}

# what counts as skin inside a face / body patch (anime and realistic skin alike; drops eyes, lines, white highlights, dark gaps,
# blue-purple hair): L* 20 - 99, chroma 3 - 60, hue -30 - 120 degrees (authors bright, nearly white faces reach hue 100 - 110; the
# game under its pink night light, below 0)
SKIN_L = (20.0, 99.0)
SKIN_C = (3.0, 60.0)
SKIN_HUE = (-30.0, 120.0)
MIN_SKIN_PIXELS = 30
MIN_SKIN_SHARE = 0.3  # hue / b* / chroma only when this share of a patch looks like skin (a face left dark has none to speak of)


def srgb_to_linear(x):
    return np.where(x <= 0.04045, x / 12.92, ((x + 0.055) / 1.055) ** 2.4)


def lab(rgb):
    """CIE L*a*b* (D65) of sRGB display values (0 - 1, ... x 3)."""
    r, g, b = (srgb_to_linear(rgb[..., i]) for i in range(3))
    X = 0.4124 * r + 0.3576 * g + 0.1805 * b
    Y = 0.2126 * r + 0.7152 * g + 0.0722 * b
    Z = 0.0193 * r + 0.1192 * g + 0.9505 * b

    def f(t):
        return np.where(t > 0.008856, np.cbrt(t), 7.787 * t + 16 / 116)
    fx, fy, fz = f(X / 0.9505), f(Y), f(Z / 1.089)
    return 116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz)


def load(path, width=None):
    """A picture as display values 0 - 1 (H x W x 3, float64), scaled to width when given."""
    im = Image.open(path).convert('RGB')
    if width and im.width != width:
        im = im.resize((width, max(1, round(im.height * width / im.width))), Image.LANCZOS)
    return np.asarray(im, dtype=np.float64) / 255.0


def _blur(a, sigma):
    from scipy.ndimage import gaussian_filter
    return gaussian_filter(a, sigma)


# ---- placing things in the picture from the bot's camera ------------------------------------------------------------------------

def camera_of(record):
    """The camera of a bot picture's record (<picture>.json): position, forward, vertical fov (degrees), picture size."""
    cam = record.get('camera') or {}
    if not cam.get('position') or not cam.get('forward'):
        return None
    return dict(position=np.array(cam['position'], float), forward=np.array(cam['forward'], float), fov=float(cam.get('fov', 30)),
                size=tuple(record.get('size') or (1920, 1080)))


def _basis(forward):
    f = forward / np.linalg.norm(forward)
    up = np.array([0.0, 1.0, 0.0])
    r = np.cross(up, f)  # Unity's Vector3.Cross(up, forward): the camera's right (no roll: the bot's cameras look at a point)
    if np.linalg.norm(r) < 1e-6:
        r = np.array([1.0, 0.0, 0.0])
    r /= np.linalg.norm(r)
    u = np.cross(f, r)
    return r, u, f


def project(points, camera, size=None):
    """World points (N x 3) to pixels (N x 2, from the top left) of a picture size (W, H) (default the camera's) and their depth
    (N); depth <= 0 is behind the camera."""
    W, H = size or camera['size']
    p = np.atleast_2d(np.asarray(points, float)) - camera['position']
    r, u, f = _basis(camera['forward'])
    x, y, z = p @ r, p @ u, p @ f
    t = math.tan(math.radians(camera['fov']) / 2)
    zs = np.where(z > 1e-6, z, 1e-6)
    px = (x / (zs * t * W / H) + 1) / 2 * W
    py = (1 - y / (zs * t)) / 2 * H
    return np.stack([px, py], axis=1), z


def pixels_per_metre(camera, depth, size=None):
    W, H = size or camera['size']
    return H / (2 * max(depth, 1e-3) * math.tan(math.radians(camera['fov']) / 2))


def _vec(x):
    return None if x is None else np.array(x, float)


# capsules (bone, bone, radius in metres) roughly filling a standing character; a missing bone drops its capsules
BODY_CAPSULES = [
    ('cf_j_hips', 'cf_j_spine01', 0.14), ('cf_j_spine01', 'cf_j_spine02', 0.13), ('cf_j_spine02', 'cf_j_spine03', 0.13),
    ('cf_j_spine03', 'cf_j_neck', 0.10), ('cf_j_neck', 'cf_j_head', 0.06),
    ('cf_j_hips', 'cf_j_thigh00_L', 0.11), ('cf_j_hips', 'cf_j_thigh00_R', 0.11),
    ('cf_j_thigh00_L', 'cf_j_leg01_L', 0.08), ('cf_j_thigh00_R', 'cf_j_leg01_R', 0.08),
    ('cf_j_leg01_L', 'cf_j_leg03_L', 0.055), ('cf_j_leg01_R', 'cf_j_leg03_R', 0.055),
    ('cf_j_spine03', 'cf_j_arm00_L', 0.07), ('cf_j_spine03', 'cf_j_arm00_R', 0.07),
    ('cf_j_arm00_L', 'cf_j_forearm01_L', 0.045), ('cf_j_arm00_R', 'cf_j_forearm01_R', 0.045),
    ('cf_j_forearm01_L', 'cf_j_hand_L', 0.04), ('cf_j_forearm01_R', 'cf_j_hand_R', 0.04),
]
BONES = sorted({b for c in BODY_CAPSULES for b in c[:2]})


def subject_mask(camera, locate, size):
    """The character as capsules on her bones plus a head sphere, drawn into a mask of size (W, H) (bool, H x W); None without
    bones."""
    bones = {k: _vec(v) for k, v in (locate.get('bones') or {}).items()}
    eyes, front = _vec(locate.get('eyes')), _vec(locate.get('front'))
    W, H = size
    scale = W / camera['size'][0]
    im = Image.new('L', (W, H), 0)
    draw = ImageDraw.Draw(im)
    drawn = 0

    def disc(centre, radius):
        nonlocal drawn
        xy, z = project([centre], camera)
        if z[0] <= 0.05:
            return
        rp = radius * pixels_per_metre(camera, z[0]) * scale
        x, y = xy[0] * scale
        draw.ellipse([x - rp, y - rp, x + rp, y + rp], fill=255)
        drawn += 1

    for a, b, radius in BODY_CAPSULES:
        if bones.get(a) is None or bones.get(b) is None:
            continue
        length = np.linalg.norm(bones[b] - bones[a])
        steps = max(2, int(length / (radius * 0.5)) + 1)
        for t in np.linspace(0, 1, steps):
            disc(bones[a] + (bones[b] - bones[a]) * t, radius)
    if eyes is not None:
        head = eyes + np.array([0, 0.02, 0]) - (front if front is not None else 0) * 0.04
        disc(head, 0.13)
    return (np.asarray(im) > 0) if drawn else None


def _patch(camera, centre, right, up, half_w, half_h):
    corners = [centre + right * sx * half_w + up * sy * half_h for sx, sy in ((-1, -1), (1, -1), (1, 1), (-1, 1))]
    xy, z = project(corners, camera)
    return None if (z <= 0.05).any() else xy


def face_patches(camera, locate):
    """Two cheek patches (3 x 2.4 cm, 3 cm beside and below the eyes' midpoint) as pixel polygons of the full picture."""
    eyes, front = _vec(locate.get('eyes')), _vec(locate.get('front'))
    if eyes is None or front is None:
        return []
    up = np.array([0.0, 1.0, 0.0])
    right = np.cross(up, front)
    right /= max(np.linalg.norm(right), 1e-6)
    patches = []
    for side in (-1, 1):
        p = _patch(camera, eyes + right * side * 0.03 - up * 0.03, right, up, 0.015, 0.012)
        if p is not None:
            patches.append(p)
    return patches


def skin_patches(camera, locate):
    """Body skin patches as pixel polygons: the belly (between cf_j_spine01 and cf_j_waist01 or the hips) and the middle of each
    thigh, 6 x 6 cm facing the camera (in a swimsuit these are bare)."""
    bones = {k: _vec(v) for k, v in (locate.get('bones') or {}).items()}
    r, u, f = _basis(camera['forward'])
    centres = []
    belly_low = bones.get('cf_j_waist01') if bones.get('cf_j_waist01') is not None else bones.get('cf_j_hips')
    if bones.get('cf_j_spine01') is not None and belly_low is not None:
        centres.append((bones['cf_j_spine01'] + belly_low) / 2)
    for side in 'LR':
        a, b = bones.get('cf_j_thigh00_' + side), bones.get('cf_j_leg01_' + side)
        if a is not None and b is not None:
            centres.append(a + (b - a) * 0.55)
    patches = []
    for c in centres:
        p = _patch(camera, c, r, u, 0.03, 0.03)
        if p is not None:
            patches.append(p)
    return patches


def box_polygon(box, size):
    """A box (x0, y0, x1, y1, 0 - 1 of the picture) as a pixel polygon of size (W, H)."""
    W, H = size
    x0, y0, x1, y1 = box
    return np.array([[x0 * W, y0 * H], [x1 * W, y0 * H], [x1 * W, y1 * H], [x0 * W, y1 * H]])


# ---- measuring ------------------------------------------------------------------------------------------------------------------

def skin_stats(rgb, polygons):
    """Skin inside the polygons (pixels of rgb), patch by patch: a patch counts when MIN_SKIN_SHARE of it looks like skin, or
    when it is too dark to tell (median L* < 20 with skin's hue or no colour: a face the light left dark must read dark -
    2026-11-12: filtering by L* first kept a dark face's few lit hair strands and read it bright); a patch on cloth (a
    one-piece swimsuit over the belly) does not. L = the median L* of every pixel of the patches that count; a, b, hue, C = medians over their skin-like pixels, when
    those are MIN_SKIN_SHARE of them. None when no patch counts."""
    if not polygons:
        return None
    H, W = rgb.shape[:2]
    Ls, kept_a, kept_b, kept_hue, kept_C = [], [], [], [], []
    total = skin = 0
    for poly in polygons:
        im = Image.new('L', (W, H), 0)
        ImageDraw.Draw(im).polygon([tuple(map(float, p)) for p in poly], fill=255)
        inside = np.asarray(im) > 0
        if inside.sum() < 8:
            continue
        L, a, b = lab(rgb[inside])
        C = np.hypot(a, b)
        hue = np.degrees(np.arctan2(b, a))
        keep = (L >= SKIN_L[0]) & (L <= SKIN_L[1]) & (C >= SKIN_C[0]) & (C <= SKIN_C[1]) & (hue >= SKIN_HUE[0]) & (hue <= SKIN_HUE[1])
        mh, mc = float(np.median(hue)), float(np.median(C))
        dark_skin = np.median(L) < SKIN_L[0] and (mc < 6 or SKIN_HUE[0] <= mh <= SKIN_HUE[1])  # not dark navy cloth
        if keep.mean() < MIN_SKIN_SHARE and not dark_skin:
            continue  # cloth, hair of another colour: not this patch
        Ls.append(L)
        kept_a.append(a[keep]), kept_b.append(b[keep]), kept_hue.append(hue[keep]), kept_C.append(C[keep])
        total += int(inside.sum())
        skin += int(keep.sum())
    if total < MIN_SKIN_PIXELS:
        return None
    out = dict(L=float(np.median(np.concatenate(Ls))), n=total, skin=skin, share=skin / total)
    if skin >= MIN_SKIN_PIXELS and skin / total >= MIN_SKIN_SHARE:
        out.update(a=float(np.median(np.concatenate(kept_a))), b=float(np.median(np.concatenate(kept_b))),
                   hue=float(np.median(np.concatenate(kept_hue))), C=float(np.median(np.concatenate(kept_C))))
    return out


def whole_picture(rgb, subject=None):
    """The whole-picture metrics of rgb (display values, measured as given: pass it WIDTH wide); subject: a bool mask of the same
    size for subject_bg."""
    L = 0.2126 * rgb[..., 0] + 0.7152 * rgb[..., 1] + 0.0722 * rgb[..., 2]
    lin = srgb_to_linear(rgb)
    Y = 0.2126 * lin[..., 0] + 0.7152 * lin[..., 1] + 0.0722 * lin[..., 2]
    h, w = L.shape
    out = {}
    p1, p5, p50, p95 = np.percentile(L, [1, 5, 50, 95])
    out.update(p5=float(p5), p50=float(p50), p95=float(p95), black=float(p1))
    y1, y99 = np.percentile(Y, [1, 99])
    out['dr'] = float(np.log2(max(y99, 1e-4) / max(y1, 1e-4)))
    mx, mn = rgb.max(axis=2), rgb.min(axis=2)
    sat = np.where(mx > 1e-3, (mx - mn) / np.maximum(mx, 1e-3), 0)
    lit = mx > 0.15
    out['sat'] = float(sat[lit].mean()) if lit.any() else 0.0
    Lab_L, _, b = lab(rgb)
    bright, dark = Lab_L > 70, Lab_L < 30
    out['warm_cool'] = float(b[bright].mean() - b[dark].mean()) if bright.sum() > 50 and dark.sum() > 50 else None
    high = L > 0.9
    out['hi_area'] = float(high.mean())
    out['hi_sharp'] = None
    if high.sum() >= 20:
        from scipy.ndimage import binary_erosion, sobel
        ring = high & ~binary_erosion(high)
        grad = np.hypot(sobel(L, axis=0), sobel(L, axis=1)) / 8.0
        if ring.sum() >= 20:
            out['hi_sharp'] = float(np.median(grad[ring]))
    lap = np.abs(L - _blur(L, 1.0))
    t = 32
    tiles = [lap[y:y + t, x:x + t].mean() for y in range(0, h - t + 1, t) for x in range(0, w - t + 1, t)]
    out['defocus'] = float(np.mean(np.array(tiles) < 0.004)) if tiles else None
    yy, xx = np.mgrid[0:h, 0:w]
    d = ((xx - w / 2) / (w / 2)) ** 2 + ((yy - h / 2) / (h / 2)) ** 2
    out['centre_surround'] = float(np.log2(max(Y[d < 0.25].mean(), 1e-4) / max(Y[d > 0.81].mean(), 1e-4)))
    out['subject_bg'] = None
    if subject is not None and subject.shape == L.shape:
        from scipy.ndimage import distance_transform_edt
        far = distance_transform_edt(~subject) > 0.04 * h
        if subject.mean() > 0.02 and far.mean() > 0.02:
            out['subject_bg'] = float(np.log2(max(Y[subject].mean(), 1e-4) / max(Y[far].mean(), 1e-4)))
        out['subject_share'] = float(subject.mean())
        out['background_share'] = float(far.mean())
    return out


def measure(path, record=None, locate=None, face_box=None, skin_box=None, body_skin=True):
    """Every metric of one picture: {key: value or None} (METRICS' keys) plus where face / skin / subject came from.

    record: the picture's bot record (default: <picture>.json when it is there); locate: bot.locate()'s answer for the character
    in it (eyes, front, bones; BONES are the ones used) - with both, subject_bg, face_* and skin_* are measured where the camera
    saw her. face_box / skin_box: boxes (x0, y0, x1, y1, 0 - 1) for pictures without them (an author's render). body_skin=False:
    no body skin (an outfit that covers the belly and thighs: cloth would be measured as skin)."""
    if record is None:
        try:
            with open(os.path.splitext(path)[0] + '.json', encoding='utf-8') as f:
                record = json.load(f)
        except (OSError, ValueError):
            record = {}
    full = load(path)
    H, W = full.shape[:2]
    small = load(path, WIDTH)
    camera = camera_of(record) if record else None
    if camera is not None:
        camera['size'] = (W, H)  # the picture as saved (the record's size is the render's)
    subject = None
    face_polys, skin_polys = [], []
    facing = None
    if camera is not None and locate:
        subject = subject_mask(camera, locate, (small.shape[1], small.shape[0]))
        face_polys = face_patches(camera, locate)
        skin_polys = skin_patches(camera, locate) if body_skin else []
        eyes, front = _vec(locate.get('eyes')), _vec(locate.get('front'))
        if eyes is not None and front is not None:
            to_camera = camera['position'] - eyes
            facing = float(np.degrees(np.arccos(np.clip(np.dot(front, to_camera) / max(np.linalg.norm(front) * np.linalg.norm(to_camera),
                                                                                     1e-9), -1, 1))))
            if facing > 100:  # the camera behind her head: the cheek patches would land on her hair
                face_polys = []
    if face_box:
        face_polys = [box_polygon(face_box, (W, H))]
    if skin_box:
        skin_polys = [box_polygon(skin_box, (W, H))]
    m = whole_picture(small, subject)
    m['face_angle'] = facing  # degrees between where the face looks and the camera (0 = straight at it)
    m['source'] = dict(subject='bones' if subject is not None else None,
                       face='bones' if (camera is not None and locate and not face_box) else ('box' if face_box else None),
                       skin='bones' if (camera is not None and locate and not skin_box) else ('box' if skin_box else None))
    for prefix, polys in (('face', face_polys), ('skin', skin_polys)):
        s = skin_stats(full, polys)
        m[prefix + '_pixels'] = s.get('n') if s else 0
        m[prefix + '_skin_share'] = s.get('share') if s else None
        for k in ('L', 'hue', 'b', 'C'):
            key = prefix + '_' + k
            if key in METRICS:
                m[key] = s.get(k) if s else None
    m['polygons'] = dict(face=[p.tolist() for p in face_polys], skin=[p.tolist() for p in skin_polys])
    m['_subject'] = subject  # the mask (not saved: keys starting with _ stay out of the json)
    return m


def saved(m):
    """A measure() result without its in-memory parts (for json)."""
    return {k: v for k, v in m.items() if not k.startswith('_')}


def overlay(path, m, width=WIDTH):
    """The picture (width wide) with where it was measured: the subject's outline (cyan, its mask from the bones), the face and
    skin patches (yellow, green). For checking that the numbers measured the right place."""
    im = Image.open(path).convert('RGB')
    W, H = im.size
    s = width / W
    im = im.resize((width, round(H * s)), Image.LANCZOS)
    mask = m.get('_subject')
    if mask is not None and mask.shape == (im.height, im.width):
        from scipy.ndimage import binary_erosion
        edge = mask & ~binary_erosion(mask, iterations=2)
        a = np.asarray(im).copy()
        a[edge] = (0, 255, 255)
        im = Image.fromarray(a)
    draw = ImageDraw.Draw(im)
    for colour, key in (((255, 230, 0), 'face'), ((0, 255, 120), 'skin')):
        for poly in m.get('polygons', {}).get(key, []):
            draw.polygon([(x * s, y * s) for x, y in poly], outline=colour)
    return im


# ---- targets and comparisons ----------------------------------------------------------------------------------------------------

def distance(value, rng):
    """How far value lies outside the range [lo, hi] (0 inside; None when either is missing)."""
    if value is None or not rng:
        return None
    lo, hi = rng
    if lo is not None and value < lo:
        return lo - value
    if hi is not None and value > hi:
        return value - hi
    return 0.0


def verdict(key, now, prev, rng):
    """'worse' / 'better' / 'changed' / '' for one metric between the previous run and now: with a target range, worse when now
    lies further outside it by more than the metric's tol; without one, changed when it moved by more than tol."""
    if now is None or prev is None:
        return ''
    tol = METRICS[key]['tol']
    dn, dp = distance(now, rng), distance(prev, rng)
    if dn is not None and dp is not None:
        if dn - dp > tol:
            return 'worse'
        if dp - dn > tol:
            return 'better'
        return ''
    return 'changed' if abs(now - prev) > tol else ''


def fmt(key, value):
    if value is None:
        return '—'
    return METRICS[key]['fmt'] % value


def percentiles(values, q=(20, 80)):
    """The q percentiles [lo, hi] of the values that are there (None, NaN left out); None when none are: a target range."""
    v = [x for x in values if x is not None and not (isinstance(x, float) and math.isnan(x))]
    if not v:
        return None
    return [float(np.percentile(v, q[0])), float(np.percentile(v, q[1]))]
