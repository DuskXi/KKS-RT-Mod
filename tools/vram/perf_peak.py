# Peak process VRAM per session, with the texture breakdown the probe records on the same row.
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv, glob, os, sys, io, collections

ROOTS = [(kks_paths.game(r'BepInEx\KKS_RTBridge_perf'), "G"),
         (kks_paths.user_game(r'BepInEx\KKS_RTBridge_perf'), "RT2")]
COLS = ["vram_used_mb","vram_budget_mb","bridge_vram_mb","unity_textures_mb","unity_uncompressed_mb",
        "unity_duplicates_mb","render_textures_mb","unity_allocated_mb","characters","fps","screen"]

pat = sys.argv[1] if len(sys.argv) > 1 else "2026111*"
out = []
for root, tag in ROOTS:
    for p in sorted(glob.glob(os.path.join(root, "perf_%s.csv" % pat))):
        best = None
        try:
            with io.open(p, "r", encoding="utf-8-sig", newline="") as f:
                for r in csv.DictReader(f):
                    try: v = float(r.get("vram_used_mb") or 0)
                    except ValueError: continue
                    if best is None or v > best[0]:
                        best = (v, r)
        except Exception as e:
            continue
        if best:
            out.append((tag, os.path.basename(p)[5:-4], best[1]))

def g(r, c):
    try: return float(r.get(c) or 0)
    except ValueError: return 0.0

out.sort(key=lambda o: -g(o[2], "vram_used_mb"))
print("%-4s %-16s %-24s %4s %6s %6s %7s %6s %7s %7s %7s" % (
      "set","session","scene","ch","vram","budget","margin","bridge","unityTex","dup","RT"))
for tag, sess, r in out[:28]:
    margin = g(r, "vram_headroom_mb") or (g(r, "vram_budget_mb") - g(r, "vram_used_mb"))
    print("%-4s %-16s %-24s %4s %6.0f %6.0f %7.0f %6.0f %7.0f %7.0f %7.0f" % (
        tag, sess, (r.get("scene") or "")[:24], r.get("characters"),
        g(r,"vram_used_mb"), g(r,"vram_budget_mb"), margin, g(r,"bridge_vram_mb"),
        g(r,"unity_textures_mb"), g(r,"unity_duplicates_mb"), g(r,"render_textures_mb")))
print("\nsessions scanned:", len(out))
