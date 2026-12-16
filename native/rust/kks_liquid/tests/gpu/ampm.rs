//! (design section 85) AMPM against the port kit's golden data: the float64 reference engine's particles after the check
//! steps (two and three levels, explicit and semi-implicit, with the J-bar), within the kit's tolerances (its 08 4.1).
//! The golden files are not in the repository: AMPM_GOLDEN names the folder of their text indexes (the kit's JSON
//! headers turned into lines by kp/liquid_offline/ampm_ref/scripts/golden_index.py); without it the check is skipped.

use std::collections::HashMap;
use std::path::Path;

use kks_liquid::ampm::{Ampm, Params, RECORD_FLOATS};

use crate::common::Warp;

struct Golden {
    name: String,
    bin: Vec<u8>,
    dt: f32,
    check: Vec<u64>,
    args: HashMap<String, String>,
    tol: HashMap<String, f64>,
    arrays: HashMap<String, (String, usize, usize)>,
}

impl Golden {
    fn read(idx: &Path) -> Golden {
        let text = std::fs::read_to_string(idx).unwrap();
        let mut g = Golden { name: String::new(), bin: Vec::new(), dt: 0.0, check: Vec::new(), args: HashMap::new(), tol: HashMap::new(), arrays: HashMap::new() };
        for line in text.lines() {
            let mut it = line.splitn(2, ' ');
            let (key, rest) = (it.next().unwrap_or(""), it.next().unwrap_or(""));
            match key {
                "case" => g.name = rest.to_string(),
                "bin" => g.bin = std::fs::read(rest).unwrap(),
                "dt" => g.dt = rest.parse().unwrap(),
                "check" => g.check = rest.split_whitespace().map(|s| s.parse().unwrap()).collect(),
                "arg" => {
                    let mut a = rest.splitn(2, ' ');
                    g.args.insert(a.next().unwrap().to_string(), a.next().unwrap_or("").to_string());
                }
                "tol" => {
                    let mut a = rest.split(' ');
                    g.tol.insert(a.next().unwrap().to_string(), a.next().unwrap().parse().unwrap());
                }
                "array" => {
                    let a: Vec<&str> = rest.split(' ').collect();
                    g.arrays.insert(a[0].to_string(), (a[1].to_string(), a[2].parse().unwrap(), a[3].parse().unwrap()));
                }
                _ => {}
            }
        }
        g
    }

    fn f32s(&self, name: &str) -> Vec<f32> {
        let (t, off, n) = &self.arrays[name];
        assert_eq!(t, "f32", "{name}");
        self.bin[*off..*off + n * 4].chunks_exact(4).map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect()
    }

    fn i32s(&self, name: &str) -> Vec<i32> {
        let (t, off, n) = &self.arrays[name];
        assert_eq!(t, "i32", "{name}");
        self.bin[*off..*off + n * 4].chunks_exact(4).map(|c| i32::from_le_bytes([c[0], c[1], c[2], c[3]])).collect()
    }

    fn arg(&self, k: &str) -> &str {
        self.args.get(k).map(|s| s.as_str()).unwrap_or("none")
    }

    fn argf(&self, k: &str) -> f64 {
        self.arg(k).parse().unwrap()
    }

    fn params(&self, n: usize) -> Params {
        let mut p = Params::default();
        // the reference's own algorithm: no slaves (ours, 2026-11-17, B; the invariants below run with them), the finish node
        // by node (ours, D)
        p.slave_floor = 0.0;
        p.mom_share = false;
        p.h0 = self.argf("h0");
        p.k = self.argf("K") as i32;
        let nt: Vec<i32> = self.arg("ntiles").split(' ').map(|s| s.parse().unwrap()).collect();
        p.ntiles = [nt[0], nt[1], nt[2]];
        p.max_particles = n as u32;
        p.rho = self.argf("rho");
        p.k_bulk = self.argf("K_bulk");
        p.mu = self.argf("mu");
        p.p_min = self.argf("p_min");
        let g: Vec<f64> = self.arg("gravity").split(' ').map(|s| s.parse().unwrap()).collect();
        p.gravity = [g[0], g[1], g[2]];
        p.semi = self.arg("integrator") == "semi_implicit";
        p.cg_iters = self.argf("cg_iters") as u32;
        p.jbar_every = self.argf("jbar_every") as u32;
        p.jbar_alpha = self.argf("jbar_alpha");
        p.jd_beta = self.argf("jd_beta");
        p.q1 = self.arg("advect") == "q1";
        p.walls = self.arg("walls") == "1";
        p.respin = self.arg("respin") == "1";
        assert_eq!(self.arg("material"), "none", "{}: a material case (not in the reference golden set)", self.name);
        assert_eq!(self.arg("cg_variant"), "pipelined");
        p.sort = false; // the golden particles keep their order (compared by index)
        p
    }
}

