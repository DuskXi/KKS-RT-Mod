//! Particle split / merge on a tile layout (relayout.py:729-1061; reference mucus/adaptive/resample.py), double
//! precision. New particles (split children, merged particles) refer their spin to the NOMINAL second moment
//! h^2/4 I of their level (the engine's next P2G re-spins everybody to the composite D_p); the others keep D and W.
//! Mass, momentum, the volume sum V0 J and APIC angular momentum are conserved exactly (to round-off).
//!
//! The particle order of every stage is the reference's: the untouched particles in their order, then the new ones
//! (split children parent by parent in the sign order (-,-,-), (-,-,+), ..., (+,+,+); merged particles by ascending
//! bin key).

use crate::field::Dims;
use crate::particles::{cross, inv3, matmul, matvec, scale, solve_w, spin, Particles, Totals, M3, V3, ZERO3};

/// What the resampling needs of a layout: the leaf level per finest tile (relayout.TileLayout, relayout.py:733-786).
/// `keep_fine` (optional, per tile): under-resolved features whose finer-than-leaf particles are not merged.
#[derive(Clone, Debug)]
pub struct TileLayout {
    pub h0: f64,
    pub k: i32,
    pub dims: Dims,
    pub tile: usize,
    pub lev: Vec<i32>,
    pub keep_fine: Option<Vec<bool>>,
    ncell: [i64; 3],
    hi: [f64; 3],
    shift: Option<u32>,
}

impl TileLayout {
    pub fn new(h0: f64, k: i32, ntiles: [usize; 3], lev: &[i32], keep_fine: Option<&[bool]>) -> Self {
        Self::with_tile(h0, k, ntiles, lev, keep_fine, 4)
    }

    pub fn with_tile(h0: f64, k: i32, ntiles: [usize; 3], lev: &[i32], keep_fine: Option<&[bool]>, tile: usize)
                     -> Self {
        let dims = Dims::new(ntiles);
        assert_eq!(lev.len(), dims.len());
        if let Some(kf) = keep_fine {
            assert_eq!(kf.len(), dims.len());
        }
        let ncell = [0, 1, 2].map(|a| (ntiles[a] * tile) as i64);
        TileLayout {
            h0,
            k,
            dims,
            tile,
            lev: lev.to_vec(),
            keep_fine: keep_fine.map(|k| k.to_vec()),
            ncell,
            hi: [0, 1, 2].map(|a| ncell[a] as f64 * h0),
            shift: if tile.is_power_of_two() { Some(tile.trailing_zeros()) } else { None },
        }
    }

    /// h_k = h0 2^k.
    #[inline]
    pub fn h(&self, k: i32) -> f64 {
        self.h0 * (1i64 << k) as f64
    }

    /// Finest tile containing x (cells clamped into the domain).
    #[inline]
    pub fn tile_of(&self, x: &V3) -> usize {
        let mut t = [0usize; 3];
        for a in 0..3 {
            let c = ((x[a] / self.h0).floor() as i64).max(0).min(self.ncell[a] - 1);
            t[a] = match self.shift {
                Some(s) => (c >> s) as usize,
                None => c.div_euclid(self.tile as i64) as usize,
            };
        }
        self.dims.idx(t[0], t[1], t[2])
    }

    /// Leaf level at x.
    #[inline]
    pub fn level_at(&self, x: &V3) -> i32 {
        self.lev[self.tile_of(x)]
    }

    /// x sits in a keep_fine tile.
    #[inline]
    pub fn kept(&self, x: &V3) -> bool {
        match &self.keep_fine {
            None => false,
            Some(k) => k[self.tile_of(x)],
        }
    }

    /// Into [eps, hi - eps], eps = 1e-6 h0.
    #[inline]
    pub fn clamp(&self, x: V3) -> V3 {
        let eps = 1e-6 * self.h0;
        [0, 1, 2].map(|a| x[a].max(eps).min(self.hi[a] - eps))
    }
}

/// Nominal basis second moment of level lam: h^2/4 I (relayout.nominal_D).
#[inline]
pub fn nominal_d(h0: f64, lam: i32) -> M3 {
    let h = h0 * 2f64.powi(lam);
    let s = 0.25 * h * h;
    [[s, 0.0, 0.0], [0.0, s, 0.0], [0.0, 0.0, s]]
}

