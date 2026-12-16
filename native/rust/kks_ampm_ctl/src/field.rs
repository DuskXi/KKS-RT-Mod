//! Tile fields (relayout.py:34-110, layout.py:99-146, ampm.py:371-390): flat arrays over `ntiles = [nx, ny, nz]` finest
//! tiles, linear index `(tx * ny + ty) * nz + tz` (numpy C order, x slowest). Level fields are octrees (a level-l leaf is
//! an aligned 2^l x 2^l x 2^l group of tiles) with 2:1 balance between the 26 neighbours.
//!
//! Neighbourhood operators clamp coordinates into the domain (= the reference's edge replication; for minima and maxima
//! that is the same as ignoring outside neighbours). Internally level fields are `i8` ([`Lev`]); the public functions take
//! and return `i32` like the engine's `set_layout`.

/// Level of a tile inside the controller (0..=K, K <= 30 in practice <= 6).
pub type Lev = i8;

/// Tile counts per axis.
#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
pub struct Dims {
    pub n: [usize; 3],
}

impl Dims {
    pub fn new(n: [usize; 3]) -> Self {
        Dims { n }
    }
    #[inline]
    pub fn len(self) -> usize {
        self.n[0] * self.n[1] * self.n[2]
    }
    #[inline]
    pub fn is_empty(self) -> bool {
        self.len() == 0
    }
    #[inline]
    pub fn idx(self, x: usize, y: usize, z: usize) -> usize {
        (x * self.n[1] + y) * self.n[2] + z
    }
    #[inline]
    pub fn coords(self, i: usize) -> [usize; 3] {
        let z = i % self.n[2];
        let r = i / self.n[2];
        [r / self.n[1], r % self.n[1], z]
    }
    pub fn max_dim(self) -> usize {
        self.n[0].max(self.n[1]).max(self.n[2])
    }
    /// Dimensions of the aligned 2^l groups (every axis must be a multiple of 2^l).
    pub fn shr(self, l: u32) -> Dims {
        Dims { n: [self.n[0] >> l, self.n[1] >> l, self.n[2] >> l] }
    }
}

#[inline]
pub(crate) fn pmin<T: PartialOrd>(a: T, b: T) -> T {
    if b < a {
        b
    } else {
        a
    }
}

#[inline]
pub(crate) fn pmax<T: PartialOrd>(a: T, b: T) -> T {
    if b > a {
        b
    } else {
        a
    }
}

/// One pass of the 3-window operator along the middle axis of `a` viewed as [outer][n][inner]; edge-clamped.
fn window3<T: Copy, F: Fn(T, T) -> T + Copy>(a: &[T], out: &mut [T], outer: usize, n: usize, inner: usize, op: F) {
    if n == 1 {
        out.copy_from_slice(a);
        return;
    }
    let plane = n * inner;
    for o in 0..outer {
        let a = &a[o * plane..(o + 1) * plane];
        let out = &mut out[o * plane..(o + 1) * plane];
        if inner == 1 {
            out[0] = op(a[0], a[1]);
            for i in 1..n - 1 {
                out[i] = op(op(a[i - 1], a[i]), a[i + 1]);
            }
            out[n - 1] = op(a[n - 2], a[n - 1]);
        } else {
            for i in 0..n {
                let lo = i.saturating_sub(1);
                let hi = (i + 1).min(n - 1);
                let r0 = &a[lo * inner..(lo + 1) * inner];
                let r1 = &a[i * inner..(i + 1) * inner];
                let r2 = &a[hi * inner..(hi + 1) * inner];
                let o_ = &mut out[i * inner..(i + 1) * inner];
                for j in 0..inner {
                    o_[j] = op(op(r0[j], r1[j]), r2[j]);
                }
            }
        }
    }
}