fn records(g: &Golden) -> Vec<[f32; RECORD_FLOATS]> {
    let x = g.f32s("init/x");
    let v = g.f32s("init/v");
    let c = g.f32s("init/C");
    let j = g.f32s("init/J");
    let m = g.f32s("init/m");
    let v0 = g.f32s("init/V0");
    let d = g.f32s("init/D");
    let w = g.f32s("init/W");
    let m2 = g.f32s("init/M2");
    let lam = g.i32s("init/lam");
    (0..j.len())
        .map(|i| {
            let mut r = [0f32; RECORD_FLOATS];
            r[0..3].copy_from_slice(&x[3 * i..3 * i + 3]);
            r[3..6].copy_from_slice(&v[3 * i..3 * i + 3]);
            r[6..15].copy_from_slice(&c[9 * i..9 * i + 9]);
            r[15] = j[i] - 1.0;
            r[16] = v0[i];
            r[17] = m[i];
            r[18..27].copy_from_slice(&d[9 * i..9 * i + 9]);
            r[27..30].copy_from_slice(&w[3 * i..3 * i + 3]);
            r[30] = f32::from_bits(lam[i] as u32);
            r[32..41].copy_from_slice(&m2[9 * i..9 * i + 9]);
            r[41] = 0.9;
            r[42] = 0.8;
            r
        })
        .collect()
}

fn max_abs(a: &[f32]) -> f64 {
    a.iter().fold(0.0f64, |m, &v| m.max((v as f64).abs()))
}

/// One golden case: (passed, report)
fn run_case(g: &Golden) -> bool {
    let init = records(g);
    let n = init.len();
    let p = g.params(n);
    let h0 = p.h0;
    let mut warp = Warp::new();
    let mut e = Ampm::new(&warp.dev, p).unwrap_or_else(|err| panic!("{}: {err}", g.name));
    e.record_set_layout(&warp.list, &g.i32s("layout/lev_tile"), None);
    e.record_load(&warp.list, &init, 0);
    warp.run();
    e.reset_uploads();
    let mut ok = true;
    let mut done = 0u64;
    let started = std::time::Instant::now();
    for &s in &g.check {
        while done < s {
            e.record_step(&warp.list, g.dt);
            done += 1;
        }
        e.record_export(&warp.list);
        e.record_counters(&warp.list);
        warp.run();
        e.reset_uploads();
        let got = e.read_export();
        let (counters, scalars) = e.read_counters();
        let rx = g.f32s(&format!("step{s}/x"));
        let rv = g.f32s(&format!("step{s}/v"));
        let rc = g.f32s(&format!("step{s}/C"));
        let rj = g.f32s(&format!("step{s}/J"));
        let (vmax, cmax) = (max_abs(&rv).max(1e-12), max_abs(&rc).max(1e-12));
        let (mut dx, mut dv, mut dc, mut dj) = (0f64, 0f64, 0f64, 0f64);
        let (mut wx, mut wv) = (0usize, 0usize);
        for (i, r) in got.iter().enumerate() {
            for a in 0..3 {
                let ex_ = (r[a] as f64 - rx[3 * i + a] as f64).abs();
                let ev_ = (r[3 + a] as f64 - rv[3 * i + a] as f64).abs();
                if ex_ > dx {
                    dx = ex_;
                    wx = i;
                }
                if ev_ > dv {
                    dv = ev_;
                    wv = i;
                }
            }
            for a in 0..9 {
                dc = dc.max((r[6 + a] as f64 - rc[9 * i + a] as f64).abs());
            }
            dj = dj.max((1.0 + r[15] as f64 - rj[i] as f64).abs());
        }
        let (ex, ev, ec) = (dx / h0, dv / vmax, dc / cmax);
        if std::env::var("AMPM_DEBUG").is_ok() {
            for (what, i) in [("x", wx), ("v", wv)] {
                let r = &got[i];
                println!(
                    "  worst {what}: particle {i} lev {} at ({:.5} {:.5} {:.5}) v ({:.4} {:.4} {:.4}); reference ({:.5} {:.5} {:.5}) v ({:.4} {:.4} {:.4}); started at ({:.5} {:.5} {:.5})",
                    r[62].to_bits() as i32, r[0], r[1], r[2], r[3], r[4], r[5],
                    rx[3 * i], rx[3 * i + 1], rx[3 * i + 2], rv[3 * i], rv[3 * i + 1], rv[3 * i + 2],
                    init[i][0], init[i][1], init[i][2]
                );
            }
        }
        let jbar = g.name.contains("jbar");
        let pass = ex < g.tol["x_over_h0"] && ev < g.tol["v_rel"] && ec < g.tol["C_rel"] && (jbar || dj < g.tol["J_abs"]);
        ok &= pass;
        println!(
            "{} step {s}: x {ex:.2e} h0, v {ev:.2e}, C {ec:.2e}, J {dj:.2e}{} | blocks listed {}, hanging {}, pool overflow {}, writes to unlisted blocks {}, wall impulse {:?} -> {}",
            g.name,
            if jbar { " (not compared: the J-bar's timing)" } else { "" },
            counters[0],
            counters[1],
            counters[2],
            counters[3],
            Ampm::wall_impulse_from(&scalars),
            if pass { "ok" } else { "FAIL" }
        );
    }
    println!("{}: {} particles, {} steps in {:.2} s (with the read-backs)", g.name, n, done, started.elapsed().as_secs_f64());
    warp.check(&g.name);
    ok
}