const SIGNS: [[f64; 3]; 8] = [
    [-1.0, -1.0, -1.0],
    [-1.0, -1.0, 1.0],
    [-1.0, 1.0, -1.0],
    [-1.0, 1.0, 1.0],
    [1.0, -1.0, -1.0],
    [1.0, -1.0, 1.0],
    [1.0, 1.0, -1.0],
    [1.0, 1.0, 1.0],
];

/// The 8 children of particle i of `p`, one level finer, appended to `out` (relayout.split_once, relayout.py:816-837).
pub fn split_into(out: &mut Particles, p: &Particles, i: usize, lay: &TileLayout) {
    let lam = p.lam[i];
    let h = lay.h0 * 2f64.powi(lam);
    let e = h / 8.0;
    let x = p.x[i];
    let mut xk = [[0.0; 3]; 8];
    for (k, s) in SIGNS.iter().enumerate() {
        xk[k] = lay.clamp([x[0] + e * s[0], x[1] + e * s[1], x[2] + e * s[2]]);
    }
    let dk = nominal_d(lay.h0, lam - 1);
    let mut xc = [0.0; 3];
    for a in 0..3 {
        let mut s = 0.0;
        for k in xk.iter() {
            s += k[a];
        }
        xc[a] = s / 8.0;
    }
    let mut d = [[0.0; 3]; 8];
    for k in 0..8 {
        d[k] = [xk[k][0] - xc[0], xk[k][1] - xc[1], xk[k][2] - xc[2]];
    }
    let m = p.m[i];
    let mk = m / 8.0;
    let mut dd = ZERO3;
    for a in 0..3 {
        for b in 0..3 {
            let mut s = 0.0;
            for dk_ in d.iter() {
                s += dk_[a] * dk_[b];
            }
            dd[a][b] = s;
        }
    }
    let qo = scale(&dd, mk);
    let qd = scale(&dk, 8.0 * mk);
    let c = p.c[i];
    let s_eff = spin(&p.c_eff(i), &scale(&p.d[i], m));
    let xr = [x[0] - xc[0], x[1] - xc[1], x[2] - xc[2]];
    let xv = cross(&xr, &p.v[i]);
    let lt = [s_eff[0] + m * xv[0], s_eff[1] + m * xv[1], s_eff[2] + m * xv[2]];
    let so = spin(&c, &qo);
    let wn = solve_w(&c, &qd, &[lt[0] - so[0], lt[1] - so[1], lt[2] - so[2]]);
    let v = p.v[i];
    let m2 = scale(&p.m2[i], 0.25);
    let v0 = p.v0[i] / 8.0;
    for k in 0..8 {
        let cd = matvec(&c, &d[k]);
        let vk = [v[0] + cd[0], v[1] + cd[1], v[2] + cd[2]];
        let aux = if p.naux > 0 { p.aux_of(i) } else { &[][..] };
        out.push(xk[k], vk, c, p.j[i], mk, v0, lam - 1, m2, p.mat[i], dk, wn, aux);
    }
}

/// Groups of candidate particles `ci` sharing a bin of edge `edge` (lattice shifted by `shift`) and material, groups
/// with >= `min_count` members (relayout._bin_groups, relayout.py:840-848). Returns (members in `ci` order, group
/// index per member, number of groups), groups numbered by ascending bin key; None when there is none.
pub fn bin_groups(p: &Particles, lay: &TileLayout, ci: &[usize], edge: f64, shift: f64, min_count: usize)
                  -> Option<(Vec<usize>, Vec<usize>, usize)> {
    if ci.is_empty() {
        return None;
    }
    let nb = lay.ncell.map(|c| (c as f64 * lay.h0 / edge).round() as i64 + 3);
    let mut kp: Vec<(i64, u32)> = ci
        .iter()
        .enumerate()
        .map(|(pos, &i)| {
            let x = p.x[i];
            let b = [0, 1, 2].map(|a| ((x[a] + shift) / edge).floor() as i64 + 1);
            (((p.mat[i] as i64 * nb[0] + b[0]) * nb[1] + b[1]) * nb[2] + b[2], pos as u32)
        })
        .collect();
    kp.sort_unstable();
    let mut gid = vec![usize::MAX; ci.len()];
    let mut g = 0usize;
    let mut s = 0usize;
    while s < kp.len() {
        let mut e = s + 1;
        while e < kp.len() && kp[e].0 == kp[s].0 {
            e += 1;
        }
        if e - s >= min_count {
            for q in &kp[s..e] {
                gid[q.1 as usize] = g;
            }
            g += 1;
        }
        s = e;
    }
    if g == 0 {
        return None;
    }
    let mut gi = Vec::new();
    let mut ginv = Vec::new();
    for (pos, &i) in ci.iter().enumerate() {
        if gid[pos] != usize::MAX {
            gi.push(i);
            ginv.push(gid[pos]);
        }
    }
    Some((gi, ginv, g))
}

