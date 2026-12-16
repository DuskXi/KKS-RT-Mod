"""The scene export for the liquid line, after the game wrote it (managed/SceneExport.cs: scene.json + scene.bin): her targets on
the skin, the emitters whose jets reach them, a glTF copy and a preview (the skin line, 2026-11-04). Used by liquid_scenes.py;
on its own it redoes the work on an export already made:

    python tools/rtbot/scripts_h/scene_export_tools.py <export folder> standing|missionary [<out folder>]

Coordinates: the game's (Unity world: left-handed, metres, y up; triangles clockwise seen from the front), as scene.bin holds
them and as the bridge hands them to the liquid engine. Only scene.glb is converted (glTF is right-handed: z negated, the winding
turned, v flipped).
"""
import json
import math
import os
import shutil
import struct
import sys

import numpy as np

G = np.array([0.0, -9.81, 0.0])

# ---------------------------------------------------------------------------------------------------------------- loading


def load(folder):
    meta = json.load(open(os.path.join(folder, 'scene.json'), encoding='utf-8'))
    raw = open(os.path.join(folder, 'scene.bin'), 'rb').read()
    meshes = []
    for m in meta['meshes']:
        n, o = m['vertices'], m['offset']
        pos = np.frombuffer(raw, np.float32, n * 3, o).reshape(n, 3).astype(np.float64)
        o += n * 12
        nor = np.frombuffer(raw, np.float32, n * 3, o).reshape(n, 3).astype(np.float64)
        o += n * 12
        uv = np.frombuffer(raw, np.float32, n * 2, o).reshape(n, 2).astype(np.float64)
        o += n * 8
        col = np.frombuffer(raw, np.uint8, n * 4, o).reshape(n, 4)
        subs = [(s['material'], np.frombuffer(raw, np.uint32, s['triangles'] * 3, s['offset']).reshape(-1, 3).astype(np.int64))
                for s in m['submeshes']]
        meshes.append(dict(index=len(meshes), meta=m, pos=pos, nor=nor, uv=uv, col=col, subs=subs, kind=kind_of(m, meta['materials'], subs)))
    # a shadow caster and the config scene's samples are not surfaces: left out of everything here (still listed in scene.json)
    return meta, [m for m in meshes if m['kind'] not in ('shadow', 'helper')], meshes


def kind_of(m, materials, subs):
    """body, face, hair, eyes, accessory, room or other: from the renderer's path and its materials' class (the rule packs)."""
    path = (m['path'] + '/' + m['name']).lower()
    shaders = {materials[s[0]].get('shader', '').lower() for s in subs}
    if 'shadowcast' in path or any('shadowcast' in s for s in shaders):
        return 'shadow'                                   # drawn into the shadow map only: not a surface (exports before 07:30)
    if 'configscene' in path:
        return 'helper'
    if m['owner'] == 'room':
        return 'room'
    classes = {materials[s[0]].get('kksrt.class', '') for s in subs}
    if 'hair' in classes:                                 # her hair: most of it in accessory slots
        return 'hair'
    if 'ca_slot' in path or 'acs' in path:
        return 'accessory'
    if 'o_body' in path or 'skin' in classes and 'face' not in path:
        return 'body'
    if 'eye' in path or 'namida' in path or 'matuge' in path or 'mayuge' in path or 'hitomi' in path or 'sirome' in path:
        return 'eyes'
    if 'face' in classes or 'o_head' in path or 'face' in path:
        return 'face'
    if 'hair' in classes or 'hair' in path:
        return 'hair'
    return 'other'


def soup(meshes, kinds=None):
    """All triangles (or those of these kinds) as three corner arrays, with each one's mesh index."""
    a, b, c, which = [], [], [], []
    for k, m in enumerate(meshes):
        if kinds is not None and m['kind'] not in kinds:
            continue
        for _, tri in m['subs']:
            a.append(m['pos'][tri[:, 0]])
            b.append(m['pos'][tri[:, 1]])
            c.append(m['pos'][tri[:, 2]])
            which.append(np.full(len(tri), k))
    return np.concatenate(a), np.concatenate(b), np.concatenate(c), np.concatenate(which)