/// `(2r+1)^3` neighbourhood operator in place (separable: r times the 3-window along x, y, z). `tmp` is scratch.
pub(crate) fn nbr_op_in<T: Copy, F: Fn(T, T) -> T + Copy>(a: &mut Vec<T>, tmp: &mut Vec<T>, d: Dims, r: usize, op: F) {
    let [nx, ny, nz] = d.n;
    if tmp.len() != a.len() {
        tmp.clear();
        tmp.extend_from_slice(a);
    }
    for _ in 0..r {
        window3(a, tmp, 1, nx, ny * nz, op);
        std::mem::swap(a, tmp);
        window3(a, tmp, nx, ny, nz, op);
        std::mem::swap(a, tmp);
        window3(a, tmp, nx * ny, nz, 1, op);
        std::mem::swap(a, tmp);
    }
}

/// Minimum over the `(2r+1)^3` tile neighbourhood, edge-replicated (= relayout.nbr_min, layout._nbr_min).
pub fn nbr_min<T: Copy + PartialOrd>(a: &[T], d: Dims, r: usize) -> Vec<T> {
    let mut v = a.to_vec();
    let mut tmp = Vec::new();
    nbr_op_in(&mut v, &mut tmp, d, r, pmin);
    v
}

/// Maximum over the 3^3 tile neighbourhood, edge-replicated (= relayout.nbr_max).
pub fn nbr_max<T: Copy + PartialOrd>(a: &[T], d: Dims) -> Vec<T> {
    let mut v = a.to_vec();
    let mut tmp = Vec::new();
    nbr_op_in(&mut v, &mut tmp, d, 1, pmax);
    v
}

/// Minimum over aligned `s^3` tile groups, broadcast back to the tiles (= relayout.pool_min).
pub fn pool_min<T: Copy + PartialOrd>(a: &[T], d: Dims, s: usize) -> Vec<T> {
    assert!(s >= 1 && d.n.iter().all(|&n| n % s == 0), "pool_min: ntiles must be multiples of s");
    if s == 1 {
        return a.to_vec();
    }
    let [nx, ny, nz] = d.n;
    let (gx, gy, gz) = (nx / s, ny / s, nz / s);
    let mut m: Vec<Option<T>> = vec![None; gx * gy * gz];
    for x in 0..nx {
        for y in 0..ny {
            for z in 0..nz {
                let g = ((x / s) * gy + y / s) * gz + z / s;
                let v = a[d.idx(x, y, z)];
                m[g] = Some(match m[g] {
                    None => v,
                    Some(c) => pmin(c, v),
                });
            }
        }
    }
    let mut out = Vec::with_capacity(a.len());
    for x in 0..nx {
        for y in 0..ny {
            for z in 0..nz {
                out.push(m[((x / s) * gy + y / s) * gz + z / s].unwrap());
            }
        }
    }
    out
}

/// Scratch of the octree / 2:1 balance (kept between calls: no allocation per layout evaluation).
#[derive(Default)]
pub struct LevelScratch {
    mins: Vec<Vec<Lev>>,
    nbr: Vec<Lev>,
    tmp: Vec<Lev>,
    new: Vec<Lev>,
}