/// Merge each group (members `gi`, group index `ginv`, `ng` groups) into one particle of level `new_lam`, conserving
/// mass, momentum, volume and APIC angular momentum (relayout._merge_groups, relayout.py:851-881). The result: the
/// particles not in a group (in order), then the merged ones by group index.
pub fn merge_groups(mut p: Particles, lay: &TileLayout, gi: &[usize], ginv: &[usize], ng: usize, new_lam: i32)
                    -> Particles {
    let na = p.naux;
    let mut m = vec![0.0; ng];
    let mut v0 = vec![0.0; ng];
    let mut vc = vec![0.0; ng];
    let mut xs = vec![[0.0; 3]; ng];
    let mut vs = vec![[0.0; 3]; ng];
    for (&i, &g) in gi.iter().zip(ginv) {
        let mi = p.m[i];
        m[g] += mi;
        v0[g] += p.v0[i];
        vc[g] += p.v0[i] * p.j[i];
        for a in 0..3 {
            xs[g][a] += mi * p.x[i][a];
            vs[g][a] += mi * p.v[i][a];
        }
    }
    for g in 0..ng {
        for a in 0..3 {
            xs[g][a] /= m[g];
            vs[g][a] /= m[g];
        }
    }
    let mut qm = vec![ZERO3; ng];
    let mut bm = vec![ZERO3; ng];
    let mut lt = vec![[0.0; 3]; ng];
    let mut m2 = vec![ZERO3; ng];
    let mut mat = vec![0i32; ng];
    let mut aux = vec![0.0; ng * na];
    for (&i, &g) in gi.iter().zip(ginv) {
        let mi = p.m[i];
        let x = p.x[i];
        let v = p.v[i];
        let d = [x[0] - xs[g][0], x[1] - xs[g][1], x[2] - xs[g][2]];
        let dg = &p.d[i];
        let cd = matmul(&p.c[i], dg);
        let pm2 = &p.m2[i];
        for a in 0..3 {
            for b in 0..3 {
                let dab = d[a] * d[b];
                qm[g][a][b] += mi * (dab + dg[a][b]);
                bm[g][a][b] += mi * (v[a] * d[b] + cd[a][b]);
                m2[g][a][b] += mi * (dab + pm2[a][b]);
            }
        }
        let xv = cross(&d, &v);
        let s = spin(&p.c_eff(i), &scale(dg, mi));
        for a in 0..3 {
            lt[g][a] += mi * xv[a] + s[a];
        }
        mat[g] = p.mat[i];
        if na > 0 {
            let src = p.aux_of(i);
            let dst = &mut aux[g * na..(g + 1) * na];
            for q in 0..na {
                dst[q] += mi * src[q];
            }
        }
    }
    let mut keep = vec![true; p.len()];
    for &i in gi {
        keep[i] = false;
    }
    let mut out = Particles::with_capacity(na, ng);
    let dn = crate::resample::nominal_d(lay.h0, new_lam);
    let mut abuf = vec![0.0; na];
    for g in 0..ng {
        let mg = m[g];
        let gv = matmul(&bm[g], &inv3(&qm[g]));
        let wn = solve_w(&gv, &scale(&dn, mg), &lt[g]);
        let mut m2g = m2[g]; // (torch divides: M2 / m)
        for row in m2g.iter_mut() {
            for x in row.iter_mut() {
                *x /= mg;
            }
        }
        for q in 0..na {
            abuf[q] = aux[g * na + q] / mg;
        }
        out.push(xs[g], vs[g], gv, vc[g] / v0[g], mg, v0[g], new_lam, m2g, mat[g], dn, wn, &abuf);
    }
    p.retain(&keep);
    p.append(&out);
    p
}