def bones_of(meta):
    return {b['name']: b for b in meta['bones']}


def bone(bones, *names):
    for n in names:
        if n in bones:
            return n, np.array(bones[n]['position'])
    raise KeyError('none of these bones: ' + ', '.join(names))


def unit(v):
    v = np.asarray(v, dtype=np.float64)
    n = np.linalg.norm(v)
    return v / n if n > 1e-12 else v

# ------------------------------------------------------------------------------------------------------------ ray casting


class Tris:
    def __init__(self, a, b, c, which):
        self.a, self.e1, self.e2, self.which = a, b - a, c - a, which
        self.lo = np.minimum(np.minimum(a, b), c)
        self.hi = np.maximum(np.maximum(a, b), c)

    def near(self, lo, hi):
        keep = np.all(self.hi >= lo, axis=1) & np.all(self.lo <= hi, axis=1)
        sub = Tris.__new__(Tris)
        sub.a, sub.e1, sub.e2, sub.which = self.a[keep], self.e1[keep], self.e2[keep], self.which[keep]
        sub.lo, sub.hi = self.lo[keep], self.hi[keep]
        return sub

    def ray(self, o, d, tmax):
        """The first hit along o + t d (d unit), 0 < t < tmax: (t, triangle index) or None (Moller and Trumbore)."""
        if len(self.a) == 0:
            return None
        p = np.cross(d, self.e2)
        det = np.einsum('ij,ij->i', self.e1, p)
        ok = np.abs(det) > 1e-14
        inv = np.where(ok, 1.0 / np.where(ok, det, 1.0), 0.0)
        s = o - self.a
        u = np.einsum('ij,ij->i', s, p) * inv
        q = np.cross(s, self.e1)
        v = (q @ d) * inv
        t = np.einsum('ij,ij->i', self.e2, q) * inv
        hit = ok & (u >= 0) & (v >= 0) & (u + v <= 1) & (t > 1e-6) & (t < tmax)
        if not hit.any():
            return None
        i = np.where(hit)[0][np.argmin(t[hit])]
        return float(t[i]), int(i)

    def normal(self, i):
        return unit(np.cross(self.e1[i], self.e2[i]))


def project(tris, aim, direction, reach=0.4):
    """The skin's point in front of aim along direction (from reach outside, inwards), and the surface normal there."""
    d = unit(direction)
    origin = aim + d * reach
    hit = tris.ray(origin, -d, 2 * reach)
    if hit is None:
        return None, None
    t, i = hit
    n = tris.normal(i)
    if n @ d < 0:
        n = -n
    return origin - d * t, n


def trajectory(e, d, speed, tris, seconds=1.2, step=0.002):
    """The jet's centre line from e (direction d, speed), under gravity, up to the first thing it meets: (point, mesh index,
    seconds) or None."""
    v = unit(d) * speed
    path = [e + v * t + 0.5 * G * t * t for t in np.arange(0.0, seconds + step, step)]
    path = np.array(path)
    near = tris.near(path.min(0) - 0.01, path.max(0) + 0.01)
    for k in range(len(path) - 1):
        seg = path[k + 1] - path[k]
        length = np.linalg.norm(seg)
        hit = near.ray(path[k], seg / length, length)
        if hit is not None:
            return path[k] + seg / length * hit[0], int(near.which[hit[1]]), k * step + hit[0] / length * step, path[:k + 2]
    return None

# --------------------------------------------------------------------------------------------------------------- targets


def body_frame(bones):
    _, kokan = bone(bones, 'cf_j_kokan')
    _, neck = bone(bones, 'cf_j_neck', 'cf_j_spine03')
    up = unit(neck - kokan)                              # along the body, to the head
    front = unit(np.array(bones[bone(bones, 'cf_j_spine02', 'cf_j_spine01')[0]]['forward']))  # the bones' +z: her front
    front = unit(front - up * (front @ up))
    return up, front