/// Coarsest octree whose leaves are never coarser than `req` (values clamped to [0, K] first): a tile's level is the
/// largest l whose aligned 2^l group has min(req) >= l, 0 if none (relayout.py:77-95). Group minima level by level on
/// shrinking arrays, then coarse to fine with a running maximum (a group that qualifies at l qualifies at l - 1 too).
pub(crate) fn octree_in(req: &[Lev], out: &mut [Lev], d: Dims, k: i32, s: &mut LevelScratch) {
    assert_eq!(req.len(), d.len());
    assert_eq!(out.len(), d.len());
    if k <= 0 {
        out.fill(0);
        return;
    }
    let ku = k as u32;
    assert!(d.n.iter().all(|&n| n % (1usize << ku) == 0), "ntiles must be multiples of 2^K");
    if s.mins.len() < ku as usize + 1 {
        s.mins.resize_with(ku as usize + 1, Vec::new);
    }
    // mins[l]: min over the aligned 2^l groups (l = 1..=K); level 1 straight from the clamped requirement
    let kl = k as Lev;
    for l in 1..=ku {
        let dl = d.shr(l);
        let dp = d.shr(l - 1);
        let (lower, upper) = s.mins.split_at_mut(l as usize);
        let cur = &mut upper[0];
        cur.clear();
        cur.resize(dl.len(), 0);
        let src: &[Lev] = if l == 1 { req } else { &lower[l as usize - 1] };
        let clamp = l == 1;
        let [px, py, pz] = dp.n;
        let [_, gy, gz] = dl.n;
        for x in 0..px {
            for y in 0..py {
                let row = &src[(x * py + y) * pz..(x * py + y + 1) * pz];
                let orow = &mut cur[((x >> 1) * gy + (y >> 1)) * gz..((x >> 1) * gy + (y >> 1) + 1) * gz];
                let first = (x & 1) == 0 && (y & 1) == 0;
                let pairs = orow.iter_mut().zip(row.chunks_exact(2));
                match (first, clamp) {
                    (true, true) => pairs.for_each(|(o, p)| *o = pmin(p[0], p[1]).clamp(0, kl)),
                    (true, false) => pairs.for_each(|(o, p)| *o = pmin(p[0], p[1])),
                    (false, true) => pairs.for_each(|(o, p)| *o = pmin(*o, pmin(p[0], p[1]).clamp(0, kl))),
                    (false, false) => pairs.for_each(|(o, p)| *o = pmin(*o, pmin(p[0], p[1]))),
                }
            }
        }
    }
    // coarse to fine: cur_l = max(cur_{l+1} upsampled, l if mins[l] >= l); written into mins[l]
    for l in (1..=ku).rev() {
        let dl = d.shr(l);
        let lv = l as Lev;
        if l == ku {
            for v in s.mins[l as usize].iter_mut() {
                *v = if *v >= lv { lv } else { 0 };
            }
        } else {
            let du = d.shr(l + 1);
            let (lower, upper) = s.mins.split_at_mut(l as usize + 1);
            let cur = &mut lower[l as usize];
            let up = &upper[0];
            let [nx, ny, nz] = dl.n;
            let [_, uy, uz] = du.n;
            for x in 0..nx {
                for y in 0..ny {
                    let urow = &up[((x >> 1) * uy + (y >> 1)) * uz..((x >> 1) * uy + (y >> 1) + 1) * uz];
                    let row = &mut cur[(x * ny + y) * nz..(x * ny + y + 1) * nz];
                    for (pair, &u) in row.chunks_exact_mut(2).zip(urow) {
                        for r in pair.iter_mut() {
                            let mine = if *r >= lv { lv } else { 0 };
                            *r = pmax(u, mine);
                        }
                    }
                }
            }
        }
    }
    let c1 = &s.mins[1];
    let [nx, ny, nz] = d.n;
    let [_, cy, cz] = d.shr(1).n;
    for x in 0..nx {
        for y in 0..ny {
            let crow = &c1[((x >> 1) * cy + (y >> 1)) * cz..((x >> 1) * cy + (y >> 1) + 1) * cz];
            let row = &mut out[(x * ny + y) * nz..(x * ny + y + 1) * nz];
            for (pair, &c) in row.chunks_exact_mut(2).zip(crow) {
                pair[0] = c;
                pair[1] = c;
            }
        }
    }
}