pub fn golden() {
    let Some(dir) = std::env::var_os("AMPM_GOLDEN") else {
        println!("ampm: AMPM_GOLDEN not set (the folder of the golden indexes): skipped");
        return;
    };
    let only = std::env::var("AMPM_CASE").unwrap_or_default();
    let mut idx: Vec<_> = std::fs::read_dir(&dir).unwrap().flatten().map(|e| e.path()).filter(|p| p.extension().is_some_and(|x| x == "idx")).collect();
    idx.sort();
    let mut failed = Vec::new();
    for path in idx {
        let g = Golden::read(&path);
        if !only.is_empty() && !only.split(',').any(|c| g.name.contains(c.trim())) {
            continue;
        }
        if !run_case(&g) {
            failed.push(g.name.clone());
        }
    }
    assert!(failed.is_empty(), "AMPM golden cases failed: {failed:?}");
}

// ---------------------------------------------------------------- the reference's own invariants (tests/test_ampm.py)
/// _block / _setup: 8 ppc particles of each tile's level in the box [lo, hi) at the quarter points of the level's cells;
/// a block rotating about z with a drift (two levels: tiles x >= 2 at level 1)
fn setup_block(h0: f64, nt: [i32; 3], lev: &[i32], lo: [f64; 3], hi: [f64; 3]) -> (Vec<[f32; 3]>, Vec<[f32; 3]>, Vec<i32>) {
    let mut xs = Vec::new();
    let mut lam = Vec::new();
    let mut levels: Vec<i32> = lev.to_vec();
    levels.sort();
    levels.dedup();
    for &k in &levels {
        let s = 0.5 * h0 * (1 << k) as f64;
        let o = -1.5 * h0 * ((1 << k) - 1) as f64;
        let axis = |a: usize| {
            let mut v = Vec::new();
            let mut t = o + 0.5 * s;
            while t < 4.0 * nt[a] as f64 * h0 {
                v.push(t);
                t += s;
            }
            v
        };
        let (gx, gy, gz) = (axis(0), axis(1), axis(2));
        for &x in &gx {
            for &y in &gy {
                for &z in &gz {
                    let p = [x, y, z];
                    if (0..3).all(|a| p[a] >= lo[a] && p[a] < hi[a]) {
                        let t: Vec<i32> = (0..3).map(|a| ((p[a] / (4.0 * h0)).floor() as i32).clamp(0, nt[a] - 1)).collect();
                        if lev[((t[0] * nt[1] + t[1]) * nt[2] + t[2]) as usize] == k {
                            xs.push(p);
                            lam.push(k);
                        }
                    }
                }
            }
        }
    }
    let c = [0.08, 0.08, 0.05];
    let w = [0.0, 0.0, 3.0];
    let v: Vec<[f32; 3]> = xs
        .iter()
        .map(|p| {
            let r = [p[0] - c[0], p[1] - c[1], p[2] - c[2]];
            let cr = [w[1] * r[2] - w[2] * r[1], w[2] * r[0] - w[0] * r[2], w[0] * r[1] - w[1] * r[0]];
            [(cr[0] + 0.05) as f32, cr[1] as f32, (cr[2] - 0.1) as f32]
        })
        .collect();
    (xs.iter().map(|p| [p[0] as f32, p[1] as f32, p[2] as f32]).collect(), v, lam)
}