def targets(meta, meshes, skin):
    """Each target's aim (a bone, or a point from bones) and the direction to look for its skin from."""
    bones = bones_of(meta)
    up, front = body_frame(bones)
    head_front = unit(np.array(bones[bone(bones, 'cf_j_head')[0]]['forward']))
    _, nip = bone(bones, 'cf_j_bnip02_L')
    root_name, root = bone(bones, 'cf_j_bust01_L', 'cf_s_bust00_L', 'cf_d_bust00')
    axis = unit(nip - root)                               # the breast's own outward axis
    _, kokan = bone(bones, 'cf_j_kokan')
    _, rootR = bone(bones, 'cf_j_bust01_R', 'cf_s_bust00_R')
    face_name, face = bone(bones, 'cf_J_Nose_tip', 'cf_J_NoseBase_trs', 'cf_J_FaceBase', 'cf_J_FaceRoot', 'cf_j_head')
    spec = {
        'face': (face, head_front, 'the nose (%s), from in front of the face' % face_name),
        'nipple': (nip, axis, 'the left nipple (cf_j_bnip02_L), along the breast'),
        'upper_breast': (nip + up * 0.045, axis * 0.5 + front * 0.5, 'the left breast 4.5 cm above the nipple, towards the head'),
        'breast': (nip - up * 0.02, axis * 0.5 + front * 0.5, 'the left breast 2 cm below the nipple'),
        'lower_belly': (kokan + up * 0.085, front, 'the lower belly 8.5 cm above the crotch bone (cf_j_kokan)'),
        'cleavage': ((root + rootR) * 0.5, front, 'between the breasts (%s and the right one)' % root_name),
        'vulva': (kokan, front, 'the vulva (cf_j_kokan), from in front of the body'),
    }
    out = {}
    for name, (aim, look, about) in spec.items():
        point, normal = project(skin, aim, look)
        if point is None:
            point, normal = project(skin, aim, front)
        out[name] = dict(aim=aim, point=point, normal=normal, about=about)
    return out, up, front

# -------------------------------------------------------------------------------------------------------------- emitters


def solve(name, target, make, candidates, tris, meshes, tolerance=0.03):
    """The first candidate whose jet's first hit is within tolerance of the target (its trajectory traced against everything)."""
    tried = []
    for c in candidates:
        e, d, v = make(*c)
        if not (0.2 <= v <= 7.0):
            continue
        r = trajectory(e, d, v, tris)
        if r is None:
            tried.append((c, None))
            continue
        hit, mesh, t, path = r
        miss = float(np.linalg.norm(hit - target['point']))
        tried.append((c, miss))
        if miss <= tolerance:
            return dict(position=e, direction=unit(d), speed=v, hit=hit, hitMesh=meshes[mesh]['meta']['name'],
                        hitKind=meshes[mesh]['kind'], flight=t, miss=miss, path=path)
    best = min((x for x in tried if x[1] is not None), key=lambda x: x[1], default=None)
    print('  %s: no jet reaches it within %.0f mm (best %s)' % (name, tolerance * 1000, best))
    return None