/// Refine until every tile differs from its 26 neighbours by at most one level, keeping the octree
/// (relayout.py:98-105): Jacobi rounds `octree(min(lev, nbr_min(lev) + 1))` to the fixed point, every round over the
/// whole field. Returns the number of rounds, None when it did not converge in `max_iter` rounds (the reference raises;
/// never seen). The controller uses [`balance_sparse`] (same rounds, same result); this one is the cross-check.
pub(crate) fn balance_dense(lev: &mut Vec<Lev>, d: Dims, k: i32, s: &mut LevelScratch, max_iter: usize)
                            -> Option<usize> {
    let n = d.len();
    let mut new = std::mem::take(&mut s.new);
    new.clear();
    new.resize(n, 0);
    octree_in(lev, &mut new, d, k, s);
    std::mem::swap(lev, &mut new);
    let mut nbr = std::mem::take(&mut s.nbr);
    let mut tmp = std::mem::take(&mut s.tmp);
    let mut done = None;
    for it in 0..max_iter {
        nbr.clear();
        nbr.extend_from_slice(lev);
        nbr_op_in(&mut nbr, &mut tmp, d, 1, pmin);
        for (t, v) in nbr.iter_mut().enumerate() {
            *v = pmin(lev[t], *v + 1);
        }
        octree_in(&nbr, &mut new, d, k, s);
        if new == *lev {
            done = Some(it + 1);
            break;
        }
        std::mem::swap(lev, &mut new);
    }
    s.nbr = nbr;
    s.tmp = tmp;
    s.new = new;
    done
}

/// Scratch of [`balance_sparse`].
#[derive(Default)]
pub struct SparseScratch {
    pad: Vec<Lev>,
    pad_tmp: Vec<Lev>,
    blk: Vec<Lev>,
    out: Vec<Lev>,
    stage: Vec<Lev>,
    staged: Vec<usize>,
    dirty: Vec<bool>,
    cand: Vec<bool>,
    bmin: Vec<Lev>,
    bmax: Vec<Lev>,
    lvl: LevelScratch,
}

/// Min and max of block `b` (origin x0, y0, z0, size bs) of `lev`.
fn block_minmax(lev: &[Lev], d: Dims, x0: usize, y0: usize, z0: usize, bs: [usize; 3]) -> (Lev, Lev) {
    let [_, ny, nz] = d.n;
    let (mut lo, mut hi) = (Lev::MAX, Lev::MIN);
    for ix in 0..bs[0] {
        for iy in 0..bs[1] {
            let src = ((x0 + ix) * ny + y0 + iy) * nz + z0;
            for &v in &lev[src..src + bs[2]] {
                lo = lo.min(v);
                hi = hi.max(v);
            }
        }
    }
    (lo, hi)
}

/// Block size per axis: a multiple of 2^K (the octree of a tile only looks at its aligned 2^K group) dividing the axis,
/// at least 8 tiles where possible (fewer blocks, less ring overhead).
fn block_size(n: usize, k: i32) -> usize {
    let g = 1usize << k;
    let mut b = g;
    let mut m = 2;
    while g * m <= 16.max(g) {
        if n % (g * m) == 0 {
            b = g * m;
        }
        m += 1;
    }
    b
}

