# Per-session: heaviest census moment, by maker, for sessions in a time window. Shows whether BC7 compression took effect.
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv, glob, os, sys, collections, io

ROOTS = [(kks_paths.game(r'BepInEx\KKS_RTBridge_perf'), "G"),
         (kks_paths.user_game(r'BepInEx\KKS_RTBridge_perf'), "RT2")]

def rows(path):
    with io.open(path, "r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f):
            try:
                r["mb"] = float(r["mb"]); r["count"] = int(r["count"])
            except (ValueError, TypeError, KeyError):
                continue
            yield r

# By method name, not "Type.Method": once any plugin patches a method, Harmony renames the frame, and the recorded maker
# becomes e.g. "TextureContainerManager.DMD<KK_Plugins.TextureContainerManager::TextureFromBytes>". Matching on
# "TextureContainerManager.TextureFromBytes" then finds nothing, and the bucket seems to fall to zero - which is how the
# 2026-11-13 conclusion "after 04:25 BC7 took effect, this bucket dropped to 0" came about. Our own CardTextureDecode and
# CardTextureCompression patch that method, so from the moment they were installed the old match stopped working.
# (The review, <notes>/reports/复查_20261113.md section 5.)
GROUPS = [
    ("ME card textures",   lambda m: "TextureFromBytes" in m),
    ("ME normal maps",     lambda m: "ConvertNormalMap" in m),
    ("game composite",     lambda m: "CustomTextureCreate" in m),
    ("unknown/asset",      lambda m: m.startswith("(earlier")),
    ("Unity camera",       lambda m: m.startswith("Unity (camera)") or "DepthOfField" in m or "CameraSystem" in m or "CameraEffector" in m or "CrossFade" in m),
    ("bridge",             lambda m: "KKS_RTBridge" in m),
]
def bucket(m):
    for name, f in GROUPS:
        if f(m): return name
    return "other: " + m[:60]

out = []
for root, tag in ROOTS:
    for p in sorted(glob.glob(os.path.join(root, "textures_2026111*.csv"))):
        sess = os.path.basename(p)[9:-4]
        moments = collections.OrderedDict()
        for r in rows(p):
            moments.setdefault((r["time"], r["scene"]), []).append(r)
        if not moments: continue
        key, rs = max(moments.items(), key=lambda kv: sum(r["mb"] for r in kv[1] if r["kind"] == "sum by maker"))
        tot = sum(r["mb"] for r in rs if r["kind"] == "sum by maker")
        b = collections.Counter()
        for r in rs:
            if r["kind"] == "sum by maker":
                b[bucket(r["maker"])] += r["mb"]
        # how many card textures are BC7 Texture2D vs ARGB32 RT
        bc7 = sum(r["mb"] for r in rs if r["kind"].startswith("BC7"))
        out.append((tag, sess, key[1], tot, b, bc7))

out.sort(key=lambda o: o[1])
hdr = [g[0] for g in GROUPS]
print("%-4s %-16s %-26s %7s %7s | %s" % ("set", "session", "scene", "total", "BC7", "  ".join("%9s" % h[:9] for h in hdr)))
for tag, sess, scene, tot, b, bc7 in out:
    if tot < 4000: continue
    print("%-4s %-16s %-26s %7.0f %7.0f | %s" % (tag, sess, scene[:26], tot, bc7,
          "  ".join("%9.0f" % b.get(h, 0) for h in hdr)))
