# Ports the hard-coded map material tables (C#: the Optic table and the OpticPart atlases) into the default rule pack's
# YAML, exactly (smoothness s becomes roughness 1 - s, a clear coat's smoothness its roughness, a cloth sheen weight its
# grey sheen colour). Run after the C# tables changed (e.g. a merge from master added an Optic):
#
#   python tools/materials/port_legacy.py [source.cs ...]
#
# Default sources: managed/Materials/LegacyMaterialTables.cs (the frozen reference copy) or managed/RtBridgePlugin.cs.
# Writes rules/kksrt-default/map-optics.yaml and map-atlas-parts.yaml.

import os
import re
import sys

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

# Chinese descriptions for the doc: field (the label stays the English name: the log and code refer to it)
ZH = {
    "leaves (waxy, thin)": "树叶（蜡质、薄，透光）",
    "glazed ceramic (plates)": "上釉陶瓷（盘子）",
    "candle wax": "蜡烛",
    "iron grill (bare metal)": "铁网 / 烤架（裸金属）",
    "charcoal": "木炭",
    "clay flower pot": "陶土花盆",
    "painted shop front": "刷漆的店面（清漆层）",
    "painted metal tools": "刷漆的金属工具",
    "plastic barrier": "塑料路障",
    "tatami (woven rush)": "榻榻米（蔺草编织）",
    "woven mat": "草席",
    "rock cliff": "岩壁",
    "grass": "草",
    "flowers": "花",
    "bark": "树皮",
    "paper door / frosted glass": "纸门 / 磨砂玻璃门",
    "outdoor paving tile": "室外铺地砖（防滑，哑光）",
    "glazed pool tile": "泳池釉面砖",
    "surfboard (gloss coat)": "冲浪板（亮光涂层）",
    "clay roof tile": "陶瓦屋顶",
    "painted sign board": "刷漆的招牌",
    "mailbox (painted metal)": "邮筒（刷漆金属）",
    "painted iron (railings, fences)": "刷漆的铁（栏杆、围栏）",
    "lamp glass (frosted)": "灯罩玻璃（磨砂）",
    "window glass": "窗玻璃",
    "street lamp (painted metal)": "路灯（刷漆金属）",
    "plastic (buckets, tables, chairs, cool boxes)": "塑料（桶、桌椅、保温箱）",
    "rubber / PVC (floats, tyres)": "橡胶 / PVC（游泳圈、轮胎）",
    "canvas / tarp (awnings, parasols, tents)": "帆布 / 篷布（遮阳篷、伞、帐篷）",
    "fabric (curtains, cushions, bedding)": "布艺（窗帘、坐垫、被褥）",
    "burlap sacks": "麻袋",
    "unglazed clay (shisa)": "素烧陶（风狮爷）",
    "brick": "砖",
    "stone / pebble wall": "石墙 / 卵石墙",
    "mossy dirt path": "长青苔的土路",
    "concrete (gutters, poles, blocks)": "水泥（水沟、电线杆、砌块）",
    "painted ceiling": "刷漆的天花板",
    "plaster wall": "灰泥墙",
    "raw wood (posts, boards, floors, furniture)": "原木（柱子、木板、地板、家具）",
}

# glass lets light through straight (KHR_materials_transmission); the rest scatter it (KHR_materials_diffuse_transmission)
CLEAR = {"window glass", "lamp glass (frosted)"}
# the bridge's glow decision treats glows on these as lights (RtBridgePlugin.LightOptics): tagged for later
LIGHTS = {"window glass", "paper door / frosted glass", "lamp glass (frosted)", "street lamp (painted metal)", "painted sign board"}

ATLAS_ZH = {
    "t_ks_m01_door00_00": "民宿主楼的门 / 外墙图集",
    "t_ks_m01_door00_00".upper(): "",
    "t_ks_r07_door00e": "民宿客房的纸门和玻璃门",
}


def num(x):
    """A decimal as short as it can be written (1 - 0.35 -> 0.65)."""
    v = round(x, 6)
    if v == int(v):
        return str(int(v))
    return repr(v)


def slug(name, taken):
    base = re.split(r"[(/]", name)[0].strip().lower()
    base = re.sub(r"[^a-z0-9]+", "-", base).strip("-")
    s = "map." + base
    n = 2
    while s in taken:
        s = "map." + base + "-" + str(n)
        n += 1
    taken.add(s)
    return s


def yaml_str(s):
    if re.match(r"^[A-Za-z_][A-Za-z0-9_.-]*$", s) and s.lower() not in ("true", "false", "null", "yes", "no", "on", "off", "y", "n"):
        return s
    return '"' + s.replace("\\", "\\\\").replace('"', '\\"') + '"'