fn two_level() -> (Vec<i32>, Vec<[f32; 3]>, Vec<[f32; 3]>, Vec<i32>) {
    let nt = [4, 4, 4];
    let lev: Vec<i32> = (0..64).map(|i| if i / 16 >= 2 { 1 } else { 0 }).collect();
    let (x, v, lam) = setup_block(0.01, nt, &lev, [0.04, 0.04, 0.02], [0.12, 0.12, 0.08]);
    (lev, x, v, lam)
}

fn momentum(recs: &[[f32; RECORD_FLOATS]]) -> ([f64; 3], f64) {
    let mut p = [0f64; 3];
    let mut m = 0f64;
    for r in recs {
        for a in 0..3 {
            p[a] += r[17] as f64 * r[3 + a] as f64;
        }
        m += r[17] as f64;
    }
    (p, m)
}

/// run n steps of dt on the rotating block; (records before, records after, wall impulse, counters)
fn run_block(p: Params, n: u32, dt: f32) -> (Vec<[f32; RECORD_FLOATS]>, Vec<[f32; RECORD_FLOATS]>, [f32; 3], Vec<u32>) {
    let (lev, x, v, lam) = two_level();
    let mut warp = Warp::new();
    let mut e = Ampm::new(&warp.dev, p).unwrap();
    let recs: Vec<_> = (0..x.len()).map(|i| e.fresh_record(x[i], v[i], lam[i], 0.0, 0)).collect();
    e.record_set_layout(&warp.list, &lev, None);
    e.record_load(&warp.list, &recs, 0);
    e.record_export(&warp.list);
    warp.run();
    e.reset_uploads();
    let before = e.read_export();
    for _ in 0..n {
        e.record_step(&warp.list, dt);
    }
    e.record_export(&warp.list);
    e.record_counters(&warp.list);
    warp.run();
    e.reset_uploads();
    let after = e.read_export();
    let (c, s) = e.read_counters();
    warp.check("ampm block");
    (before, after, Ampm::wall_impulse_from(&s), c)
}

fn budget(name: &str, before: &[[f32; RECORD_FLOATS]], after: &[[f32; RECORD_FLOATS]], wall: [f32; 3], steps: u32, dt: f32, g: [f64; 3], tol: f64) -> bool {
    let (p0, m) = momentum(before);
    let (p1, _) = momentum(after);
    let mut err = 0f64;
    for a in 0..3 {
        let expect = p0[a] + m * g[a] * dt as f64 * steps as f64 + wall[a] as f64;
        err = err.max((p1[a] - expect).abs());
    }
    let scale = p0.iter().fold(0f64, |s, v| s.max(v.abs()));
    let ok = err < tol * scale + 1e-9;
    println!("{name}: momentum budget error {err:.3e} (limit {:.3e}) -> {}", tol * scale + 1e-9, if ok { "ok" } else { "FAIL" });
    ok
}

