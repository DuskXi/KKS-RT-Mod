//! kks_ampm_ctl against the Python reference: a plain program (no test harness, so nothing in it starts processes).
//! Fixtures: kp/liquid_offline/ampm_ref/ctl_fixtures (AMPM_CTL_FIXTURES overrides), written by
//! ctl_scripts/gen_fixtures.py from the reference (mucus/fused/relayout.py, float32 fast controller, float64 resampling).
//!   fields    octree / 2:1 balance / flat tiles / neighbourhood operators / box means (bit for bit)
//!   clock     RelayoutClock over 300 frames
//!   seed      seed_box_levels (bit for bit)
//!   resample  resample / resample_local: particle counts, stats, every field, conservation (08 §4.3 thresholds)
//!   ctrl      five controller scenarios step by step: layouts, keep_fine, importance, caps, thresholds, floors
//!   timing    1M tiles and ~3e4 particles (synthetic, no fixture)
//! AMPM_CTL_ONLY=fields,ctrl runs a subset. A failed check panics at the end (exit code != 0).

mod kctf;

use std::time::Instant;

use kctf::Kctf;
use kks_ampm_ctl::*;

// the fixtures are generated outside the repository (see README.md): point AMPM_CTL_FIXTURES at them
const DEFAULT_DIR: &str = "ctl_fixtures";

#[derive(Default)]
struct Report {
    fails: Vec<String>,
    n_checks: usize,
}

impl Report {
    fn check(&mut self, ok: bool, msg: impl FnOnce() -> String) {
        self.n_checks += 1;
        if !ok {
            let m = msg();
            println!("  FAIL {m}");
            self.fails.push(m);
        }
    }
}

fn rel(a: f64, b: f64) -> f64 {
    if a == b {
        0.0
    } else {
        (a - b).abs() / a.abs().max(b.abs()).max(1e-300)
    }
}

// ============================================================================================================ fields
fn check_fields(dir: &str, r: &mut Report) {
    let f = Kctf::load(&format!("{dir}/fields.kctf"));
    let ncases = f.i64("ncases") as usize;
    let mut n = 0;
    for ci in 0..ncases {
        for rr in 0..3 {
            let p = format!("c{ci}_{rr}");
            let nt = f.nt(&format!("{p}/nt"));
            let k = f.i64(&format!("{p}/K")) as i32;
            let d = Dims::new(nt);
            let req = f.i32s(&format!("{p}/req"));
            let oc = octree_from_required(&req, nt, k);
            r.check(oc == f.i32s(&format!("{p}/octree")), || format!("{p}: octree_from_required"));
            let bal = balance_21(&req, nt, k).expect("balance");
            r.check(bal == f.i32s(&format!("{p}/balance")), || format!("{p}: balance_21"));
            r.check(is_octree(&bal, nt, k) && is_balanced(&bal, nt), || format!("{p}: balanced layout invalid"));
            let (bd, _) = balance_21_dense(&req, nt, k).expect("balance (dense)");
            r.check(bd == bal, || format!("{p}: balance_21 dense vs sparse rounds"));
            r.check(flat_tiles(&bal, nt, k) == f.i32s(&format!("{p}/flat")), || format!("{p}: flat_tiles"));
            r.check(is_octree(&req, nt, k) == (f.i64(&format!("{p}/req_is_octree")) != 0), || format!("{p}: is_octree"));
            r.check(is_balanced(&req, nt) == (f.i64(&format!("{p}/req_is_balanced")) != 0),
                    || format!("{p}: is_balanced(req)"));
            r.check(is_balanced(&oc, nt) == (f.i64(&format!("{p}/oc_is_balanced")) != 0),
                    || format!("{p}: is_balanced(octree)"));
            let a = f.f32s(&format!("{p}/a"));
            let bits = |x: &[f32]| x.iter().map(|v| v.to_bits()).collect::<Vec<_>>();
            r.check(bits(&nbr_min(&a, d, 1)) == bits(&f.f32s(&format!("{p}/nbr_min1"))), || format!("{p}: nbr_min r1"));
            r.check(bits(&nbr_min(&a, d, 2)) == bits(&f.f32s(&format!("{p}/nbr_min2"))), || format!("{p}: nbr_min r2"));
            r.check(bits(&nbr_max(&a, d)) == bits(&f.f32s(&format!("{p}/nbr_max1"))), || format!("{p}: nbr_max"));
            let bm = box_mean(&a, nt);
            let bm_ref = f.f32s(&format!("{p}/box_mean"));
            let nbm = bm.iter().zip(&bm_ref).filter(|(x, y)| x.to_bits() != y.to_bits()).count();
            r.check(nbm == 0, || format!("{p}: box_mean differs on {nbm} tiles"));
            let br = kks_ampm_ctl::field::box_mean_replicate(&a, nt);
            let br_ref = f.f32s(&format!("{p}/box_mean_rep"));
            let nbr = br.iter().zip(&br_ref).filter(|(x, y)| x.to_bits() != y.to_bits()).count();
            r.check(nbr == 0, || format!("{p}: box_mean (replicate) differs on {nbr} tiles"));
            for s in [1usize, 2] {
                let key = format!("{p}/pool_min{s}");
                if f.has(&key) {
                    r.check(bits(&pool_min(&a, d, s)) == bits(&f.f32s(&key)), || format!("{p}: pool_min {s}"));
                }
            }
            n += 1;
        }
    }
    println!("fields: {n} cases (K 0..4, up to 16x16x32 tiles): octree, balance, flat tiles, is_octree / is_balanced, \
              nbr_min / nbr_max, box means, pool_min");
}