def emitters(pose, meta, meshes, tris, skin):
    tg, up, front = targets(meta, meshes, skin)
    world_up = np.array([0.0, 1.0, 0.0])
    out = []
    if pose == 'standing':
        fh = unit(front - world_up * (front @ world_up))     # her front, level
        for name in ('face', 'nipple', 'upper_breast', 'lower_belly', 'vulva'):
            t = tg[name]
            # horizontal, close: from d in front at the target's height (raised by the drop over d), level, at v

            def make(d, v, t=t):
                drop = 9.81 * d * d / (2 * v * v)
                return t['point'] + fh * d + world_up * drop, -fh, v
            sol = solve('horizontal ' + name, t, make, [(d, v) for d in (0.2, 0.15, 0.25, 0.1) for v in (3.0, 2.5, 3.5, 2.0, 4.0)], tris, meshes)
            out.append(dict(mode='horizontal', target=name, **(sol or {}), about=t['about'], targetPoint=t['point'], targetNormal=t['normal']))
        for name in ('face', 'breast', 'lower_belly', 'vulva'):
            t = tg[name]
            # 45 degrees up: from dx in front and dy below, so the jet passes through the target, dy = dx - g dx^2 / v^2

            def make(dx, v, t=t):
                dy = dx - 9.81 * dx * dx / (v * v)
                return t['point'] + fh * dx - world_up * dy, unit(-fh + world_up), v
            sol = solve('45 up ' + name, t, make, [(dx, v) for dx in (0.25, 0.2, 0.3, 0.15, 0.35, 0.4) for v in (3.0, 3.5, 2.5, 4.0, 4.5, 5.0)],
                        tris, meshes)
            out.append(dict(mode='up45', target=name, **(sol or {}), about=t['about'], targetPoint=t['point'], targetNormal=t['normal']))
    else:
        bones = bones_of(meta)
        _, kokan = bone(bones, 'cf_j_kokan')
        _, neck = bone(bones, 'cf_j_neck', 'cf_j_spine03')
        axis = unit((neck - kokan) - world_up * ((neck - kokan) @ world_up))   # level, from her crotch to her head
        male = tg['vulva']['point'] - axis * 0.06            # where he kneels: just past her crotch
        for name in ('face', 'nipple', 'lower_belly', 'cleavage', 'vulva'):
            t = tg[name]
            # horizontal throw: from his place (in line with the target), h above the target, level along her body; the speed
            # that lands it there, v = D / sqrt(2 h / g)
            D = float((t['point'] - male) @ axis)

            def make(h, t=t, D=D):
                start = t['point'] - axis * D + world_up * h
                return start, axis, max(D, 0.02) / math.sqrt(2 * h / 9.81)
            sol = solve('throw ' + name, t, make, [(h,) for h in np.arange(0.12, 0.62, 0.02)], tris, meshes)
            out.append(dict(mode='throw', target=name, **(sol or {}), about=t['about'], targetPoint=t['point'], targetNormal=t['normal']))
        for name in ('face', 'nipple', 'lower_belly', 'cleavage', 'vulva'):
            t = tg[name]
            # vertical: from h straight above, downwards at 1.5 m/s (as the in-game test jet)

            def make(h, t=t):
                return t['point'] + world_up * h, -world_up, 1.5
            sol = solve('vertical ' + name, t, make, [(h,) for h in (0.15, 0.2, 0.1, 0.25, 0.3)], tris, meshes)
            out.append(dict(mode='vertical', target=name, **(sol or {}), about=t['about'], targetPoint=t['point'], targetNormal=t['normal']))
    return out, tg, up, front


def spurt_train(millilitres=3.0):
    """The ejaculation the game's own finish plays (managed/BodyFluids.cs SpurtTrain, its measured defaults): 7 spurts, each 0.88
    of the one before; the first 20 % of the volume the thin first fraction (semen.thin), the rest the gel (semen); each spurt's
    peak speed from its driving pressure (50 cmH2O first to 13 last, geometric), flowing as half a sine through an 8 mm2 opening;
    the first spurt 0.6 s after the start, each next contraction 0.1 s later than the last."""
    press = [20.0, 50.0, 100.0, 200.0, 400.0, 500.0]
    thin_v = [1.45, 2.37, 3.37, 4.81, 6.77, 7.58]
    gel_v = [0.79, 1.65, 2.66, 4.12, 6.20, 7.04]

    def speed(p, thin):
        v = thin_v if thin else gel_v
        k = 0
        while k < len(press) - 2 and p > press[k + 1]:
            k += 1
        alpha = math.log(v[k + 1] / v[k]) / math.log(press[k + 1] / press[k])
        return v[k] * (p / press[k]) ** alpha
    n, decay, area = 7, 0.88, 8e-6
    shares = sum(decay ** i for i in range(n))
    thin_left, before, start, out = 0.2 * millilitres, 0.0, 0.6, []
    for i in range(n):
        volume = millilitres * decay ** i / shares
        pressure = 50.0 * (13.0 / 50.0) ** (i / (n - 1))
        thin = thin_left - before >= 0.5 * volume
        before += volume
        v = max(speed(pressure, thin), 0.05)
        seconds = max(math.pi * volume * 1e-6 / (2 * area * v), 0.03)
        out.append(dict(start=round(start, 4), millilitres=round(volume, 4), peakSpeed=round(v, 3), seconds=round(seconds, 4),
                        liquid='semen.thin' if thin else 'semen', pressureCmH2O=round(pressure, 2)))
        start += 0.6 + 0.1 * (i + 1)
    return out