/// Merge level-`lam` particles whose leaf is coarser into level lam + 1, per aligned bin of edge h_lam (8 nominal
/// particles), bins with >= min_merge members holding >= min_fill of a nominal level-(lam+1) particle; keep_fine
/// tiles keep their fine particles (relayout.merge_level, relayout.py:884-902). Returns (particles, merges).
pub fn merge_level(p: Particles, lay: &TileLayout, lam: i32, min_merge: usize, min_fill: f64) -> (Particles, usize) {
    let ci: Vec<usize> = (0..p.len())
        .filter(|&i| p.lam[i] == lam && lay.level_at(&p.x[i]) > lam && !lay.kept(&p.x[i]))
        .collect();
    if ci.is_empty() {
        return (p, 0);
    }
    let Some((mut gi, mut ginv, mut ng)) = bin_groups(&p, lay, &ci, lay.h(lam), 0.0, min_merge) else {
        return (p, 0);
    };
    if min_fill > 0.0 {
        let mut vol = vec![0.0; ng];
        for (&i, &g) in gi.iter().zip(&ginv) {
            vol[g] += p.v0[i];
        }
        let thr = min_fill * (0.5 * lay.h(lam + 1)).powf(3.0);
        let full: Vec<bool> = vol.iter().map(|&v| v >= thr).collect();
        if !full.iter().any(|&b| b) {
            return (p, 0);
        }
        let mut rank = vec![usize::MAX; ng];
        let mut r = 0;
        for g in 0..ng {
            if full[g] {
                rank[g] = r;
                r += 1;
            }
        }
        let (gi2, ginv2): (Vec<usize>, Vec<usize>) =
            gi.iter().zip(&ginv).filter(|(_, &g)| full[g]).map(|(&i, &g)| (i, rank[g])).unzip();
        gi = gi2;
        ginv = ginv2;
        ng = r;
    }
    let q = merge_groups(p, lay, &gi, &ginv, ng, lam + 1);
    (q, ng)
}

/// For each particle of `si`: the nearest particle of `hi` with the same material and its distance, among the hosts
/// within one bin of edge `edge` per axis; ties: the smaller index into `hi` (relayout._nearest_host, 905-932).
fn nearest_host(p: &Particles, lay: &TileLayout, si: &[usize], hi: &[usize], edge: f64) -> (Vec<usize>, Vec<f64>) {
    let nb = lay.ncell.map(|c| (c as f64 * lay.h0 / edge).round() as i64 + 3);
    let key = |mat: i32, b: [i64; 3]| ((mat as i64 * nb[0] + b[0]) * nb[1] + b[1]) * nb[2] + b[2];
    let bin = |x: &V3| [0, 1, 2].map(|a| (x[a] / edge).floor() as i64 + 1);
    let mut ks: Vec<(i64, u32)> = hi.iter().enumerate().map(|(j, &i)| (key(p.mat[i], bin(&p.x[i])), j as u32)).collect();
    ks.sort_unstable(); // (key, j): within a key ascending j = the reference's stable argsort
    let mut best = vec![usize::MAX; si.len()];
    let mut dist = vec![f64::INFINITY; si.len()];
    for (s, &i) in si.iter().enumerate() {
        let xs = p.x[i];
        let bs = bin(&xs);
        for oa in -1..=1i64 {
            for ob in -1..=1i64 {
                for oc in -1..=1i64 {
                    let kq = key(p.mat[i], [bs[0] + oa, bs[1] + ob, bs[2] + oc]);
                    let st = ks.partition_point(|e| e.0 < kq);
                    for e in &ks[st..] {
                        if e.0 != kq {
                            break;
                        }
                        let j = e.1 as usize;
                        let xh = p.x[hi[j]];
                        let dx = [xs[0] - xh[0], xs[1] - xh[1], xs[2] - xh[2]];
                        let dd = (dx[0] * dx[0] + dx[1] * dx[1] + dx[2] * dx[2]).sqrt();
                        if dd < dist[s] || (dd == dist[s] && j < best[s]) {
                            dist[s] = dd;
                            best[s] = j;
                        }
                    }
                }
            }
        }
    }
    (best, dist)
}

