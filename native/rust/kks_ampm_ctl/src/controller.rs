//! The budget controller: which finest tile gets which level (relayout.py:113-602, `TorchController` in fast mode;
//! reference controller.py). Port of the FAST mode: float32 tile fields with torch's elementwise rounding, the threshold
//! tracked per (floor, tag), the work test from a table and two reductions, other finest-level floors re-examined every
//! `floor_every` updates.
//!
//! Precision (see README "Deviations"): elementwise float32 operations are done in the same order and with the same
//! roundings as torch on the CPU (verified bit for bit on the fixtures); `log2` / `pow(., 1/3)` are correctly rounded
//! here (torch: MKL / SLEEF, a last-bit difference on ~0.1 % / ~2 % of the inputs); sums are accumulated in double where
//! torch uses its float32 cascade sum (~1e-7 relative apart). Decisions can differ only when a budget test, a quantile or
//! a floor comparison sits within that rounding of its threshold.

use std::collections::HashMap;
use std::time::Instant;

use crate::field::{balance_sparse, box_mean_masked, nbr_op_in, pmax, pmin, Dims, Lev, SparseScratch};
use crate::particles::Particles;

/// = mucus.adaptive.controller.ControllerSpec (controller.py:34-47).
#[derive(Clone, Debug, PartialEq)]
pub struct ControllerSpec {
    /// particle capacity (pour 60,000; ladder 400,000)
    pub budget: f64,
    pub headroom: f64,
    /// liquid tiles less full than this are free surface
    pub fill_surface: f64,
    /// depth scale (tiles)
    pub d0: f64,
    /// reference speed of the speed importance (m/s)
    pub v_ref: f64,
    pub w_thin: f64,
    /// level hysteresis (levels)
    pub hysteresis: f64,
    /// empty tiles within this many tiles of liquid take the finest neighbouring liquid level
    pub air_margin: usize,
    /// importance of pinned tiles (4: two levels finer than the free surface)
    pub pin_importance: f64,
    /// pinned tiles never coarser than their pin
    pub hard_pins: bool,
    /// (ours, 2026-11-14) importance of tiles with liquid within a cell of a solid (Controller::set_walls): 4, two levels finer
    /// than the free surface, as the pins. The reference poured into a box and weighed only the free surface; on a body a
    /// film thinner than its cell slid off as if without friction (the same spurt stopped where 0.25 mm and 2 mm cells
    /// stopped it, ran on 5 - 55 mm at 8 mm), the controller holding the films at the free surface's level. How fine they
    /// get stays the work budget's (the floor search, the measured headroom)
    pub wall_importance: f64,
}

impl ControllerSpec {
    /// The reference defaults.
    pub fn new(budget: f64) -> Self {
        ControllerSpec {
            budget,
            headroom: 0.05,
            fill_surface: 0.6,
            d0: 1.0,
            v_ref: 1.0,
            w_thin: 0.5,
            hysteresis: 0.35,
            air_margin: 1,
            pin_importance: 4.0,
            hard_pins: false,
            wall_importance: 4.0,
        }
    }
    /// scripts/ampm_pour.py:224: `ControllerSpec(budget=60000, hard_pins=True)`.
    pub fn pour() -> Self {
        ControllerSpec { hard_pins: true, ..ControllerSpec::new(60_000.0) }
    }
}

/// = relayout.WorkModel (relayout.py:114-144): the cost of a layout per simulated second in particle-step equivalents,
/// `(N_eff + w_node nodes + w_sub) / dt`, dt = min(cfl h / max(v_safety v, v_floor), courant h / c, dt_cap) at the
/// finest occupied level and the largest speed. Multirate is not ported (`multirate` must stay false).
#[derive(Clone, Debug, PartialEq)]
pub struct WorkModel {
    pub budget: f64,
    pub c: f64,
    pub cfl: f64,
    pub courant: f64,
    pub v_floor: f64,
    pub v_safety: f64,
    pub dt_cap: f64,
    pub w_node: f64,
    pub w_sub: f64,
    pub multirate: bool,
    pub tau_max: i32,
    pub floor_switch: f64,
    pub over_slack: f64,
    pub finer_margin: f64,
}

impl WorkModel {
    /// The reference defaults.
    pub fn new(budget: f64, c: f64) -> Self {
        WorkModel {
            budget,
            c,
            cfl: 0.4,
            courant: 4.0,
            v_floor: 0.3,
            v_safety: 1.25,
            dt_cap: 1.0 / 30.0,
            w_node: 0.5,
            w_sub: 48_000.0,
            multirate: false,
            tau_max: 3,
            floor_switch: 0.03,
            over_slack: 0.10,
            finer_margin: 0.9,
        }
    }
    /// scripts/ampm_pour.py:221-223 with its defaults: budget = throughput / realtime (7e7 / 1.2), dt_cap = 1 / fps,
    /// w_node = 0, w_sub = 24,000 + 9,000 min(K, 1) (then replaced by RelayoutClock's calibration every relayout).
    pub fn pour(throughput: f64, realtime: f64, c: f64, fps: f64, k: i32) -> Self {
        WorkModel {
            dt_cap: 1.0 / fps,
            w_node: 0.0,
            w_sub: 24_000.0 + 9_000.0 * k.min(1) as f64,
            ..WorkModel::new(throughput / realtime, c)
        }
    }
    /// The time step rule (double precision, as the fast test computes it).
    pub fn dt(&self, h: f64, v: f64) -> f64 {
        let a = self.cfl * h / pmax(self.v_safety * v, self.v_floor);
        let b = self.courant * h / self.c;
        pmin(pmin(a, b), self.dt_cap)
    }
}

/// TorchController's constructor options besides the scene (relayout.py:151-154), reference defaults.
#[derive(Clone, Debug, PartialEq)]
pub struct ControllerOptions {
    /// level-0 cells per tile edge (4)
    pub tile: usize,
    /// finest level allowed at the start (the floor search rewrites it)
    pub min_level: i32,
    /// cells across a detached drop / thin feature (0: off)
    pub drop_cells: f64,
    pub drop_iters: usize,
    pub thin_fill: f64,
    /// pins never finer than the current floor
    pub relax_pins: bool,
    /// under-resolved features keep fine particles (info keep_fine)
    pub keep_fine: bool,
}

impl Default for ControllerOptions {
    fn default() -> Self {
        ControllerOptions { tile: 4, min_level: 0, drop_cells: 0.0, drop_iters: 6, thin_fill: 0.3, relax_pins: false,
                            keep_fine: false }
    }
}

impl ControllerOptions {
    /// scripts/ampm_pour.py:224-226: drop_cells 4, relax_pins, keep_fine.
    pub fn pour() -> Self {
        ControllerOptions { drop_cells: 4.0, relax_pins: true, keep_fine: true, ..Default::default() }
    }
}

/// One candidate floor of an update (info["floors"]).
#[derive(Clone, Debug, PartialEq)]
pub struct FloorInfo {
    pub floor: i32,
    pub ok: bool,
    /// quality (effective theta); None when there was a single candidate
    pub quality: Option<f64>,
    pub cost: f64,
    /// volume-weighted mean spacing; None when there was a single candidate
    pub hm: Option<f64>,
}

/// The work-budget part of the info (relayout.py:591-594).
#[derive(Clone, Debug, PartialEq)]
pub struct WorkInfo {
    pub floor: i32,
    pub work: f64,
    pub dt_model: f64,
    pub quality: Option<f64>,
    pub work_ok: bool,
    pub drop_deficit: f64,
    /// nothing fitted the work budget (self._over)
    pub over: bool,
    /// in the order they were searched
    pub floors: Vec<FloorInfo>,
}

/// What an update returns besides the layout (the scalar part of the reference's info; the tile fields stay in the
/// controller: [`Controller::importance`], [`Controller::occ`], ...).
#[derive(Clone, Debug, PartialEq)]
pub struct UpdateInfo {
    pub log2theta: f64,
    pub estimate: f64,
    pub target: f64,
    pub kappa: f64,
    pub over_budget: bool,
    pub mean_level: f64,
    pub volume: f64,
    pub n_drops: usize,
    pub v_drops: f64,
    pub v_thin: f64,
    pub work: Option<WorkInfo>,
    /// tiles of under-resolved features (occ && cap < lev), when keep_fine and drop_cells are on
    pub keep_fine: Option<Vec<bool>>,
    /// layout evaluations in this update
    pub n_eval: u64,
}

