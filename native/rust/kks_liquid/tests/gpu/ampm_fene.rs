//! (2026-11-17, item (B)) The FENE-P polymer's own step (LiquidAmpm.hlsl FeneStep) in uniaxial extension, against
//! its analytic transient extensional viscosity. Every particle holds a homogeneous velocity gradient as its C (ε̇ along x,
//! -ε̇/2 across) and AmpmFeneProbe advances its conformation, starting at rest; the polymer's transient extensional viscosity
//! η_E+(t) = (τ_xx - τ_yy) / ε̇ against:
//! - Oldroyd-B (L² 1e8, f = a = 1), in closed form: c_xx = 1/(1-2Wi) + (1 - 1/(1-2Wi)) e^{-(1-2Wi) t/λ}, c_yy = 1/(1+Wi) + (1 -
//!   1/(1+Wi)) e^{-(1+Wi) t/λ}, τ = η_p/λ (c - I); Wi = λ ε̇ at 0.1, 0.4 (bounded) and 2 (unbounded growth, to t = λ);
//! - FENE-P (L² 100) at Wi 2 and 10: the same equations with Peterlin's f = 1/(1 - tr c/L²), a = 1/(1 - 3/L²), integrated by
//!   RK4 at λ/20000 (its plateau: the bounded extensional viscosity of a finitely extensible chain, near 2 η_p L² at high Wi:
//!   tr c near L², f near 2 Wi), to t = 5 λ.
//! The step is first order in ε̇ dt (dt = λ / (1000 max(1, Wi)): ε̇ dt at most 0.001): within 3 % of the reference wherever
//! η_E+ has grown past 1 % of its value at the end. (2026-11-17: the first FeneStep took f at the stretched state before the
//! relaxation and came out 28 % low at Wi 10, L² 100 - f = 1 / (1 - tr c / L²) moves a third for 2 % of tr c there; implicit
//! in c and f together it is within 0.4 %, the CPU replica of the step in float32 at these steps)

use kks_liquid::ampm::{Ampm, Fene, Params, RECORD_FLOATS};

use crate::common::Warp;

struct Case {
    l2: f64,
    wi: f64,
    t_end: f64,
}

/// The reference η_E+ at the sample times: closed form for Oldroyd-B (l2 >= 1e7), else RK4
fn reference(case: &Case, lam: f64, eta_p: f64, times: &[f64]) -> Vec<f64> {
    let ed = case.wi / lam;
    if case.l2 >= 1e7 {
        let wi = case.wi;
        return times
            .iter()
            .map(|&t| {
                let cxx = 1.0 / (1.0 - 2.0 * wi) + (1.0 - 1.0 / (1.0 - 2.0 * wi)) * (-(1.0 - 2.0 * wi) * t / lam).exp();
                let cyy = 1.0 / (1.0 + wi) + (1.0 - 1.0 / (1.0 + wi)) * (-(1.0 + wi) * t / lam).exp();
                eta_p / lam * (cxx - cyy) / ed
            })
            .collect();
    }
    let a = 1.0 / (1.0 - 3.0 / case.l2);
    let rhs = |c: [f64; 2]| {
        let f = 1.0 / (1.0 - (c[0] + 2.0 * c[1]) / case.l2);
        [2.0 * ed * c[0] - (f * c[0] - a) / lam, -ed * c[1] - (f * c[1] - a) / lam]
    };
    let h = lam / 20000.0;
    let mut c = [1.0f64, 1.0];
    let mut t = 0.0;
    let mut out = Vec::new();
    for &ts in times {
        while t < ts - 1e-15 {
            let s = h.min(ts - t);
            let k1 = rhs(c);
            let k2 = rhs([c[0] + 0.5 * s * k1[0], c[1] + 0.5 * s * k1[1]]);
            let k3 = rhs([c[0] + 0.5 * s * k2[0], c[1] + 0.5 * s * k2[1]]);
            let k4 = rhs([c[0] + s * k3[0], c[1] + s * k3[1]]);
            c[0] += s / 6.0 * (k1[0] + 2.0 * k2[0] + 2.0 * k3[0] + k4[0]);
            c[1] += s / 6.0 * (k1[1] + 2.0 * k2[1] + 2.0 * k3[1] + k4[1]);
            t += s;
        }
        let f = 1.0 / (1.0 - (c[0] + 2.0 * c[1]) / case.l2);
        out.push(eta_p / lam * f * (c[0] - c[1]) / ed);
    }
    out
}

pub fn ampm_fene() {
    let (lam, eta_p) = (0.02f64, 0.5f64);
    let cases = [
        Case { l2: 1e8, wi: 0.1, t_end: 5.0 * lam },
        Case { l2: 1e8, wi: 0.4, t_end: 5.0 * lam },
        Case { l2: 1e8, wi: 2.0, t_end: lam },
        Case { l2: 100.0, wi: 2.0, t_end: 5.0 * lam },
        Case { l2: 100.0, wi: 10.0, t_end: 5.0 * lam },
    ];
    let samples = 50u32;
    let mut failed = Vec::new();
    for case in &cases {
        let dt = lam / (1000.0 * case.wi.max(1.0));
        let mut p = Params::default();
        p.h0 = 0.002;
        p.k = 0;
        p.ntiles = [4, 4, 4];
        p.max_particles = 64;
        p.fene = Some(Fene { lambda: lam, eta_p, l2: case.l2 });
        let mut warp = Warp::new();
        let mut e = Ampm::new(&warp.dev, p).unwrap();
        let ed = (case.wi / lam) as f32;
        let mut r = e.fresh_record([0.004, 0.004, 0.004], [0.0; 3], 0, 0.0, 1);
        // C: the velocity gradient, row-major (6 - 14): diag(ε̇, -ε̇/2, -ε̇/2)
        r[6] = ed;
        r[10] = -0.5 * ed;
        r[14] = -0.5 * ed;
        let recs: Vec<[f32; RECORD_FLOATS]> = vec![r];
        e.record_load(&warp.list, &recs, 0);
        warp.run();
        e.reset_uploads();
        let total = (case.t_end / dt).round() as u32;
        let per = (total / samples).max(1);
        let mut times = Vec::new();
        let mut got = Vec::new();
        let mut done = 0u32;
        while done < total {
            let steps = per.min(total - done);
            e.record_fene_probe(&warp.list, dt as f32, steps);
            warp.run();
            e.reset_uploads();
            done += steps;
            let tau = e.read_fene_probe()[0];
            times.push(f64::from(done) * dt);
            got.push((f64::from(tau[0]) - f64::from(tau[4])) / f64::from(ed));
        }
        let want = reference(case, lam, eta_p, &times);
        let last = want.last().copied().unwrap_or(0.0).abs();
        let mut worst = 0.0f64;
        for (g, w) in got.iter().zip(&want) {
            if w.abs() > 0.01 * last {
                worst = worst.max((g - w).abs() / w.abs());
            }
        }
        let ok = worst < 0.03;
        println!(
            "fene: L² {:.0e}, Wi {:.1}: η_E+ at the end {:.4} Pa s (reference {:.4}), worst {:.2} % -> {}",
            case.l2,
            case.wi,
            got.last().copied().unwrap_or(0.0),
            last,
            worst * 100.0,
            if ok { "ok" } else { "FAIL" }
        );
        if !ok {
            failed.push(format!("L² {} Wi {}: {:.2} %", case.l2, case.wi, worst * 100.0));
        }
        warp.check("ampm fene");
    }
    assert!(failed.is_empty(), "ampm fene: {}", failed.join("; "));
}