# -------------------------------------------------------------------------------------------------------------- glTF


def write_glb(meta, meshes, path):
    """glTF 2.0 binary: each mesh with its submeshes as primitives (POSITION, NORMAL, TEXCOORD_0, COLOR_0 linear), each material
    its PBR factors (base colour white: the vertex colours carry it; roughness and metallic from the rule packs) and the rest in
    extras. Right-handed: z negated, the winding turned, v flipped."""
    blob = bytearray()
    views, accessors = [], []

    def add(array, target=None, ctype=5126, kind='VEC3', bounds=False):
        nonlocal blob
        while len(blob) % 4:
            blob += b'\0'
        data = np.ascontiguousarray(array).tobytes()
        views.append(dict(buffer=0, byteOffset=len(blob), byteLength=len(data), **({'target': target} if target else {})))
        blob += data
        acc = dict(bufferView=len(views) - 1, componentType=ctype, count=int(array.shape[0]), type=kind)
        if bounds:
            acc['min'] = [float(x) for x in array.min(0)]
            acc['max'] = [float(x) for x in array.max(0)]
        accessors.append(acc)
        return len(accessors) - 1
    flip = np.array([1.0, 1.0, -1.0])
    gl_meshes, nodes = [], []
    for m in meshes:
        pos = (m['pos'] * flip).astype(np.float32)
        nor = (m['nor'] * flip).astype(np.float32)
        uv = np.stack([m['uv'][:, 0], 1.0 - m['uv'][:, 1]], 1).astype(np.float32)
        stored = m['col'][:, :3] / 255.0
        lin = np.where(stored <= 0.04045, stored / 12.92, ((stored + 0.055) / 1.055) ** 2.4)
        col = np.concatenate([lin, m['col'][:, 3:4] / 255.0], 1).astype(np.float32)
        a_pos = add(pos, 34962, bounds=True)
        a_nor = add(nor, 34962)
        a_uv = add(uv, 34962, kind='VEC2')
        a_col = add(col, 34962, kind='VEC4')
        prims = []
        for mat, tri in m['subs']:
            idx = tri[:, [0, 2, 1]].astype(np.uint32).reshape(-1)
            a_idx = add(idx.reshape(-1, 1), 34963, ctype=5125, kind='SCALAR')
            prims.append(dict(attributes=dict(POSITION=a_pos, NORMAL=a_nor, TEXCOORD_0=a_uv, COLOR_0=a_col), indices=a_idx, material=mat))
        gl_meshes.append(dict(name=m['meta']['name'], primitives=prims, extras=dict(owner=m['meta']['owner'], kind=m['kind'],
                                                                                        path=m['meta']['path'])))
        nodes.append(dict(name=m['meta']['name'], mesh=len(gl_meshes) - 1))
    mats = []
    for mt in meta['materials']:
        alpha = float(mt.get('alpha', 1.0))
        mats.append(dict(name=mt['name'], pbrMetallicRoughness=dict(baseColorFactor=[1.0, 1.0, 1.0, 1.0],
                                                                     metallicFactor=float(mt.get('metallic', 0.0)),
                                                                     roughnessFactor=float(mt.get('roughness', 0.5))),
                         doubleSided=False, extras={k: v for k, v in mt.items() if k not in ('name',)}))
    gltf = dict(asset=dict(version='2.0', generator='kks_rt scene export (skin line)'), scene=0,
                scenes=[dict(nodes=list(range(len(nodes))))], nodes=nodes, meshes=gl_meshes, materials=mats,
                accessors=accessors, bufferViews=views, buffers=[dict(byteLength=len(blob))])
    js = json.dumps(gltf, ensure_ascii=False).encode('utf-8')
    js += b' ' * ((4 - len(js) % 4) % 4)
    while len(blob) % 4:
        blob += b'\0'
    with open(path, 'wb') as f:
        f.write(struct.pack('<III', 0x46546C67, 2, 12 + 8 + len(js) + 8 + len(blob)))
        f.write(struct.pack('<II', len(js), 0x4E4F534A) + js)
        f.write(struct.pack('<II', len(blob), 0x004E4942) + bytes(blob))