// ============================================================================================================= clock
fn check_clock(dir: &str, r: &mut Report) {
    let f = Kctf::load(&format!("{dir}/clock.kctf"));
    let rows = f.f64s("rows");
    let mut ck = RelayoutClock::new(3, 15, 1.0);
    let mut n_due = 0;
    let mut worst = 0.0f64;
    for (i, row) in rows.chunks_exact(15).enumerate() {
        ck.observe(row[0], row[1] as u32, row[2] as usize, 7.0e7);
        let due = ck.due(row[3], 1.0 / 30.0, row[4], row[5] != 0.0);
        if due {
            ck.done(row[6]);
            n_due += 1;
        }
        r.check(due == (row[7] != 0.0), || format!("clock frame {i}: due"));
        for (a, b) in [(ck.w_sub(33_000.0), row[8]), (ck.share, row[9]), (ck.physics_budget(7.0e7, 1.2), row[10]),
                       (ck.frames as f64, row[11]), (ck.moved, row[12]), (ck.sim, row[13]), (ck.n as f64, row[14])] {
            worst = worst.max(rel(a, b));
        }
    }
    r.check(worst == 0.0, || format!("clock: values differ (max rel {worst:.2e})"));
    println!("clock: {} frames, {n_due} relayouts, max rel difference {worst:.1e}", rows.len() / 15);
}

// ============================================================================================================== seed
fn check_seed(dir: &str, r: &mut Report) {
    let f = Kctf::load(&format!("{dir}/seed.kctf"));
    let nt = f.nt("a/nt");
    let bx = f.f64s("a/box");
    let (x, lam) = seed_box_levels(&f.i32s("a/lev"), nt, f.f64("a/h0"), |q| q[0] < bx[0] && q[1] < bx[1] && q[2] < bx[2], 4);
    let xr = f.v3s("a/x");
    let same = x.len() == xr.len() && x.iter().zip(&xr).all(|(a, b)| a.iter().zip(b).all(|(p, q)| p.to_bits() == q.to_bits()));
    r.check(same, || "seed_box_levels: positions".into());
    r.check(lam == f.i32s("a/lam"), || "seed_box_levels: levels".into());
    println!("seed: {} particles, positions bit for bit: {same}", x.len());
}

// ========================================================================================================= resample
fn load_particles(f: &Kctf, p: &str) -> Particles {
    let x = f.v3s(&format!("{p}/x"));
    let naux = if f.has(&format!("{p}/aux")) { f.dims(&format!("{p}/aux"))[1] } else { 0 };
    Particles {
        x,
        v: f.v3s(&format!("{p}/v")),
        c: f.m3s(&format!("{p}/C")),
        j: f.f64s(&format!("{p}/J")),
        m: f.f64s(&format!("{p}/m")),
        v0: f.f64s(&format!("{p}/V0")),
        lam: f.i32s(&format!("{p}/lam")),
        m2: f.m3s(&format!("{p}/M2")),
        mat: f.i32s(&format!("{p}/mat")),
        d: f.m3s(&format!("{p}/D")),
        w: f.v3s(&format!("{p}/W")),
        naux,
        aux: if naux > 0 { f.f64s(&format!("{p}/aux")) } else { Vec::new() },
    }
}

/// max |a - b| / max |b| over all components
fn nerr(a: &[f64], b: &[f64]) -> f64 {
    let s = b.iter().fold(0.0f64, |m, x| m.max(x.abs())).max(1e-300);
    a.iter().zip(b).fold(0.0f64, |m, (x, y)| m.max((x - y).abs())) / s
}

fn flat3(v: &[V3]) -> Vec<f64> {
    v.iter().flat_map(|a| a.iter().copied()).collect()
}

fn flat9(v: &[M3]) -> Vec<f64> {
    v.iter().flat_map(|a| a.iter().flat_map(|r| r.iter().copied())).collect()
}