def read_source(paths):
    for p in paths:
        if os.path.exists(p):
            with open(p, encoding="utf-8-sig") as f:
                text = f.read()
            if "private static readonly Optic[] Optics" in text or "Optic[] Optics" in text:
                return p, text
    raise SystemExit("no source with the Optic table found in " + ", ".join(paths))


def parse_optics(text):
    start = text.index("Optic[] Optics")
    body = text[text.index("{", start) + 1:]
    end = body.index("};")
    body = body[:end]
    entries = []
    comments = []
    # one entry may span lines: join until the closing ")," at depth 0
    buf = ""
    for line in body.splitlines():
        s = line.strip()
        if s.startswith("//"):
            comments.append(s[2:].strip())
            continue
        if not s:
            continue
        buf += " " + s
        if buf.count("(") == buf.count(")") and buf.rstrip().endswith(","):
            entries.append((buf.strip().rstrip(","), comments))
            comments = []
            buf = ""
    result = []
    rx = re.compile(r'new Optic\("([^"]+)",\s*([-0-9.]+)f,\s*([-0-9.]+)f,\s*([-0-9.]+)f,\s*(.*?)\)((?:\.\w+\([^)]*\))*)$')
    for src, cmt in entries:
        m = rx.match(src)
        if not m:
            raise SystemExit("cannot read Optic entry: " + src)
        name, s, metal, trans, keys, tail = m.groups()
        keys = re.findall(r'"([^"]+)"', keys)
        coat = re.search(r"\.Coated\(([-0-9.]+)f,\s*([-0-9.]+)f\)", tail)
        cloth = re.search(r"\.Cloth\(([-0-9.]+)f,\s*([-0-9.]+)f\)", tail)
        result.append(dict(name=name, s=float(s), m=float(metal), t=float(trans), keys=keys,
                           coat=(float(coat.group(1)), float(coat.group(2))) if coat else None,
                           cloth=(float(cloth.group(1)), float(cloth.group(2))) if cloth else None,
                           comments=cmt))
    return result


def parse_parts(text):
    start = text.index("Dictionary<string, OpticPart[]> OpticParts")
    body = text[text.index("{", start) + 1:]
    body = body[:body.index("};")]
    atlases = []
    cur = None
    pending = []
    for line in body.splitlines():
        s = line.strip()
        if s.startswith("//"):
            pending.append(s[2:].strip())
            continue
        m = re.match(r'\["([^"]+)"\]\s*=\s*new\[\]', s)
        if m:
            cur = dict(texture=m.group(1), parts=[], comments=pending)
            pending = []
            atlases.append(cur)
            continue
        m = re.match(r'OpticPart\.Rect\("([^"]+)",\s*([-0-9.]+),\s*([-0-9.]+),\s*([-0-9.]+),\s*([-0-9.]+),\s*([-0-9.]+)f(?:,\s*([-0-9.]+)f)?\)', s)
        if m:
            g = m.groups()
            cur["parts"].append(dict(label=g[0], size=1024.0, rect=[float(v) for v in g[1:5]], lum=[-1.0, 2.0], br=[-2.0, 2.0],
                                     front=float(g[5]), metal=0.0, trans=0.0, back=float(g[6]) if g[6] else -1.0))
            continue
        m = re.match(r'new OpticPart\("([^"]+)",\s*(.*)\)', s)
        if m:
            vals = [float(v.strip().rstrip("f")) for v in m.group(2).rstrip(")").split(",")]
            size, x0, y0, x1, y1, lmin, lmax, bmin, bmax, front, metal, trans, back = vals
            cur["parts"].append(dict(label=m.group(1), size=size, rect=[x0, y0, x1, y1], lum=[lmin, lmax], br=[bmin, bmax],
                                     front=front, metal=metal, trans=trans, back=back))
    return atlases


HEADER = """# KKS RT Bridge default rules: {what}
#
# Generated by tools/materials/port_legacy.py from the C# tables of 0.10.29 ({source}); edit the C# table and run it
# again, or edit here and drop the C# table (the bridge reads only this). Values: roughness = 1 - the old smoothness.
"""