# -------------------------------------------------------------------------------------------------------------- preview


def preview(meshes, shots, up, front, path, title):
    import matplotlib
    matplotlib.use('Agg')
    import matplotlib.pyplot as plt
    right = unit(np.cross(up, front))
    body = np.concatenate([m['pos'] for m in meshes if m['kind'] in ('body', 'face')])
    hair = np.concatenate([m['pos'] for m in meshes if m['kind'] == 'hair']) if any(m['kind'] == 'hair' for m in meshes) else np.zeros((0, 3))
    rng = np.random.default_rng(1)
    body = body[rng.choice(len(body), min(len(body), 40000), replace=False)]
    hair = hair[rng.choice(len(hair), min(len(hair), 8000), replace=False)] if len(hair) else hair
    world_up = np.array([0.0, 1.0, 0.0])
    # two elevations and a plan in the world's axes: her right and her facing (standing) or her length (lying), levelled
    lead = front if abs(up @ world_up) > 0.7 else up
    lead = unit(lead - world_up * (lead @ world_up))
    across = unit(np.cross(world_up, lead))
    views = [('elevation, from in front of her' if abs(up @ world_up) > 0.7 else 'elevation, from her feet', across, world_up),
             ('elevation, from her side', lead, world_up), ('plan, from above', across, lead)]
    fig, axes = plt.subplots(1, 3, figsize=(24, 10))
    colours = dict(horizontal='tab:blue', up45='tab:green', throw='tab:orange', vertical='tab:purple')
    for ax, (name, ux, uy) in zip(axes, views):
        ax.scatter(body @ ux, body @ uy, s=0.2, c='0.75')
        if len(hair):
            ax.scatter(hair @ ux, hair @ uy, s=0.2, c='wheat')
        for s in shots:
            if s.get('path') is None:
                if s.get('targetPoint') is not None:
                    ax.plot(s['targetPoint'] @ ux, s['targetPoint'] @ uy, 'kx', ms=10)
                continue
            p = s['path']
            ax.plot(p @ ux, p @ uy, '-', c=colours[s['mode']], lw=1.2)
            ax.plot(s['position'] @ ux, s['position'] @ uy, 's', c=colours[s['mode']], ms=5)
            ax.plot(s['targetPoint'] @ ux, s['targetPoint'] @ uy, 'o', mfc='none', mec='r', ms=9)
            ax.plot(s['hit'] @ ux, s['hit'] @ uy, 'r.', ms=6)
        ax.set_aspect('equal')
        ax.set_title(name)
    fig.suptitle(title + '  (squares: emitters; lines: the jets; red circles: targets; red dots: first hits)')
    fig.tight_layout()
    fig.savefig(path, dpi=80)
    plt.close(fig)

# --------------------------------------------------------------------------------------------------------------- all