fn check_resample(dir: &str, r: &mut Report) {
    let f = Kctf::load(&format!("{dir}/resample.kctf"));
    let ncases = f.i64("ncases") as usize;
    println!("resample: {ncases} cases (particles in -> out; normalized max field error vs the reference; conservation)");
    for ci in 0..ncases {
        let p = format!("r{ci}");
        let h0 = f.f64(&format!("{p}/h0"));
        let k = f.i64(&format!("{p}/K")) as i32;
        let nt = f.nt(&format!("{p}/nt"));
        let kind = f.i64(&format!("{p}/kind"));
        let lev = f.i32s(&format!("{p}/lev"));
        let kf = if f.has(&format!("{p}/keep_fine")) { Some(f.bools(&format!("{p}/keep_fine"))) } else { None };
        let lay = TileLayout::new(h0, k, nt, &lev, kf.as_deref());
        r.check(is_octree(&lev, nt, k) && is_balanced(&lev, nt), || format!("{p}: layout invalid"));
        let pin = load_particles(&f, &format!("{p}/in"));
        let pref = load_particles(&f, &format!("{p}/out"));
        let mut prm = ResampleParams::default();
        if f.has(&format!("{p}/arg/light")) {
            prm.light = f.f64(&format!("{p}/arg/light"));
        }
        if f.has(&format!("{p}/arg/tiny")) {
            prm.tiny = f.f64(&format!("{p}/arg/tiny"));
        }
        let t_in = pin.totals();
        let n_in = pin.len();
        let pscale: f64 = (0..n_in).map(|i| pin.m[i] * pin.v[i].iter().map(|x| x.abs()).sum::<f64>()).sum();
        let t0 = Instant::now();
        let (q, st) = if kind == 0 { resample(pin, &lay, prm) } else { resample_local(pin, &lay, prm.min_merge, prm.min_fill) };
        let ms = t0.elapsed().as_secs_f64() * 1e3;
        let g = |k: &str| if f.has(&format!("{p}/stats/{k}")) { f.i64(&format!("{p}/stats/{k}")) as usize } else { 0 };
        r.check(st.n_split == g("n_split") && st.n_merge == g("n_merge") && st.n_consolidate == g("n_consolidate")
                    && st.n_tiny == g("n_tiny") && st.n_local == g("n_local"),
                || format!("{p}: stats {st:?} vs reference split {} merge {} cons {} tiny {} local {}", g("n_split"),
                           g("n_merge"), g("n_consolidate"), g("n_tiny"), g("n_local")));
        r.check(q.len() == pref.len(), || format!("{p}: N {} vs reference {}", q.len(), pref.len()));
        let mut worst_kin = 0.0f64;
        let mut worst_der = 0.0f64;
        if q.len() == pref.len() {
            r.check(q.lam == pref.lam, || format!("{p}: lam"));
            r.check(q.mat == pref.mat, || format!("{p}: mat"));
            for (nm, e) in [("x", nerr(&flat3(&q.x), &flat3(&pref.x))), ("v", nerr(&flat3(&q.v), &flat3(&pref.v))),
                            ("m", nerr(&q.m, &pref.m)), ("V0", nerr(&q.v0, &pref.v0)), ("J", nerr(&q.j, &pref.j))] {
                worst_kin = worst_kin.max(e);
                r.check(e <= 1e-12, || format!("{p}: {nm} off by {e:.2e} (normalized)"));
            }
            let mut es = vec![("C", nerr(&flat9(&q.c), &flat9(&pref.c))), ("D", nerr(&flat9(&q.d), &flat9(&pref.d))),
                              ("W", nerr(&flat3(&q.w), &flat3(&pref.w))), ("M2", nerr(&flat9(&q.m2), &flat9(&pref.m2)))];
            if q.naux > 0 {
                es.push(("aux", nerr(&q.aux, &pref.aux)));
            }
            r.check(q.naux == pref.naux, || format!("{p}: naux"));
            for (nm, e) in es {
                worst_der = worst_der.max(e);
                r.check(e <= 1e-10, || format!("{p}: {nm} off by {e:.2e} (normalized)"));
            }
        }
        let t_out = q.totals();
        let c = conservation(&t_in, &t_out);
        let mm = t_in.mass;
        let vv = t_in.volume;
        let ok08 = c.dm.abs() < 1e-9 * mm && c.dp < 1e-9 + 1e-7 * mm && c.dv.abs() < 1e-9 * vv;
        r.check(ok08, || format!("{p}: conservation (08 §4.3) dm {:.2e} dP {:.2e} dV {:.2e}", c.dm, c.dp, c.dv));
        // tests/test_fused_relayout.py::test_resample_matches_reference's thresholds
        let strict = c.dm.abs() < 1e-12 * mm && c.dp < 1e-12 * pscale && c.dv.abs() < 1e-12 * vv
            && c.dl < 1e-11 * c.l.max(1.0);
        r.check(strict, || format!("{p}: conservation (reference test) dm {:.2e} dP {:.2e} dV {:.2e} dL {:.2e}", c.dm,
                                   c.dp, c.dv, c.dl));
        println!("  {p} {}: {n_in} -> {} ({st:?}) {ms:.2} ms | x v m V0 J {worst_kin:.1e}, C D W M2 aux {worst_der:.1e} | \
                  dm/M {:.1e} dP {:.1e} dV/V {:.1e} dL/L {:.1e}",
                 if kind == 0 { "resample" } else { "resample_local" }, q.len(), c.dm.abs() / mm, c.dp,
                 c.dv.abs() / vv, c.dl / c.l.max(1e-300));
    }
}

