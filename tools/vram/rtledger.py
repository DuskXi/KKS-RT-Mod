# The render-texture ledger (managed/Perf/RenderTextureLedger.cs): one moment's whole population, by maker and by what
# still draws from it, plus the cameras that own a target. Read-only.
#
#   python -I tools\vram\rtledger.py "<test copy>\BepInEx\KKS_RTBridge_perf\rtledger_*.csv" [HH:MM:SS]
import csv, glob, io, sys, collections

def rows(path):
    with io.open(path, "r", encoding="utf-8-sig", newline="") as f:
        for r in csv.DictReader(f):
            try:
                r["mb"] = float(r["mb"]); r["count"] = int(r["count"])
            except (ValueError, TypeError, KeyError):
                continue
            yield r

paths = sorted(p for g in sys.argv[1:2] for p in glob.glob(g))
want = sys.argv[2] if len(sys.argv) > 2 else None
if not paths:
    sys.exit("no ledger files matched")

moments = collections.OrderedDict()
for p in paths:
    for r in rows(p):
        moments.setdefault((p, r["time"], r["scene"]), []).append(r)

def mass(rs):
    return sum(r["mb"] for r in rs if r["section"] == "rt")

key = ([k for k in moments if k[1] == want] or [max(moments, key=lambda k: mass(moments[k]))])[0]
rs = moments[key]
print("%s  %s  %s   render textures %.0f MB in %d groups" %
      (key[0].rsplit("\\", 1)[-1], key[1], key[2], mass(rs), sum(1 for r in rs if r["section"] == "rt")))

print("\n=== what the card and the machine say this process holds ===")
for r in rs:
    if r["section"] == "vram":
        print("  card: %9.0f MB in use; %s" % (r["mb"], r["detail"]))
    elif r["section"] == "ram":
        print("  RAM : %9.0f MB working set; %s" % (r["mb"], r["detail"]))
    elif r["section"] == "managed":
        # "live-after-collect" when the census collected first ([Performance] Census collects garbage first), else as it stood
        print("  heap: %9.0f MB (%s); %s" % (r["mb"], r["hold"], r["detail"]))
print("  (the census adds up texture sizes; the card's figure is what the driver reports for this process. They")
print("   differ, and this data does not say why - see docs/vram/基线结果_20261113.md, the review's corrections)")

holds = [r for r in rs if r["section"] == "holds"]
if holds:
    print("\n=== what the bridge's Material-keyed dictionaries keep (materials on no renderer, and the RTs they reach) ===")
    for r in holds:
        print("  %-28s %6d on no renderer, reaching %8.0f MB   (%s)" % (r["maker"], r["count"], r["mb"], r["detail"]))

# who holds characters that are gone ([Performance] Find holders of destroyed characters)
holders = [r for p in paths for r in rows(p) if r["section"] == "holders"]
if holders:
    print('\n=== fields still holding characters (destroyed, live) ===')
    for r in sorted(holders, key=lambda r: -r["mb"])[:40]:
        print("  %4.0f destroyed %4d live  %s" % (r["mb"], r["count"], r["maker"]))

# the unload test ([Performance] Unload unused assets now): what came back is what nothing referenced
unloads = [r for p in paths for r in rows(p) if r["section"] == "unload"]
if unloads:
    print("\n=== unload tests (Resources.UnloadUnusedAssets + a full collection): after, and before ===")
    for r in unloads:
        print("  %s %-24s %-16s after %9.0f MB  (%s)" % (r["time"], r["scene"][:24], r["maker"], r["mb"], r["detail"]))

print("\n=== totals ===")
for r in rs:
    if r["section"] == "total":
        print("  %-16s %9.0f MB %6d" % (r["hold"], r["mb"], r["count"]), r["detail"] or "")

print("\n=== by maker x hold ===")
t = collections.Counter(); c = collections.Counter()
for r in rs:
    if r["section"] == "rt":
        t[(r["maker"], r["hold"])] += r["mb"]; c[(r["maker"], r["hold"])] += r["count"]
for k, v in sorted(t.items(), key=lambda kv: -kv[1])[:28]:
    print("%9.0f MB %6d  %-16s %s" % (v, c[k], k[1], k[0][:72]))

print("\n=== biggest groups ===")
for r in sorted((r for r in rs if r["section"] == "rt"), key=lambda r: -r["mb"])[:22]:
    print("%9.0f MB %5d x %-11s %-26s %-16s %s" % (r["mb"], r["count"], r["size"], r["kind"][:26], r["hold"], r["maker"][:50]))

cams = [r for r in rs if r["section"] == "camera"]
print("\n=== cameras owning a target (%d) ===" % len(cams))
for r in sorted(cams, key=lambda r: -r["mb"])[:25]:
    print("%8.0f MB %-11s %-18s %-10s %s" % (r["mb"], r["size"], r["kind"][:18], r["hold"], r["detail"][:120]))
by = collections.Counter()
for r in cams:
    by[(r["maker"], r["hold"])] += r["mb"]
print("\n  camera targets by maker x hold:")
for k, v in by.most_common(12):
    print("  %8.0f MB  %-10s %s" % (v, k[1], k[0][:66]))