/// Where an update's wall time went (seconds, accumulated since construction or the last [`Controller::take_profile`]).
#[derive(Clone, Copy, Debug, Default, PartialEq)]
pub struct CtrlProfile {
    pub updates: u64,
    /// the whole update calls
    pub total: f64,
    /// importance: fill, surface, depth, box mean, log2 (includes `droplets`)
    pub importance: f64,
    /// detached-drop labels and thin-feature caps
    pub droplets: f64,
    /// layout evaluations (threshold -> levels, air margin, 2:1 balance; includes `balance`)
    pub layouts: f64,
    pub balance: f64,
    /// Jacobi rounds of the 2:1 balance
    pub balance_rounds: u64,
    /// layout evaluations
    pub evals: u64,
    /// budget tests (ok) during the threshold searches
    pub tests: f64,
    /// candidate costs (work, test, deficit)
    pub candidates: f64,
    /// quality / mean spacing of the candidates
    pub measure: f64,
    /// the rest: inputs, estimate list, keep_fine, final estimate, output
    pub other: f64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq, Hash)]
enum Tag {
    Plain,
    Over,
}

#[derive(Clone, Copy, Debug)]
enum Test {
    /// estimate <= target (no work model)
    Particles,
    /// particle budget and work <= limit
    Work(f64),
}

struct Cand {
    floor: i32,
    lev: Vec<Lev>,
    theta: f64,
    ok: bool,
    cost: f64,
    dt: f64,
    deficit: f64,
    q: Option<f64>,
    hm: Option<f64>,
}

/// The inputs of one update (borrowed from the caller).
struct Frame<'a> {
    v: &'a [f32],
    vdt: &'a [f32],
}

/// = TorchController(fast=True) (relayout.py:147-602).
pub struct Controller {
    pub h0: f64,
    pub k: i32,
    pub dims: Dims,
    pub spec: ControllerSpec,
    pub work: Option<WorkModel>,
    pub opts: ControllerOptions,
    /// finest level allowed (the floor of the last update)
    pub min_level: i32,
    pub theta_step: f64,
    pub floor_every: u64,
    pub n_update: u64,
    /// layout evaluations since construction (diagnostics)
    pub n_eval: u64,
    pub floor_prev: Option<i32>,
    pub kappa: f64,
    tile_vol: f64,
    pin: Vec<Lev>,
    /// (ours) per tile the particles within a cell of a solid (set_walls; empty: none)
    walls: Vec<f32>,
    /// (ours) per tile what the liquid reaches before the next layout lands: 1 liquid, 2 a wall film (set_reach; empty: none)
    reach: Vec<f32>,
    theta: HashMap<(i32, Tag), f64>,
    cost_prev: Option<f64>,
    over: bool,
    // ---- per update (kept: the next update's kappa estimate uses this update's cap)
    imp: Vec<f32>,
    l2i: Vec<f32>,
    liquid: Vec<bool>,
    occ: Vec<bool>,
    surf: Vec<bool>,
    depth: Vec<f32>,
    fill: Vec<f32>,
    cap: Vec<Lev>,
    cap_valid: bool,
    drop: Vec<bool>,
    thin: Vec<bool>,
    drop_d: Vec<f32>,
    ntile: Vec<f32>,
    ntile_valid: bool,
    /// tiles that can contribute to a particle estimate (V > 0, or a particle count there)
    act: Vec<u32>,
    any_occ: bool,
    v_top: f64,
    target: f64,
    fast_ok: bool,
    n_drops: usize,
    v_drops: f64,
    v_thin: f64,
    // ---- tables (per level)
    tab: Vec<f32>,
    vol3: Vec<f32>,
    hyst_lo: Vec<f32>,
    hyst_hi: Vec<f32>,
    // ---- scratch
    scratch: SparseScratch,
    pool: Vec<Vec<Lev>>,
    tmp_f: Vec<f32>,
    tmp_f2: Vec<f32>,
    tmp_i: Vec<i32>,
    tmp_i2: Vec<i32>,
    tmp_i3: Vec<i32>,
    tmp_i4: Vec<i32>,
    tmp_i5: Vec<i32>,
    liq_idx: Vec<u32>,
    air_idx: Vec<u32>,
    tmp_b: Vec<bool>,
    tmp_b2: Vec<bool>,
    tmp_u8: Vec<u8>,
    tmp_u82: Vec<u8>,
    lab_vol: Vec<f32>,
    lab_bad: Vec<u32>,
    lab_d: Vec<f32>,
    q_hist: Vec<f64>,
    pow2: Vec<f32>,
    nodes_tab: Vec<f32>,
    ok_time: std::cell::Cell<f64>,
    prof: CtrlProfile,
}

#[inline]
fn log2f(x: f32) -> f32 {
    (x as f64).log2() as f32
}

#[inline]
fn cap_of(d: f32, scale: f32, k: i32) -> Lev {
    // floor(log2(max(d / scale, 1e-6))) clamped to [0, K] (float32 like torch)
    let r = pmax(d / scale, 1e-6f32);
    let l = log2f(r).floor();
    pmin(pmax(l, 0.0), k as f32) as Lev
}

impl Controller {
    /// `pin`: per tile the pinned level, -1 = none (None: no pins).
    pub fn new(h0: f64, k: i32, ntiles: [usize; 3], spec: ControllerSpec, pin: Option<&[i32]>, work: Option<WorkModel>,
               opts: ControllerOptions) -> Self {
        assert!((0..=30).contains(&k), "K out of range");
        let dims = Dims::new(ntiles);
        assert!(ntiles.iter().all(|&n| n > 0 && n % (1usize << k) == 0), "ntiles must be multiples of 2^K");
        if let Some(w) = &work {
            assert!(!w.multirate, "multirate is not ported");
        }
        let n = dims.len();
        let mut c = Controller {
            h0,
            k,
            dims,
            min_level: opts.min_level,
            spec,
            work,
            theta_step: 1.0 / 16.0,
            floor_every: 8,
            n_update: 0,
            n_eval: 0,
            floor_prev: None,
            kappa: 1.0,
            tile_vol: (opts.tile as f64 * h0).powf(3.0),
            opts,
            pin: vec![-1; n],
            walls: Vec::new(),
            reach: Vec::new(),
            theta: HashMap::new(),
            cost_prev: None,
            over: false,
            imp: vec![0.0; n],
            l2i: vec![0.0; n],
            liquid: vec![false; n],
            occ: vec![false; n],
            surf: vec![false; n],
            depth: vec![0.0; n],
            fill: vec![0.0; n],
            cap: vec![0; n],
            cap_valid: false,
            drop: vec![false; n],
            thin: vec![false; n],
            drop_d: vec![0.0; n],
            ntile: Vec::new(),
            ntile_valid: false,
            act: Vec::new(),
            any_occ: false,
            v_top: 0.0,
            target: 0.0,
            fast_ok: false,
            n_drops: 0,
            v_drops: 0.0,
            v_thin: 0.0,
            tab: Vec::new(),
            vol3: Vec::new(),
            hyst_lo: Vec::new(),
            hyst_hi: Vec::new(),
            scratch: SparseScratch::default(),
            pool: Vec::new(),
            tmp_f: Vec::new(),
            tmp_f2: Vec::new(),
            tmp_i: Vec::new(),
            tmp_i2: Vec::new(),
            tmp_i3: Vec::new(),
            tmp_i4: Vec::new(),
            tmp_i5: Vec::new(),
            liq_idx: Vec::new(),
            air_idx: Vec::new(),
            tmp_b: Vec::new(),
            tmp_b2: Vec::new(),
            tmp_u8: Vec::new(),
            tmp_u82: Vec::new(),
            lab_vol: Vec::new(),
            lab_bad: Vec::new(),
            lab_d: Vec::new(),
            q_hist: Vec::new(),
            pow2: Vec::new(),
            nodes_tab: Vec::new(),
            ok_time: std::cell::Cell::new(0.0),
            prof: CtrlProfile::default(),
        };
        c.set_pins(pin);
        c.tables();
        c
    }