// ======================================================================================================= controller
fn controller_from(f: &Kctf) -> Controller {
    let h0 = f.f64("meta/h0");
    let k = f.i64("meta/K") as i32;
    let nt = f.nt("meta/nt");
    let s = |n: &str| f.f64(&format!("meta/spec/{n}"));
    let spec = ControllerSpec {
        budget: s("budget"),
        headroom: s("headroom"),
        fill_surface: s("fill_surface"),
        d0: s("d0"),
        v_ref: s("v_ref"),
        w_thin: s("w_thin"),
        hysteresis: s("hysteresis"),
        air_margin: s("air_margin") as usize,
        pin_importance: s("pin_importance"),
        hard_pins: s("hard_pins") != 0.0,
        wall_importance: 4.0, // ours: no walls in the reference fixtures (set_walls never called)
    };
    let work = if f.f64("meta/has_work") != 0.0 {
        let w = |n: &str| f.f64(&format!("meta/work/{n}"));
        Some(WorkModel {
            budget: w("budget"),
            c: w("c"),
            cfl: w("cfl"),
            courant: w("courant"),
            v_floor: w("v_floor"),
            v_safety: w("v_safety"),
            dt_cap: w("dt_cap"),
            w_node: w("w_node"),
            w_sub: w("w_sub"),
            multirate: w("multirate") != 0.0,
            tau_max: w("tau_max") as i32,
            floor_switch: w("floor_switch"),
            over_slack: w("over_slack"),
            finer_margin: w("finer_margin"),
        })
    } else {
        None
    };
    assert!(f.f64("meta/fast") != 0.0, "only the fast controller is ported");
    let opts = ControllerOptions {
        tile: f.i64("meta/tile") as usize,
        min_level: f.f64("meta/min_level") as i32,
        drop_cells: f.f64("meta/drop_cells"),
        drop_iters: f.f64("meta/drop_iters") as usize,
        thin_fill: f.f64("meta/thin_fill"),
        relax_pins: f.f64("meta/relax_pins") != 0.0,
        keep_fine: f.f64("meta/keep_fine") != 0.0,
    };
    let pin = f.i32s("meta/pin");
    Controller::new(h0, k, nt, spec, Some(&pin), work, opts)
}

#[derive(Default)]
struct Worst {
    l2i_ulp_tiles: usize,
    estimate: f64,
    work: f64,
    kappa: f64,
    misc: f64,
}

