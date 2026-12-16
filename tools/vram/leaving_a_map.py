# Does leaving a map give the textures back? Per session, the texture totals at the first and last Title stretch,
# with the map stretches between them. Read-only over perf_*.csv.
#
# Read the answer with care: the census only runs every 60 s and 5 s after each new scene, so a Title stretch the
# session ends a few seconds later still carries the map's figures. Of the 318 bot sessions of 2026-11-11 to 11-13,
# the last Title stretch lasted 3 s in the median and 19 s at the most, and the census re-ran inside only 26 of them.
# Those 26 still held 67 % of the map's peak render textures in the median, a few seconds after leaving - a clue,
# not an answer, since Unity unloads asynchronously. tools/rtbot/scripts/vram_baseline.py stands a minute at the
# title for the answer.
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import csv, glob, io, os, sys, collections

ROOTS = [(kks_paths.game(r'BepInEx\KKS_RTBridge_perf'), "G"),
         (kks_paths.user_game(r'BepInEx\KKS_RTBridge_perf'), "RT2")]

def f(r, c):
    try: return float(r.get(c) or 0)
    except ValueError: return 0.0

def stretches(path):
    """Consecutive rows with the same scene -> (scene, rows)."""
    out = []
    with io.open(path, "r", encoding="utf-8-sig", newline="") as fh:
        for r in csv.DictReader(fh):
            s = r.get("scene") or ""
            if not out or out[-1][0] != s:
                out.append((s, []))
            out[-1][1].append(r)
    return out

pat = sys.argv[1] if len(sys.argv) > 1 else "2026111*"
rows = []
for root, tag in ROOTS:
    for p in sorted(glob.glob(os.path.join(root, "perf_%s.csv" % pat))):
        st = stretches(p)
        if len(st) < 3:
            continue
        # a Title stretch that follows a map stretch, with a Title before it somewhere
        titles = [i for i, (s, _) in enumerate(st) if s.strip().lower() in ("title", "")]
        if len(titles) < 2:
            continue
        first, last = titles[0], titles[-1]
        if last <= first:
            continue
        between = [s for s, _ in st[first + 1:last] if s.strip()]
        if not between:
            continue
        def at(i, c, how=max):
            vals = [f(r, c) for r in st[i][1]]
            return how(vals) if vals else 0.0
        # the end of each Title stretch: settled, after the map is gone
        def tail(i, c, n=10):
            vals = [f(r, c) for r in st[i][1][-n:]]
            return sum(vals) / len(vals) if vals else 0.0
        peak_chars = max((int(f(r, "characters")) for s, rs in st[first + 1:last] for r in rs), default=0)
        rows.append((tag, os.path.basename(p)[5:-4], peak_chars, len(between),
                     tail(first, "render_textures_mb"), tail(last, "render_textures_mb"),
                     tail(first, "unity_textures_mb"), tail(last, "unity_textures_mb"),
                     tail(first, "vram_used_mb"), tail(last, "vram_used_mb"),
                     max(at(i, "render_textures_mb") for i in range(first + 1, last)),
                     between[0][:22]))

rows.sort(key=lambda r: -(r[5] - r[4]))
print("%-4s %-16s %3s %3s | %7s %7s %7s | %6s %6s | %7s  %s" %
      ("set", "session", "ch", "maps", "RT@T1", "RT@T2", "dRT", "V@T1", "V@T2", "RTpeak", "first map"))
for r in rows[:25]:
    print("%-4s %-16s %3d %3d | %7.0f %7.0f %+7.0f | %6.0f %6.0f | %7.0f  %s" %
          (r[0], r[1], r[2], r[3], r[4], r[5], r[5] - r[4], r[8], r[9], r[10], r[11]))
print("\nsessions with a title-map-title shape:", len(rows))
if rows:
    d = sorted(r[5] - r[4] for r in rows)
    print("leftover render textures at the title afterwards: median %+.0f MB, p90 %+.0f MB, max %+.0f MB"
          % (d[len(d) // 2], d[int(len(d) * 0.9)], d[-1]))
    du = sorted(r[7] - r[6] for r in rows)
    print("leftover Texture2D:                              median %+.0f MB, p90 %+.0f MB, max %+.0f MB"
          % (du[len(du) // 2], du[int(len(du) * 0.9)], du[-1]))