    /// The pour script's controller (ampm_pour.py:224-226): `ControllerSpec(budget=60000, hard_pins=True)`, fast,
    /// drop_cells 4, relax_pins, keep_fine, with the given pins and work model.
    pub fn pour(h0: f64, k: i32, ntiles: [usize; 3], pin: Option<&[i32]>, work: WorkModel) -> Self {
        Controller::new(h0, k, ntiles, ControllerSpec::pour(), pin, Some(work), ControllerOptions::pour())
    }

    /// Replace the pins (None or all -1: none). The pour script releases them (`ctrl.pin[:] = -1`) when the pour ends.
    pub fn set_pins(&mut self, pin: Option<&[i32]>) {
        match pin {
            None => self.pin.fill(-1),
            Some(p) => {
                assert_eq!(p.len(), self.dims.len());
                for (o, &v) in self.pin.iter_mut().zip(p) {
                    *o = if v < 0 { -1 } else { v.min(127) as Lev };
                }
            }
        }
    }

    /// (ours) The particles within a cell of a solid per tile, for the next update (None: none); their tiles weigh
    /// spec.wall_importance.
    pub fn set_walls(&mut self, walls: Option<&[f32]>) {
        match walls {
            None => self.walls.clear(),
            Some(w) => {
                assert_eq!(w.len(), self.dims.len());
                self.walls.clear();
                self.walls.extend_from_slice(w);
            }
        }
    }

    /// (ours) The tiles the liquid reaches before the layout after this one can land (Ampm::read_tile_reach: 1 liquid, 2 a
    /// wall film), for the next update (None: none): an empty one is levelled as liquid of a free surface's importance, a
    /// wall film's as spec.wall_importance - the buffer an adaptive grid keeps ahead of what moves.
    pub fn set_reach(&mut self, reach: Option<&[f32]>) {
        match reach {
            None => self.reach.clear(),
            Some(r) => {
                assert_eq!(r.len(), self.dims.len());
                self.reach.clear();
                self.reach.extend_from_slice(r);
            }
        }
    }

    /// The accumulated phase timings, reset.
    pub fn take_profile(&mut self) -> CtrlProfile {
        std::mem::take(&mut self.prof)
    }

    pub fn pins(&self) -> Vec<i32> {
        self.pin.iter().map(|&v| v as i32).collect()
    }

    fn tables(&mut self) {
        let k = self.k;
        let h = self.spec.hysteresis as f32;
        let b = (0.5 * self.h0) as f32;
        self.tab = (0..=k).map(|l| (0.5 * self.h0 * 2f64.powi(l)).powf(-3.0) as f32).collect();
        self.vol3 = (0..=k)
            .map(|l| {
                let s = b * (2.0f32).powi(l);
                s * s * s
            })
            .collect();
        self.hyst_lo = (0..=k).map(|l| l as f32 - h).collect();
        self.pow2 = (0..=k).map(|l| 2.0f32.powi(l)).collect();
        self.nodes_tab = (0..=k).map(|l| 64.0f32 / 8.0f32.powi(l)).collect();
        self.hyst_hi = (0..=k).map(|l| (l as f32 + 1.0) + h).collect();
    }

    // ----------------------------------------------------------------------------------------------- tile fields
    /// Importance of the last update (0 where no liquid, pin_importance on pins).
    pub fn importance(&self) -> &[f32] {
        &self.imp
    }
    /// log2 of the importance (0 where it is 0), the field the thresholds are compared with.
    pub fn log2_importance(&self) -> &[f32] {
        &self.l2i
    }
    pub fn occ(&self) -> &[bool] {
        &self.occ
    }
    pub fn surf(&self) -> &[bool] {
        &self.surf
    }
    /// Distance from the free surface through liquid (tiles; 1e6 where none / no liquid).
    pub fn depth(&self) -> &[f32] {
        &self.depth
    }
    pub fn fill(&self) -> &[f32] {
        &self.fill
    }
    /// Level cap per tile from the detached drops / thin features (K where none); None when drop_cells is 0.
    pub fn cap(&self) -> Option<&[Lev]> {
        if self.cap_valid {
            Some(&self.cap)
        } else {
            None
        }
    }
    /// info["drop"]: detached-drop tiles with a cap below K.
    pub fn drop_mask(&self) -> &[bool] {
        &self.drop
    }
    /// info["thin"]: thin attached-feature tiles with a cap below K.
    pub fn thin_mask(&self) -> &[bool] {
        &self.thin
    }
    /// info["drop_d"]: equivalent drop diameter of the tile's label (computed on liquid tiles only; 0 elsewhere).
    pub fn drop_diameter(&self) -> &[f32] {
        &self.drop_d
    }

    // ------------------------------------------------------------------------------------------ tile statistics
    /// Controller version of the tile statistics from particles (relayout.py:220-237): per tile the liquid volume
    /// sum V0 J, the max speed and the particle count (float32, accumulated in particle order like index_add_).
    pub fn tile_stats(&self, p: &Particles) -> (Vec<f32>, Vec<f32>, Vec<f32>) {
        let d = self.dims;
        let n = d.len();
        let mut v = vec![0.0f32; n];
        let mut vmax = vec![0.0f32; n];
        let mut cnt = vec![0.0f32; n];
        let tile = self.opts.tile as i64;
        for i in 0..p.len() {
            let mut t = [0usize; 3];
            for a in 0..3 {
                let c = (p.x[i][a] / self.h0).floor() as i64;
                t[a] = c.div_euclid(tile).clamp(0, d.n[a] as i64 - 1) as usize;
            }
            let f = d.idx(t[0], t[1], t[2]);
            v[f] += (p.v0[i] * p.j[i]) as f32;
            cnt[f] += 1.0;
            let s = p.v[i];
            let sp = ((s[0] * s[0] + s[1] * s[1]) + s[2] * s[2]).sqrt() as f32;
            vmax[f] = pmax(vmax[f], sp);
        }
        (v, vmax, cnt)
    }

    // ------------------------------------------------------------------------------------------------ importance
    /// relayout.py:239-265 (+ droplet_caps 267-303 when drop_cells > 0).
    fn compute_importance(&mut self, v: &[f32], vmax: &[f32]) {
        let d = self.dims;
        let n = d.len();
        let sp = self.spec.clone();
        let tv = self.tile_vol as f32;
        let fs = sp.fill_surface as f32;
        for t in 0..n {
            self.occ[t] = v[t] > 0.0;
            self.fill[t] = pmin(pmax(v[t] / tv, 0.0), 1.0);
        }
        // surf = occ & (fill < fill_surface | nbr_min(occ) == 0)
        let mut o8 = std::mem::take(&mut self.tmp_u8);
        let mut t8 = std::mem::take(&mut self.tmp_u82);
        o8.clear();
        o8.extend(self.occ.iter().map(|&b| b as u8));
        nbr_op_in(&mut o8, &mut t8, d, 1, pmin);
        for t in 0..n {
            self.surf[t] = self.occ[t] && (self.fill[t] < fs || o8[t] == 0);
        }
        // distance from the surface through liquid: BFS over the 26-neighbourhood, at most max(ntiles) + 1 layers
        // (= the reference's Jacobi relaxation with its iteration cap)
        let big = 1.0e6f32;
        self.bfs_depth(big);
        // full-neighbourhood flags for the box means (exact shortcut: 27 x 1.0 = 27)
        o8.clear();
        o8.extend(self.fill.iter().map(|&f| (f == 1.0) as u8));
        nbr_op_in(&mut o8, &mut t8, d, 1, pmin);
        let mut thin = std::mem::take(&mut self.tmp_f);
        thin.clear();
        thin.resize(n, 0.0);
        box_mean_masked(&self.fill, d, &mut thin, Some(&self.occ), false, Some(&o8));
        let d0 = sp.d0 as f32;
        let d04 = (4.0 * sp.d0) as f32;
        let wthin = sp.w_thin as f32;
        let vref = sp.v_ref as f32;
        let pimp = sp.pin_importance as f32;
        let wimp = sp.wall_importance as f32;
        let walls = std::mem::take(&mut self.walls);
        let reach = std::mem::take(&mut self.reach);
        // log2 of repeated importance values (same depth, same fill pattern): a small direct-mapped cache
        let mut ck = [u32::MAX; 1024];
        let mut cv = [0.0f32; 1024];
        for t in 0..n {
            let mut i = 0.0f32;
            if self.occ[t] {
                let dd = self.depth[t];
                let th = 1.0f32 - thin[t];
                let i_depth = 1.0f32 / (1.0f32 + dd / d0);
                let shape = 1.0f32 - wthin * (1.0f32 - th);
                let i_speed = pmin(vmax[t] / vref, 1.0f32) / (1.0f32 + dd / d04);
                let im = pmax(i_depth * shape, i_speed);
                i = pmin(pmax(im, 1e-6f32), 1.0f32);
            }
            if self.occ[t] && walls.get(t).is_some_and(|&w| w > 0.0) {
                i = i.max(wimp);
            }
            // (ours) liquid on its way here: at least a free surface's importance, a wall film's where it reaches a solid
            let r = reach.get(t).copied().unwrap_or(0.0);
            if r > 0.0 {
                i = i.max(if r >= 2.0 { wimp.max(1.0) } else { 1.0 });
            }
            if self.pin[t] >= 0 {
                i = pimp;
            }
            self.imp[t] = i;
            self.liquid[t] = self.occ[t] || self.pin[t] >= 0 || reach.get(t).is_some_and(|&r| r > 0.0);
            self.l2i[t] = if i > 0.0 {
                let b = i.to_bits();
                let h = ((b ^ (b >> 11) ^ (b >> 21)) & 1023) as usize;
                if ck[h] != b {
                    ck[h] = b;
                    cv[h] = log2f(i);
                }
                cv[h]
            } else {
                0.0
            };
        }
        self.tmp_f = thin;
        self.walls = walls;
        self.reach = reach;
        self.cap_valid = false;
        self.n_drops = 0;
        self.v_drops = 0.0;
        self.v_thin = 0.0;
        self.drop.iter_mut().for_each(|b| *b = false);
        self.thin.iter_mut().for_each(|b| *b = false);
        if self.opts.drop_cells > 0.0 {
            let t0 = Instant::now();
            self.droplet_caps(v, &o8);
            self.prof.droplets += t0.elapsed().as_secs_f64();
        }
        self.tmp_u8 = o8;
        self.tmp_u82 = t8;
    }