fn check_ctrl(dir: &str, name: &str, r: &mut Report) {
    let f = Kctf::load(&format!("{dir}/ctrl_{name}.kctf"));
    let mut c = controller_from(&f);
    let nt = f.nt("meta/nt");
    let k = f.i64("meta/K") as i32;
    let nsteps = f.i64("nsteps") as usize;
    let mut w = Worst::default();
    let mut first_bad: Option<usize> = None;
    let mut t_total = 0.0;
    let mut evals = Vec::new();
    let fails0 = r.fails.len();
    for i in 0..nsteps {
        let p = format!("s{i}");
        let has = |n: &str| f.has(&format!("{p}/{n}"));
        if has("pre/budget") {
            c.work.as_mut().unwrap().budget = f.f64(&format!("{p}/pre/budget"));
        }
        if has("pre/w_sub") {
            c.work.as_mut().unwrap().w_sub = f.f64(&format!("{p}/pre/w_sub"));
        }
        if has("pre/clear_pins") {
            c.set_pins(None);
        }
        if has("pre/floor_every") {
            c.floor_every = f.f64(&format!("{p}/pre/floor_every")) as u64;
        }
        let prev = if has("prev") { Some(f.i32s(&format!("{p}/prev"))) } else { None };
        let mode = f.i64(&format!("{p}/mode"));
        let t0 = Instant::now();
        let (lev, info) = match mode {
            0 | 1 => {
                let v = f.f32s(&format!("{p}/V"));
                let vm = f.f32s(&format!("{p}/vmax"));
                let nti = if has("ntile") { Some(f.f32s(&format!("{p}/ntile"))) } else { None };
                if mode == 0 {
                    let vdt = if has("vdt") { Some(f.f32s(&format!("{p}/vdt"))) } else { None };
                    c.update_from(&v, &vm, prev.as_deref(), vdt.as_deref(), nti.as_deref())
                } else {
                    c.update_stats(&v, &vm, f.i64(&format!("{p}/npart")) as usize, prev.as_deref(), nti.as_deref())
                }
            }
            _ => {
                let x = f.v3s(&format!("{p}/P/x"));
                let n = x.len();
                let mut pp = Particles::new(0);
                pp.x = x;
                pp.v = f.v3s(&format!("{p}/P/v"));
                pp.j = f.f64s(&format!("{p}/P/J"));
                pp.v0 = f.f64s(&format!("{p}/P/V0"));
                pp.m = vec![0.0; n];
                let (tv, tvm, tn) = c.tile_stats(&pp);
                let bits = |x: &[f32]| x.iter().map(|v| v.to_bits()).collect::<Vec<_>>();
                r.check(bits(&tv) == bits(&f.f32s(&format!("{p}/out/tile_V"))), || format!("{name} {p}: tile_stats V"));
                r.check(bits(&tvm) == bits(&f.f32s(&format!("{p}/out/tile_vmax"))),
                        || format!("{name} {p}: tile_stats vmax"));
                if has("out/tile_n") {
                    r.check(bits(&tn) == bits(&f.f32s(&format!("{p}/out/tile_n"))), || format!("{name} {p}: tile_stats n"));
                }
                c.update(&pp, prev.as_deref())
            }
        };
        t_total += t0.elapsed().as_secs_f64();
        evals.push(info.n_eval);
        let o = |n: &str| format!("{p}/out/{n}");
        let nf = r.fails.len();
        // layout and masks: exact
        let lref = f.i32s(&o("lev"));
        let nl = lev.iter().zip(&lref).filter(|(a, b)| a != b).count();
        r.check(nl == 0, || format!("{name} {p}: layout differs on {nl} tiles"));
        r.check(is_octree(&lev, nt, k) && is_balanced(&lev, nt), || format!("{name} {p}: layout not octree + 2:1"));
        let bits = |x: &[f32]| x.iter().map(|v| v.to_bits()).collect::<Vec<_>>();
        let ni = c.importance().iter().zip(f.f32s(&o("I"))).filter(|(a, b)| a.to_bits() != b.to_bits()).count();
        r.check(ni == 0, || format!("{name} {p}: importance differs on {ni} tiles"));
        w.l2i_ulp_tiles += c.log2_importance().iter().zip(f.f32s(&o("l2I"))).filter(|(a, b)| a.to_bits() != b.to_bits()).count();
        r.check(c.occ() == f.bools(&o("occ")).as_slice(), || format!("{name} {p}: occ"));
        r.check(c.surf() == f.bools(&o("surf")).as_slice(), || format!("{name} {p}: surf"));
        r.check(bits(c.depth()) == bits(&f.f32s(&o("depth"))), || format!("{name} {p}: depth"));
        r.check(bits(c.fill()) == bits(&f.f32s(&o("fill"))), || format!("{name} {p}: fill"));
        if f.has(&o("cap")) {
            let cref = f.f32s(&o("cap"));
            let cap = c.cap().expect("cap");
            let nc = cap.iter().zip(&cref).filter(|(a, b)| **a as f32 != **b).count();
            r.check(nc == 0, || format!("{name} {p}: cap differs on {nc} tiles"));
            r.check(c.drop_mask() == f.bools(&o("drop")).as_slice(), || format!("{name} {p}: drop mask"));
            r.check(c.thin_mask() == f.bools(&o("thin")).as_slice(), || format!("{name} {p}: thin mask"));
            r.check(info.n_drops as i64 == f.i64(&o("n_drops")), || format!("{name} {p}: n_drops"));
            w.misc = w.misc.max(rel(info.v_drops, f.f64(&o("v_drops")))).max(rel(info.v_thin, f.f64(&o("v_thin"))));
        } else {
            r.check(c.cap().is_none(), || format!("{name} {p}: cap present"));
        }
        match (&info.keep_fine, f.has(&o("keep_fine"))) {
            (Some(kf), true) => r.check(*kf == f.bools(&o("keep_fine")), || format!("{name} {p}: keep_fine")),
            (None, false) => {}
            _ => r.check(false, || format!("{name} {p}: keep_fine presence")),
        }
        r.check(info.n_eval as i64 == f.i64(&o("n_eval")),
                || format!("{name} {p}: layout evaluations {} vs {}", info.n_eval, f.i64(&o("n_eval"))));
        r.check(info.log2theta == f.f64(&o("log2theta")),
                || format!("{name} {p}: log2theta {} vs {}", info.log2theta, f.f64(&o("log2theta"))));
        r.check(c.min_level as i64 == f.i64(&o("min_level")), || format!("{name} {p}: min_level"));
        r.check(info.over_budget == (f.i64(&o("over_budget")) != 0), || format!("{name} {p}: over_budget"));
        w.estimate = w.estimate.max(rel(info.estimate, f.f64(&o("estimate"))));
        w.kappa = w.kappa.max(rel(info.kappa, f.f64(&o("kappa")))).max(rel(info.target, f.f64(&o("target"))));
        w.misc = w.misc.max(rel(info.mean_level, f.f64(&o("mean_level")))).max(rel(info.volume, f.f64(&o("volume"))));
        if f.has(&o("floor")) {
            let wi = info.work.as_ref().expect("work info");
            r.check(wi.floor as i64 == f.i64(&o("floor")), || format!("{name} {p}: floor {} vs {}", wi.floor, f.i64(&o("floor"))));
            r.check(wi.work_ok == (f.i64(&o("work_ok")) != 0), || format!("{name} {p}: work_ok"));
            r.check(wi.over == (f.i64(&o("over")) != 0), || format!("{name} {p}: over"));
            r.check(wi.dt_model == f.f64(&o("dt_model")), || format!("{name} {p}: dt_model {} vs {}", wi.dt_model, f.f64(&o("dt_model"))));
            w.work = w.work.max(rel(wi.work, f.f64(&o("work"))));
            let qref = f.f64(&o("quality"));
            r.check(match wi.quality { None => qref.is_nan(), Some(q) => q == qref },
                    || format!("{name} {p}: quality {:?} vs {qref}", wi.quality));
            let dref = f.f64(&o("drop_deficit"));
            r.check((wi.drop_deficit - dref).abs() <= 1e-6 * dref.abs() + 1e-9,
                    || format!("{name} {p}: drop_deficit {} vs {dref}", wi.drop_deficit));
            let fl = f.f64s(&o("floors"));
            let mut mine = wi.floors.clone();
            mine.sort_by_key(|x| x.floor);
            r.check(mine.len() * 5 == fl.len(), || format!("{name} {p}: floors searched {:?}", mine.iter().map(|x| x.floor).collect::<Vec<_>>()));
            if mine.len() * 5 == fl.len() {
                for (a, b) in mine.iter().zip(fl.chunks_exact(5)) {
                    r.check(a.floor as f64 == b[0] && a.ok == (b[1] != 0.0), || format!("{name} {p}: floor {} ok", a.floor));
                    r.check(match a.quality { None => b[2].is_nan(), Some(q) => q == b[2] },
                            || format!("{name} {p}: floor {} quality {:?} vs {}", a.floor, a.quality, b[2]));
                    w.work = w.work.max(rel(a.cost, b[3]));
                    if let Some(h) = a.hm {
                        w.misc = w.misc.max(rel(h, b[4]));
                    }
                }
            }
        }
        if r.fails.len() > nf && first_bad.is_none() {
            first_bad = Some(i);
        }
    }
    r.check(w.estimate < 1e-5 && w.kappa < 1e-5 && w.work < 1e-5 && w.misc < 1e-5,
            || format!("{name}: sums off: estimate {:.1e} kappa/target {:.1e} work {:.1e} misc {:.1e}", w.estimate, w.kappa,
                       w.work, w.misc));
    println!("ctrl {name}: {nsteps} updates, {} | evaluations {evals:?} | log2 importance last-bit differences on {} tile \
              updates | max rel: estimate {:.1e}, kappa/target {:.1e}, work {:.1e}, other {:.1e} | {:.1} ms total",
             if r.fails.len() == fails0 { "all layouts, masks, thresholds and floors equal".to_string() }
             else { format!("FIRST DIFFERENCE at step {:?}", first_bad) },
             w.l2i_ulp_tiles, w.estimate, w.kappa, w.work, w.misc, t_total * 1e3);
}

