//! Particle state and the APIC spin algebra (mucus/adaptive/particles.py), double precision like the reference's
//! resampling (the engine exports float32 particles as float64 for it, ampm.py:445-472, and loads them back).

pub type V3 = [f64; 3];
/// Row-major 3x3: `m[a][b]`.
pub type M3 = [[f64; 3]; 3];

pub const ZERO3: M3 = [[0.0; 3]; 3];

#[inline]
pub fn eye(s: f64) -> M3 {
    [[s, 0.0, 0.0], [0.0, s, 0.0], [0.0, 0.0, s]]
}

#[inline]
pub fn matmul(a: &M3, b: &M3) -> M3 {
    let mut c = ZERO3;
    for i in 0..3 {
        for j in 0..3 {
            c[i][j] = a[i][0] * b[0][j] + a[i][1] * b[1][j] + a[i][2] * b[2][j];
        }
    }
    c
}

#[inline]
pub fn matvec(a: &M3, v: &V3) -> V3 {
    [
        a[0][0] * v[0] + a[0][1] * v[1] + a[0][2] * v[2],
        a[1][0] * v[0] + a[1][1] * v[1] + a[1][2] * v[2],
        a[2][0] * v[0] + a[2][1] * v[1] + a[2][2] * v[2],
    ]
}

#[inline]
pub fn scale(a: &M3, s: f64) -> M3 {
    let mut c = *a;
    for r in c.iter_mut() {
        for x in r.iter_mut() {
            *x *= s;
        }
    }
    c
}

#[inline]
pub fn add(a: &M3, b: &M3) -> M3 {
    let mut c = *a;
    for i in 0..3 {
        for j in 0..3 {
            c[i][j] += b[i][j];
        }
    }
    c
}

#[inline]
pub fn cross(a: &V3, b: &V3) -> V3 {
    [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]]
}

/// spin(C, Q)_a = eps_abc (C Q)_cb = (M21 - M12, M02 - M20, M10 - M01), M = C Q.
#[inline]
pub fn spin(c: &M3, q: &M3) -> V3 {
    let m = matmul(c, q);
    [m[2][1] - m[1][2], m[0][2] - m[2][0], m[1][0] - m[0][1]]
}

/// [w]x with [w]x u = w x u.
#[inline]
pub fn skew(w: &V3) -> M3 {
    [[0.0, -w[2], w[1]], [w[2], 0.0, -w[0]], [-w[1], w[0], 0.0]]
}

/// Solve A x = b, Gaussian elimination with partial pivoting (LAPACK getrf/getrs order of pivots).
pub fn solve3(a: &M3, b: &V3) -> V3 {
    let mut m = *a;
    let mut r = *b;
    for col in 0..3 {
        let mut p = col;
        for row in col + 1..3 {
            if m[row][col].abs() > m[p][col].abs() {
                p = row;
            }
        }
        if p != col {
            m.swap(p, col);
            r.swap(p, col);
        }
        for row in col + 1..3 {
            let f = m[row][col] / m[col][col];
            for k in col..3 {
                m[row][k] -= f * m[col][k];
            }
            r[row] -= f * r[col];
        }
    }
    let mut x = [0.0; 3];
    for i in (0..3).rev() {
        let mut s = r[i];
        for k in i + 1..3 {
            s -= m[i][k] * x[k];
        }
        x[i] = s / m[i][i];
    }
    x
}

/// Inverse by partial-pivoting elimination (column by column).
pub fn inv3(a: &M3) -> M3 {
    let c0 = solve3(a, &[1.0, 0.0, 0.0]);
    let c1 = solve3(a, &[0.0, 1.0, 0.0]);
    let c2 = solve3(a, &[0.0, 0.0, 1.0]);
    [[c0[0], c1[0], c2[0]], [c0[1], c1[1], c2[1]], [c0[2], c1[2], c2[2]]]
}

/// W with spin(C + [W]x, Q) = L (Q SPD: tr Q I - Q is SPD, always solvable).
pub fn solve_w(c: &M3, q: &M3, l: &V3) -> V3 {
    let tr = q[0][0] + q[1][1] + q[2][2];
    let mut a = ZERO3;
    for i in 0..3 {
        for j in 0..3 {
            a[i][j] = if i == j { tr - q[i][j] } else { -q[i][j] };
        }
    }
    let s = spin(c, q);
    solve3(&a, &[l[0] - s[0], l[1] - s[1], l[2] - s[2]])
}

