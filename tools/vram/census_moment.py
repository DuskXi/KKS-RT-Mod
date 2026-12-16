# A heavy 17-character moment: detail rows split by maker bucket x "has a user" x RT/Texture2D, and the duplicate mass.
import csv, glob, os, sys, collections, io

def rows(path):
    with io.open(path, "r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f):
            try:
                r["mb"] = float(r["mb"]); r["count"] = int(r["count"])
            except (ValueError, TypeError, KeyError):
                continue
            yield r

path = sys.argv[1]
want = sys.argv[2] if len(sys.argv) > 2 else None
moments = collections.OrderedDict()
for r in rows(path):
    moments.setdefault((r["time"], r["scene"]), []).append(r)
if want:
    key = [k for k in moments if k[0] == want][0]
else:
    key = max(moments, key=lambda k: sum(r["mb"] for r in moments[k] if r["kind"] == "sum by maker"))
rs = [r for r in moments[key] if r["kind"] not in ("sum by maker", "sum by user")]
print("moment", key, " detail rows:", len(rs), " detail MB: %.0f" % sum(r["mb"] for r in rs))

def mbucket(m):
    if "TextureFromBytes" in m: return "ME card tex"
    if "ConvertNormalMap" in m: return "ME normal"
    if "CustomTextureCreate" in m: return "game composite"
    if m.startswith("(earlier"): return "unknown/asset"
    if "Unity (camera)" in m or "DepthOfField" in m or "CameraSystem" in m or "CameraEffector" in m or "CrossFade" in m: return "camera"
    if "KKS_RTBridge" in m: return "bridge"
    return "other"

t = collections.Counter(); c = collections.Counter()
for r in rs:
    rt = r["kind"].startswith("RT ")
    used = not (r["user"] in ("(no material)", "") )
    k = (mbucket(r["maker"]), "RT" if rt else "tex2D", "used" if used else "NO USER")
    t[k] += r["mb"]; c[k] += r["count"]
print("\n%-16s %-6s %-8s %9s %6s" % ("bucket","kind","user","MB","count"))
for k, v in sorted(t.items(), key=lambda kv: -kv[1]):
    print("%-16s %-6s %-8s %9.0f %6d" % (k[0], k[1], k[2], v, c[k]))

print("\n=== rows with count >= 4 (the same group many times over: dedup candidates) ===")
for r in sorted((r for r in rs if r["count"] >= 4), key=lambda r: -r["mb"])[:20]:
    print("%8.0f MB %4d x %-10s %-24s %-28s %s" % (r["mb"], r["count"], r["size"], r["kind"][:24], (r["name"] or "")[:28], r["maker"][:44]))
dup = sum(r["mb"] * (r["count"] - 1) / r["count"] for r in rs if r["count"] >= 2)
print("\nmass in repeats of identical groups (count-1 of each): %.0f MB" % dup)