// ============================================================================================================ timing
struct Lcg(u64);

impl Lcg {
    fn next(&mut self) -> f64 {
        self.0 = self.0.wrapping_mul(6364136223846793005).wrapping_add(1442695040888963407);
        (self.0 >> 11) as f64 / (1u64 << 53) as f64
    }
}

fn timing(r: &mut Report) {
    let nt = [128usize, 128, 64];
    let k = 4;
    let h0 = 0.002;
    let d = Dims::new(nt);
    let n = d.len();
    let ts = 4.0 * h0;
    let tv = (ts * ts * ts) as f32;
    let mut rng = Lcg(12345);
    let field = |s: usize, rng: &mut Lcg| {
        let mut v = vec![0.0f32; n];
        let mut vm = vec![0.0f32; n];
        for x in 0..nt[0] {
            for y in 0..nt[1] {
                let surf = 12.0 + 2.5 * ((0.11 * x as f64 + 0.3 * s as f64).sin() * (0.07 * y as f64).cos());
                for z in 0..nt[2] {
                    let fz = (surf - z as f64).clamp(0.0, 1.0) as f32;
                    if fz > 0.0 {
                        let t = d.idx(x, y, z);
                        v[t] = fz * tv;
                        vm[t] = (0.1 + 0.8 * rng.next()) as f32;
                    }
                }
            }
        }
        for z in 14..60 {
            // the jet
            for (x, y) in [(63, 63), (64, 63), (63, 64), (64, 64)] {
                let t = d.idx(x, y, z);
                v[t] = 0.2 * tv;
                vm[t] = 1.8;
            }
        }
        for _ in 0..300 {
            // drops
            let t = d.idx((rng.next() * 128.0) as usize, (rng.next() * 128.0) as usize, 16 + (rng.next() * 40.0) as usize);
            v[t] = (0.02 + 0.3 * rng.next()) as f32 * tv;
            vm[t] = (0.5 + rng.next()) as f32;
        }
        (v, vm)
    };
    let mut pin = vec![-1i32; n];
    for x in 62..66 {
        for y in 62..66 {
            for z in 58..64 {
                pin[d.idx(x, y, z)] = 1;
            }
        }
    }
    let wm = WorkModel::pour(7.0e7, 1.2, 19.0, 30.0, k);
    let mut c = Controller::pour(h0, k, nt, Some(&pin), wm);
    let t0 = Instant::now();
    let (mut lev, _) = c.update_from(&vec![0.0; n], &vec![0.0; n], None, None, None);
    let t_empty = t0.elapsed().as_secs_f64() * 1e3;
    let _ = c.take_profile();
    let mut prof_first = CtrlProfile::default();
    let mut dense_rounds = Vec::new();
    let mut times = Vec::new();
    let mut evals = Vec::new();
    let mut keep: Option<Vec<bool>> = None;
    let mut fields = Vec::new();
    for s in 0..12 {
        let (v, vm) = field(s, &mut rng);
        let tab: Vec<f32> = (0..=k).map(|l| ((0.5 * h0 * 2f64.powi(l)).powi(3)) as f32).collect();
        let nti: Vec<f32> = (0..n).map(|t| (v[t] / tab[lev[t] as usize] * 1.1).round()).collect();
        let np = nti.iter().map(|&x| x as f64).sum::<f64>() as usize;
        let t0 = Instant::now();
        let (l2, info) = c.update_stats(&v, &vm, np, if s == 0 { None } else { Some(&lev) }, Some(&nti));
        times.push(t0.elapsed().as_secs_f64() * 1e3);
        evals.push(info.n_eval);
        r.check(is_octree(&l2, nt, k) && is_balanced(&l2, nt), || format!("timing step {s}: layout invalid"));
        if s == 0 {
            prof_first = c.take_profile();
        }
        if s % 4 == 1 {
            // the sparse 2:1 rounds against the dense ones on 1M-tile requirements (this layout one level finer near
            // the liquid, and a random field)
            let req: Vec<i32> = (0..n).map(|t| if v[t] > 0.0 { (l2[t] - 1).max(0) } else { l2[t] }).collect();
            let a = balance_21(&req, nt, k).unwrap();
            let (b, rounds) = balance_21_dense(&req, nt, k).unwrap();
            dense_rounds.push(rounds);
            r.check(a == b, || format!("timing step {s}: sparse vs dense 2:1 balance"));
            let rq: Vec<i32> = (0..n).map(|_| (rng.next() * 7.0) as i32 - 1).collect();
            let a = balance_21(&rq, nt, k).unwrap();
            let (b, rounds) = balance_21_dense(&rq, nt, k).unwrap();
            dense_rounds.push(rounds);
            r.check(a == b, || format!("timing step {s}: sparse vs dense 2:1 balance (random)"));
        }
        lev = l2;
        keep = info.keep_fine;
        fields.push(v);
    }
    let occ = fields.last().unwrap().iter().filter(|&&x| x > 0.0).count();
    let mut hist = vec![0usize; k as usize + 1];
    lev.iter().for_each(|&l| hist[l as usize] += 1);
    let pr = c.take_profile();
    let mut st = times[2..].to_vec();
    st.sort_by(|a, b| a.partial_cmp(b).unwrap());
    println!("timing: controller on {n} tiles ({occ} with liquid, K {k}, pour config): first plan (no liquid) {t_empty:.1} ms, \
              first update with liquid (full floor search) {:.1} ms, then median {:.1} ms / max {:.1} ms; evaluations {evals:?}; \
              levels {hist:?}", times[0], st[st.len() / 2], st[st.len() - 1]);
    for (nm, p) in [("first update", prof_first), ("the other 11", pr)] {
        let u = p.updates.max(1) as f64 * 1e-3;
        println!("timing: per update ({nm}): total {:.1} ms = importance {:.1} (drops {:.1}) + {:.1} layouts {:.1} (2:1 \
                  balance {:.1}, {:.1} rounds each) + budget tests {:.1} + candidates {:.1} + quality {:.1} + other {:.1} ms",
                 p.total / u, p.importance / u, p.droplets / u, p.evals as f64 / p.updates.max(1) as f64, p.layouts / u,
                 p.balance / u, p.balance_rounds as f64 / p.evals.max(1) as f64, p.tests / u, p.candidates / u,
                 p.measure / u, p.other / u);
    }
    println!("timing: sparse 2:1 rounds = dense rounds on 1M-tile fields (dense needed {dense_rounds:?} rounds)");
    let t0 = Instant::now();
    let fl = flat_tiles(&lev, nt, k);
    let t_flat = t0.elapsed().as_secs_f64() * 1e3;
    let t0 = Instant::now();
    let b2 = balance_21(&lev.iter().map(|&l| (l - 1).max(0)).collect::<Vec<_>>(), nt, k).unwrap();
    let t_bal = t0.elapsed().as_secs_f64() * 1e3;
    println!("timing: flat_tiles {t_flat:.1} ms ({} flat), balance_21 of a shifted layout {t_bal:.1} ms",
             fl.iter().filter(|&&x| x != 0).count());
    let _ = b2;
    // particles: seed the current layout's leaves inside the liquid of the last field
    let vlast = fields.last().unwrap().clone();
    let (x, lam) = seed_box_levels(&lev, nt, h0, |q| {
        let t = d.idx(((q[0] / ts) as usize).min(nt[0] - 1), ((q[1] / ts) as usize).min(nt[1] - 1),
                      ((q[2] / ts) as usize).min(nt[2] - 1));
        let fz = vlast[t] / tv;
        fz > 0.0 && (q[2] / ts).fract() < fz as f64
    }, 4);
    let np = x.len();
    let mut p = Particles::make(&x, &[[0.0, 0.0, 0.0]], &lam, h0, 1000.0, 20);
    for i in 0..np {
        p.v[i] = [rng.next() - 0.5, rng.next() - 0.5, rng.next() - 0.5];
        for a in 0..3 {
            for b in 0..3 {
                p.c[i][a][b] = rng.next() - 0.5;
            }
        }
        p.j[i] = 0.95 + 0.1 * rng.next();
        for q in 0..20 {
            p.aux[i * 20 + q] = rng.next();
        }
    }
    let (v, vm) = field(12, &mut rng);
    let (lev2, info) = c.update_stats(&v, &vm, np, Some(&lev), None);
    let lay = TileLayout::new(h0, k, nt, &lev2, info.keep_fine.as_deref().or(keep.as_deref()));
    let tot0 = p.totals();
    let pc = p.clone();
    let t0 = Instant::now();
    let (q, st1) = resample_local(pc, &lay, 2, 0.5);
    let t_loc = t0.elapsed().as_secs_f64() * 1e3;
    let pc = p.clone();
    let t0 = Instant::now();
    let (q2, st2) = resample(pc, &lay, ResampleParams::default());
    let t_full = t0.elapsed().as_secs_f64() * 1e3;
    let qc = q.clone();
    let t0 = Instant::now();
    let (q3, st3) = resample_local(qc, &lay, 2, 0.5);
    let t_none = t0.elapsed().as_secs_f64() * 1e3;
    let qc = q3.clone();
    let t0 = Instant::now();
    let (q4, st4) = resample_local(qc, &lay, 2, 0.5);
    let t_clean = t0.elapsed().as_secs_f64() * 1e3;
    let c1 = conservation(&tot0, &q.totals());
    let c2 = conservation(&tot0, &q2.totals());
    r.check(c1.dm.abs() < 1e-9 * tot0.mass && c2.dm.abs() < 1e-9 * tot0.mass && c1.dv.abs() < 1e-9 * tot0.volume
                && c2.dv.abs() < 1e-9 * tot0.volume && c1.dp < 1e-9 + 1e-7 * tot0.mass && c2.dp < 1e-9 + 1e-7 * tot0.mass,
            || "timing: resample conservation".into());
    println!("timing: {np} particles (aux 20) on the 1M-tile layout -> next layout: resample_local {t_loc:.1} ms ({st1:?}, -> {}), \
              full resample {t_full:.1} ms ({st2:?}, -> {}), resample_local with nothing misplaced {t_none:.1} ms ({} misplaced, \
              -> {}), and once more {t_clean:.1} ms ({} misplaced, -> {})", q.len(), q2.len(), st3.n_local, q3.len(),
             st4.n_local, q4.len());
}