/// New spin correction W' with spin(C + [W']x, m Dnew) = spin(C + [W]x, m Dold).
pub fn respin(c: &M3, w: &V3, m: f64, dold: &M3, dnew: &M3) -> V3 {
    let ce = add(c, &skew(w));
    solve_w(c, &scale(dnew, m), &spin(&ce, &scale(dold, m)))
}

/// Covariance of a uniformly filled cube of edge h/2 (one particle at 8 ppc): (h/2)^2 / 12 per axis.
pub fn default_m2(h_lam: f64) -> M3 {
    eye((0.5 * h_lam) * (0.5 * h_lam) / 12.0)
}

/// The particles (SoA). `aux`: `naux` extra values per particle (the gel state: 20), copied to split children and
/// mass-averaged on merges; empty when `naux == 0`.
#[derive(Clone, Debug, Default, PartialEq)]
pub struct Particles {
    pub x: Vec<V3>,
    pub v: Vec<V3>,
    /// APIC affine matrix (velocity gradient of the last G2P)
    pub c: Vec<M3>,
    /// volume ratio (current volume V0 J)
    pub j: Vec<f64>,
    pub m: Vec<f64>,
    pub v0: Vec<f64>,
    /// particle level: nominal spacing h_lam / 2
    pub lam: Vec<i32>,
    /// sub-particle mass covariance (shape state)
    pub m2: Vec<M3>,
    /// material id (merges never mix materials)
    pub mat: Vec<i32>,
    /// basis second moment the spin refers to
    pub d: Vec<M3>,
    /// spin correction: the next P2G uses C + [W]x
    pub w: Vec<V3>,
    pub naux: usize,
    pub aux: Vec<f64>,
}

/// Conserved totals: mass, linear momentum, current volume sum V0 J, APIC angular momentum about the origin
/// sum m x x v + spin(C + [W]x, m D).
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Totals {
    pub mass: f64,
    pub momentum: V3,
    pub volume: f64,
    pub angular: V3,
}

impl Particles {
    pub fn new(naux: usize) -> Self {
        Particles { naux, ..Default::default() }
    }

    pub fn with_capacity(naux: usize, n: usize) -> Self {
        Particles {
            x: Vec::with_capacity(n),
            v: Vec::with_capacity(n),
            c: Vec::with_capacity(n),
            j: Vec::with_capacity(n),
            m: Vec::with_capacity(n),
            v0: Vec::with_capacity(n),
            lam: Vec::with_capacity(n),
            m2: Vec::with_capacity(n),
            mat: Vec::with_capacity(n),
            d: Vec::with_capacity(n),
            w: Vec::with_capacity(n),
            naux,
            aux: Vec::with_capacity(n * naux),
        }
    }

    #[inline]
    pub fn len(&self) -> usize {
        self.x.len()
    }

    #[inline]
    pub fn is_empty(&self) -> bool {
        self.x.is_empty()
    }

    #[inline]
    pub fn aux_of(&self, i: usize) -> &[f64] {
        &self.aux[i * self.naux..(i + 1) * self.naux]
    }

    /// Append particle `i` of `src`.
    #[inline]
    pub fn push_from(&mut self, src: &Particles, i: usize) {
        self.x.push(src.x[i]);
        self.v.push(src.v[i]);
        self.c.push(src.c[i]);
        self.j.push(src.j[i]);
        self.m.push(src.m[i]);
        self.v0.push(src.v0[i]);
        self.lam.push(src.lam[i]);
        self.m2.push(src.m2[i]);
        self.mat.push(src.mat[i]);
        self.d.push(src.d[i]);
        self.w.push(src.w[i]);
        if self.naux > 0 {
            self.aux.extend_from_slice(src.aux_of(i));
        }
    }

    /// Append one particle.
    #[allow(clippy::too_many_arguments)]
    #[inline]
    pub fn push(&mut self, x: V3, v: V3, c: M3, j: f64, m: f64, v0: f64, lam: i32, m2: M3, mat: i32, d: M3, w: V3,
                aux: &[f64]) {
        self.x.push(x);
        self.v.push(v);
        self.c.push(c);
        self.j.push(j);
        self.m.push(m);
        self.v0.push(v0);
        self.lam.push(lam);
        self.m2.push(m2);
        self.mat.push(mat);
        self.d.push(d);
        self.w.push(w);
        debug_assert_eq!(aux.len(), self.naux);
        if self.naux > 0 {
            self.aux.extend_from_slice(aux);
        }
    }

