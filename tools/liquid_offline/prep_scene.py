"""The liquid line's offline simulation: one exported scene (the skin line's liquid_scenes/<pose>) and the rule pack's liquids
and wetting profiles, flattened for the GPU checks' scene runner (native/rust/kks_liquid/tests/gpu/scene.rs) - no JSON or
YAML parser there. MIT.

    python -I prep_scene.py <scene dir> <rules dir> <out dir>

<scene dir>: scene.json, scene.bin, emitters.json (game coordinates: Unity world, left-handed, metres, y up).
<rules dir>: rules/kksrt-default (liquids.yaml, body-fluids.yaml, wetting.yaml).
<out dir>: scene.txt (one record a line, whitespace separated) and mesh.bin (per mesh: positions f32 x 3n, normals f32 x 3n,
uv0 f32 x 2n, colours u8 x 4n (sRGB), triangles u32 x 3t, all submeshes together), little-endian.

The liquid and wetting arrays are the ones the game sends (managed/Liquid/LiquidSystem.cs SendType / SendWetting).
"""
import json
import os
import struct
import sys

import yaml

scene_dir, rules_dir, out_dir = sys.argv[1:4]
os.makedirs(out_dir, exist_ok=True)
scene = json.load(open(os.path.join(scene_dir, 'scene.json'), encoding='utf-8'))
shots = json.load(open(os.path.join(scene_dir, 'emitters.json'), encoding='utf-8'))
blob = open(os.path.join(scene_dir, 'scene.bin'), 'rb').read()


def profiles(name, kind):
    doc = yaml.safe_load(open(os.path.join(rules_dir, name), encoding='utf-8'))
    return doc['profiles'][kind]


liquids = {}
for f in ['liquids.yaml', 'body-fluids.yaml']:
    liquids.update(profiles(f, 'liquids'))
wettings = profiles('wetting.yaml', 'wetting')


def liquid_values(m):
    """LiquidSystem.cs SendType: the 21 values"""
    mu = m.get('viscosity', 0.001002)
    t = m.get('shearThinning')
    v = [0.0] * 21
    v[0] = m.get('density', 998.2)
    v[1] = mu
    v[2] = t.get('viscosityInfinite', mu) if t else mu
    v[3] = t.get('time', 0.0) if t else 0.0
    v[4] = t.get('exponent', 1.0) if t else 1.0
    v[5] = m.get('surfaceTension', 0.0728)
    c = m.get('debugColor') or [0.25, 0.55, 1.0]
    v[10:13] = c[:3]
    turbid = m.get('film') == 'turbid'
    v[13] = 1.0 if turbid else 0.0
    v[14] = m.get('evaporation', 0.04 if turbid else 0.05)
    v[15] = m.get('spacing', 0.0)
    v[16] = m.get('yieldStress', 0.0)
    v[17] = m.get('solids', 0.0)
    e = m.get('elasticity')
    if e:
        v[18] = e.get('shearModulus', 0.0)
        v[19] = e.get('relaxationTime', 0.0)
        v[20] = e.get('breakingStress', 0.0)
    return v


def wetting_values(w):
    """LiquidSystem.cs SendWetting: the 8 values"""
    a = w.get('contactAngle') or [80, 50]
    return [a[0], a[1] if len(a) > 1 else a[0] - 30, w.get('capacity', 0.0), w.get('sorptivity', 0.0), w.get('dryRate', 0.0),
            w.get('porosity', 0.0), w.get('spreadAnisotropy', 1.0), w.get('slipLength', 0.0)]


types = ['water', 'semen', 'semen.thin']
wetting_names = list(wettings.keys())
lines = [f"scene {shots['pose']}"]
for i, name in enumerate(types):
    lines.append(f"type {i} {name} " + ' '.join(f'{x:.9g}' for x in liquid_values(liquids[name])))
    m = liquids[name]
    ab = m.get('absorption') or [0.00034, 0.000057, 0.0000092]
    sc = m.get('scattering') or [0, 0, 0]
    lines.append(f"optics {i} " + ' '.join(f'{x:.9g}' for x in list(ab) + list(sc) + [m.get('ior', 1.333)]))