pub fn invariants() {
    let mut failed = Vec::new();
    for semi in [false, true] {
        let tag = if semi { "semi-implicit" } else { "explicit" };
        // test_ampm_momentum_budget: the constructor's defaults, 30 steps of 1e-4 s
        let mut p = Params::default();
        p.h0 = 0.01;
        p.k = 1;
        p.ntiles = [4, 4, 4];
        p.semi = semi;
        p.max_particles = 4096;
        let (b, a, w, _) = run_block(p.clone(), 30, 1e-4);
        if !budget(&format!("budget {tag}"), &b, &a, w, 30, 1e-4, [0.0, 0.0, -9.81], 1e-4) {
            failed.push(format!("budget {tag}"));
        }
        // test_ampm_semen_material: rho 1030, CG 8, the material, (semi:) surface tension 0.05 with a 60 degree wall
        // layer, no slip; 12 steps
        p.rho = 1030.0;
        p.cg_iters = 8;
        p.material = Some(kks_liquid::ampm::Material::default());
        p.gamma = if semi { 0.05 } else { 0.0 };
        p.contact_angle = if semi { Some(60.0) } else { None };
        p.wall_slip = Some(0.0);
        let (b, a, w, _) = run_block(p, 12, 1e-4);
        let finite = a.iter().all(|r| r.iter().take(62).all(|v| v.is_finite()));
        let xi_max = a.iter().fold(f32::MIN, |m, r| m.max(r[42]));
        let xi_min = a.iter().fold(f32::MAX, |m, r| m.min(r[42]));
        let er_max = a.iter().fold(0f32, |m, r| r[43..52].iter().fold(m, |m, v| m.max(v.abs())));
        let tr_max = a.iter().fold(0f32, |m, r| m.max((r[43] + r[47] + r[51]).abs()));
        let inv = finite && xi_max <= 0.8 + 1e-6 && xi_min > 0.0 && er_max > 0.0 && tr_max < 1e-5;
        println!(
            "semen {tag}: finite {finite}, xi in [{xi_min:.6}, {xi_max:.6}], |Er| max {er_max:.3e}, |tr Er| max {tr_max:.3e} -> {}",
            if inv { "ok" } else { "FAIL" }
        );
        if !inv {
            failed.push(format!("semen invariants {tag}"));
        }
        if !budget(&format!("semen budget {tag}"), &b, &a, w, 12, 1e-4, [0.0, 0.0, -9.81], 2e-4) {
            failed.push(format!("semen budget {tag}"));
        }
    }
    // test_ampm_sort_invariant: the same block with and without the sort, compared by order-free sums (mass, momentum,
    // first and second moments, kinetic energy, volume) after 6 steps; relative 1e-6 (mass) and 2e-5
    let mut sums = Vec::new();
    for sort in [false, true] {
        let mut p = Params::default();
        p.h0 = 0.01;
        p.k = 1;
        p.ntiles = [4, 4, 4];
        p.semi = true;
        p.max_particles = 4096;
        p.sort = sort;
        p.rebuild_every = 2;
        let (_, a, _, _) = run_block(p, 6, 1e-4);
        let mut t = [0f64; 12];
        for r in &a {
            let m = r[17] as f64;
            t[0] += m;
            for k in 0..3 {
                t[1 + k] += m * r[3 + k] as f64;
                t[4 + k] += m * r[k] as f64;
                t[7 + k] += m * (r[k] as f64).powi(2);
            }
            t[10] += 0.5 * m * (0..3).map(|k| (r[3 + k] as f64).powi(2)).sum::<f64>();
            t[11] += r[16] as f64 * (1.0 + r[15] as f64);
        }
        sums.push(t);
    }
    let rel = |i: usize| (sums[0][i] - sums[1][i]).abs() / sums[0][i].abs().max(1e-30);
    let worst = (1..12).map(rel).fold(0f64, f64::max);
    let ok = rel(0) < 1e-6 && worst < 2e-5;
    println!("sort invariance: mass {:.2e}, the other sums at most {worst:.2e} -> {}", rel(0), if ok { "ok" } else { "FAIL" });
    if !ok {
        failed.push("sort invariance".into());
    }
    // (2026-11-17, the polymer under B) the momentum budget with many slaves: the rotating block with the slave floor at 30 %
    // of a full node (its surface's corners slaves). (The slaves' velocity carried on by the master's gradient for the
    // particles alone, Params::slave_mode 2, failed it: 0.22 against 4.6e-6 - not a transfer the solve knows of)
    // (mode 0, the gradient with central and one-sided terms mixed, fails it: 1.7e-2, not understood - eeb5e9c, default off)
    for mode in [10u32, 11, 12, 13, 14] {
        let mut p = Params::default();
        p.h0 = 0.01;
        p.k = 1;
        p.ntiles = [4, 4, 4];
        p.semi = true;
        p.max_particles = 4096;
        p.slave_floor = 0.3;
        // (diagnostics) 10: the gradient's passes with no terms; 11: no gradient at all
        // (10 no terms, 12 central only, 13 one-sided only)
        p.slave_grad_zero = match mode { 10 => 1, 12 => 2, 13 => 3, _ => 0 };
        p.slave_grad = mode != 11 && mode != 14;
        // (14: the slaves keep the particles' own forces, no gradient)
        p.slave_force_local = mode == 14;
        let (b, a, w, c) = run_block(p, 30, 1e-4);
        println!("slaves (mode {mode}): {} node-steps made slaves", c.get(100).copied().unwrap_or(0));
        if !budget(&format!("budget slaves mode {mode}"), &b, &a, w, 30, 1e-4, [0.0, 0.0, -9.81], 1e-4) {
            failed.push(format!("budget slaves mode {mode}"));
        }
    }
    // (2026-11-17, D on the light nodes only) the budget with the missing momentum shared among the nodes under 5 % of a full
    // one, the others finishing node by node
    {
        let mut p = Params::default();
        p.h0 = 0.01;
        p.k = 1;
        p.ntiles = [4, 4, 4];
        p.semi = true;
        p.max_particles = 4096;
        p.mom_share_light = 0.05;
        let (b, a, w, _) = run_block(p, 30, 1e-4);
        if !budget("budget light share", &b, &a, w, 30, 1e-4, [0.0, 0.0, -9.81], 1e-4) {
            failed.push("budget light share".into());
        }
    }
    assert!(failed.is_empty(), "AMPM invariants failed: {failed:?}");
}