    /// The particles where `keep` is true, in order.
    pub fn select(&self, keep: &[bool]) -> Particles {
        let n = keep.iter().filter(|&&b| b).count();
        let mut q = Particles::with_capacity(self.naux, n);
        for (i, &k) in keep.iter().enumerate() {
            if k {
                q.push_from(self, i);
            }
        }
        q
    }

    /// Keep the particles where `keep` is true, in order, in place (no new allocation).
    pub fn retain(&mut self, keep: &[bool]) {
        assert_eq!(keep.len(), self.len());
        let Some(first) = keep.iter().position(|&k| !k) else {
            return;
        };
        fn ret<T: Copy>(v: &mut Vec<T>, keep: &[bool], first: usize) {
            let mut w = first;
            for i in first + 1..v.len() {
                if keep[i] {
                    v[w] = v[i];
                    w += 1;
                }
            }
            v.truncate(w);
        }
        ret(&mut self.x, keep, first);
        ret(&mut self.v, keep, first);
        ret(&mut self.c, keep, first);
        ret(&mut self.j, keep, first);
        ret(&mut self.m, keep, first);
        ret(&mut self.v0, keep, first);
        ret(&mut self.lam, keep, first);
        ret(&mut self.m2, keep, first);
        ret(&mut self.mat, keep, first);
        ret(&mut self.d, keep, first);
        ret(&mut self.w, keep, first);
        let na = self.naux;
        if na > 0 {
            let mut w = first;
            for i in first + 1..keep.len() {
                if keep[i] {
                    self.aux.copy_within(i * na..(i + 1) * na, w * na);
                    w += 1;
                }
            }
            self.aux.truncate(w * na);
        }
    }

    /// Append all of `other` (same naux).
    pub fn append(&mut self, other: &Particles) {
        assert_eq!(self.naux, other.naux);
        self.x.extend_from_slice(&other.x);
        self.v.extend_from_slice(&other.v);
        self.c.extend_from_slice(&other.c);
        self.j.extend_from_slice(&other.j);
        self.m.extend_from_slice(&other.m);
        self.v0.extend_from_slice(&other.v0);
        self.lam.extend_from_slice(&other.lam);
        self.m2.extend_from_slice(&other.m2);
        self.mat.extend_from_slice(&other.mat);
        self.d.extend_from_slice(&other.d);
        self.w.extend_from_slice(&other.w);
        self.aux.extend_from_slice(&other.aux);
    }

    #[inline]
    pub fn c_eff(&self, i: usize) -> M3 {
        add(&self.c[i], &skew(&self.w[i]))
    }

    /// Fresh particles at 8 ppc of their level (particles.make_particles): volume (h_lam/2)^3, J = 1, C = 0,
    /// M2 = (h/2)^2/12 I, D = h^2/4 I, W = 0, mass rho V0.
    pub fn make(x: &[V3], v: &[V3], lam: &[i32], h0: f64, rho: f64, naux: usize) -> Particles {
        let n = x.len();
        assert!(v.len() == n || v.len() == 1);
        assert!(lam.len() == n || lam.len() == 1);
        let mut p = Particles::with_capacity(naux, n);
        let zero_aux = vec![0.0; naux];
        for i in 0..n {
            let l = if lam.len() == 1 { lam[0] } else { lam[i] };
            let h = h0 * 2f64.powi(l);
            let b = 0.5 * h;
            let v0 = b * b * b; // (torch: tensor ** 3 = b * b * b)
            p.push(x[i], if v.len() == 1 { v[0] } else { v[i] }, ZERO3, 1.0, rho * v0, v0, l, default_m2(h), 0,
                   eye(0.25 * h * h), [0.0; 3], &zero_aux);
        }
        p
    }

    pub fn totals(&self) -> Totals {
        let mut t = Totals { mass: 0.0, momentum: [0.0; 3], volume: 0.0, angular: [0.0; 3] };
        for i in 0..self.len() {
            let m = self.m[i];
            t.mass += m;
            t.volume += self.v0[i] * self.j[i];
            let xv = cross(&self.x[i], &self.v[i]);
            let s = spin(&self.c_eff(i), &scale(&self.d[i], m));
            for a in 0..3 {
                t.momentum[a] += m * self.v[i][a];
                t.angular[a] += m * xv[a] + s[a];
            }
        }
        t
    }
}