for i, name in enumerate(wetting_names):
    lines.append(f"wetting {i} {name} " + ' '.join(f'{x:.9g}' for x in wetting_values(wettings[name])))
profile = {n: i for i, n in enumerate(wetting_names)}

used = {k['index']: k for k in shots['meshKinds']}
out = bytearray()
for index, m in enumerate(scene['meshes']):
    kind = used.get(index, {})
    if not kind.get('used', True):
        continue
    n = m['vertices']
    at = m['offset']
    positions = blob[at:at + 12 * n]
    normals = blob[at + 12 * n:at + 24 * n]
    uvs = blob[at + 24 * n:at + 32 * n]
    colours = blob[at + 32 * n:at + 36 * n]
    tris = b''.join(blob[s['offset']:s['offset'] + 12 * s['triangles']] for s in m['submeshes'])
    t = sum(s['triangles'] for s in m['submeshes'])
    # the wetting of the submesh with most triangles (the rule pack's, as the game hands the liquid); none: skin (the
    # face's small parts: eyelines, brows)
    main = max(m['submeshes'], key=lambda s: s['triangles'])
    wet = scene['materials'][main['material']].get('kksrt.wetting') or 'skin'
    cls = scene['materials'][main['material']].get('kksrt.class') or 'none'
    # a closed solid (what is inside is pushed out): the body and the face, as the game flags them
    solid = 1 if m['name'] in ('o_body_a', 'cf_O_face') else 0
    lines.append(f"mesh {1000 + index} {solid} {profile.get(wet, profile['default'])} {n} {t} {len(out)} {cls} {m['name'].strip().replace(' ', '_')}")
    out += positions + normals + uvs + colours + tris
open(os.path.join(out_dir, 'mesh.bin'), 'wb').write(out)

lines.append(f"floor {shots['support']['planeY']:.6f} {profile['wood']}")
b = shots['heroine']['bounds']
lines.append('bounds ' + ' '.join(f'{x:.6f}' for x in b['min'] + b['max']))
lines.append('bodyup ' + ' '.join(f'{x:.6f}' for x in shots['bodyUp']))
lines.append('bodyfront ' + ' '.join(f'{x:.6f}' for x in shots['bodyFront']))
for l in scene['lights']:
    lines.append(f"light {l['type']} " + ' '.join(f'{x:.6f}' for x in l['position'] + l['direction'] + l['colour'] + [l['intensity']]))
c = scene['camera']
lines.append('camera ' + ' '.join(f'{x:.6f}' for x in c['position'] + c['forward'] + [c['fov']]))
j = shots['jetDefaults']
lines.append(f"jet {j['litresPerSecond']:.6g} {j['seconds']:.6g} {j['spreadDegrees']:.6g} {types.index(j['liquid'])}")
for i, s in enumerate(shots['shots']):
    if 'position' not in s:
        continue
    lines.append(f"shot {i} {s['mode']} {s['target']} " + ' '.join(f'{x:.6f}' for x in s['position'] + s['direction'] + [s['speed']] + s['targetPoint'] + s['targetNormal']))
t = shots['spurtTrain']
lines.append(f"opening {t['openingSquareMillimetres']:.6g}")
for s in t['spurts']:
    lines.append(f"spurt {s['start']:.6g} {s['millilitres']:.6g} {s['peakSpeed']:.6g} {s['seconds']:.6g} {types.index(s['liquid'])}")
open(os.path.join(out_dir, 'scene.txt'), 'w', encoding='utf-8', newline='\n').write('\n'.join(lines) + '\n')
print(f"{out_dir}: {sum(1 for l in lines if l.startswith('mesh'))} meshes, {len(out) / 1e6:.1f} MB, "
      f"{sum(1 for l in lines if l.startswith('shot'))} shots, {sum(1 for l in lines if l.startswith('spurt'))} spurts")