/// The production configuration (the pour script's: semi-implicit, CG 16, Q1, J-bar every substep with the density
/// correction, the semen model with surface tension 0.05, 60 degrees, no slip) on a falling cube at 2 mm: stays finite,
/// keeps its volume; and the time a substep takes for the particle counts asked (AMPM_BENCH=n1,n2,..). AMPM_BENCH_K=3
/// (2026-11-14): with the game's three levels above the finest (the operator's pull and push passes, as in the game's
/// substeps; the layout still all level 0), the box rounded to whole level-3 tiles
pub fn production() {
    let h0 = 0.002;
    let bench_k = std::env::var("AMPM_BENCH_K").ok().and_then(|v| v.parse::<i32>().ok()).unwrap_or(0).clamp(0, 3);
    let counts: Vec<u32> = std::env::var("AMPM_BENCH").ok().map(|s| s.split(',').filter_map(|v| v.trim().parse().ok()).collect()).unwrap_or_else(|| vec![4096]);
    for &target in &counts {
        // a cube of `target` particles at 8 ppc (side n cells), a level-0 layout around it, falling 1 cm
        let side = ((target as f64 / 8.0).cbrt().ceil() as i32).max(2);
        let tiles = (side / 4 + 6).max(4);
        let m = 1 << bench_k;
        let tiles = tiles + (m - tiles % m) % m;
        let nt = [tiles, tiles, tiles];
        let lev = vec![0i32; (tiles * tiles * tiles) as usize];
        let mut p = Params::default();
        p.h0 = h0;
        p.k = bench_k;
        p.ntiles = nt;
        p.semi = true;
        p.cg_iters = 16;
        p.material = Some(kks_liquid::ampm::Material::default());
        p.gamma = 0.05;
        p.contact_angle = Some(60.0);
        p.wall_slip = Some(0.0);
        if let Some(g) = std::env::var("AMPM_GST").ok().and_then(|v| v.parse().ok()) {
            p.gst = g;
        }
        // AMPM_BENCH_PRESSURE=cg,p (2026-11-18, A): the pressure projection with these iterations
        if let Some((cg, pi)) = std::env::var("AMPM_BENCH_PRESSURE").ok().and_then(|v| {
            let mut it = v.split(',').map(|x| x.trim().parse::<u32>());
            Some((it.next()?.ok()?, it.next()?.ok()?))
        }) {
            p.pressure = true;
            p.cg_iters = cg;
            p.p_iters = pi;
        }
        let mut x = Vec::new();
        let c0 = 3.0 * 4.0 * h0;
        for i in 0..2 * side {
            for j in 0..2 * side {
                for k in 0..2 * side {
                    x.push([(c0 + (i as f64 + 0.5) * 0.5 * h0) as f32, (c0 + (j as f64 + 0.5) * 0.5 * h0) as f32, (c0 + 0.01 + (k as f64 + 0.5) * 0.5 * h0) as f32]);
                }
            }
        }
        p.max_particles = x.len() as u32 + 64;
        let mut warp = Warp::new();
        let mut e = Ampm::new(&warp.dev, p).unwrap();
        let recs: Vec<_> = x.iter().map(|q| e.fresh_record(*q, [0.0, 0.0, 0.0], 0, 0.0, 1)).collect();
        let v0: f64 = recs.iter().map(|r| r[16] as f64 * (1.0 + r[15] as f64)).sum();
        e.record_set_layout(&warp.list, &lev, None);
        e.record_load(&warp.list, &recs, 0);
        warp.run();
        e.reset_uploads();
        // 1 ms substeps (about the pour's at 2 mm), 300 of them = 0.3 s; timed in chunks of 50 per command list, the
        // last chunk with GPU timestamps per dispatch
        let dt = 1.0e-3f32;
        let mut best = f64::MAX;
        let frequency = unsafe { warp.queue.GetTimestampFrequency() }.unwrap_or(0);
        for chunk in 0..6 {
            if chunk == 5 {
                e.enable_profile(&warp.dev, 50 * 120).unwrap();
            }
            for _ in 0..50 {
                e.record_step(&warp.list, dt);
            }
            e.record_profile(&warp.list);
            let t0 = std::time::Instant::now();
            warp.run();
            if chunk < 5 {
                best = best.min(t0.elapsed().as_secs_f64() / 50.0);
            }
            e.collect_profile(frequency);
            e.reset_uploads();
        }
        let prof = e.take_profile();
        let total: f64 = prof.iter().map(|p| p.1).sum();
        println!("  GPU time a substep {:.0} us (timestamps; wall {:.0} us):", total / 50.0 * 1e6, best * 1e6);
        for (name, t, n) in prof.iter().take(12) {
            println!("    {name:<18} {:7.1} us a substep, {:5.2} us a dispatch ({} a substep)", t / 50.0 * 1e6, t / *n as f64 * 1e6, n / 50);
        }
        e.record_export(&warp.list);
        e.record_counters(&warp.list);
        warp.run();
        e.reset_uploads();
        let a = e.read_export();
        let (c, _) = e.read_counters();
        let finite = a.iter().all(|r| r.iter().take(62).all(|v| v.is_finite()));
        let v1: f64 = a.iter().map(|r| r[16] as f64 * (1.0 + r[15] as f64)).sum();
        let zmin = a.iter().fold(f32::MAX, |m, r| m.min(r[2]));
        let zmax = a.iter().fold(f32::MIN, |m, r| m.max(r[2]));
        println!(
            "production {} particles, {} tiles^3: {:.0} us a substep (best of 6 x 50), finite {finite}, volume ratio {:.4}, z {:.4} - {:.4} m, blocks {}, pool overflow {}, unlisted writes {}",
            x.len(),
            tiles,
            best * 1e6,
            v1 / v0,
            zmin,
            zmax,
            c[0],
            c[2],
            c[3]
        );
        warp.check("ampm production");
        assert!(finite, "production: not finite");
    }
}