/// The same Jacobi rounds as [`balance_dense`], computed only where something can change: the domain is cut into blocks
/// aligned to multiples of 2^K; a round's new value of a tile depends on its block and the one-tile ring around it, so
/// round r recomputes only the blocks next to (or in) a block that changed in round r - 1 (round 1: all). Exactly the
/// dense iteration (same rounds, same fixed point, same round cap).
pub(crate) fn balance_sparse(lev: &mut Vec<Lev>, d: Dims, k: i32, ss: &mut SparseScratch, max_iter: usize)
                             -> Option<usize> {
    let n = d.len();
    if k <= 0 {
        lev.iter_mut().for_each(|v| *v = 0);
        return Some(1);
    }
    debug_assert_eq!(lev.len(), n);
    let [nx, ny, nz] = d.n;
    let bs = [block_size(nx, k), block_size(ny, k), block_size(nz, k)];
    let nb = [nx / bs[0], ny / bs[1], nz / bs[2]];
    let nblk = nb[0] * nb[1] * nb[2];
    let bd = Dims::new(bs);
    let pd = Dims::new([bs[0] + 2, bs[1] + 2, bs[2] + 2]);
    let bl = bd.len();
    ss.dirty.clear();
    ss.dirty.resize(nblk, true);
    ss.cand.clear();
    ss.cand.resize(nblk, false);
    ss.pad.clear();
    ss.pad.resize(pd.len(), 0);
    ss.blk.clear();
    ss.blk.resize(bl, 0);
    ss.out.clear();
    ss.out.resize(bl, 0);
    // round 0, the octree of the requirement, block by block (it only looks inside aligned 2^K groups): a block whose
    // clamped requirement is uniform (L) is its own octree. Then the per-block min / max: a uniform block (level L)
    // whose neighbour blocks are all >= L - 1 cannot change in a round (min(L, nbr_min + 1) = L everywhere in it, and
    // the octree of a uniform L block is L)
    ss.bmin.clear();
    ss.bmin.resize(nblk, 0);
    ss.bmax.clear();
    ss.bmax.resize(nblk, 0);
    let kl = k as Lev;
    for bx in 0..nb[0] {
        for by in 0..nb[1] {
            for bz in 0..nb[2] {
                let b = (bx * nb[1] + by) * nb[2] + bz;
                let (x0, y0, z0) = (bx * bs[0], by * bs[1], bz * bs[2]);
                let (lo, hi) = block_minmax(lev, d, x0, y0, z0, bs);
                let (clo, chi) = (lo.clamp(0, kl), hi.clamp(0, kl));
                if clo == chi {
                    if lo != clo || hi != chi {
                        for ix in 0..bs[0] {
                            for iy in 0..bs[1] {
                                let dst = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                                lev[dst..dst + bs[2]].iter_mut().for_each(|v| *v = clo);
                            }
                        }
                    }
                    ss.bmin[b] = clo;
                    ss.bmax[b] = clo;
                    continue;
                }
                for ix in 0..bs[0] {
                    for iy in 0..bs[1] {
                        let src = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                        let brow = (ix * bs[1] + iy) * bs[2];
                        ss.blk[brow..brow + bs[2]].copy_from_slice(&lev[src..src + bs[2]]);
                    }
                }
                octree_in(&ss.blk, &mut ss.out, bd, k, &mut ss.lvl);
                for ix in 0..bs[0] {
                    for iy in 0..bs[1] {
                        let dst = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                        let brow = (ix * bs[1] + iy) * bs[2];
                        lev[dst..dst + bs[2]].copy_from_slice(&ss.out[brow..brow + bs[2]]);
                    }
                }
                ss.bmin[b] = ss.out.iter().copied().min().unwrap();
                ss.bmax[b] = ss.out.iter().copied().max().unwrap();
            }
        }
    }
    for round in 0..max_iter {
        // candidates: dirty blocks and their 26 neighbours (round 1: every block)
        for b in 0..nblk {
            ss.cand[b] = false;
        }
        for bx in 0..nb[0] {
            for by in 0..nb[1] {
                for bz in 0..nb[2] {
                    let b = (bx * nb[1] + by) * nb[2] + bz;
                    if !ss.dirty[b] {
                        continue;
                    }
                    for cx in bx.saturating_sub(1)..=(bx + 1).min(nb[0] - 1) {
                        for cy in by.saturating_sub(1)..=(by + 1).min(nb[1] - 1) {
                            for cz in bz.saturating_sub(1)..=(bz + 1).min(nb[2] - 1) {
                                ss.cand[(cx * nb[1] + cy) * nb[2] + cz] = true;
                            }
                        }
                    }
                }
            }
        }
        ss.stage.clear();
        ss.staged.clear();
        for b in 0..nblk {
            ss.dirty[b] = false;
        }
        for bx in 0..nb[0] {
            for by in 0..nb[1] {
                for bz in 0..nb[2] {
                    let b = (bx * nb[1] + by) * nb[2] + bz;
                    if !ss.cand[b] {
                        continue;
                    }
                    if ss.bmin[b] == ss.bmax[b] {
                        let floor = ss.bmin[b] - 1;
                        let mut stable = true;
                        'nb: for cx in bx.saturating_sub(1)..=(bx + 1).min(nb[0] - 1) {
                            for cy in by.saturating_sub(1)..=(by + 1).min(nb[1] - 1) {
                                for cz in bz.saturating_sub(1)..=(bz + 1).min(nb[2] - 1) {
                                    if ss.bmin[(cx * nb[1] + cy) * nb[2] + cz] < floor {
                                        stable = false;
                                        break 'nb;
                                    }
                                }
                            }
                        }
                        if stable {
                            continue;
                        }
                    }
                    let (x0, y0, z0) = (bx * bs[0], by * bs[1], bz * bs[2]);
                    // the block with a one-tile ring (coordinates clamped = edge replication)
                    let mut q = 0;
                    for px in 0..bs[0] + 2 {
                        let gx = (x0 + px).saturating_sub(1).min(nx - 1);
                        for py in 0..bs[1] + 2 {
                            let gy = (y0 + py).saturating_sub(1).min(ny - 1);
                            let base = (gx * ny + gy) * nz;
                            for pz in 0..bs[2] + 2 {
                                let gz = (z0 + pz).saturating_sub(1).min(nz - 1);
                                ss.pad[q] = lev[base + gz];
                                q += 1;
                            }
                        }
                    }
                    nbr_op_in(&mut ss.pad, &mut ss.pad_tmp, pd, 1, pmin);
                    for ix in 0..bs[0] {
                        for iy in 0..bs[1] {
                            let src = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                            let prow = ((ix + 1) * pd.n[1] + iy + 1) * pd.n[2] + 1;
                            let brow = (ix * bs[1] + iy) * bs[2];
                            for iz in 0..bs[2] {
                                ss.blk[brow + iz] = pmin(lev[src + iz], ss.pad[prow + iz] + 1);
                            }
                        }
                    }
                    octree_in(&ss.blk, &mut ss.out, bd, k, &mut ss.lvl);
                    let mut same = true;
                    'cmp: for ix in 0..bs[0] {
                        for iy in 0..bs[1] {
                            let src = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                            let brow = (ix * bs[1] + iy) * bs[2];
                            if lev[src..src + bs[2]] != ss.out[brow..brow + bs[2]] {
                                same = false;
                                break 'cmp;
                            }
                        }
                    }
                    if !same {
                        ss.dirty[b] = true;
                        ss.staged.push(b);
                        ss.stage.extend_from_slice(&ss.out);
                    }
                }
            }
        }
        if ss.staged.is_empty() {
            return Some(round + 1);
        }
        // commit (Jacobi: every block of the round read the old field)
        for (j, &b) in ss.staged.iter().enumerate() {
            let bz = b % nb[2];
            let r = b / nb[2];
            let (bx, by) = (r / nb[1], r % nb[1]);
            let (x0, y0, z0) = (bx * bs[0], by * bs[1], bz * bs[2]);
            let blk = &ss.stage[j * bl..(j + 1) * bl];
            for ix in 0..bs[0] {
                for iy in 0..bs[1] {
                    let dst = ((x0 + ix) * ny + y0 + iy) * nz + z0;
                    let brow = (ix * bs[1] + iy) * bs[2];
                    lev[dst..dst + bs[2]].copy_from_slice(&blk[brow..brow + bs[2]]);
                }
            }
            ss.bmin[b] = blk.iter().copied().min().unwrap();
            ss.bmax[b] = blk.iter().copied().max().unwrap();
        }
    }
    None
}

