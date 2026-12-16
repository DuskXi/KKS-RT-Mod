# Scan the probe's texture census CSVs: find the heaviest census moments and break them down by maker.
# Read-only; no game needed.
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv, glob, os, sys, collections, io

ROOTS = [kks_paths.game(r'BepInEx\KKS_RTBridge_perf'),
         kks_paths.user_game(r'BepInEx\KKS_RTBridge_perf')]

def rows(path):
    with io.open(path, "r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f):
            if not r.get("mb"):
                continue
            try:
                r["mb"] = float(r["mb"]); r["count"] = int(r["count"])
            except ValueError:
                continue
            yield r

# one "moment" = (file, time, scene)
Moment = collections.namedtuple("Moment", "file time scene detail maker user")

def moments(path):
    cur = {}
    for r in rows(path):
        key = (r["time"], r["scene"])
        m = cur.setdefault(key, {"detail": [], "maker": [], "user": []})
        k = r["kind"]
        if k == "sum by maker": m["maker"].append(r)
        elif k == "sum by user": m["user"].append(r)
        else: m["detail"].append(r)
    for (t, s), m in cur.items():
        yield Moment(os.path.basename(path), t, s, m["detail"], m["maker"], m["user"])

def rt_mb(detail):
    return sum(r["mb"] for r in detail if r["kind"].startswith("RT "))

def total_mb(maker):
    return sum(r["mb"] for r in maker)

all_moments = []
for root in ROOTS:
    for p in sorted(glob.glob(os.path.join(root, "textures_*.csv"))):
        try:
            all_moments.extend(moments(p))
        except Exception as e:
            print("skip", p, e, file=sys.stderr)

print("moments:", len(all_moments))
# rank by total MB attributed in the by-maker sums (that is the >=4 MB population)
ranked = sorted(all_moments, key=lambda m: -total_mb(m.maker))
print("\n=== top 15 census moments by total (>=4 MB textures) ===")
for m in ranked[:15]:
    print("%8.0f MB  RT %7.0f MB  %s %s  %s" % (total_mb(m.maker), rt_mb(m.detail), m.file[9:-4], m.time, m.scene))

print("\n=== by maker, summed over the 40 heaviest moments ===")
agg = collections.Counter(); cnt = collections.Counter(); peak = {}
for m in ranked[:40]:
    for r in m.maker:
        agg[r["maker"]] += r["mb"]; cnt[r["maker"]] += r["count"]
        peak[r["maker"]] = max(peak.get(r["maker"], 0), r["mb"])
for k, v in agg.most_common(25):
    print("%9.0f MB  peak %7.0f MB  %6d tex  %s" % (v, peak[k], cnt[k], k))