    /// The liquid tiles (occ or pinned) and the empty tiles within air_margin of them (levels_for's work lists).
    fn liquid_lists(&mut self) {
        let n = self.dims.len();
        self.liq_idx.clear();
        self.air_idx.clear();
        for t in 0..n {
            if self.liquid[t] {
                self.liq_idx.push(t as u32);
            }
        }
        if self.spec.air_margin > 0 {
            let mut m = std::mem::take(&mut self.tmp_u8);
            let mut tmp = std::mem::take(&mut self.tmp_u82);
            m.clear();
            m.extend(self.liquid.iter().map(|&b| b as u8));
            nbr_op_in(&mut m, &mut tmp, self.dims, self.spec.air_margin, pmax);
            for t in 0..n {
                if m[t] != 0 && !self.liquid[t] {
                    self.air_idx.push(t as u32);
                }
            }
            self.tmp_u8 = m;
            self.tmp_u82 = tmp;
        }
    }

    fn bfs_depth(&mut self, big: f32) {
        let d = self.dims;
        let n = d.len();
        let [nx, ny, nz] = d.n;
        self.depth.iter_mut().for_each(|x| *x = big);
        let mut cur: Vec<u32> = Vec::new();
        for t in 0..n {
            if self.surf[t] {
                self.depth[t] = 0.0;
                cur.push(t as u32);
            }
        }
        let layers = d.max_dim() + 1;
        let mut next: Vec<u32> = Vec::new();
        let mut offs = [0isize; 27];
        let mut q = 0;
        for dx in -1isize..=1 {
            for dy in -1isize..=1 {
                for dz in -1isize..=1 {
                    offs[q] = (dx * ny as isize + dy) * nz as isize + dz;
                    q += 1;
                }
            }
        }
        for layer in 1..=layers {
            if cur.is_empty() {
                break;
            }
            next.clear();
            let dv = layer as f32;
            for &t in &cur {
                let [x, y, z] = d.coords(t as usize);
                if x > 0 && y > 0 && z > 0 && x + 1 < nx && y + 1 < ny && z + 1 < nz {
                    for &o in &offs {
                        let s = (t as isize + o) as usize;
                        if self.occ[s] && self.depth[s] == big {
                            self.depth[s] = dv;
                            next.push(s as u32);
                        }
                    }
                    continue;
                }
                for xx in x.saturating_sub(1)..=(x + 1).min(nx - 1) {
                    for yy in y.saturating_sub(1)..=(y + 1).min(ny - 1) {
                        let base = (xx * ny + yy) * nz;
                        for zz in z.saturating_sub(1)..=(z + 1).min(nz - 1) {
                            let s = base + zz;
                            if self.occ[s] && self.depth[s] == big {
                                self.depth[s] = dv;
                                next.push(s as u32);
                            }
                        }
                    }
                }
            }
            std::mem::swap(&mut cur, &mut next);
        }
    }