def support(meta, meshes, pose):
    """What she stands or lies on, where the export has no room mesh for it (the room's static batches are left out: reading
    their vertices crashed the game): a level plane at her lowest point - her soles standing, her back on the futon lying."""
    body = np.concatenate([m['pos'] for m in meshes if m['kind'] in ('body',)])
    y = float(body[:, 1].min())
    room = [m for m in meshes if m['kind'] == 'room']
    return dict(planeY=round(y, 5), note='a level plane at her lowest point (%s): the floor or futon the room export may lack; the '
                'room meshes exported: %d' % ('her soles' if pose == 'standing' else 'her back', len(room)))


def process(export, pose, out):
    os.makedirs(out, exist_ok=True)
    for f in ('scene.json', 'scene.bin'):
        if os.path.abspath(os.path.join(export, f)) != os.path.abspath(os.path.join(out, f)):
            shutil.copyfile(os.path.join(export, f), os.path.join(out, f))
    meta, meshes, listed = load(out)
    everything = Tris(*soup(meshes))
    skin = Tris(*soup(meshes, ('body', 'face')))
    shots, tg, up, front = emitters(pose, meta, meshes, everything, skin)
    tri = sum(len(t) for m in meshes for _, t in m['subs'])
    print('%s: %d meshes, %d triangles; kinds %s' % (pose, len(meshes), tri, sorted({m['kind'] for m in meshes})))
    rows = []
    for s in shots:
        ok = s.get('position') is not None
        print('  %-10s %-12s %s' % (s['mode'], s['target'], ('%.2f m/s, flies %.2f s, first hit %s %.0f mm off' % (
            s['speed'], s['flight'], s['hitKind'], s['miss'] * 1000)) if ok else 'NOT REACHED'))
        row = dict(mode=s['mode'], target=s['target'], about=s['about'],
                   targetPoint=[round(float(x), 5) for x in s['targetPoint']] if s.get('targetPoint') is not None else None,
                   targetNormal=[round(float(x), 4) for x in s['targetNormal']] if s.get('targetNormal') is not None else None)
        if ok:
            row.update(position=[round(float(x), 5) for x in s['position']], direction=[round(float(x), 5) for x in s['direction']],
                       speed=round(float(s['speed']), 4), firstHit=[round(float(x), 5) for x in s['hit']], firstHitMesh=s['hitMesh'],
                       firstHitKind=s['hitKind'], flightSeconds=round(float(s['flight']), 4), missMillimetres=round(float(s['miss']) * 1000, 1))
        rows.append(row)
    doc = dict(
        pose=pose, space='the game\'s (Unity world: left-handed, metres, y up), as scene.bin',
        heroine=meta['heroine'], bodyUp=[round(float(x), 4) for x in up], bodyFront=[round(float(x), 4) for x in front],
        jetDefaults=dict(liquid='semen', spreadDegrees=0.0, litresPerSecond=0.004, seconds=0.5, millilitres=2.0,
                         note='the in-game test jet (Liquid|Test emitter): coherent (any spread is a spray), 2 mL over 0.5 s; '
                              'speed and direction per shot below'),
        spurtTrain=dict(note='the game\'s own finish (BodyFluids.cs): a real ejaculation, 3 mL here (the game shoots far more); '
                             'speeds from measured pressures - the later, weaker spurts land shorter than the shot\'s aim',
                        openingSquareMillimetres=8.0, spurts=spurt_train(3.0)),
        shots=rows,
        meshKinds=[dict(index=m['index'], name=m['meta']['name'], kind=m['kind'], used=m['kind'] not in ('shadow', 'helper'))
                   for m in listed],
        support=support(meta, meshes, pose),
        skippedInGame=meta.get('skipped', []))
    with open(os.path.join(out, 'emitters.json'), 'w', encoding='utf-8') as f:
        json.dump(doc, f, ensure_ascii=False, indent=1)
    write_glb(meta, meshes, os.path.join(out, 'scene.glb'))
    preview(meshes, shots, up, front, os.path.join(out, 'preview.png'), '%s - %s' % (meta['heroine']['name'], pose))
    return doc


if __name__ == '__main__':
    export, pose = sys.argv[1], sys.argv[2]
    process(export, pose, sys.argv[3] if len(sys.argv) > 3 else export)