/// Merge every level-`lam` particle lighter than tiny x nominal into its nearest same-level, same-material neighbour
/// within h_lam (relayout.absorb_tiny, relayout.py:935-951). Returns (particles, groups).
pub fn absorb_tiny(p: Particles, lay: &TileLayout, lam: i32, tiny: f64) -> (Particles, usize) {
    let nominal = (0.5 * lay.h(lam)).powf(3.0);
    let small: Vec<bool> = (0..p.len()).map(|i| p.lam[i] == lam && p.v0[i] < tiny * nominal).collect();
    if !small.iter().any(|&b| b) {
        return (p, 0);
    }
    let si: Vec<usize> = (0..p.len()).filter(|&i| small[i]).collect();
    let hi: Vec<usize> = (0..p.len()).filter(|&i| p.lam[i] == lam && !small[i]).collect();
    if hi.is_empty() {
        return (p, 0);
    }
    let h = lay.h(lam);
    let (best, dist) = nearest_host(&p, lay, &si, &hi, h);
    let ok: Vec<usize> = (0..si.len()).filter(|&s| dist[s] <= h).collect();
    if ok.is_empty() {
        return (p, 0);
    }
    let host: Vec<usize> = ok.iter().map(|&s| hi[best[s]]).collect();
    let mut uh = host.clone();
    uh.sort_unstable();
    uh.dedup();
    let rank = |x: usize| uh.binary_search(&x).unwrap();
    let mut gi: Vec<usize> = ok.iter().map(|&s| si[s]).collect();
    let mut ginv: Vec<usize> = host.iter().map(|&x| rank(x)).collect();
    for (r, &x) in uh.iter().enumerate() {
        gi.push(x);
        ginv.push(r);
    }
    let ng = uh.len();
    let q = merge_groups(p, lay, &gi, &ginv, ng, lam);
    (q, ng)
}

/// Merge LIGHT particles (V0 < light x nominal) at their leaf's level sharing a bin of one particle spacing h_lam/2,
/// two passes (the second on a lattice shifted by h_lam/4) (relayout.consolidate_level, relayout.py:954-967).
pub fn consolidate_level(mut p: Particles, lay: &TileLayout, lam: i32, light: f64) -> (Particles, usize) {
    let nominal = (0.5 * lay.h(lam)).powf(3.0);
    let mut g_tot = 0;
    for shift in [0.0, 0.25 * lay.h(lam)] {
        let ci: Vec<usize> = (0..p.len())
            .filter(|&i| p.lam[i] == lam && lay.level_at(&p.x[i]) == lam && p.v0[i] < light * nominal)
            .collect();
        if ci.len() < 2 {
            break;
        }
        let Some((gi, ginv, ng)) = bin_groups(&p, lay, &ci, 0.5 * lay.h(lam), shift, 2) else {
            continue;
        };
        p = merge_groups(p, lay, &gi, &ginv, ng, lam);
        g_tot += ng;
    }
    (p, g_tot)
}

/// Resampling parameters (relayout.resample defaults).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct ResampleParams {
    pub min_merge: usize,
    pub light: f64,
    pub min_fill: f64,
    pub tiny: f64,
}

impl Default for ResampleParams {
    fn default() -> Self {
        ResampleParams { min_merge: 2, light: 0.6, min_fill: 0.5, tiny: 0.1 }
    }
}

#[derive(Clone, Copy, Debug, Default, PartialEq, Eq)]
pub struct ResampleStats {
    /// parents split (each into 8)
    pub n_split: usize,
    /// merge groups (level up)
    pub n_merge: usize,
    /// light-particle consolidation groups
    pub n_consolidate: usize,
    /// dust absorption groups
    pub n_tiny: usize,
    /// resample_local: misplaced particles that went through the stages
    pub n_local: usize,
}

impl ResampleStats {
    /// Anything split or merged (the particles must be reloaded).
    pub fn changed(&self) -> bool {
        self.n_split + self.n_merge + self.n_consolidate + self.n_tiny > 0
    }
}

/// = relayout.resample (relayout.py:970-1011): splits (recursive, up to K + 1 rounds), merges finest first, light
/// particle consolidation (light > 0), dust absorption (tiny > 0).
pub fn resample(mut p: Particles, lay: &TileLayout, prm: ResampleParams) -> (Particles, ResampleStats) {
    let mut st = ResampleStats::default();
    for _ in 0..=lay.k {
        let s: Vec<bool> = (0..p.len()).map(|i| p.lam[i] > lay.level_at(&p.x[i])).collect();
        let ns = s.iter().filter(|&&b| b).count();
        if ns == 0 {
            break;
        }
        st.n_split += ns;
        let mut ch = Particles::with_capacity(p.naux, 8 * ns);
        for i in 0..p.len() {
            if s[i] {
                split_into(&mut ch, &p, i, lay);
            }
        }
        let keep: Vec<bool> = s.iter().map(|&b| !b).collect();
        p.retain(&keep);
        p.append(&ch);
    }
    for lam in 0..lay.k {
        let (q, g) = merge_level(p, lay, lam, prm.min_merge, prm.min_fill);
        p = q;
        st.n_merge += g;
    }
    if prm.light > 0.0 {
        for lam in 0..=lay.k {
            let (q, g) = consolidate_level(p, lay, lam, prm.light);
            p = q;
            st.n_consolidate += g;
        }
    }
    if prm.tiny > 0.0 {
        for lam in 0..=lay.k {
            let (q, g) = absorb_tiny(p, lay, lam, prm.tiny);
            p = q;
            st.n_tiny += g;
        }
    }
    (p, st)
}

