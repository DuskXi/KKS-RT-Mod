"""The standalone renderer's cache store: hit rate, block values, clean-up (2026-11-17; docs/standalone/进度.md "缓存库设计").

Every instance with the texture cache on (KKSR_TEXCACHE) appends one line per hit and per stored miss to
<cache>\\<version folder>\\stats\\<time>_<pid>.log: kind (H / M), the block's file (relative), its bytes, milliseconds (a
hit: the fill; a miss: the decode a later hit saves), Unix seconds.

Value of a block (11-17): decayed hits x time one hit saves / bytes on disk. Hits decay with a half-life
(default 7 days); the fill counts as one use, so a block just stored is not the first to go. The time saved is the block's
decode time (median of its misses) minus its fill time (median of its hits). Blocks with no record at all (written before
the accounting existed) have the value of a block hit once at the version folder's median saving.

    python tools/standalone/kksr/cache_stats.py                      report (hit rate, totals, lowest / highest value)
    python tools/standalone/kksr/cache_stats.py --max-gb 20          remove the lowest-value blocks until the store fits 20 GB
    python tools/standalone/kksr/cache_stats.py --max-gb 20 --dry-run  what would go
Only a block file is ever removed (its stats lines stay; a removed block that is asked for again is a miss and is stored anew).
"""
import os, sys; sys.path.append(os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', '..')); import kks_paths  # 2026-12-16: the machine's own paths (tools/kks_paths.py)
import argparse
import glob
import os
import statistics
import time

DEFAULT_CACHE = kks_paths.state(r'kksr_texcache\v1')


def read(version_dir):
    blocks = {}
    for log in glob.glob(os.path.join(version_dir, 'stats', '*.log')):
        with open(log, encoding='utf-8', errors='replace') as f:
            for line in f:
                p = line.rstrip('\n').split('\t')
                if len(p) != 5 or p[0] not in ('H', 'M'):
                    continue
                b = blocks.setdefault(p[1], {'hits': [], 'misses': [], 'bytes': int(p[2])})
                (b['hits'] if p[0] == 'H' else b['misses']).append((float(p[3]), int(p[4])))
    return blocks


def value(b, size, now, half_life, fallback_saved):
    decayed = 1.0 + sum(0.5 ** ((now - t) / half_life) for _, t in b['hits'])
    cost = statistics.median([ms for ms, _ in b['misses']]) if b['misses'] else fallback_saved
    fill = statistics.median([ms for ms, _ in b['hits']]) if b['hits'] else 0.0
    saved = max(cost - fill, 0.0)
    return decayed * saved / max(size, 1), saved, decayed


def main():
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument('--cache', default=DEFAULT_CACHE)
    ap.add_argument('--half-life-days', type=float, default=7.0)
    ap.add_argument('--max-gb', type=float, help='remove the lowest-value blocks until the store fits')
    ap.add_argument('--dry-run', action='store_true')
    ap.add_argument('--top', type=int, default=8)
    args = ap.parse_args()
    now = time.time()
    half_life = args.half_life_days * 86400
    for vdir in sorted(d for d in glob.glob(os.path.join(args.cache, 'kktc*')) if os.path.isdir(d)):  # one folder per cache format and Unity version
        files = {os.path.relpath(p, vdir): os.path.getsize(p) for p in glob.glob(os.path.join(vdir, '*', '*.tc'))}
        stats = read(vdir)
        hits = sum(len(b['hits']) for b in stats.values())
        misses = sum(len(b['misses']) for b in stats.values())
        # a block stored before the accounting (no miss recorded): its decode time estimated from its size at the measured rate
        # of the stored misses (ms per MB), or 2.6 ms/MB (11-17: a 4096x4096 skin overlay, 64 MB, decoded in about 165 ms)
        rates = [statistics.median([ms for ms, _ in b['misses']]) / (b['bytes'] / 2 ** 20) for b in stats.values() if b['misses'] and b['bytes'] > 2 ** 20]
        per_mb = statistics.median(rates) if rates else 2.6
        estimated = 0
        rows = []
        for rel, size in files.items():
            b = stats.get(rel, {'hits': [], 'misses': [], 'bytes': size})
            if not b['misses']:
                estimated += 1
            v, saved, decayed = value(b, size, now, half_life, per_mb * size / 2 ** 20)
            rows.append((v, rel, size, saved, decayed, len(b['hits'])))
        rows.sort()
        total = sum(files.values())
        saved_ms = sum(r[3] * r[5] for r in rows)
        print('%s: %d blocks, %.2f GB; recorded hits %d, stored misses %d, hit rate %.1f %% (of the cacheable decodes); time saved by '
              'the recorded hits %.1f s' % (os.path.basename(vdir), len(files), total / 2 ** 30, hits, misses,
                                            100.0 * hits / max(hits + misses, 1), saved_ms / 1000.0))
        if estimated:
            print('  %d blocks have no recorded decode (stored before the accounting): their saving estimated at %.2f ms/MB' % (estimated, per_mb))
        for label, part in (('lowest value', rows[:args.top]), ('highest value', rows[::-1][:args.top])):
            print('  %s:' % label)
            for v, rel, size, saved, decayed, n in part:
                print('    %10.3g ms/MB  %7.1f MB  saves %6.1f ms x %5.2f (hits %d)  %s' % (v * 2 ** 20, size / 2 ** 20, saved, decayed, n, rel))
        if args.max_gb is not None:
            budget = args.max_gb * 2 ** 30
            gone, freed = 0, 0
            for v, rel, size, saved, decayed, n in rows:
                if total - freed <= budget:
                    break
                if not args.dry_run:
                    try:
                        os.remove(os.path.join(vdir, rel))
                    except OSError as e:  # mapped by a running instance: it stays this time
                        print('  kept %s (%s)' % (rel, e))
                        continue
                gone += 1
                freed += size
            print('  %s %d blocks, %.2f GB -> %.2f GB' % ('would remove' if args.dry_run else 'removed', gone, total / 2 ** 30, (total - freed) / 2 ** 30))


if __name__ == '__main__':
    main()