/// A dam break in a 1M-tile tank (128 x 128 x 64 tiles, K 4): a collapsing column in one third of the tank with a few
/// splashes ahead of the front, the pour configuration's controller without pins.
fn timing_dam(r: &mut Report) {
    let nt = [128usize, 128, 64];
    let k = 4;
    let h0 = 0.002;
    let d = Dims::new(nt);
    let n = d.len();
    let ts = 4.0 * h0;
    let tv = (ts * ts * ts) as f32;
    let mut rng = Lcg(777);
    let wm = WorkModel::pour(7.0e7, 1.2, 19.0, 30.0, k);
    let mut c = Controller::pour(h0, k, nt, None, wm);
    let mut lev: Option<Vec<i32>> = None;
    let mut times = Vec::new();
    let mut evals = Vec::new();
    let mut occ = 0;
    for s in 0..10 {
        let front = 40.0 + 6.0 * s as f64;
        let mut v = vec![0.0f32; n];
        let mut vm = vec![0.0f32; n];
        for x in 0..nt[0] {
            let xf = x as f64 + 0.5;
            if xf > front {
                continue;
            }
            let hgt = 40.0 * (1.0 - 0.6 * (xf / front).powi(2)) / (1.0 + 0.15 * s as f64);
            for y in 0..nt[1] {
                let hy = hgt + 1.5 * (0.2 * y as f64 + s as f64).sin();
                for z in 0..nt[2] {
                    let f = (hy - z as f64).clamp(0.0, 1.0) as f32;
                    if f > 0.0 {
                        let t = d.idx(x, y, z);
                        v[t] = f * tv;
                        vm[t] = (0.2 + 1.8 * xf / front) as f32;
                    }
                }
            }
        }
        for _ in 0..40 {
            let x = ((front + rng.next() * 8.0) as usize).min(nt[0] - 1);
            let t = d.idx(x, (rng.next() * 128.0) as usize, (rng.next() * 20.0) as usize);
            v[t] = (0.02 + 0.3 * rng.next()) as f32 * tv;
            vm[t] = 2.0;
        }
        occ = v.iter().filter(|&&x| x > 0.0).count();
        let np = match &lev {
            None => 0,
            Some(l) => (0..n).map(|t| v[t] as f64 / (0.5 * h0 * 2f64.powi(l[t])).powi(3)).sum::<f64>() as usize,
        };
        let t0 = Instant::now();
        let (l2, info) = c.update_stats(&v, &vm, np, lev.as_deref(), None);
        times.push(t0.elapsed().as_secs_f64() * 1e3);
        evals.push(info.n_eval);
        r.check(is_octree(&l2, nt, k) && is_balanced(&l2, nt), || format!("timing dam step {s}: layout invalid"));
        lev = Some(l2);
    }
    let p = c.take_profile();
    let mut st = times[1..].to_vec();
    st.sort_by(|a, b| a.partial_cmp(b).unwrap());
    let u = p.updates.max(1) as f64 * 1e-3;
    println!("timing (dam break, {n} tiles, {occ} with liquid at the end): first update {:.1} ms, then median {:.1} ms / max \
              {:.1} ms; evaluations {evals:?}; per update on average: importance {:.1} (drops {:.1}) + layouts {:.1} \
              (balance {:.1}) + tests / candidates / quality / other {:.1} ms",
             times[0], st[st.len() / 2], st[st.len() - 1], p.importance / u, p.droplets / u, p.layouts / u, p.balance / u,
             (p.tests + p.candidates + p.measure + p.other) / u);
}