fn to_lev(a: &[i32], k: i32) -> Vec<Lev> {
    a.iter().map(|&v| v.clamp(0, k.max(0)) as Lev).collect()
}

/// = relayout.octree_from_required / layout.octree_from_required (`req` clamped to [0, K]).
pub fn octree_from_required(req: &[i32], ntiles: [usize; 3], k: i32) -> Vec<i32> {
    let d = Dims::new(ntiles);
    let r = to_lev(req, k);
    let mut out = vec![0 as Lev; d.len()];
    octree_in(&r, &mut out, d, k, &mut LevelScratch::default());
    out.into_iter().map(|v| v as i32).collect()
}

/// The 2:1 balance did not reach its fixed point within 64 rounds (the reference raises RuntimeError).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct NotConverged;

/// = relayout.balance_21 / layout.balance_21: octree with 2:1 balance from any integer field (clamped to [0, K]).
pub fn balance_21(lev: &[i32], ntiles: [usize; 3], k: i32) -> Result<Vec<i32>, NotConverged> {
    let d = Dims::new(ntiles);
    let mut l = to_lev(lev, k);
    if balance_sparse(&mut l, d, k, &mut SparseScratch::default(), 64).is_none() {
        return Err(NotConverged);
    }
    Ok(l.into_iter().map(|v| v as i32).collect())
}