/// = relayout.resample_local (relayout.py:1014-1029): splits and merges touching only the particles whose level
/// differs from their leaf's (finer than the leaf in a keep_fine tile: not misplaced). Same particles as
/// resample(light = 0, tiny = 0) up to the order: the well-placed ones first (in order), then the resampled subset.
/// Returns the input untouched (stats all 0) when nothing is misplaced.
pub fn resample_local(mut p: Particles, lay: &TileLayout, min_merge: usize, min_fill: f64)
                      -> (Particles, ResampleStats) {
    let mis: Vec<bool> = (0..p.len())
        .map(|i| {
            let e = lay.level_at(&p.x[i]);
            let l = p.lam[i];
            l != e && !(l < e && lay.kept(&p.x[i]))
        })
        .collect();
    let n_mis = mis.iter().filter(|&&b| b).count();
    if n_mis == 0 {
        return (p, ResampleStats::default());
    }
    let sub = p.select(&mis);
    let prm = ResampleParams { min_merge, light: 0.0, min_fill, tiny: 0.0 };
    let (sub, mut st) = resample(sub, lay, prm);
    st.n_local = n_mis;
    let keep: Vec<bool> = mis.iter().map(|&b| !b).collect();
    p.retain(&keep);
    p.append(&sub);
    (p, st)
}

/// Conservation errors of a resampling (the reference's check=True statistics): dm, max |dP|, dV, max |dL|, max |L0|.
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Conservation {
    pub dm: f64,
    pub dp: f64,
    pub dv: f64,
    pub dl: f64,
    pub l: f64,
}

pub fn conservation(before: &Totals, after: &Totals) -> Conservation {
    let mx = |a: V3, b: V3| (0..3).map(|i| (a[i] - b[i]).abs()).fold(0.0, f64::max);
    Conservation {
        dm: after.mass - before.mass,
        dp: mx(after.momentum, before.momentum),
        dv: after.volume - before.volume,
        dl: mx(after.angular, before.angular),
        l: before.angular.iter().map(|x| x.abs()).fold(0.0, f64::max),
    }
}

/// Particles at 8 ppc of each leaf's level on a lattice aligned to the LEAF (relayout.seed_box_levels,
/// relayout.py:1033-1061): x = leaf corner + (j + 1/2 + 1e-3) h_k / 2, j = 0..7 per axis (tile 4); `inside` selects
/// the liquid. Returns positions and levels, level by level (ascending), leaves in C order.
pub fn seed_box_levels(lev: &[i32], ntiles: [usize; 3], h0: f64, inside: impl Fn(&V3) -> bool, tile: usize)
                       -> (Vec<V3>, Vec<i32>) {
    let d = Dims::new(ntiles);
    assert_eq!(lev.len(), d.len());
    let ts = tile as f64 * h0;
    let mut levels: Vec<i32> = lev.to_vec();
    levels.sort_unstable();
    levels.dedup();
    let mut xs = Vec::new();
    let mut lam = Vec::new();
    for &k in &levels {
        let s = 1usize << k;
        let hk = h0 * s as f64;
        let n1 = ((s as f64 * ts) / (0.5 * hk)).round() as usize;
        let o: Vec<f64> = (0..n1).map(|j| ((j as f64 + 0.5) + 1e-3) * 0.5 * hk).collect();
        let [nx, ny, nz] = d.n;
        for gx in (0..nx).step_by(s) {
            for gy in (0..ny).step_by(s) {
                for gz in (0..nz).step_by(s) {
                    if lev[d.idx(gx, gy, gz)] != k {
                        continue;
                    }
                    let corner = [gx as f64 * ts, gy as f64 * ts, gz as f64 * ts];
                    for &a in &o {
                        for &b in &o {
                            for &c in &o {
                                let x = [corner[0] + a, corner[1] + b, corner[2] + c];
                                if inside(&x) {
                                    xs.push(x);
                                    lam.push(k);
                                }
                            }
                        }
                    }
                }
            }
        }
    }
    (xs, lam)
}