    /// relayout.py:267-303: detached drops by a fixed number of Jacobi label sweeps (NOT connected components: a
    /// "drop" is a group whose labels agree after drop_iters sweeps), thin attached features by the edge-replicated
    /// 3^3 fill. Labels are i32 here (the reference keeps them in float32, exact below 2^24 tiles).
    fn droplet_caps(&mut self, v: &[f32], o8: &[u8]) {
        let d = self.dims;
        let n = d.len();
        let k = self.k;
        // The label sweeps run on the liquid's bounding box grown by one tile (exact: the tiles outside hold label 0
        // and are no liquid, so they neither raise a maximum nor lower the liquid-only minimum of any liquid tile).
        let [nx, ny, nz] = d.n;
        let (mut lo3, mut hi3) = ([usize::MAX; 3], [0usize; 3]);
        for x in 0..nx {
            for y in 0..ny {
                let base = (x * ny + y) * nz;
                let row = &self.occ[base..base + nz];
                if let Some(z0) = row.iter().position(|&b| b) {
                    let z1 = nz - 1 - row.iter().rev().position(|&b| b).unwrap();
                    lo3 = [lo3[0].min(x), lo3[1].min(y), lo3[2].min(z0)];
                    hi3 = [hi3[0].max(x), hi3[1].max(y), hi3[2].max(z1)];
                }
            }
        }
        let mut lab = std::mem::take(&mut self.tmp_i);
        lab.clear();
        lab.resize(n, 0);
        if lo3[0] == usize::MAX {
            // no liquid: no drops, no caps below K
            self.cap.iter_mut().for_each(|c| *c = k as Lev);
            self.drop_d.iter_mut().for_each(|x| *x = 0.0);
            self.cap_valid = true;
            self.tmp_i = lab;
            return;
        }
        let lo3 = [0, 1, 2].map(|a| lo3[a].saturating_sub(1));
        let hi3 = [0, 1, 2].map(|a| (hi3[a] + 1).min(d.n[a] - 1));
        let sd = Dims::new([hi3[0] - lo3[0] + 1, hi3[1] - lo3[1] + 1, hi3[2] - lo3[2] + 1]);
        let mut sl = std::mem::take(&mut self.tmp_i5);
        let mut tmp = std::mem::take(&mut self.tmp_i2);
        let mut so = std::mem::take(&mut self.tmp_b2);
        sl.clear();
        so.clear();
        for x in lo3[0]..=hi3[0] {
            for y in lo3[1]..=hi3[1] {
                for z in lo3[2]..=hi3[2] {
                    let g = d.idx(x, y, z);
                    so.push(self.occ[g]);
                    sl.push(if self.occ[g] { g as i32 + 1 } else { 0 });
                }
            }
        }
        for _ in 0..self.opts.drop_iters {
            nbr_op_in(&mut sl, &mut tmp, sd, 1, pmax);
            for (l, &o) in sl.iter_mut().zip(&so) {
                if !o {
                    *l = 0;
                }
            }
        }
        // a tile of a finished, isolated component sees only its own label around it
        let mut lo_n = std::mem::take(&mut self.tmp_i3);
        let mut hi_n = std::mem::take(&mut self.tmp_i4);
        lo_n.clear();
        lo_n.extend(sl.iter().zip(&so).map(|(&l, &o)| if o { l } else { n as i32 + 2 }));
        hi_n.clear();
        hi_n.extend_from_slice(&sl);
        nbr_op_in(&mut lo_n, &mut tmp, sd, 1, pmin);
        nbr_op_in(&mut hi_n, &mut tmp, sd, 1, pmax);
        if self.lab_vol.len() != n + 1 {
            self.lab_vol = vec![0.0; n + 1];
            self.lab_bad = vec![0; n + 1];
            self.lab_d = vec![f32::NAN; n + 1];
        }
        // per label, in the flat tile order (= torch's index_add): volume and mixed tiles; labels back to the domain
        let mut s = 0;
        for x in lo3[0]..=hi3[0] {
            for y in lo3[1]..=hi3[1] {
                for z in lo3[2]..=hi3[2] {
                    if so[s] {
                        let g = d.idx(x, y, z);
                        let l = sl[s];
                        lab[g] = l;
                        self.lab_vol[l as usize] += v[g];
                        let mixed = lo_n[s] != l || hi_n[s] != l;
                        self.lab_bad[l as usize] += mixed as u32;
                    }
                    s += 1;
                }
            }
        }
        self.tmp_i3 = lo_n;
        self.tmp_i4 = hi_n;
        self.tmp_i5 = sl;
        self.tmp_b2 = so;
        let scale = (self.opts.drop_cells * self.h0) as f32;
        let pi32 = std::f64::consts::PI as f32;
        let third = (1.0f64 / 3.0) as f32; // (torch casts the exponent to float32)
        for t in 0..n {
            let mut c = k as Lev;
            self.drop_d[t] = 0.0;
            if self.occ[t] {
                let l = lab[t] as usize;
                if self.lab_d[l].is_nan() {
                    let vc = pmax(self.lab_vol[l], 1e-30f32);
                    let x = (6.0f32 * vc) / pi32;
                    self.lab_d[l] = ((x as f64).powf(third as f64)) as f32;
                }
                let dd = self.lab_d[l];
                self.drop_d[t] = dd;
                if self.lab_bad[l] == 0 {
                    self.drop[t] = true; // (provisional: drop before the cap < K test)
                    c = cap_of(dd, scale, k);
                }
            }
            self.cap[t] = c;
        }
        if self.opts.thin_fill > 0.0 {
            // fill of the 3^3 neighbourhood, edge-replicated, only where it is used (liquid that is no drop)
            // (o8 still holds nbr_min(fill == 1) from the importance)
            let mut fnb = std::mem::take(&mut self.tmp_f2);
            fnb.clear();
            fnb.resize(n, 0.0);
            let mut mask = std::mem::take(&mut self.tmp_b);
            mask.clear();
            mask.extend((0..n).map(|t| self.occ[t] && !self.drop[t]));
            box_mean_masked(&self.fill, d, &mut fnb, Some(&mask), true, Some(o8));
            let lw = 3.0 * self.opts.tile as f64 * self.h0;
            let a27 = (27.0 * self.tile_vol) as f32;
            let den = (std::f64::consts::PI * lw) as f32;
            let tf = self.opts.thin_fill as f32;
            for t in 0..n {
                if mask[t] && fnb[t] < tf {
                    let dc = 2.0f32 * (pmax(a27 * fnb[t], 1e-30f32) / den).sqrt();
                    let ct = cap_of(dc, scale, k);
                    self.cap[t] = pmin(self.cap[t], ct);
                    self.thin[t] = true; // (provisional)
                }
            }
            self.tmp_f2 = fnb;
            self.tmp_b = mask;
        }
        // is_drop = drop & cap < K; thin & cap < K; their counts and volumes
        let mut labels: Vec<i32> = Vec::new();
        let mut vd = 0.0f64;
        let mut vt = 0.0f64;
        for t in 0..n {
            let under = (self.cap[t] as i32) < k;
            if self.drop[t] {
                self.drop[t] = under;
                if under {
                    labels.push(lab[t]);
                    vd += v[t] as f64;
                }
            }
            if self.thin[t] {
                self.thin[t] = under;
                if under {
                    vt += v[t] as f64;
                }
            }
        }
        labels.sort_unstable();
        labels.dedup();
        self.n_drops = labels.len();
        self.v_drops = if self.n_drops > 0 { vd } else { 0.0 };
        self.v_thin = vt;
        self.cap_valid = true;
        // reset the per-label accumulators where they were used (kept allocated between updates)
        for t in 0..n {
            if self.occ[t] {
                let l = lab[t] as usize;
                self.lab_vol[l] = 0.0;
                self.lab_bad[l] = 0;
                self.lab_d[l] = f32::NAN;
            }
        }
        self.tmp_i = lab;
        self.tmp_i2 = tmp;
    }

    // ------------------------------------------------------------------------------------------- layouts
    fn take_buf(&mut self) -> Vec<Lev> {
        let mut b = self.pool.pop().unwrap_or_default();
        b.clear();
        b.resize(self.dims.len(), self.k as Lev);
        b
    }

    fn give_buf(&mut self, b: Vec<Lev>) {
        if self.pool.len() < 64 {
            self.pool.push(b);
        }
    }

    /// relayout.py:305-326: the layout of one threshold (log2 theta), with hysteresis against `prev`.
    fn levels_for(&mut self, log2theta: f64, prev: Option<&[Lev]>) -> Vec<Lev> {
        self.n_eval += 1;
        let t_start = Instant::now();
        let n = self.dims.len();
        let k = self.k;
        let lo_cl = self.min_level.min(k);
        let t32 = log2theta as f32;
        let mut r = self.take_buf();
        let hard = self.spec.hard_pins;
        let relax = self.opts.relax_pins;
        let cap = if self.cap_valid { Some(&self.cap) } else { None };
        // (r starts at K: the tiles without liquid)
        for &t in &self.liq_idx {
            let t = t as usize;
            let xc = t32 - self.l2i[t];
            let f = xc.floor();
            let mut rv: i32 = if f < lo_cl as f32 {
                lo_cl
            } else if f > k as f32 {
                k
            } else {
                f as i32
            };
            if let Some(p) = prev {
                let pl = p[t] as usize;
                if xc >= self.hyst_lo[pl] && xc < self.hyst_hi[pl] {
                    rv = pl as i32;
                }
            }
            if let Some(c) = cap {
                rv = rv.min((c[t] as i32).max(lo_cl));
            }
            if hard && self.pin[t] >= 0 {
                let pv = if relax { (self.pin[t] as i32).max(lo_cl) } else { self.pin[t] as i32 };
                rv = rv.min(pv);
            }
            r[t] = rv as Lev;
        }
        if self.spec.air_margin > 0 {
            // empty tiles near liquid: the finest liquid level within air_margin tiles (= nbr_min of liquid ? r : K;
            // only the empty tiles with liquid in reach can be below K, the list of them is made once per update)
            let am = self.spec.air_margin;
            let [nx, ny, nz] = self.dims.n;
            for &t in &self.air_idx {
                let t = t as usize;
                let [x, y, z] = self.dims.coords(t);
                let mut m = k as Lev;
                for xx in x.saturating_sub(am)..=(x + am).min(nx - 1) {
                    for yy in y.saturating_sub(am)..=(y + am).min(ny - 1) {
                        let base = (xx * ny + yy) * nz;
                        for zz in z.saturating_sub(am)..=(z + am).min(nz - 1) {
                            let s = base + zz;
                            if self.liquid[s] {
                                m = pmin(m, r[s]);
                            }
                        }
                    }
                }
                r[t] = m;
            }
        }
        debug_assert_eq!(r.len(), n);
        let t0 = Instant::now();
        let rounds = balance_sparse(&mut r, self.dims, k, &mut self.scratch, 64);
        let t1 = Instant::now();
        self.prof.balance += (t1 - t0).as_secs_f64();
        self.prof.layouts += (t1 - t_start).as_secs_f64();
        self.prof.balance_rounds += rounds.unwrap_or(64) as u64;
        self.prof.evals += 1;
        assert!(rounds.is_some(), "2:1 balance did not converge");
        r
    }

    // ------------------------------------------------------------------------------------- particle estimates
    #[inline]
    fn counts(&self) -> bool {
        self.opts.keep_fine && self.ntile_valid && self.cap_valid
    }