/// [`balance_21`] with every Jacobi round over the whole field (the reference's literal iteration; a cross-check of
/// the block-sparse rounds). Also returns the number of rounds.
pub fn balance_21_dense(lev: &[i32], ntiles: [usize; 3], k: i32) -> Result<(Vec<i32>, usize), NotConverged> {
    let d = Dims::new(ntiles);
    let mut l = to_lev(lev, k);
    let r = balance_dense(&mut l, d, k, &mut LevelScratch::default(), 64).ok_or(NotConverged)?;
    Ok((l.into_iter().map(|v| v as i32).collect(), r))
}

/// = layout.is_octree: `octree_from_required(lev) == lev` (values outside [0, K] are not an octree).
pub fn is_octree(lev: &[i32], ntiles: [usize; 3], k: i32) -> bool {
    lev.iter().all(|&v| v >= 0 && v <= k.max(0)) && octree_from_required(lev, ntiles, k) == lev
}

/// = layout.is_balanced: every tile at most one level coarser than the finest of its 26 neighbours.
pub fn is_balanced(lev: &[i32], ntiles: [usize; 3]) -> bool {
    let m = nbr_min(lev, Dims::new(ntiles), 1);
    lev.iter().zip(&m).all(|(&a, &b)| a as i64 <= b as i64 + 1)
}

/// Sum of the 27 neighbours in torch's avg_pool3d order (x offset outermost, z innermost), float32, divided by 27.
#[inline]
fn box27(a: &[f32], d: Dims, x: usize, y: usize, z: usize, replicate: bool) -> f32 {
    let [nx, ny, nz] = d.n;
    let mut s = 0.0f32;
    for dx in -1i64..=1 {
        let xx = x as i64 + dx;
        let xo = xx < 0 || xx >= nx as i64;
        let xc = xx.clamp(0, nx as i64 - 1) as usize;
        for dy in -1i64..=1 {
            let yy = y as i64 + dy;
            let yo = yy < 0 || yy >= ny as i64;
            let yc = yy.clamp(0, ny as i64 - 1) as usize;
            let base = (xc * ny + yc) * nz;
            for dz in -1i64..=1 {
                let zz = z as i64 + dz;
                let zo = zz < 0 || zz >= nz as i64;
                if !replicate && (xo || yo || zo) {
                    continue; // zero padding: + 0.0 changes nothing
                }
                s += a[base + zz.clamp(0, nz as i64 - 1) as usize];
            }
        }
    }
    s / 27.0f32
}

/// Mean over the 3^3 neighbourhood of the tiles where `mask` is set (all when None), torch's float32 summation order;
/// `replicate`: edge-replicated padding (droplet_caps' thin test), else zero padding (relayout.box_mean). Tiles whose
/// whole neighbourhood is 0.0 or 1.0 take the exact value without the 27-term sum (`full_nbr`: nbr_min of
/// `a == 1.0`). Elsewhere `out` is left as it is.
pub(crate) fn box_mean_masked(a: &[f32], d: Dims, out: &mut [f32], mask: Option<&[bool]>, replicate: bool,
                              full_nbr: Option<&[u8]>) {
    let [nx, ny, nz] = d.n;
    for x in 0..nx {
        for y in 0..ny {
            for z in 0..nz {
                let t = d.idx(x, y, z);
                if let Some(m) = mask {
                    if !m[t] {
                        continue;
                    }
                }
                if let Some(f) = full_nbr {
                    let interior = replicate
                        || (x > 0 && y > 0 && z > 0 && x + 1 < nx && y + 1 < ny && z + 1 < nz);
                    if f[t] != 0 && interior {
                        out[t] = 1.0;
                        continue;
                    }
                }
                out[t] = box27(a, d, x, y, z, replicate);
            }
        }
    }
}