// ---------------------------------------------------------------- ours: the solids' bricks (design section 85)
/// A falling block onto a floor given as bricks for every tile (the distance y - floor, at rest), on a uniform layout of
/// each level: the solver's walls alone (no brick requests, no lag). The lowest particle must stay on the floor.
pub fn solid_floor() {
    use windows::Win32::Graphics::Direct3D12::*;
    let h0 = 0.002f64;
    let nt = [32, 32, 32];
    let tiles = 32 * 32 * 32usize;
    let floor_y = 0.05f64;
    let mut failed = Vec::new();
    for level in 0..=3 {
        let mut p = Params::default();
        p.h0 = h0;
        p.k = 3;
        p.ntiles = nt;
        p.semi = true;
        p.cg_iters = 16;
        p.material = Some(kks_liquid::ampm::Material::default());
        p.gamma = 0.05;
        p.contact_angle = Some(60.0);
        p.wall_slip = Some(0.0);
        p.gravity = [0.0, -9.81, 0.0];
        p.k_bulk = 1000.0 * 12.5 * 12.5;
        p.solids = true;
        p.max_requests = tiles as u32;
        p.max_particles = 8192;
        let mut warp = Warp::new();
        let mut e = Ampm::new(&warp.dev, p).unwrap();
        // the bricks: every tile, its 5^3 corner points' distance to the floor, the calibrated cosine of 60 degrees
        let map_bytes = (tiles * 4).div_ceil(16) * 16;
        let mut bytes = vec![0u8; e.brick_bytes() as usize];
        for t in 0..tiles {
            bytes[t * 4..t * 4 + 4].copy_from_slice(&((t + 1) as u32).to_le_bytes());
            let (tx, ty, tz) = (t / (32 * 32), (t / 32) % 32, t % 32);
            let base = map_bytes + t * 512 * 4;
            for c in 0..125usize {
                let (cx, cy, cz) = (c / 25, (c / 5) % 5, c % 5);
                let _ = (tx, tz, cx, cz);
                let y = ((ty * 4 + cy) as f64) * h0;
                let phi = (y - floor_y) as f32;
                bytes[base + c * 16..base + c * 16 + 4].copy_from_slice(&phi.to_le_bytes());
            }
            let cos_in = (0.893 * (60f64.to_radians().cos() + 0.07)) as f32;
            bytes[base + 500 * 4..base + 501 * 4].copy_from_slice(&cos_in.to_le_bytes());
        }
        let staging = crate::common::upload(&warp.dev, &bytes);
        let bricks = crate::common::buffer(&warp.dev, bytes.len() as u64, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COMMON, true);
        unsafe { warp.list.CopyBufferRegion(&bricks, 0, &staging, 0, bytes.len() as u64) };
        warp.run();
        e.set_solid(Some(bricks.clone()));
        // a 2 cm cube of liquid 2 cm over the floor, particles of the layout's level
        let lev = vec![level; tiles];
        let hl = h0 * f64::from(1u32 << level);
        let s = 0.5 * hl;
        let mut recs = Vec::new();
        let n = (0.02 / s).round() as i32;
        for i in 0..n {
            for j in 0..n {
                for k in 0..n {
                    let x = [(0.11 + (i as f64 + 0.5) * s) as f32, (floor_y + 0.02 + (j as f64 + 0.5) * s) as f32, (0.11 + (k as f64 + 0.5) * s) as f32];
                    recs.push(e.fresh_record(x, [0.0, 0.0, 0.0], level, 0.0, 1));
                }
            }
        }
        e.record_set_layout(&warp.list, &lev, None);
        e.record_load(&warp.list, &recs, 0);
        warp.run();
        e.reset_uploads();
        let c = 12.5f64;
        let mut t = 0.0f64;
        let mut lowest = f32::MAX;
        let mut vmax = 0.0f64;
        while t < 0.4 {
            // the step rule, 60 frames a second
            let dt = (0.4 * hl / (1.25 * vmax).max(0.3)).min(4.0 * hl / c).min(1.0 / 60.0);
            let n_sub = ((1.0 / 60.0) / dt).ceil() as u32;
            assert!(vmax.is_finite() && vmax < 50.0 && n_sub <= 2000, "ampm: blew up: fastest {vmax:.3e} m/s, {n_sub} substeps a frame");
            let dt = (1.0 / 60.0) / f64::from(n_sub);
            for _ in 0..n_sub {
                e.record_step(&warp.list, dt as f32);
            }
            e.record_max_speed(&warp.list);
            e.record_export(&warp.list);
            e.record_counters(&warp.list);
            warp.run();
            e.reset_uploads();
            let a = e.read_export();
            let (cn, _) = e.read_counters();
            vmax = f64::from(Ampm::vmax_from(&cn));
            lowest = lowest.min(a.iter().filter(|r| r[63].to_bits() == 1).fold(f32::MAX, |m, r| m.min(r[1])));
            t += 1.0 / 60.0;
        }
        let ok = f64::from(lowest) > floor_y - 0.5 * h0;
        println!("solid floor, level {level} ({:.0} mm): lowest particle {:.4} m (floor {floor_y}) -> {}", hl * 1000.0, lowest, if ok { "ok" } else { "FAIL" });
        if !ok {
            failed.push(level);
        }
        warp.check("ampm solid floor");
    }
    assert!(failed.is_empty(), "the floor did not hold at levels {failed:?}");
}