    /// _n_tiles summed (relayout.py:328-337): V / (h_l / 2)^3 per tile (float32), at least the particles that are
    /// there in keep_fine tiles (cap < lev); double accumulation.
    fn estimate(&self, v: &[f32], lev: &[Lev]) -> f64 {
        let counts = self.counts();
        let mut s = 0.0f64;
        for &t in &self.act {
            let t = t as usize;
            let mut x = v[t] / self.vol3[lev[t] as usize];
            if counts && self.cap[t] < lev[t] {
                x = pmax(x, self.ntile[t]);
            }
            s += x as f64;
        }
        s
    }

    /// relayout.py:359-383 (single rate): (cost per simulated second, dt). float32 per tile like torch.
    fn work_of(&self, fr: &Frame, lev: &[Lev]) -> (f64, f64) {
        let wm = self.work.as_ref().unwrap();
        if !self.any_occ {
            return (0.0, wm.dt_cap);
        }
        let counts = self.counts();
        let kap = self.kappa as f32;
        let mut neff = 0.0f64;
        let mut nodes = 0.0f64;
        let mut lmin = i32::MAX;
        let mut vtop = f32::NEG_INFINITY;
        for &t in &self.act {
            let t = t as usize;
            if !self.occ[t] {
                continue;
            }
            let l = lev[t];
            let mut x = fr.v[t] / self.vol3[l as usize];
            if counts && self.cap[t] < l {
                x = pmax(x, self.ntile[t]);
            }
            neff += (x * kap) as f64;
            nodes += self.nodes_tab[l as usize] as f64;
            lmin = lmin.min(l as i32);
            vtop = pmax(vtop, fr.vdt[t]);
        }
        let h = (self.h0 as f32) * 2.0f32.powi(lmin);
        let a = (wm.cfl as f32) * h / pmax((wm.v_safety as f32) * vtop, wm.v_floor as f32);
        let b = (wm.courant as f32) * h / (wm.c as f32);
        let dt = pmin(pmin(a, b), wm.dt_cap as f32) as f64;
        ((neff + wm.w_node * nodes + wm.w_sub) / dt, dt)
    }

    /// The fast budget test (relayout.py:512-526): a table look-up and two reductions.
    fn ok_fast(&self, fr: &Frame, lev: &[Lev], limit: f64) -> bool {
        let wm = self.work.as_ref().unwrap();
        let counts = self.counts();
        let mut est = 0.0f64;
        let mut lmin = self.k;
        for &t in &self.act {
            let t = t as usize;
            let l = lev[t];
            let mut x = fr.v[t] * self.tab[l as usize];
            if counts && self.cap[t] < l {
                x = pmax(x, self.ntile[t]);
            }
            est += x as f64;
            if self.occ[t] && (l as i32) < lmin {
                lmin = l as i32;
            }
        }
        if est > self.target {
            return false;
        }
        if !self.any_occ {
            return true;
        }
        let h = self.h0 * 2f64.powi(lmin);
        let dt = wm.dt(h, self.v_top);
        (est * self.kappa + wm.w_sub) / dt <= limit
    }

    fn ok(&self, fr: &Frame, lev: &[Lev], test: Test) -> bool {
        let t0 = Instant::now();
        let r = self.ok_inner(fr, lev, test);
        self.ok_time.set(self.ok_time.get() + t0.elapsed().as_secs_f64());
        r
    }

    fn ok_inner(&self, fr: &Frame, lev: &[Lev], test: Test) -> bool {
        match test {
            Test::Particles => self.estimate(fr.v, lev) <= self.target,
            Test::Work(limit) => {
                if self.fast_ok {
                    self.ok_fast(fr, lev, limit)
                } else {
                    self.estimate(fr.v, lev) <= self.target && self.work_of(fr, lev).0 <= limit
                }
            }
        }
    }

    /// relayout.py:414-420.
    fn drop_deficit(&self, v: &[f32], lev: &[Lev]) -> f64 {
        if !self.cap_valid {
            return 0.0;
        }
        let k = self.k as Lev;
        let mut tot = 0.0f64;
        let mut num = 0.0f64;
        for &t in &self.act {
            let t = t as usize;
            if self.cap[t] < k {
                let w = v[t];
                tot += w as f64;
                let dl = pmax(lev[t] as i32 - self.cap[t] as i32, 0) as f32;
                num += (w * dl) as f64;
            }
        }
        if tot > 0.0 {
            num / tot
        } else {
            0.0
        }
    }

    /// relayout.py:385-400: the liquid-volume-weighted 0.95 quantile of h_t I_t (radix selection on the float32 bit
    /// pattern instead of a full sort; the same value: the smallest val whose cumulative weight, rounded to float32,
    /// reaches 0.95 of the total). val > 0 on liquid tiles, so bit order = value order.
    fn quality(&mut self, v: &[f32], lev: &[Lev]) -> f64 {
        let h0 = self.h0 as f32;
        let mut hist = std::mem::take(&mut self.q_hist);
        hist.clear();
        hist.resize(1 << 16, 0.0);
        let val = |t: usize| -> u32 { ((h0 * self.pow2[lev[t] as usize]) * self.imp[t]).to_bits() };
        let mut total = 0.0f64;
        let mut vmax = 0u32;
        let mut any = false;
        for &t in &self.act {
            let t = t as usize;
            if self.occ[t] {
                let b = val(t);
                hist[(b >> 16) as usize] += v[t] as f64;
                total += v[t] as f64;
                vmax = vmax.max(b);
                any = true;
            }
        }
        if !any {
            self.q_hist = hist;
            return 0.0;
        }
        let thr = 0.95f32 * (total as f32);
        let mut acc = 0.0f64;
        let mut hi_b: Option<u32> = None;
        for (h, &w) in hist.iter().enumerate() {
            if w == 0.0 {
                continue;
            }
            if ((acc + w) as f32) >= thr {
                hi_b = Some(h as u32);
                break;
            }
            acc += w;
        }
        let mut ans = vmax; // (rounding: nothing reached the threshold) the largest, as searchsorted's clamp gives
        if let Some(hb) = hi_b {
            hist.iter_mut().for_each(|x| *x = 0.0);
            for &t in &self.act {
                let t = t as usize;
                if self.occ[t] {
                    let b = val(t);
                    if b >> 16 == hb {
                        hist[(b & 0xffff) as usize] += v[t] as f64;
                    }
                }
            }
            for (l, &w) in hist.iter().enumerate() {
                if w == 0.0 {
                    continue;
                }
                if ((acc + w) as f32) >= thr {
                    ans = (hb << 16) | l as u32;
                    break;
                }
                acc += w;
            }
        }
        self.q_hist = hist;
        f32::from_bits(ans) as f64
    }

    /// relayout.py:407-412.
    fn measure(&mut self, fr: &Frame, c: &mut Cand) {
        let t0 = Instant::now();
        if c.q.is_none() {
            let q = self.quality(fr.v, &c.lev);
            let h0 = self.h0 as f32;
            let mut s1 = 0.0f64;
            let mut s2 = 0.0f64;
            for &t in &self.act {
                let t = t as usize;
                s1 += ((fr.v[t] * h0) * 2.0f32.powi(c.lev[t] as i32)) as f64;
                s2 += fr.v[t] as f64;
            }
            let hm = (s1 as f32) / pmax(s2 as f32, 1e-30f32);
            c.q = Some(q);
            c.hm = Some(hm as f64);
        }
        self.prof.measure += t0.elapsed().as_secs_f64();
    }

    fn make_cand(&mut self, fr: &Frame, f: i32, lev: Vec<Lev>, th: f64, test: Test) -> Cand {
        let t0 = Instant::now();
        let ok0 = self.ok_time.get();
        let (cost, dt) = self.work_of(fr, &lev);
        let ok = self.ok(fr, &lev, test);
        let deficit = self.drop_deficit(fr.v, &lev);
        self.ok_time.set(ok0); // (counted here, not as a search test)
        self.prof.candidates += t0.elapsed().as_secs_f64();
        Cand { floor: f, lev, theta: th, ok, cost, dt, deficit, q: None, hm: None }
    }