fn main() {
    let dir = std::env::var("AMPM_CTL_FIXTURES").unwrap_or_else(|_| DEFAULT_DIR.to_string());
    let only = std::env::var("AMPM_CTL_ONLY").ok();
    let want = |s: &str| only.as_deref().map_or(true, |o| o.split(',').any(|x| x.trim() == s));
    let mut r = Report::default();
    let t0 = Instant::now();
    if want("fields") {
        check_fields(&dir, &mut r);
    }
    if want("clock") {
        check_clock(&dir, &mut r);
    }
    if want("seed") {
        check_seed(&dir, &mut r);
    }
    if want("resample") {
        check_resample(&dir, &mut r);
    }
    if want("ctrl") {
        for name in ["pour", "dam", "nowork", "drops", "particles"] {
            check_ctrl(&dir, name, &mut r);
        }
    }
    if want("timing") {
        timing(&mut r);
        timing_dam(&mut r);
    }
    println!("{} checks, {} failed, {:.1} s", r.n_checks, r.fails.len(), t0.elapsed().as_secs_f64());
    if !r.fails.is_empty() {
        for f in r.fails.iter().take(40) {
            println!("FAILED: {f}");
        }
        panic!("{} checks failed", r.fails.len());
    }
    println!("ampm ctl checks passed");
}