/// = relayout.box_mean: 3^3 mean with zero padding (always / 27), float32 in torch's summation order.
pub fn box_mean(a: &[f32], ntiles: [usize; 3]) -> Vec<f32> {
    let d = Dims::new(ntiles);
    let mut out = vec![0.0f32; d.len()];
    box_mean_masked(a, d, &mut out, None, false, None);
    out
}

/// 3^3 mean with edge-replicated padding (relayout.py:294, the thin-feature test), float32 in torch's summation order.
pub fn box_mean_replicate(a: &[f32], ntiles: [usize; 3]) -> Vec<f32> {
    let d = Dims::new(ntiles);
    let mut out = vec![0.0f32; d.len()];
    box_mean_masked(a, d, &mut out, None, true, None);
    out
}

/// Box dilation of a 0/1 field by `r` tiles along one axis ([outer][n][inner] view), edge-clamped window.
fn dilate_axis(a: &[u8], out: &mut [u8], outer: usize, n: usize, inner: usize, r: usize, cnt: &mut Vec<u32>) {
    let plane = n * inner;
    cnt.clear();
    cnt.resize(inner, 0);
    for o in 0..outer {
        let a = &a[o * plane..(o + 1) * plane];
        let out = &mut out[o * plane..(o + 1) * plane];
        cnt.iter_mut().for_each(|c| *c = 0);
        for i in 0..=r.min(n - 1) {
            for j in 0..inner {
                cnt[j] += a[i * inner + j] as u32;
            }
        }
        for i in 0..n {
            for j in 0..inner {
                out[i * inner + j] = (cnt[j] > 0) as u8;
            }
            if i + r + 1 < n {
                let row = &a[(i + r + 1) * inner..(i + r + 2) * inner];
                for j in 0..inner {
                    cnt[j] += row[j] as u32;
                }
            }
            if i >= r {
                let row = &a[(i - r) * inner..(i - r + 1) * inner];
                for j in 0..inner {
                    cnt[j] -= row[j] as u32;
                }
            }
        }
    }
}

/// = AMPM._flat_tiles (ampm.py:371-390): tiles whose particles see only true DOFs. A level-e tile is flat iff no tile
/// within ceil(3/4 2^e) tiles (Chebyshev, edge-replicated) is coarser than e. Returns 0/1 per tile.
pub fn flat_tiles(lev: &[i32], ntiles: [usize; 3], k: i32) -> Vec<i32> {
    let d = Dims::new(ntiles);
    assert_eq!(lev.len(), d.len());
    let [nx, ny, nz] = d.n;
    let mut flat = vec![0i32; d.len()];
    let mut b = vec![0u8; d.len()];
    let mut t1 = vec![0u8; d.len()];
    let mut cnt = Vec::new();
    for e in 0..=k.max(0) {
        if !lev.iter().any(|&v| v == e) {
            continue;
        }
        let r = (0.75 * (1u64 << e) as f64).ceil() as usize;
        for (o, &v) in b.iter_mut().zip(lev) {
            *o = (v > e) as u8;
        }
        dilate_axis(&b, &mut t1, 1, nx, ny * nz, r, &mut cnt);
        dilate_axis(&t1, &mut b, nx, ny, nz, r, &mut cnt);
        dilate_axis(&b, &mut t1, nx * ny, nz, 1, r, &mut cnt);
        for t in 0..d.len() {
            if lev[t] == e && t1[t] == 0 {
                flat[t] = 1;
            }
        }
    }
    flat
}