    // ------------------------------------------------------------------------------------------ threshold search
    /// relayout.py:465-481.
    fn bisect_full(&mut self, fr: &Frame, prev: Option<&[Lev]>, lo: f64, hi: f64, test: Test) -> (Vec<Lev>, f64) {
        let lev_hi = self.levels_for(hi, prev);
        let lev_lo = self.levels_for(lo, None);
        if self.ok(fr, &lev_lo, test) {
            self.give_buf(lev_hi);
            return (lev_lo, lo);
        }
        self.give_buf(lev_lo);
        if !self.ok(fr, &lev_hi, test) {
            return (lev_hi, hi);
        }
        self.give_buf(lev_hi);
        let (mut a, mut b) = (lo, hi);
        let n_it = ((pmax((hi - lo) / self.theta_step, 2.0)).log2().ceil() as i64).max(1);
        for _ in 0..n_it {
            let mid = 0.5 * (a + b);
            let l = self.levels_for(mid, prev);
            if self.ok(fr, &l, test) {
                b = mid;
            } else {
                a = mid;
            }
            self.give_buf(l);
        }
        (self.levels_for(b, prev), b)
    }

    /// relayout.py:422-463: the finest layout with ok(layout); the last threshold per (floor, tag) is tracked.
    fn bisect(&mut self, fr: &Frame, prev: Option<&[Lev]>, lo: f64, hi: f64, test: Test, tag: Tag) -> (Vec<Lev>, f64) {
        let key = (self.min_level, tag);
        let th = match self.theta.get(&key) {
            Some(&t) if lo <= t && t <= hi => t,
            _ => {
                let (l, t) = self.bisect_full(fr, prev, lo, hi, test);
                self.theta.insert(key, t);
                return (l, t);
            }
        };
        let st = self.theta_step;
        let mut lev_b = self.levels_for(th, prev);
        let (mut a, mut b);
        let mut step = st;
        if self.ok(fr, &lev_b, test) {
            a = th - st;
            b = th;
            loop {
                if a < lo {
                    a = lo - st; // nothing finer exists: b is the answer
                    break;
                }
                let lev_a = self.levels_for(a, prev);
                if !self.ok(fr, &lev_a, test) {
                    self.give_buf(lev_a);
                    break;
                }
                b = a;
                let old = std::mem::replace(&mut lev_b, lev_a);
                self.give_buf(old);
                step *= 2.0;
                a = b - step;
            }
        } else {
            a = th;
            b = th + st;
            loop {
                if b > hi {
                    b = hi;
                    let l = self.levels_for(hi, prev);
                    let old = std::mem::replace(&mut lev_b, l);
                    self.give_buf(old);
                    break;
                }
                let l = self.levels_for(b, prev);
                let old = std::mem::replace(&mut lev_b, l);
                self.give_buf(old);
                if self.ok(fr, &lev_b, test) {
                    break;
                }
                a = b;
                step *= 2.0;
                b = a + step;
            }
        }
        while b - a > st * (1.0 + 1e-9) {
            let mid = 0.5 * (a + b);
            let lev_m = self.levels_for(mid, prev);
            if self.ok(fr, &lev_m, test) {
                b = mid;
                let old = std::mem::replace(&mut lev_b, lev_m);
                self.give_buf(old);
            } else {
                a = mid;
                self.give_buf(lev_m);
            }
        }
        self.theta.insert(key, b);
        (lev_b, b)
    }

    fn search(&mut self, fr: &Frame, prev: Option<&[Lev]>, lo: f64, hi: f64, floors: &[i32], test: Test, tag: Tag,
              out: &mut Vec<Cand>) {
        for &f in floors {
            self.min_level = f;
            let (l, th) = self.bisect(fr, prev, lo, hi, test, tag);
            let c = self.make_cand(fr, f, l, th, test);
            out.push(c);
        }
    }