def write_optics(optics, source):
    out = [HEADER.format(what="map materials by name", source=source)]
    out.append("""kksrt: rules/1
groups:
  - id: map-optics
    label: 地图材质光学（按名字）
    doc: >-
      Maps name their materials in romanised Japanese (kabe = wall, yuka = floor). The first rule whose names match
      decides; the material's own name is tried against every rule first, then its texture's, then the mesh's (a grill's
      brick base is brick by its material even though its mesh is "grill"). The artists' Standard values were set by eye
      for the old renderer, so these rules correct them (set:). Unknown materials keep their own values.
    applies: map
    select: first
    names: [material, texture, renderer]
    rules:
""")
    taken = set()
    for o in optics:
        rid = slug(o["name"], taken)
        out.append("      - id: " + rid + "\n")
        out.append("        label: " + yaml_str(o["name"]) + "\n")
        if o["name"] in ZH:
            out.append("        doc: " + ZH[o["name"]] + "\n")
        for c in o["comments"]:
            out.append("        # " + c + "\n")
        out.append("        when: { names: [" + ", ".join(yaml_str(k) for k in o["keys"]) + "] }\n")
        sets = ["roughness: " + num(1 - o["s"])]
        sets.append("metallic: " + num(o["m"]))
        if o["t"] > 0:
            sets.append(("transmission: " if o["name"] in CLEAR else "diffuseTransmission: ") + num(o["t"]))
        if o["coat"]:
            sets.append("clearcoat: " + num(o["coat"][0]))
            sets.append("clearcoatRoughness: " + num(1 - o["coat"][1]))
        if o["cloth"]:
            sets.append("sheenColor: " + num(o["cloth"][0]))
            sets.append("sheenRoughness: " + num(o["cloth"][1]))
        out.append("        set: { " + ", ".join(sets) + " }\n")
        if o["name"] in LIGHTS:
            out.append("        tags: [glow-is-light]\n")
    return "".join(out)


def write_parts(atlases, source):
    out = [HEADER.format(what="texture atlases holding several materials", source=source)]
    out.append("""kksrt: rules/1
groups:
  - id: map-atlas-parts
    label: 贴图图集分区
    doc: >-
      One texture atlas can hold several materials (the minshuku's door atlas: weathered planks, frosted glass, a
      varnished sign, a red mailbox). Each region: a rectangle in pixels of the image as its file shows it (top-down), an
      optional colour range (sRGB luminance, blue minus red), and its roughness on the side the mesh faces (backRoughness:
      the other side; Japanese frosted glass has its rough face inside). The first region that holds a texel decides.
    applies: map
    select: first
    rules:
""")
    taken = set()
    for a in atlases:
        rid = "atlas." + re.sub(r"[^a-z0-9]+", "-", a["texture"].lower()).strip("-")
        out.append("      - id: " + rid + "\n")
        out.append("        label: " + yaml_str(a["texture"]) + "\n")
        if a["texture"] in ATLAS_ZH:
            out.append("        doc: " + ATLAS_ZH[a["texture"]] + "\n")
        for c in a["comments"]:
            out.append("        # " + c + "\n")
        out.append("        when: { texture: { equals: " + yaml_str(a["texture"]) + " } }\n")
        out.append("        set:\n          kksrt.atlasParts:\n")
        for p in a["parts"]:
            fields = ["label: " + yaml_str(p["label"]), "rect: [" + ", ".join(num(v) for v in p["rect"]) + "]"]
            if p["size"] != 1024.0:
                fields.append("size: " + num(p["size"]))
            if p["lum"] != [-1.0, 2.0]:
                fields.append("luminance: [" + ", ".join(num(v) for v in p["lum"]) + "]")
            if p["br"] != [-2.0, 2.0]:
                fields.append("blueMinusRed: [" + ", ".join(num(v) for v in p["br"]) + "]")
            fields.append("roughness: " + num(1 - p["front"]))
            if p["back"] >= 0:
                fields.append("backRoughness: " + num(1 - p["back"]))
            if p["metal"] != 0.0:
                fields.append("metallic: " + num(p["metal"]))
            if p["trans"] != 0.0:
                fields.append("transmission: " + num(p["trans"]))
            out.append("            - { " + ", ".join(fields) + " }\n")
    return "".join(out)


def main():
    paths = sys.argv[1:] or [os.path.join(ROOT, "managed", "Materials", "LegacyMaterialTables.cs"), os.path.join(ROOT, "managed", "RtBridgePlugin.cs")]
    path, text = read_source(paths)
    source = os.path.relpath(path, ROOT).replace("\\", "/")
    optics = parse_optics(text)
    atlases = parse_parts(text)
    folder = os.path.join(ROOT, "rules", "kksrt-default")
    os.makedirs(folder, exist_ok=True)
    with open(os.path.join(folder, "map-optics.yaml"), "w", encoding="utf-8", newline="\n") as f:
        f.write(write_optics(optics, source))
    with open(os.path.join(folder, "map-atlas-parts.yaml"), "w", encoding="utf-8", newline="\n") as f:
        f.write(write_parts(atlases, source))
    print("ported", len(optics), "optics and", sum(len(a["parts"]) for a in atlases), "atlas parts in", len(atlases), "atlases from", source)


if __name__ == "__main__":
    main()