    // ------------------------------------------------------------------------------------------------ updates
    /// = TorchController.update_from (relayout.py:483-602): the layout from per-tile liquid volume and max speed.
    /// `prev`: the previous layout (hysteresis); `v_dt`: per-tile speeds for the work model's time step (default
    /// vmax); `n_tile`: particles per tile (keep_fine estimate). Returns the level field (i32, 0..=K) and the info.
    pub fn update_from(&mut self, v: &[f32], vmax: &[f32], prev: Option<&[i32]>, v_dt: Option<&[f32]>,
                       n_tile: Option<&[f32]>) -> (Vec<i32>, UpdateInfo) {
        let n = self.dims.len();
        assert_eq!(v.len(), n);
        assert_eq!(vmax.len(), n);
        self.set_ntile(n_tile);
        let vdt = v_dt.unwrap_or(vmax);
        assert_eq!(vdt.len(), n);
        let prev_l: Option<Vec<Lev>> = prev.map(|p| {
            assert_eq!(p.len(), n);
            p.iter()
                .map(|&x| {
                    assert!(x >= 0 && x <= self.k, "prev level out of range");
                    x as Lev
                })
                .collect()
        });
        let prev_s = prev_l.as_deref();
        let n_eval0 = self.n_eval;
        let t_upd = Instant::now();
        let (lay0, imp0) = (self.prof.layouts, self.prof.importance);
        let (cand0, meas0) = (self.prof.candidates, self.prof.measure);
        self.ok_time.set(0.0);
        let t0 = Instant::now();
        self.compute_importance(v, vmax);
        self.liquid_lists();
        self.prof.importance += t0.elapsed().as_secs_f64();
        // tiles that can contribute to an estimate
        self.act.clear();
        let counts = self.counts();
        self.any_occ = false;
        let mut v_top = f32::NEG_INFINITY;
        for t in 0..n {
            if self.occ[t] {
                self.any_occ = true;
                v_top = pmax(v_top, vdt[t]);
            }
            if v[t] != 0.0 || (counts && self.ntile[t] != 0.0) {
                self.act.push(t as u32);
            }
        }
        self.v_top = if self.any_occ { v_top as f64 } else { 0.0 };
        self.target = self.spec.budget * (1.0 - self.spec.headroom) / self.kappa;
        let (mut imin, mut imax) = (f32::INFINITY, f32::NEG_INFINITY);
        for &i in &self.imp {
            if i > 0.0 {
                imin = pmin(imin, i);
                imax = pmax(imax, i);
            }
        }
        let has = imin.is_finite();
        let lo = (if has { log2f(imin) as f64 } else { 0.0 }) - 1.0 - self.spec.hysteresis;
        let hi = self.k as f64 + 1.0 + self.spec.hysteresis + (if has { log2f(imax) as f64 } else { 0.0 }) + 0.5;
        let fr = Frame { v, vdt };
        let lev: Vec<Lev>;
        let theta: f64;
        let mut winfo: Option<WorkInfo> = None;
        match self.work.clone() {
            None => {
                let (l, th) = self.bisect(&fr, prev_s, lo, hi, Test::Particles, Tag::Plain);
                lev = l;
                theta = th;
            }
            Some(wm) => {
                self.fast_ok = wm.w_node == 0.0;
                let ok = Test::Work(wm.budget);
                let ok_finer = Test::Work(wm.finer_margin * wm.budget);
                let fp = self.floor_prev;
                let floors: Vec<i32> = match fp {
                    None => (0..=self.k).collect(),
                    Some(f) => [f - 1, f, f + 1].into_iter().filter(|&x| x >= 0 && x <= self.k).collect(),
                };
                self.n_update += 1;
                let mut only_prev = fp.is_some() && self.n_update % self.floor_every != 0;
                if only_prev && fp.unwrap() > 0 {
                    if let Some(cp) = self.cost_prev {
                        if 1.8 * cp <= wm.finer_margin * wm.budget {
                            only_prev = false; // far under the budget (a level finer is ~2x the cost): look at once
                        }
                    }
                }
                let mut cand: Vec<Cand> = Vec::new();
                let run = |me: &mut Self, fl: &[i32], cand: &mut Vec<Cand>| {
                    for &f in fl {
                        let t = if fp.is_some() && f < fp.unwrap() { ok_finer } else { ok };
                        me.search(&fr, prev_s, lo, hi, &[f], t, Tag::Plain, cand);
                    }
                };
                if only_prev {
                    run(self, &[fp.unwrap()], &mut cand);
                } else {
                    run(self, &floors, &mut cand);
                }
                if only_prev && !cand[0].ok {
                    let rest: Vec<i32> = floors.iter().copied().filter(|&f| Some(f) != fp).collect();
                    run(self, &rest, &mut cand);
                }
                let mut fmax = cand.iter().map(|c| c.floor).max().unwrap();
                while !cand.iter().any(|c| c.ok) && fmax < self.k {
                    fmax += 1; // still nothing: coarser floors, each halves the substeps
                    run(self, &[fmax], &mut cand);
                }
                let over = !cand.iter().any(|c| c.ok);
                if over && wm.over_slack > 0.0 {
                    let cmin = cand.iter().map(|c| c.cost).fold(f64::INFINITY, pmin);
                    let lim = (1.0 + wm.over_slack) * cmin;
                    let fl: Vec<i32> = cand.iter().map(|c| c.floor).collect();
                    for c in cand.drain(..) {
                        self.give_buf(c.lev);
                    }
                    self.search(&fr, prev_s, lo, hi, &fl, Test::Work(lim), Tag::Over, &mut cand);
                }
                self.over = over;
                if cand.len() > 1 {
                    for c in cand.iter_mut() {
                        self.measure(&fr, c);
                    }
                }
                let feas: Vec<usize> = (0..cand.len()).filter(|&i| cand[i].ok).collect();
                let best: usize = if cand.len() == 1 {
                    0
                } else if !feas.is_empty() {
                    let tq = 1.0 + wm.floor_switch;
                    let dmin = feas.iter().map(|&i| cand[i].deficit).fold(f64::INFINITY, pmin);
                    let feas: Vec<usize> = feas.into_iter().filter(|&i| cand[i].deficit <= dmin + 0.05).collect();
                    let qmin = feas.iter().map(|&i| cand[i].q.unwrap()).fold(f64::INFINITY, pmin);
                    let near: Vec<usize> = feas.into_iter().filter(|&i| cand[i].q.unwrap() <= tq * qmin).collect();
                    let mut b = near[0];
                    for &i in &near[1..] {
                        if cand[i].hm.unwrap() < cand[b].hm.unwrap() {
                            b = i;
                        }
                    }
                    let keep = near
                        .iter()
                        .copied()
                        .find(|&i| Some(cand[i].floor) == fp && cand[i].hm.unwrap() <= tq * cand[b].hm.unwrap());
                    keep.unwrap_or(b)
                } else {
                    let cmin = cand.iter().map(|c| c.cost).fold(f64::INFINITY, pmin);
                    let mut b: Option<usize> = None;
                    for (i, c) in cand.iter().enumerate() {
                        if c.cost <= 1.05 * cmin && (b.is_none() || c.floor < cand[b.unwrap()].floor) {
                            b = Some(i);
                        }
                    }
                    b.unwrap()
                };
                let bf = cand[best].floor;
                self.min_level = bf;
                self.floor_prev = Some(bf);
                self.cost_prev = Some(cand[best].cost);
                let floors_info: Vec<FloorInfo> = cand
                    .iter()
                    .map(|c| FloorInfo { floor: c.floor, ok: c.ok, quality: c.q, cost: c.cost, hm: c.hm })
                    .collect();
                winfo = Some(WorkInfo {
                    floor: bf,
                    work: cand[best].cost,
                    dt_model: cand[best].dt,
                    quality: cand[best].q,
                    work_ok: cand[best].ok && !over,
                    drop_deficit: cand[best].deficit,
                    over,
                    floors: floors_info,
                });
                theta = cand[best].theta;
                let mut chosen = None;
                for (i, c) in cand.into_iter().enumerate() {
                    if i == best {
                        chosen = Some(c.lev);
                    } else {
                        self.give_buf(c.lev);
                    }
                }
                lev = chosen.unwrap();
            }
        }
        let keep_fine = if self.opts.keep_fine && self.cap_valid {
            Some((0..n).map(|t| self.occ[t] && self.cap[t] < lev[t]).collect())
        } else {
            None
        };
        let est = self.estimate(v, &lev) * self.kappa;
        let mut vtot = 0.0f64;
        let mut vl = 0.0f64;
        for &t in &self.act {
            let t = t as usize;
            vtot += v[t] as f64;
            vl += (v[t] * lev[t] as f32) as f64;
        }
        let mean_level = if vtot > 0.0 { ((vl as f32) / (vtot as f32)) as f64 } else { 0.0 };
        let info = UpdateInfo {
            log2theta: theta,
            estimate: est,
            target: self.target * self.kappa,
            kappa: self.kappa,
            over_budget: est > self.spec.budget,
            mean_level,
            volume: vtot,
            n_drops: self.n_drops,
            v_drops: self.v_drops,
            v_thin: self.v_thin,
            work: winfo,
            keep_fine,
            n_eval: self.n_eval - n_eval0,
        };
        let out: Vec<i32> = lev.iter().map(|&x| x as i32).collect();
        let dt = t_upd.elapsed().as_secs_f64();
        self.prof.updates += 1;
        self.prof.total += dt;
        let okt = self.ok_time.get();
        self.prof.tests += okt;
        self.prof.other += dt - (self.prof.layouts - lay0) - (self.prof.importance - imp0) - okt
            - (self.prof.candidates - cand0) - (self.prof.measure - meas0);
        self.give_buf(lev);
        (out, info)
    }

    fn set_ntile(&mut self, n_tile: Option<&[f32]>) {
        match n_tile {
            None => self.ntile_valid = false,
            Some(nt) => {
                assert_eq!(nt.len(), self.dims.len());
                self.ntile.clear();
                self.ntile.extend_from_slice(nt);
                self.ntile_valid = true;
            }
        }
    }

    fn feedback(&mut self, v: &[f32], prev: &[i32], n_particles: usize) {
        // kappa from the actual / estimated particle count on the previous layout (with the PREVIOUS update's caps,
        // the reference's order)
        let n = self.dims.len();
        let pl: Vec<Lev> = prev.iter().map(|&x| x as Lev).collect();
        let counts = self.counts();
        self.act.clear();
        for t in 0..n {
            if v[t] != 0.0 || (counts && self.ntile[t] != 0.0) {
                self.act.push(t as u32);
            }
        }
        let est = self.estimate(v, &pl);
        if est > 0.0 {
            self.kappa = 0.5 * self.kappa + 0.5 * pmin(pmax(n_particles as f64 / est, 0.5), 4.0);
        }
    }

    /// = TorchController.update_stats (relayout.py:348-357): update from the engine's tile statistics.
    pub fn update_stats(&mut self, v: &[f32], vmax: &[f32], n_particles: usize, prev: Option<&[i32]>,
                        n_tile: Option<&[f32]>) -> (Vec<i32>, UpdateInfo) {
        self.set_ntile(n_tile);
        if let Some(p) = prev {
            if n_particles > 0 {
                self.feedback(v, p, n_particles);
            }
        }
        self.update_from(v, vmax, prev, None, n_tile)
    }

    /// = TorchController.update (relayout.py:339-346): update from particles (their tile statistics).
    pub fn update(&mut self, p: &Particles, prev: Option<&[i32]>) -> (Vec<i32>, UpdateInfo) {
        let (v, vmax, cnt) = self.tile_stats(p);
        let nt = if self.opts.keep_fine { Some(cnt) } else { None };
        self.set_ntile(nt.as_deref());
        if let Some(pr) = prev {
            if p.len() > 0 {
                self.feedback(&v, pr, p.len());
            }
        }
        self.update_from(&v, &vmax, prev, None, nt.as_deref())
    }

    /// Cost per simulated second and dt of a layout under the work model (relayout.py:359-383, single rate), for the
    /// liquid of the last update's statistics `v`, `vdt`.
    pub fn work_of_layout(&mut self, lev: &[i32], v: &[f32], vdt: &[f32]) -> (f64, f64) {
        let n = self.dims.len();
        let l: Vec<Lev> = lev.iter().map(|&x| x as Lev).collect();
        let counts = self.counts();
        self.act.clear();
        self.any_occ = false;
        for t in 0..n {
            self.any_occ |= v[t] > 0.0;
            if v[t] != 0.0 || (counts && self.ntile[t] != 0.0) {
                self.act.push(t as u32);
            }
        }
        // occ must describe v (it does after an update with the same v)
        for t in 0..n {
            self.occ[t] = v[t] > 0.0;
        }
        let fr = Frame { v, vdt };
        self.work_of(&fr, &l)
    }
}
