//! AMPM, the spatially adaptive MLS-MPM on a composite multi-level grid (design section 85): the host of
//! native/LiquidAmpm.hlsl. A port of the project's reference mucus/fused/ampm.py (class AMPM): the same parameters, the same
//! passes in the same order (`record_step` = `step` / `_substep`), the same block-list rebuild rule; multirate and free
//! flight are not ported (off in the reference's production configuration).
//!
//! The engine records into a command list it is handed (any type that runs compute: the bridge's direct list or a compute
//! list of its own). Its buffers stay in the unordered-access state; uploads and read-backs go through `io` (rest state
//! copy destination) and the host pokes the meta buffer through two small kernels. Nothing is read back between the passes
//! of a step.

use std::ffi::c_void;

use windows::Win32::Graphics::Direct3D::ID3DBlob;
use windows::Win32::Graphics::Direct3D12::*;

use crate::system::buffer_desc;
use crate::system::shaders;

/// The kernels, in the order of build.rs' AMPM_KERNELS
pub mod k {
    pub const PREP: usize = 0;
    pub const TOUCH: usize = 1;
    pub const JBAR_DEPOSIT: usize = 2;
    pub const MASK: usize = 3;
    pub const JB_NODE: usize = 4;
    pub const P_JBAR: usize = 5;
    pub const P2G: usize = 6;
    pub const PUSH: usize = 7;
    pub const GRID: usize = 8;
    pub const PULL: usize = 9;
    pub const PUSH_RHS: usize = 10;
    pub const FREE: usize = 11;
    pub const PULL3: usize = 12;
    pub const CELL_OP: usize = 13;
    pub const PUSH3: usize = 14;
    pub const R0: usize = 15;
    pub const PCG_NODE: usize = 16;
    pub const FINISH: usize = 17;
    pub const G2P: usize = 18;
    pub const CLEAR_POOL: usize = 19;
    pub const CLEAR_MASKS: usize = 20;
    pub const CLEAR_COUNTERS: usize = 21;
    pub const MAX_SPEED: usize = 22;
    pub const LOAD: usize = 23;
    pub const DEACTIVATE: usize = 24;
    pub const EXPORT: usize = 25;
    pub const COPY_IN: usize = 26;
    pub const COPY_OUT: usize = 27;
    pub const SORT_CLEAR: usize = 28;
    pub const SORT_COUNT: usize = 29;
    pub const SCAN_LOCAL: usize = 30;
    pub const SCAN_SUMS: usize = 31;
    pub const SCAN_ADD: usize = 32;
    pub const SORT_SCATTER: usize = 33;
    pub const REQ_RESET: usize = 34;
    pub const REQ_ZERO: usize = 35;
    pub const REQ_MARK: usize = 36;
    pub const REQ_DILATE: usize = 37;
    pub const SNAPSHOT: usize = 38;
    pub const SNAPSHOT_HEADER: usize = 39;
    pub const TILE_STATS_CLEAR: usize = 40;
    pub const TILE_STATS: usize = 41;
    pub const REQ_EMIT: usize = 42;
    pub const ARGS: usize = 43;
    pub const FENE_PROBE: usize = 44;
    pub const SLAVE_MARK: usize = 45;
    pub const SLAVE_MOVE: usize = 46;
    pub const SLAVE_TREE: usize = 47;
    pub const MOM_SUM: usize = 48;
    pub const MOM_FIX: usize = 49;
    pub const SLAVE_CLAIM: usize = 50;
    pub const SLAVE_DECIDE: usize = 51;
    pub const P_INIT: usize = 52;
    pub const P_SCATTER: usize = 53;
    pub const P_NODE: usize = 54;
    pub const P_DIV: usize = 55;
    pub const P_UPDATE: usize = 56;
    pub const COUNT: usize = 57;
}

// the shader's layout (LiquidAmpmCommon.hlsli)
/// float planes of a node, then 64-bit fixed-point planes (the scatter sums)
const GRID_PLANES: u64 = 83;
const FIX_PLANES: u64 = 38;
const PART_PLANES: u64 = 73;
const COUNTER_WORDS: u64 = 128;
/// where the tile statistics go in the read-back buffer: past the records (io_bytes) and the counters' words
fn readback_stats_at(io_bytes: u64) -> u64 {
    (io_bytes + (COUNTER_WORDS + SCALAR_WORDS * SUB) * 4).div_ceil(256) * 256
}
const SCALAR_WORDS: u64 = 400;
/// slots a reduced scalar (SUB in the shader)
const SUB: u64 = 32;
const G_X: u32 = 16;
const G_Z: u32 = 22;
const G_PU: u32 = 80;
/// (2026-11-18, F_PRESS) the pressure CG's sums: r.z after each iteration, d.Sd of each (scalar slots)
pub const S_PRZ: usize = 272;
/// a particle's record (LiquidAmpm.hlsl RECORD_BYTES): 64 - 69 the polymer's conformation (2026-11-17)
pub const RECORD_FLOATS: usize = 72;

/// (2026-11-17) The most substeps one command list takes (record_step between two reset_uploads): past it record_step
/// records nothing and counts the refusal (steps_refused). The game's worker records at most 48 a chunk; an offline loop
/// whose step rule followed a blown-up velocity recorded hundreds of millions into one list - 21 GB of the 4090's memory and
/// 9 GB of the host's before it was stopped (the FENE-P sweep at lambda 1 s)
pub const MAX_LIST_STEPS: u32 = 4096;

/// (2026-11-17) the leftovers' stash (LiquidAmpmCommon.hlsli LEFT_CAP)
pub const LEFT_CAP: u64 = 4096;
const C_NALL: u32 = 0;
const C_VMAX: u32 = 6;
const C_FENE_C2: u32 = 60;
const S_WALL: u32 = 258;

const F_SEMI: u32 = 1 << 0;
const F_MAT: u32 = 1 << 1;
const F_CSS: u32 = 1 << 2;
const F_CONTACT: u32 = 1 << 3;
const F_WALLDRAG: u32 = 1 << 4;
const F_WALLS: u32 = 1 << 5;
const F_RESPIN: u32 = 1 << 6;
const F_JBAR: u32 = 1 << 7;
const F_JD: u32 = 1 << 8;
const F_Q1: u32 = 1 << 9;
const F_GZONE: u32 = 1 << 10;
const F_PFORCE: u32 = 1 << 11;
const F_GELR: u32 = 1 << 12;
const F_GELN: u32 = 1 << 13;
const F_LAMN: u32 = 1 << 14;
pub const F_SOLIDS: u32 = 1 << 15;
const F_PIPE: u32 = 1 << 16;
const F_FENE: u32 = 1 << 17;
const F_MOMSHARE: u32 = 1 << 18;
const F_SLAVEGRAD: u32 = 1 << 19;
const F_SLAVEFL: u32 = 1 << 20;
const F_SLAVENOPAR: u32 = 1 << 21;
const F_ADHERE: u32 = 1 << 23;
const F_PRESS: u32 = 1 << 26;
const F_CSSG: u32 = 1 << 24;

/// (ours, 2026-11-17) The FENE-P polymer (LiquidAmpm.hlsl FeneStep): relaxation time (s), polymer viscosity (Pa s), the
/// springs' extensibility L^2 (the most tr c)
#[derive(Clone, Copy, Debug, PartialEq)]
pub struct Fene {
    pub lambda: f64,
    pub eta_p: f64,
    pub l2: f64,
}

/// The semen / mucus model (mucus.common.scene.Material: its defaults)
#[derive(Clone, Copy, Debug)]
pub struct Material {
    pub mu0: f64,
    pub mu_inf: f64,
    pub cross_k: f64,
    pub cross_n: f64,
    pub tau_y_dyn: f64,
    pub g_r: f64,
    pub eta_p: f64,
    pub tau_y_gel: f64,
    pub g_gel: f64,
    pub m_xi: f64,
    pub j_m: f64,
    pub k_b: f64,
    pub lambda_n: f64,
    /// ours (2026-11-18): the network's formation time (s; 0: none, the reference's - born with xi0, only broken): semen
    /// sets to a gel within seconds of landing (LiquidAmpm.hlsl ParticleStress)
    pub t_coag: f64,
}

/// The port package's semen values (`mucus/common/scene.py`). All estimates (估计, 2026-11-17): the package cites no source;
/// only mu0 is held to one measurement (Shi et al. 2004, Asian J Androl 6:299: 2.4 Pa s at 1 /s, a minute after ejaculation,
/// 28.5 C, one sample); mu_inf, cross_k, cross_n and the gel elements have none for the human coagulum (design section 85)
impl Default for Material {
    fn default() -> Self {
        Material {
            mu0: 30.0,
            mu_inf: 0.02,
            cross_k: 20.0,
            cross_n: 0.8,
            tau_y_dyn: 1.0,
            g_r: 10.0,
            eta_p: 0.5,
            tau_y_gel: 15.0,
            g_gel: 30.0,
            m_xi: 1.0,
            j_m: 10.0,
            k_b: 1.0,
            lambda_n: 0.0,
            t_coag: 0.0,
        }
    }
}

/// The constructor's parameters (ampm.py:55-65, its defaults); `production()` the pour script's
#[derive(Clone, Debug)]
pub struct Params {
    pub h0: f64,
    pub k: i32,
    pub ntiles: [i32; 3],
    pub max_particles: u32,
    pub rho: f64,
    pub k_bulk: f64,
    pub mu: f64,
    pub p_min: f64,
    pub gravity: [f64; 3],
    pub walls: bool,
    pub respin: bool,
    pub semi: bool,
    pub cg_iters: u32,
    pub jbar_every: u32,
    pub jbar_alpha: f64,
    pub jd_beta: f64,
    pub jd_fill: f64,
    pub q1: bool,
    pub material: Option<Material>,
    /// (ours, 2026-11-17) a FENE-P polymer stress beside the solvent and the gel (None: none)
    pub fene: Option<Fene>,
    /// (ours, 2026-11-17) a true node under this fraction of a full node's mass (rho h^3) becomes a slave of its heaviest
    /// neighbour holding at least that much (LiquidAmpm.hlsl AmpmSlaveMark; 0: none)
    pub slave_floor: f64,
    /// (ours, 2026-11-17) the slaves' velocity for the particles (LiquidAmpm.hlsl AmpmFinish): 0 the master's with its gradient
    /// as a hanging node's, 1 the master's alone, 2 the master's carried on by its gradient
    pub slave_mode: u32,
    /// (ours, 2026-11-17, the polymer under B) a slave's velocity its master's carried on by the master's gradient, a linear
    /// prolongation in the solve (LiquidAmpmCommon.hlsli SlaveParents; false: the master's alone)
    pub slave_grad: bool,
    /// (diagnostics) the slaves through the gradient's passes: 0 as designed, 1 with no gradient terms, 2 central terms only,
    /// 3 one-sided only
    pub slave_grad_zero: u32,
    /// (ours, 2026-11-17, experiment) a slave keeps the particles' own forces on it (its velocity its master's + dt F / m)
    pub slave_force_local: bool,
    /// (ours, 2026-11-17, the start-of-job blow-up) a hanging node's parent (its children holding mass) never a slave: the chain
    /// hanging node -> slave -> master blew the game's finish up after its first relayout (LiquidAmpm.hlsl HangParent)
    pub slave_no_parent: bool,
    /// (ours, 2026-11-18, the polymer under B and D) with a polymer, B and D are off (slaves(), shares()): the polymer's
    /// nodes keep their own degrees of freedom and their own residual. The spurt (0.5 mm, lambda 50 ms, ten runs each): with
    /// B and D 0 of 10 held, without them 9 of 10. B and D guard the start-of-job blow-up of the Newtonian finish: before a
    /// polymer goes into the game, the start-of-job repro (ampm_ledge LIQUID_LEDGE_FINISH=1) must run with it
    pub poly_dof: bool,
    /// (ours, 2026-11-18, strings and hanging drops) a wetted solid holds its liquid back from leaving it, up to the liquid's
    /// tension p_min times Dupre's (1 + cos theta) / 2 (LiquidAmpmCommon.hlsli WallHold)
    pub adhesion: bool,
    /// (ours, 2026-11-18, A: item (i)) the pressure solved as a projection apart from the viscous solve
    /// (LiquidAmpm.hlsl AmpmPInit ...): no bulk term, no equation of state; `p_iters` its CG iterations (at most 62)
    pub pressure: bool,
    pub p_iters: u32,
    /// (F_PRESS) the share of a cell's volume drift its projection takes back in a step (0: none - the velocity divergence
    /// free; 1: all of it, as velocity: energy put in)
    pub p_drift: f64,
    /// (F_PRESS) the substep still under the penalty form's sound speed (LIQUID_AMPM_PSOUND=0: not - the flow's CFL and the
    /// capillary limit alone; 2026-11-18: at the coarse levels' 17 ms steps another explicit term ran away, unfound yet)
    pub p_keep_sound: bool,
    /// (F_PRESS) B and D (the light nodes' guards) kept with the projection (LIQUID_AMPM_PGUARDS=1; the data decides)
    pub p_guards: bool,
    /// (F_PRESS) the fill (X_CW) under which a cell is the free surface's, its pressure 0 (LIQUID_AMPM_PFILL)
    pub p_fill: f64,
    /// (F_PRESS) the pressure-jump stabilisation's delta (LIQUID_AMPM_PSTAB; 0 none): the trilinear-velocity / cell-pressure
    /// pair is not inf-sup stable - without it the finish repro blew up 1 - 4 of 4, with 0.05 or 0.2 none of 6
    pub p_stab: f64,
    /// (ours, 2026-11-17, diagnostics) the isolated sparse nodes hung on their local maximum (AmpmSlaveTree; false: not run)
    pub slave_tree: bool,
    /// (diagnostics, 2026-11-17) the speed the first-fast particle / node records start at (m/s; 0: 15)
    pub fast_speed: f64,
    /// (ours, 2026-11-17, item D) the finish takes the solve's x and shares the momentum the incomplete solve misses
    /// by mass (LiquidAmpm.hlsl AmpmMomSum / AmpmMomFix / Vfin), instead of each node's residual over its own mass
    pub mom_share: bool,
    /// (ours, 2026-11-17) with mom_share: only true nodes under this fraction of a full node's mass share (0: all of them).
    /// 5 %: the 0.5 mm spurt broke up as without D (26.9 % of its volume outside the largest piece; 25.9 % without, 55.6 % with
    /// all nodes sharing - the unfinished solve's x for the heavy nodes too took the liquid's cohesion); the game's blown node
    /// held 1.4 % of a full one
    pub mom_share_light: f64,
    pub gamma: f64,
    pub st_calib: f64,
    pub css_gate: (f64, f64),
    /// ours (2026-11-18, the flattening: a drop at rest ended as a film 0.3 of a cell thick, the finer the grid the thinner -
    /// the unmodified reference too): the surface tension and the Young layer integrated on the grid, over the air's side
    /// of the interface's band too (LiquidAmpm.hlsl CssNode), instead of sampled on the particles; no st_calib, no gate,
    /// the contact cosine as it is (no young_scale / young_offset)
    pub css_grid: bool,
    pub contact_angle: Option<f64>,
    pub young_h: f64,
    pub young_scale: f64,
    pub young_offset: f64,
    pub wall_slip: Option<f64>,
    pub csv0: f64,
    pub xi0: f64,
    pub gravity_zmax: Option<f64>,
    pub rebuild_every: u32,
    /// grid-stride threads of every loop (whole 64-thread groups)
    pub gst: u32,
    /// pool slots (= block-list entries over all levels); 0: the reference's per-level capacity times the levels
    pub pool_blocks: u32,
    /// the solids' bricks (ours)
    pub solids: bool,
    /// sort the particles whenever the block lists are rebuilt (sort_particles: the P2G's wave runs need it)
    pub sort: bool,
    /// the domain's origin in the world (the game: the box placed round the liquid; the snapshot's positions are world)
    pub origin: [f64; 3],
    /// particles under this height (world, along -gravity) are gone
    pub kill_height: Option<f64>,
    /// particles within this of the box's faces are gone (m; 0: the box's faces are walls, as the reference's)
    pub box_margin: f64,
    /// the most tiles a chunk asks solid bricks for
    pub max_requests: u32,
}

impl Default for Params {
    fn default() -> Self {
        Params {
            h0: 0.002,
            k: 0,
            ntiles: [4, 4, 4],
            max_particles: 65536,
            rho: 1000.0,
            k_bulk: 1.0e5,
            mu: 1.0e-2,
            p_min: -1.0e4,
            gravity: [0.0, 0.0, -9.81],
            walls: true,
            respin: true,
            semi: false,
            cg_iters: 8,
            jbar_every: 1,
            jbar_alpha: 1.0,
            jd_beta: 0.2,
            jd_fill: 0.8,
            q1: true,
            material: None,
            fene: None,
            slave_floor: 0.01,
            slave_mode: 0,
            slave_grad: false, // (WIP 2026-11-17: mixed central / one-sided terms fail the momentum budget; neither restores the polymer)
            slave_grad_zero: 0,
            slave_force_local: false,
            slave_no_parent: true,
            poly_dof: true,
            adhesion: false,
            pressure: false,
            p_iters: 30,
            p_drift: 1.0,
            p_keep_sound: true,
            p_guards: false,
            p_fill: 0.0,
            p_stab: 0.2,
            slave_tree: true,
            fast_speed: 0.0,
            mom_share: true,
            mom_share_light: 0.05,
            gamma: 0.0,
            st_calib: 1.8,
            css_gate: (0.25, 0.75),
            css_grid: false,
            contact_angle: None,
            young_h: 1.5,
            young_scale: 0.893,
            young_offset: 0.07,
            wall_slip: None,
            csv0: 0.9,
            xi0: 0.8,
            gravity_zmax: None,
            rebuild_every: 8,
            gst: 131072,
            pool_blocks: 0,
            solids: false,
            sort: true,
            origin: [0.0; 3],
            kill_height: None,
            box_margin: 0.0,
            max_requests: 16384,
        }
    }
}

impl Params {
    /// (2026-11-18) B on: the sparse nodes made slaves - not with a polymer under poly_dof (a review of
    /// 429b75d: every node with mass was the polymer's there, so B and D did nothing; now plainly off by the flag)
    pub fn slaves(&self) -> bool {
        self.slave_floor > 0.0 && !(self.fene.is_some() && self.poly_dof) && !(self.semi && self.pressure && !self.p_guards)
    }

    /// (2026-11-18) D on: the light nodes' residual shared by mass - not with a polymer under poly_dof (as slaves())
    pub fn shares(&self) -> bool {
        self.semi && self.mom_share && !(self.fene.is_some() && self.poly_dof) && !(self.pressure && !self.p_guards)
    }

    /// The speed of sound the substep's length heeds (m/s): the penalty form's sqrt(K / rho); 0 with the pressure projection
    /// (no bulk term left: the step is the flow's, CFL)
    pub fn sound(&self) -> f64 {
        if self.semi && self.pressure && !self.p_keep_sound {
            0.0
        } else {
            (self.k_bulk / self.rho).sqrt()
        }
    }

    /// The wall layer's cosine for a contact angle (degrees): the reference's calibration of its particle-sampled layer
    /// (young_scale, young_offset), or the angle's own cosine with the surface tension on the grid (css_grid)
    pub fn contact_cos_of(&self, degrees: f64) -> f64 {
        if self.css_grid {
            degrees.to_radians().cos()
        } else {
            self.young_scale * (degrees.to_radians().cos() + self.young_offset)
        }
    }

    /// (diagnostics, 2026-11-18) the material's and the fresh particles' values from "key=value,..." (LIQUID_AMPM_MAT,
    /// LIQUID_HIRES_MAT): the Material's fields by name (tau_y_dyn, t_coag, ...), csv0, xi0. Returns what it took
    pub fn apply_material_text(&mut self, text: &str) -> String {
        let mut took = Vec::new();
        for part in text.split(',') {
            let mut kv = part.splitn(2, '=');
            let (Some(k), Some(v)) = (kv.next().map(str::trim), kv.next().and_then(|v| v.trim().parse::<f64>().ok())) else { continue };
            let mut ok = true;
            match k {
                "csv0" => self.csv0 = v,
                "xi0" => self.xi0 = v,
                _ => {
                    if let Some(m) = self.material.as_mut() {
                        match k {
                            "mu0" => m.mu0 = v,
                            "mu_inf" => m.mu_inf = v,
                            "cross_k" => m.cross_k = v,
                            "cross_n" => m.cross_n = v,
                            "tau_y_dyn" => m.tau_y_dyn = v,
                            "g_r" => m.g_r = v,
                            "eta_p" => m.eta_p = v,
                            "tau_y_gel" => m.tau_y_gel = v,
                            "g_gel" => m.g_gel = v,
                            "m_xi" => m.m_xi = v,
                            "j_m" => m.j_m = v,
                            "k_b" => m.k_b = v,
                            "lambda_n" => m.lambda_n = v,
                            "t_coag" => m.t_coag = v,
                            _ => ok = false,
                        }
                    } else {
                        ok = false;
                    }
                }
            }
            if ok {
                took.push(format!("{k} {v}"));
            }
        }
        took.join(", ")
    }

    pub fn contact_cos(&self) -> f64 {
        self.contact_cos_of(self.contact_angle.unwrap_or(90.0))
    }

    fn flags(&self) -> u32 {
        let mat = self.material.is_some();
        let css = self.gamma > 0.0;
        let jbar = self.semi && self.jbar_every > 0;
        let mut f = F_PIPE;
        let mut set = |c: bool, b: u32| {
            if c {
                f |= b
            }
        };
        set(self.semi, F_SEMI);
        set(mat, F_MAT);
        set(css, F_CSS);
        set(css && self.css_grid && self.semi, F_CSSG);
        set(css && self.contact_angle.is_some(), F_CONTACT);
        set(self.wall_slip.is_some(), F_WALLDRAG);
        set(self.walls, F_WALLS);
        set(self.respin, F_RESPIN);
        set(jbar, F_JBAR);
        set(jbar && self.jd_beta > 0.0, F_JD);
        set(self.semi && self.q1, F_Q1);
        set(self.gravity_zmax.is_some(), F_GZONE);
        set(self.fene.is_some(), F_FENE);
        set(self.shares(), F_MOMSHARE);
        set(self.slaves() && self.slave_grad, F_SLAVEGRAD);
        set(self.slaves() && self.slave_force_local, F_SLAVEFL);
        set(self.slaves() && self.slave_no_parent, F_SLAVENOPAR);
        set(self.adhesion, F_ADHERE);
        set(self.semi && self.pressure, F_PRESS);
        set(!self.semi || mat || css || self.fene.is_some(), F_PFORCE);
        if let Some(m) = &self.material {
            set(m.g_r > 0.0, F_GELR);
            set(m.g_gel > 0.0, F_GELN);
            set(m.lambda_n > 0.0, F_LAMN);
        }
        set(self.solids, F_SOLIDS);
        f
    }

    /// what the reference rejects in its constructor
    fn check(&self) -> Result<(), String> {
        if self.ntiles.iter().any(|n| *n <= 0 || n % (1 << self.k) != 0) {
            return Err(format!("ntiles {:?} must be multiples of 2^K = {}", self.ntiles, 1 << self.k));
        }
        if self.k < 0 || self.k > 7 {
            return Err(format!("K = {} (0..7)", self.k));
        }
        if self.gamma > 0.0 && !(self.semi && self.jbar_every == 1) {
            return Err("surface tension needs the semi-implicit integrator and jbar_every = 1".into());
        }
        if self.cg_iters > 62 {
            return Err("cg_iters over 62".into());
        }
        Ok(())
    }
}

/// The scene constants (cbuffer AmpmScene), 16-byte rows
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct SceneCb {
    geo: [f32; 4],
    hi: [f32; 4],
    ncell: [i32; 4],
    ntiles: [i32; 4],
    nb: [i32; 4],
    cap: [u32; 4],
    grav: [f32; 4],
    phys: [f32; 4],
    jbar: [f32; 4],
    mat: [[f32; 4]; 4],
    st: [f32; 4],
    wall: [f32; 4],
    flags: [u32; 4],
    meta0: [u32; 4],
    meta1: [u32; 4],
    meta2: [u32; 4],
    solid: [f32; 4],
    solid1: [u32; 4],
    sort: [u32; 4],
    world: [f32; 4],
    req: [f32; 4],
    req1: [u32; 4],
    fene: [f32; 4],
    num: [f32; 4],
    press: [f32; 4],
}

/// The per-dispatch constants (cbuffer AmpmPass)
#[derive(Clone, Copy, Default)]
struct Pass {
    dt: f32,
    do_jb: u32,
    fresh: u32,
    it: u32,
    red: u32,
    idx: u32,
    src: u32,
    n: u32,
}

impl Pass {
    fn words(&self) -> [u32; 8] {
        [self.dt.to_bits(), self.do_jb, self.fresh, self.it, self.red, self.idx, self.src, self.n]
    }
}

/// Byte offsets of the meta buffer's parts
#[derive(Clone, Copy, Debug, Default)]
struct MetaLayout {
    counters: u64,
    scalars: u64,
    gmap: u64,
    bmask: u64,
    hmask: u64,
    gbl: u64,
    hgl: u64,
    lev_tile: u64,
    tile_flat: u64,
    req_flag: u64,
    req_seed: u64,
    req_list: u64,
    keep_fine: u64,
    left: u64,
    bytes: u64,
}

/// GPU timestamps around the dispatches (enable_profile)
struct Profile {
    heap: ID3D12QueryHeap,
    readback: ID3D12Resource,
    capacity: u32,
    kernels: Vec<usize>,
    sums: Vec<(f64, u32)>,
}

pub struct Ampm {
    pub p: Params,
    prof: std::cell::RefCell<Option<Profile>>,
    pub ncell: [i32; 3],
    pub hi: [f64; 3],
    pub nb: [i32; 3],
    pub nbt: u64,
    pub n_words: u64,
    /// particle capacity (whole 64-thread groups)
    pub n_cap: u32,
    pub cap: u32,
    pub blk_cap: u32,
    flags: u32,
    meta: MetaLayout,
    root: ID3D12RootSignature,
    pso: Vec<ID3D12PipelineState>,
    pub grid: ID3D12Resource,
    /// the two particle buffers: `cur` is the particles', the other the sort's destination
    part: [ID3D12Resource; 2],
    cur: usize,
    sort_buf: ID3D12Resource,
    sort_bins: u32,
    pub meta_buf: ID3D12Resource,
    pub io: ID3D12Resource,
    pub solid: ID3D12Resource,
    /// the solids' bricks the passes read (the game's: written in the bridge's frame); None: `solid` (empty)
    solid_ext: Option<ID3D12Resource>,
    /// the render snapshot the chunk's end writes (None: io, unused)
    snap: Option<ID3D12Resource>,
    cb: ID3D12Resource,
    upload: ID3D12Resource,
    upload_ptr: *mut u8,
    upload_bytes: u64,
    upload_at: u64,
    readback: ID3D12Resource,
    readback_ptr: *const u8,
    io_bytes: u64,
    /// io's state in the command list being recorded (buffers decay to common after every execution)
    io_state: D3D12_RESOURCE_STATES,
    /// (ours, 2026-11-17) the solid bricks' age at the chunk being recorded (s): SolidPhiV moves them on by their velocity
    solid_lag: f32,
    /// (2026-11-17) substeps recorded since the last reset_uploads, and those refused past MAX_LIST_STEPS (ever)
    list_steps: u32,
    steps_refused: u32,
    /// (ours, 2026-11-14) the substep's indirect dispatches: their arguments (AmpmArgs writes them), its state in
    /// the list being recorded, the dispatch's command signature
    args: ID3D12Resource,
    args_state: D3D12_RESOURCE_STATES,
    dispatch_sig: ID3D12CommandSignature,
    /// (diagnostics, 2026-11-17) LIQUID_AMPM_DIRECT=1: every loop dispatches GST's groups as before the indirect
    /// dispatches (cad8e4b) - the game's finish with the thrusting loop blew up in that build and not always before it
    direct: bool,
    // host state (ampm.py:349-354, 101-102)
    /// the finest level of the layout (the step rule's h_min = h0 2^min_level)
    pub min_level: i32,
    pub n_host: u32,
    rebuild: bool,
    since: u32,
    pub step_i: u64,
    pub t: f64,
}

// SAFETY: D3D12 objects are free-threaded; the mapped pointers belong to the engine's own buffers
unsafe impl Send for Ampm {}

fn make_buffer(dev: &ID3D12Device5, bytes: u64, kind: D3D12_HEAP_TYPE, flags: D3D12_RESOURCE_FLAGS, state: D3D12_RESOURCE_STATES) -> Result<ID3D12Resource, String> {
    let heap = D3D12_HEAP_PROPERTIES { Type: kind, ..Default::default() };
    let desc = buffer_desc(bytes.max(256), flags);
    let mut out: Option<ID3D12Resource> = None;
    unsafe { dev.CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, None, &mut out) }.map_err(|e| format!("a buffer of {bytes} bytes: {e}"))?;
    out.ok_or_else(|| "no buffer".to_string())
}

fn uav_barrier() -> D3D12_RESOURCE_BARRIER {
    D3D12_RESOURCE_BARRIER {
        Type: D3D12_RESOURCE_BARRIER_TYPE_UAV,
        Flags: D3D12_RESOURCE_BARRIER_FLAG_NONE,
        Anonymous: D3D12_RESOURCE_BARRIER_0 { UAV: std::mem::ManuallyDrop::new(D3D12_RESOURCE_UAV_BARRIER { pResource: std::mem::ManuallyDrop::new(None) }) },
    }
}

fn transition(r: &ID3D12Resource, before: D3D12_RESOURCE_STATES, after: D3D12_RESOURCE_STATES) -> D3D12_RESOURCE_BARRIER {
    crate::system::transition(r, before, after)
}

fn root_signature(dev: &ID3D12Device5) -> Result<ID3D12RootSignature, String> {
    // [0] b0 scene, [1] b1 pass constants (8), [2] - [9] u0 - u7: grid, particles, meta, io, solids, sort, the other
    // particle buffer, the render snapshot (space 0)
    let descriptor = |kind, register| D3D12_ROOT_PARAMETER {
        ParameterType: kind,
        Anonymous: D3D12_ROOT_PARAMETER_0 { Descriptor: D3D12_ROOT_DESCRIPTOR { ShaderRegister: register, RegisterSpace: 0 } },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    };
    let mut parameters = vec![descriptor(D3D12_ROOT_PARAMETER_TYPE_CBV, 0)];
    parameters.push(D3D12_ROOT_PARAMETER {
        ParameterType: D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS,
        Anonymous: D3D12_ROOT_PARAMETER_0 { Constants: D3D12_ROOT_CONSTANTS { ShaderRegister: 1, RegisterSpace: 0, Num32BitValues: 8 } },
        ShaderVisibility: D3D12_SHADER_VISIBILITY_ALL,
    });
    for i in 0..8 {
        parameters.push(descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, i));
    }
    // [10] u8: the indirect dispatches' arguments (ours, 2026-11-14)
    parameters.push(descriptor(D3D12_ROOT_PARAMETER_TYPE_UAV, 8));
    let desc = D3D12_ROOT_SIGNATURE_DESC {
        NumParameters: parameters.len() as u32,
        pParameters: parameters.as_ptr(),
        NumStaticSamplers: 0,
        pStaticSamplers: std::ptr::null(),
        Flags: D3D12_ROOT_SIGNATURE_FLAG_NONE,
    };
    let mut blob: Option<ID3DBlob> = None;
    let mut error: Option<ID3DBlob> = None;
    let r = unsafe { D3D12SerializeRootSignature(&desc, D3D_ROOT_SIGNATURE_VERSION_1, &mut blob, Some(&mut error)) };
    let Some(blob) = blob.filter(|_| r.is_ok()) else {
        let why = error.map(|e| unsafe {
            String::from_utf8_lossy(std::slice::from_raw_parts(e.GetBufferPointer() as *const u8, e.GetBufferSize())).trim_end_matches('\0').to_string()
        });
        return Err(format!("AMPM root signature: {}", why.unwrap_or_default()));
    };
    let bytes = unsafe { std::slice::from_raw_parts(blob.GetBufferPointer() as *const u8, blob.GetBufferSize()) };
    unsafe { dev.CreateRootSignature::<ID3D12RootSignature>(0, bytes) }.map_err(|e| format!("AMPM root signature: {e}"))
}

/// The root signature and the pipelines, made once (on whatever thread) and shared by the engines made after
pub struct Pipelines {
    pub root: ID3D12RootSignature,
    pub pso: Vec<ID3D12PipelineState>,
}

pub fn make_pipelines(dev: &ID3D12Device5) -> Result<Pipelines, String> {
    let root = root_signature(dev)?;
    let pso = build_pipelines(dev, &root)?;
    Ok(Pipelines { root, pso })
}

/// The pipelines (on whatever thread: the system makes them on its pipelines' thread)
pub fn build_pipelines(dev: &ID3D12Device5, root: &ID3D12RootSignature) -> Result<Vec<ID3D12PipelineState>, String> {
    let mut out = Vec::with_capacity(k::COUNT);
    for (i, blob) in shaders::AMPM_BLOBS.iter().enumerate() {
        let desc = D3D12_COMPUTE_PIPELINE_STATE_DESC {
            // SAFETY: borrowed for the call
            pRootSignature: unsafe { std::mem::transmute_copy(root) },
            CS: D3D12_SHADER_BYTECODE { pShaderBytecode: blob.as_ptr().cast(), BytecodeLength: blob.len() },
            ..Default::default()
        };
        match unsafe { dev.CreateComputePipelineState::<ID3D12PipelineState>(&desc) } {
            Ok(p) => out.push(p),
            Err(e) => return Err(format!("AMPM pipeline {} ({}): {e}", i, shaders::AMPM_KERNELS[i])),
        }
    }
    Ok(out)
}

/// Tiles whose particles see only DOFs (ampm.py:371-390): flat iff no tile within ceil(3/4 2^e) tiles (Chebyshev,
/// edge-replicated) is coarser than the tile's level e
pub fn flat_tiles(lev: &[i32], nt: [i32; 3], kmax: i32) -> Vec<i32> {
    let (nx, ny, nz) = (nt[0] as usize, nt[1] as usize, nt[2] as usize);
    let idx = |x: usize, y: usize, z: usize| (x * ny + y) * nz + z;
    let mut flat = vec![0i32; lev.len()];
    for e in 0..=kmax {
        if !lev.iter().any(|&l| l == e) {
            continue;
        }
        let r = (0.75 * (1u32 << e) as f64).ceil() as i64;
        let mut a: Vec<i32> = lev.to_vec();
        for ax in 0..3 {
            let mut b = a.clone();
            for x in 0..nx {
                for y in 0..ny {
                    for z in 0..nz {
                        let c = [x as i64, y as i64, z as i64];
                        let n = [nx as i64, ny as i64, nz as i64];
                        let mut m = i32::MIN;
                        for d in -r..=r {
                            let mut q = c;
                            q[ax] = (c[ax] + d).clamp(0, n[ax] - 1);
                            m = m.max(a[idx(q[0] as usize, q[1] as usize, q[2] as usize)]);
                        }
                        b[idx(x, y, z)] = m;
                    }
                }
            }
            a = b;
        }
        for i in 0..lev.len() {
            if lev[i] == e && a[i] <= e {
                flat[i] = 1;
            }
        }
    }
    flat
}

impl Ampm {
    pub fn new(dev: &ID3D12Device5, p: Params) -> Result<Ampm, String> {
        let pipes = make_pipelines(dev)?;
        Self::with_pipelines(dev, p, &pipes)
    }

    pub fn with_pipelines(dev: &ID3D12Device5, p: Params, pipes: &Pipelines) -> Result<Ampm, String> {
        p.check()?;
        let ncell = [4 * p.ntiles[0], 4 * p.ntiles[1], 4 * p.ntiles[2]];
        let hi = [ncell[0] as f64 * p.h0, ncell[1] as f64 * p.h0, ncell[2] as f64 * p.h0];
        let nb = [p.ntiles[0] + 2, p.ntiles[1] + 2, p.ntiles[2] + 2];
        let nbt = nb.iter().map(|&n| n as u64).product::<u64>();
        let n_words = nbt.div_ceil(32);
        let n_cap = p.max_particles.div_ceil(64) * 64;
        let levels = (p.k + 1) as u64;
        let blk_cap = nbt.min(n_cap as u64 / 8 + 4096) as u32;
        let cap = if p.pool_blocks > 0 { p.pool_blocks } else { (levels * blk_cap as u64).min(16383) as u32 };
        let ntile_count = p.ntiles.iter().map(|&n| n as u64).product::<u64>();
        let align = |v: u64| v.div_ceil(16) * 16;
        let mut m = MetaLayout::default();
        let mut at = 0u64;
        let mut take = |bytes: u64| {
            let o = at;
            at = align(at + bytes);
            o
        };
        m.counters = take(COUNTER_WORDS * 4);
        m.scalars = take(SCALAR_WORDS * SUB * 4);
        m.gmap = take(levels * nbt * 4);
        m.bmask = take(levels * n_words * 4);
        m.hmask = take(levels * n_words * 4);
        m.gbl = take(cap as u64 * 16);
        m.hgl = take(cap as u64 * 16);
        m.lev_tile = take(ntile_count * 4);
        m.tile_flat = take(ntile_count * 4);
        m.req_flag = take(ntile_count * 4);
        m.req_seed = take(p.max_requests as u64 * 4);
        m.req_list = take(p.max_requests as u64 * 4);
        m.keep_fine = take(ntile_count * 4);
        // (2026-11-17) the liquid past the box's faces kept for the bridge's films (LiquidAmpm.hlsl C_LEFT)
        m.left = take(LEFT_CAP * 32);
        m.bytes = at;
        let uav = D3D12_RESOURCE_FLAG_ALLOW_UNORDERED_ACCESS;
        let ua = D3D12_RESOURCE_STATE_COMMON;
        // the shaders: SM 6.6 (64-bit atomics on raw buffers) with 64-bit integers
        let mut sm = D3D12_FEATURE_DATA_SHADER_MODEL { HighestShaderModel: D3D_SHADER_MODEL_6_6 };
        let sm_ok = unsafe {
            dev.CheckFeatureSupport(D3D12_FEATURE_SHADER_MODEL, (&mut sm as *mut D3D12_FEATURE_DATA_SHADER_MODEL).cast(), std::mem::size_of::<D3D12_FEATURE_DATA_SHADER_MODEL>() as u32)
        }
        .is_ok()
            && sm.HighestShaderModel.0 >= D3D_SHADER_MODEL_6_6.0;
        let mut o1 = D3D12_FEATURE_DATA_D3D12_OPTIONS1::default();
        let i64_ok = unsafe {
            dev.CheckFeatureSupport(D3D12_FEATURE_D3D12_OPTIONS1, (&mut o1 as *mut D3D12_FEATURE_DATA_D3D12_OPTIONS1).cast(), std::mem::size_of::<D3D12_FEATURE_DATA_D3D12_OPTIONS1>() as u32)
        }
        .is_ok()
            && o1.Int64ShaderOps.as_bool();
        if !sm_ok || !i64_ok {
            return Err(format!("AMPM needs shader model 6.6 with 64-bit integers (the device: model {:#x}, 64-bit integers {i64_ok})", sm.HighestShaderModel.0));
        }
        let grid = make_buffer(dev, (GRID_PLANES * 4 + FIX_PLANES * 8) * cap as u64 * 64, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?;
        let part = [
            make_buffer(dev, PART_PLANES * n_cap as u64 * 4, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?,
            make_buffer(dev, PART_PLANES * n_cap as u64 * 4, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?,
        ];
        let sort_bins = cap * 64 + 1;
        let sort_groups = sort_bins.div_ceil(1024);
        if sort_groups > 1024 {
            return Err(format!("AMPM sort: {cap} pool slots (at most 16383)"));
        }
        let sort_buf = make_buffer(dev, (sort_bins as u64 + sort_groups as u64 + 2 * n_cap as u64) * 4, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?;
        let meta_buf = make_buffer(dev, m.bytes, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?;
        // io: the particles' records, or the tile statistics (16 bytes a tile)
        let io_bytes = (n_cap as u64 * RECORD_FLOATS as u64 * 4).max(ntile_count * 24).max(1 << 16);
        let io = make_buffer(dev, io_bytes, D3D12_HEAP_TYPE_DEFAULT, uav, D3D12_RESOURCE_STATE_COMMON)?;
        // the solids' bricks when none are given: as large as a bricks' buffer, zero (an empty map: no solid). A root UAV
        // has no bounds: a small stand-in was read far past its end before the first bricks came (a page fault)
        let solid_bytes = if p.solids { (ntile_count * 4).div_ceil(16) * 16 + p.max_requests as u64 * 512 * 4 } else { 4096 };
        let solid = make_buffer(dev, solid_bytes, D3D12_HEAP_TYPE_DEFAULT, uav, ua)?;
        let cb = make_buffer(dev, 512, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ)?;
        // the indirect arguments: the three loops', 12 bytes each
        let args = make_buffer(dev, 4096, D3D12_HEAP_TYPE_DEFAULT, uav, D3D12_RESOURCE_STATE_COMMON)?;
        let dispatch_arg = D3D12_INDIRECT_ARGUMENT_DESC { Type: D3D12_INDIRECT_ARGUMENT_TYPE_DISPATCH, ..Default::default() };
        let sig_desc = D3D12_COMMAND_SIGNATURE_DESC { ByteStride: 12, NumArgumentDescs: 1, pArgumentDescs: &dispatch_arg, NodeMask: 0 };
        let mut dispatch_sig: Option<ID3D12CommandSignature> = None;
        unsafe { dev.CreateCommandSignature(&sig_desc, None::<&ID3D12RootSignature>, &mut dispatch_sig) }.map_err(|e| format!("AMPM command signature: {e}"))?;
        let dispatch_sig = dispatch_sig.ok_or_else(|| "AMPM command signature: none".to_string())?;
        let upload_bytes = io_bytes * 2;
        let upload = make_buffer(dev, upload_bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_GENERIC_READ)?;
        // the read-back: the particles' records, the counters and reduction slots, then the tile statistics (their own
        // place: one list can export and take the statistics, the relayout's data at a chunk's end)
        let readback = make_buffer(dev, readback_stats_at(io_bytes) + ntile_count * 24, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST)?;
        let mut up: *mut c_void = std::ptr::null_mut();
        unsafe { upload.Map(0, None, Some(&mut up)) }.map_err(|e| format!("AMPM upload map: {e}"))?;
        let mut rb: *mut c_void = std::ptr::null_mut();
        unsafe { readback.Map(0, None, Some(&mut rb)) }.map_err(|e| format!("AMPM readback map: {e}"))?;
        let root = pipes.root.clone();
        let pso = pipes.pso.clone();
        let flags = p.flags();
        let mut e = Ampm {
            prof: std::cell::RefCell::new(None),
            ncell,
            hi,
            nb,
            nbt,
            n_words,
            n_cap,
            cap,
            blk_cap,
            flags,
            meta: m,
            root,
            pso,
            grid,
            part,
            cur: 0,
            sort_buf,
            sort_bins,
            meta_buf,
            io,
            solid,
            solid_ext: None,
            snap: None,
            cb,
            upload,
            upload_ptr: up as *mut u8,
            upload_bytes,
            upload_at: 0,
            readback,
            readback_ptr: rb as *const u8,
            io_bytes,
            io_state: D3D12_RESOURCE_STATE_COMMON,
            solid_lag: 0.0,
            list_steps: 0,
            steps_refused: 0,
            args,
            args_state: D3D12_RESOURCE_STATE_COMMON,
            dispatch_sig,
            direct: std::env::var("LIQUID_AMPM_DIRECT").is_ok_and(|v| v == "1"),
            min_level: 0,
            n_host: 0,
            rebuild: true,
            since: 0,
            step_i: 0,
            t: 0.0,
            p,
        };
        e.write_scene();
        Ok(e)
    }

    /// GPU memory of the engine's buffers (bytes)
    pub fn bytes(&self) -> u64 {
        (GRID_PLANES * 4 + FIX_PLANES * 8) * self.cap as u64 * 64 + 2 * PART_PLANES * self.n_cap as u64 * 4 + self.meta.bytes + self.io_bytes * 4 + (self.sort_bins as u64 + 2 * self.n_cap as u64) * 4
    }

    fn write_scene(&mut self) {
        let p = &self.p;
        let f = |v: f64| v as f32;
        let mut s = SceneCb::default();
        s.geo = [f(p.h0), f(-1.5 * p.h0), f(1e-6 * p.h0), f(1.0 / p.h0)];
        s.hi = [f(self.hi[0]), f(self.hi[1]), f(self.hi[2]), 0.0];
        s.ncell = [self.ncell[0], self.ncell[1], self.ncell[2], p.k];
        s.ntiles = [p.ntiles[0], p.ntiles[1], p.ntiles[2], self.nbt as i32];
        s.nb = [self.nb[0], self.nb[1], self.nb[2], self.n_words as i32];
        s.cap = [self.cap, self.blk_cap, p.gst, self.n_cap];
        s.grav = [f(p.gravity[0]), f(p.gravity[1]), f(p.gravity[2]), f(p.gravity_zmax.unwrap_or(0.0))];
        s.phys = [f(p.k_bulk), f(p.mu), f(p.p_min), f(p.rho)];
        s.jbar = [f(p.jbar_alpha), f(p.jd_beta), f(p.jd_fill), 0.0];
        let m = p.material.unwrap_or_default();
        s.mat[0] = [f(m.mu0), f(m.mu_inf), f(m.cross_k), f(m.cross_n)];
        s.mat[1] = [f(m.tau_y_dyn), f(m.g_r), f(m.eta_p), f(m.tau_y_gel)];
        s.mat[2] = [f(m.g_gel), f(m.m_xi), f(m.j_m), f(m.k_b)];
        s.mat[3] = [f(m.lambda_n), f(p.csv0), f(p.xi0), f(m.t_coag)];
        s.st = [f(p.gamma), f(p.gamma * p.st_calib), f(p.css_gate.0), f(p.css_gate.1)];
        let cos_in = p.contact_cos();
        let slip = p.wall_slip.unwrap_or(0.0);
        s.wall = [f(cos_in), f(p.young_h), f(slip / (slip + 0.5)), 0.0];
        s.flags = [self.flags, p.cg_iters, 0, 0];
        let m = &self.meta;
        s.meta0 = [m.counters as u32, m.scalars as u32, m.gmap as u32, m.bmask as u32];
        s.meta1 = [m.hmask as u32, m.gbl as u32, m.hgl as u32, m.lev_tile as u32];
        s.meta2 = [m.tile_flat as u32, (GRID_PLANES * 4 * self.cap as u64 * 64) as u32, m.left as u32, self.left_at() as u32];
        s.solid = [f(p.h0), self.solid_lag, f(p.fast_speed * p.fast_speed), 0.0];
        // the bricks' buffer: the tile -> brick + 1 map, then the bricks (512 words each)
        let map_bytes = (p.ntiles.iter().map(|&n| n as u64).product::<u64>() * 4).div_ceil(16) * 16;
        s.solid1 = [0, map_bytes as u32, 0, 0];
        s.world = [f(p.origin[0]), f(p.origin[1]), f(p.origin[2]), f(p.kill_height.unwrap_or(-1e30))];
        // [2], [3]: LIQUID_AMPM_LEAK_Y (diagnostics): the world height the advection reports the first particle crossing
        let leak = std::env::var("LIQUID_AMPM_LEAK_Y").ok().and_then(|v| v.parse::<f32>().ok());
        s.req = [p.max_requests as f32, f(p.box_margin), leak.unwrap_or(0.0), if leak.is_some() { 1.0 } else { 0.0 }];
        s.req1 = [self.meta.req_flag as u32, self.meta.req_seed as u32, self.meta.req_list as u32, self.meta.keep_fine as u32];
        if let Some(fp) = &p.fene {
            s.fene = [f(fp.lambda), f(fp.eta_p), f(fp.l2), 0.0];
        }
        s.num = [f(p.slave_floor), p.slave_mode as f32, f(p.mom_share_light), p.slave_grad_zero as f32];
        s.press = [f(p.p_drift), f(p.p_fill), f(p.p_stab), 0.0];
        let groups = self.sort_bins.div_ceil(1024);
        s.sort = [self.sort_bins * 4, (self.sort_bins + groups) * 4, (self.sort_bins + groups + self.n_cap) * 4, self.sort_bins];
        let mut ptr: *mut c_void = std::ptr::null_mut();
        unsafe {
            if self.cb.Map(0, None, Some(&mut ptr)).is_ok() {
                std::ptr::copy_nonoverlapping((&s as *const SceneCb).cast::<u8>(), ptr.cast::<u8>(), std::mem::size_of::<SceneCb>());
                self.cb.Unmap(0, None);
            }
        }
    }

    /// After a command list with the engine's commands ran: the next one's uploads start at the buffer's beginning (the
    /// GPU is done with the last ones) and io is back in the common state
    pub fn reset_uploads(&mut self) {
        self.upload_at = 0;
        self.io_state = D3D12_RESOURCE_STATE_COMMON;
        self.args_state = D3D12_RESOURCE_STATE_COMMON;
        self.list_steps = 0;
    }

    /// (2026-11-17) substeps record_step refused so far (more than MAX_LIST_STEPS in one command list): a caller's step bound
    /// lost - an offline check fails on it
    pub fn steps_refused(&self) -> u32 {
        self.steps_refused
    }

    /// (ours, 2026-11-17) The box's origin in the world from the next command list on (the box follows the liquid: the
    /// particles' positions and the layout are moved by the caller)
    pub fn set_origin(&mut self, origin: [f64; 3]) {
        self.p.origin = origin;
        self.write_scene();
    }

    /// (ours) The solid bricks' age at the next chunk's middle (s; between command lists only, the last one done): the
    /// solid is moved on by its velocity over it (SolidPhiV)
    pub fn set_solid_lag(&mut self, lag: f32) {
        let lag = if lag.is_finite() { lag.max(0.0) } else { 0.0 };
        if (lag - self.solid_lag).abs() > 1e-5 {
            self.solid_lag = lag;
            self.write_scene();
        }
    }

    /// Threads of every grid-stride loop from now on (whole 64-thread groups; between command lists only)
    pub fn set_gst(&mut self, gst: u32) {
        let gst = gst.div_ceil(64).max(1) * 64;
        if gst != self.p.gst {
            self.p.gst = gst;
            self.write_scene();
        }
    }

    fn args_to(&mut self, list: &ID3D12GraphicsCommandList4, to: D3D12_RESOURCE_STATES) {
        if self.args_state != to {
            unsafe { list.ResourceBarrier(&[transition(&self.args, self.args_state, to)]) };
            self.args_state = to;
        }
    }

    fn io_to(&mut self, list: &ID3D12GraphicsCommandList4, to: D3D12_RESOURCE_STATES) {
        if self.io_state != to {
            unsafe { list.ResourceBarrier(&[transition(&self.io, self.io_state, to)]) };
            self.io_state = to;
        }
    }

    fn stage(&mut self, bytes: &[u8]) -> u64 {
        let at = self.upload_at.div_ceil(256) * 256;
        assert!(at + bytes.len() as u64 <= self.upload_bytes, "AMPM upload buffer full");
        unsafe { std::ptr::copy_nonoverlapping(bytes.as_ptr(), self.upload_ptr.add(at as usize), bytes.len()) };
        self.upload_at = at + bytes.len() as u64;
        at
    }

    /// Binds the root signature and the buffers (once per command list before the engine's commands)
    pub fn bind(&self, list: &ID3D12GraphicsCommandList4) {
        unsafe {
            list.SetComputeRootSignature(&self.root);
            list.SetComputeRootConstantBufferView(0, self.cb.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(2, self.grid.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(3, self.part[self.cur].GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(4, self.meta_buf.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(5, self.io.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(6, self.solid_ext.as_ref().unwrap_or(&self.solid).GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(7, self.sort_buf.GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(8, self.part[1 - self.cur].GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(9, self.snap.as_ref().unwrap_or(&self.io).GetGPUVirtualAddress());
            list.SetComputeRootUnorderedAccessView(10, self.args.GetGPUVirtualAddress());
        }
    }

    fn run(&self, list: &ID3D12GraphicsCommandList4, kernel: usize, pass: Pass, groups: u32) {
        self.dispatch(list, kernel, pass, Err(groups));
    }

    /// (ours) a substep's loop with the groups of its indirect slot (AmpmArgs wrote them; args in the
    /// indirect-argument state)
    fn run_i(&self, list: &ID3D12GraphicsCommandList4, kernel: usize, pass: Pass, slot: u32) {
        if self.direct {
            self.dispatch(list, kernel, pass, Err(self.loop_groups()));
        } else {
            self.dispatch(list, kernel, pass, Ok(slot));
        }
    }

    fn dispatch(&self, list: &ID3D12GraphicsCommandList4, kernel: usize, pass: Pass, how: Result<u32, u32>) {
        let mut prof = self.prof.borrow_mut();
        unsafe {
            list.SetPipelineState(&self.pso[kernel]);
            let w = pass.words();
            list.SetComputeRoot32BitConstants(1, 8, w.as_ptr().cast(), 0);
            let stamp = prof.as_mut().and_then(|p| {
                let i = p.kernels.len() as u32;
                if 2 * i + 2 > p.capacity {
                    return None;
                }
                p.kernels.push(kernel);
                list.EndQuery(&p.heap, D3D12_QUERY_TYPE_TIMESTAMP, 2 * i);
                Some((p.heap.clone(), 2 * i + 1))
            });
            match how {
                Err(groups) => list.Dispatch(groups.max(1), 1, 1),
                Ok(slot) => list.ExecuteIndirect(&self.dispatch_sig, 1, &self.args, u64::from(slot) * 12, None::<&ID3D12Resource>, 0),
            }
            list.ResourceBarrier(&[uav_barrier()]);
            if let Some((heap, q)) = stamp {
                list.EndQuery(&heap, D3D12_QUERY_TYPE_TIMESTAMP, q);
            }
        }
    }

    /// GPU timestamps around every dispatch from now on (at most `dispatches` per command list), summed per kernel
    pub fn enable_profile(&mut self, dev: &ID3D12Device5, dispatches: u32) -> Result<(), String> {
        let capacity = 2 * dispatches;
        let desc = D3D12_QUERY_HEAP_DESC { Type: D3D12_QUERY_HEAP_TYPE_TIMESTAMP, Count: capacity, NodeMask: 0 };
        let mut heap: Option<ID3D12QueryHeap> = None;
        unsafe { dev.CreateQueryHeap(&desc, &mut heap) }.map_err(|e| format!("AMPM query heap: {e}"))?;
        let readback = make_buffer(dev, capacity as u64 * 8, D3D12_HEAP_TYPE_READBACK, D3D12_RESOURCE_FLAG_NONE, D3D12_RESOURCE_STATE_COPY_DEST)?;
        *self.prof.borrow_mut() = Some(Profile { heap: heap.unwrap(), readback, capacity, kernels: Vec::new(), sums: vec![(0.0, 0); k::COUNT] });
        Ok(())
    }

    /// The timestamps of this command list into the profile's read-back (after the engine's last dispatch)
    pub fn record_profile(&self, list: &ID3D12GraphicsCommandList4) {
        if let Some(p) = self.prof.borrow().as_ref() {
            let n = 2 * p.kernels.len() as u32;
            if n > 0 {
                unsafe { list.ResolveQueryData(&p.heap, D3D12_QUERY_TYPE_TIMESTAMP, 0, n, &p.readback, 0) };
            }
        }
    }

    /// After the list ran: its dispatches' times into the sums (frequency: the queue's timestamp frequency)
    pub fn collect_profile(&self, frequency: u64) {
        if let Some(p) = self.prof.borrow_mut().as_mut() {
            let n = p.kernels.len();
            if n > 0 && frequency > 0 {
                let mut ptr: *mut c_void = std::ptr::null_mut();
                let range = D3D12_RANGE { Begin: 0, End: n * 16 };
                if unsafe { p.readback.Map(0, Some(&range), Some(&mut ptr)) }.is_ok() {
                    let t = unsafe { std::slice::from_raw_parts(ptr as *const u64, 2 * n) };
                    for (i, &kernel) in p.kernels.iter().enumerate() {
                        let d = t[2 * i + 1].saturating_sub(t[2 * i]) as f64 / frequency as f64;
                        p.sums[kernel].0 += d;
                        p.sums[kernel].1 += 1;
                    }
                    unsafe { p.readback.Unmap(0, None) };
                }
            }
            p.kernels.clear();
        }
    }

    /// (kernel, seconds, dispatches) summed so far, the most expensive first; cleared
    pub fn take_profile(&self) -> Vec<(&'static str, f64, u32)> {
        let mut out = Vec::new();
        if let Some(p) = self.prof.borrow_mut().as_mut() {
            for (i, s) in p.sums.iter_mut().enumerate() {
                if s.1 > 0 {
                    out.push((shaders::AMPM_KERNELS[i], s.0, s.1));
                }
                *s = (0.0, 0);
            }
        }
        out.sort_by(|a, b| b.1.partial_cmp(&a.1).unwrap());
        out
    }

    fn loop_groups(&self) -> u32 {
        self.p.gst / 64
    }

    /// io <- upload (copy), then io as a UAV for the kernel that reads it
    fn upload_to_io(&mut self, list: &ID3D12GraphicsCommandList4, bytes: &[u8]) {
        let at = self.stage(bytes);
        self.io_to(list, D3D12_RESOURCE_STATE_COPY_DEST);
        unsafe { list.CopyBufferRegion(&self.io, 0, &self.upload, at, bytes.len() as u64) };
        self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
    }

    /// words into the meta buffer at byte `at`
    fn poke(&mut self, list: &ID3D12GraphicsCommandList4, at: u64, words: &[u32]) {
        let bytes = unsafe { std::slice::from_raw_parts(words.as_ptr().cast::<u8>(), words.len() * 4) };
        self.upload_to_io(list, bytes);
        self.bind(list);
        self.run(list, k::COPY_IN, Pass { idx: at as u32, n: words.len() as u32, ..Default::default() }, self.loop_groups());
    }

    /// The counters and reduction slots to zero, the gMap empty (a fresh engine: zero-filled buffers already are; after
    /// a device reset or a reuse call this)
    pub fn record_reset(&mut self, list: &ID3D12GraphicsCommandList4) {
        let words = vec![0u32; ((self.meta.gbl - self.meta.counters) / 4) as usize];
        self.poke(list, self.meta.counters, &words);
        self.rebuild = true;
        self.n_host = 0;
    }

    /// set_layout (ampm.py:360-369): the level of every tile; tile_flat from it (or as given); the controller's keep_fine
    /// mask (the tile statistics spare the finer particles there)
    pub fn record_set_layout(&mut self, list: &ID3D12GraphicsCommandList4, lev: &[i32], flat: Option<&[i32]>) {
        self.record_set_layout_keep(list, lev, flat, None);
    }

    pub fn record_set_layout_keep(&mut self, list: &ID3D12GraphicsCommandList4, lev: &[i32], flat: Option<&[i32]>, keep_fine: Option<&[bool]>) {
        let n = self.p.ntiles.iter().map(|&n| n as usize).product::<usize>();
        assert_eq!(lev.len(), n);
        let owned;
        let flat = match flat {
            Some(f) => f,
            None => {
                owned = flat_tiles(lev, self.p.ntiles, self.p.k);
                &owned
            }
        };
        let lw: Vec<u32> = lev.iter().map(|&v| v as u32).collect();
        let fw: Vec<u32> = flat.iter().map(|&v| v as u32).collect();
        self.poke(list, self.meta.lev_tile, &lw);
        self.poke(list, self.meta.tile_flat, &fw);
        let kw: Vec<u32> = match keep_fine {
            Some(k) => k.iter().map(|&b| b as u32).collect(),
            None => vec![0; lev.len()],
        };
        self.poke(list, self.meta.keep_fine, &kw);
        self.min_level = lev.iter().copied().min().unwrap_or(0);
        self.rebuild = true;
    }

    /// tile_stats (ampm.py:580-617) into the read-back buffer, with the counters (the misplaced particles); read them
    /// with `read_tile_stats` after the list ran. The statistics have their own place in the read-back: the same list
    /// may export the particles too (the relayout's data at a chunk's end, no round trip of its own)
    /// `look`: how far ahead (s) the wall films count the liquid on its way to a solid (read_tile_walls), and the tiles the
    /// liquid reaches are marked (read_tile_reach)
    pub fn record_tile_stats(&mut self, list: &ID3D12GraphicsCommandList4, look: f32) {
        let n = self.p.ntiles.iter().map(|&n| n as u64).product::<u64>();
        self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        self.bind(list);
        let g = self.loop_groups();
        self.run(list, k::PREP, Pass::default(), 1);
        self.run(list, k::TILE_STATS_CLEAR, Pass::default(), g);
        self.run(list, k::TILE_STATS, Pass { dt: look.max(0.0), ..Default::default() }, g);
        self.io_to(list, D3D12_RESOURCE_STATE_COPY_SOURCE);
        unsafe { list.CopyBufferRegion(&self.readback, readback_stats_at(self.io_bytes), &self.io, 0, 24 * n) };
        self.record_counters(list);
    }

    /// (liquid volume, fastest particle, particles) per tile and the misplaced particles, as `record_tile_stats` left them
    pub fn read_tile_stats(&self) -> (Vec<f32>, Vec<f32>, Vec<f32>, u32) {
        let n = self.p.ntiles.iter().map(|&n| n as usize).product::<usize>();
        let scale = 9.2e12f64 / (64.0 * self.p.h0.powi(3));
        let mut fixed = vec![0i64; n];
        let mut vm = vec![0f32; n];
        let mut nt = vec![0u32; n];
        unsafe {
            let at = self.readback_ptr.add(readback_stats_at(self.io_bytes) as usize);
            std::ptr::copy_nonoverlapping(at, fixed.as_mut_ptr().cast::<u8>(), n * 8);
            std::ptr::copy_nonoverlapping(at.add(n * 8), vm.as_mut_ptr().cast::<u8>(), n * 4);
            std::ptr::copy_nonoverlapping(at.add(n * 12), nt.as_mut_ptr().cast::<u8>(), n * 4);
        }
        let (c, _) = self.read_counters();
        let v = fixed.iter().map(|&f| (f as f64 / scale) as f32).collect();
        (v, vm, nt.iter().map(|&k| k as f32).collect(), c[29])
    }

    /// (2026-11-14) the particles within a cell of a solid per tile, as `record_tile_stats` left them (the controller's wall
    /// films: a layer on a wall thinner than its cell slides off as if without friction; Controller::set_walls)
    pub fn read_tile_walls(&self) -> Vec<f32> {
        let n = self.p.ntiles.iter().map(|&n| n as usize).product::<usize>();
        let mut w = vec![0u32; n];
        unsafe {
            let at = self.readback_ptr.add(readback_stats_at(self.io_bytes) as usize);
            std::ptr::copy_nonoverlapping(at.add(n * 16), w.as_mut_ptr().cast::<u8>(), n * 4);
        }
        w.iter().map(|&k| k as f32).collect()
    }

    /// (2026-11-14) the tiles the liquid reaches within `look` of record_tile_stats: 0 none, 1 liquid to be, 2 a wall film to
    /// be (Controller::set_reach)
    pub fn read_tile_reach(&self) -> Vec<f32> {
        let n = self.p.ntiles.iter().map(|&n| n as usize).product::<usize>();
        let mut w = vec![0u32; n];
        unsafe {
            let at = self.readback_ptr.add(readback_stats_at(self.io_bytes) as usize);
            std::ptr::copy_nonoverlapping(at.add(n * 20), w.as_mut_ptr().cast::<u8>(), n * 4);
        }
        w.iter().map(|&k| k as f32).collect()
    }

    /// load_particles / add_particles: `records` (RECORD_FLOATS each) written from slot `at`; at = 0 replaces the set
    pub fn record_load(&mut self, list: &ID3D12GraphicsCommandList4, records: &[[f32; RECORD_FLOATS]], at: u32) {
        let n = records.len() as u32;
        assert!(at + n <= self.n_cap, "AMPM particle capacity exceeded: {} > {}", at + n, self.n_cap);
        if n > 0 {
            let bytes = unsafe { std::slice::from_raw_parts(records.as_ptr().cast::<u8>(), records.len() * RECORD_FLOATS * 4) };
            self.upload_to_io(list, bytes);
        } else {
            self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        }
        self.bind(list);
        self.run(list, k::LOAD, Pass { idx: at, n, ..Default::default() }, self.loop_groups());
        if at == 0 {
            self.run(list, k::DEACTIVATE, Pass::default(), self.loop_groups());
        }
        self.n_host = at + n;
        self.rebuild = true;
    }

    /// A fresh particle (add_particles, ampm.py:392-415): 8 ppc of its level lam, J = 1 + jm1
    pub fn fresh_record(&self, x: [f32; 3], v: [f32; 3], lam: i32, jm1: f32, kind: i32) -> [f32; RECORD_FLOATS] {
        let h = self.p.h0 * 2f64.powi(lam);
        let v0 = (0.5 * h).powi(3) / (1.0 + jm1 as f64);
        let mut r = [0f32; RECORD_FLOATS];
        r[0..3].copy_from_slice(&x);
        r[3..6].copy_from_slice(&v);
        r[15] = jm1;
        r[16] = v0 as f32;
        r[17] = (self.p.rho * v0) as f32;
        let d = (0.25 * h * h) as f32;
        r[18] = d;
        r[22] = d;
        r[26] = d;
        r[30] = f32::from_bits(lam as u32);
        // the polymer at rest (64 - 66: c xx yy zz)
        r[64] = 1.0;
        r[65] = 1.0;
        r[66] = 1.0;
        r[31] = f32::from_bits(kind as u32);
        let s2 = ((0.5 * h).powi(2) / 12.0) as f32;
        r[32] = s2;
        r[36] = s2;
        r[40] = s2;
        r[41] = self.p.csv0 as f32;
        r[42] = self.p.xi0 as f32;
        r
    }

    /// the operator's three passes; `all`, `hall`: the indirect slots of its node and hanging-node loops
    fn apply(&self, list: &ID3D12GraphicsCommandList4, src: u32, dt: f32, red: u32, idx: u32, all: u32, hall: u32) {
        let pass = Pass { dt, src, red, idx, ..Default::default() };
        let hang = self.p.k > 0 || self.p.slaves();
        if hang {
            self.run_i(list, k::PULL3, pass, hall);
        }
        self.run_i(list, k::CELL_OP, pass, all);
        if hang {
            self.run_i(list, k::PUSH3, pass, hall);
        }
    }

    /// (ours) the indirect arguments as the lists stand (AmpmArgs, mode: 0 particles, 1 listed blocks, 2 hanging blocks),
    /// then back to the indirect-argument state for the loops that read them
    fn record_args(&mut self, list: &ID3D12GraphicsCommandList4, mode: u32) {
        self.args_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        self.run(list, k::ARGS, Pass { idx: mode, ..Default::default() }, 1);
        self.args_to(list, D3D12_RESOURCE_STATE_INDIRECT_ARGUMENT);
    }

    /// One substep of dt (step / _substep, ampm.py:742-767 and _substep_k / _cg_iter): the rebuild when due, part 1,
    /// the PCG iterations, part 2
    pub fn record_step(&mut self, list: &ID3D12GraphicsCommandList4, dt: f32) {
        if self.list_steps >= MAX_LIST_STEPS {
            self.steps_refused = self.steps_refused.saturating_add(1);
            return;
        }
        self.list_steps += 1;
        let p = &self.p;
        let semi = p.semi;
        let jbar = semi && p.jbar_every > 0;
        let do_jb = (jbar && self.step_i > 0 && self.step_i % p.jbar_every as u64 == 0) as u32;
        let fresh = (self.rebuild || self.since >= p.rebuild_every) as u32;
        let g = self.loop_groups();
        let kmax = p.k;
        let cg = p.cg_iters;
        self.bind(list);
        if fresh == 1 {
            self.run(list, k::CLEAR_POOL, Pass::default(), g);
            self.run(list, k::CLEAR_MASKS, Pass::default(), g);
            self.run(list, k::CLEAR_COUNTERS, Pass::default(), 1);
            self.rebuild = false;
            self.since = 0;
        }
        self.since += 1;
        let pass = Pass { dt, do_jb, fresh, ..Default::default() };
        // (ours, 2026-11-14) every loop below dispatches the groups its work has (the indirect slots: A_PART, A_ALL, A_HALL
        // in LiquidAmpm.hlsl, written as the lists are made)
        let (part, all, hall) = (0u32, 1u32, 2u32);
        self.run(list, k::PREP, pass, 1);
        self.record_args(list, 0);
        self.run_i(list, k::TOUCH, pass, part);
        if fresh == 1 && self.p.sort {
            self.record_sort(list);
        }
        self.record_args(list, 1);
        if do_jb == 1 {
            self.run_i(list, k::JBAR_DEPOSIT, pass, part);
        }
        self.run_i(list, k::MASK, pass, all);
        self.record_args(list, 2);
        if jbar && do_jb == 1 {
            self.run_i(list, k::JB_NODE, pass, all);
            self.run_i(list, k::P_JBAR, pass, part);
        }
        self.run_i(list, k::P2G, pass, part);
        if kmax > 0 {
            self.run_i(list, k::PUSH, pass, hall);
        }
        // (ours, 2026-11-17) the sparse nodes made slaves (B): marked, the hanging list's arguments again, moved
        let slaves = self.p.slaves();
        if slaves {
            self.run_i(list, k::SLAVE_MARK, pass, all);
            if self.p.slave_tree {
                self.run_i(list, k::SLAVE_TREE, pass, all);
            }
            self.record_args(list, 2);
            if self.p.slave_grad {
                self.run_i(list, k::SLAVE_CLAIM, pass, hall);
                self.run_i(list, k::SLAVE_DECIDE, pass, hall);
            }
            self.run_i(list, k::SLAVE_MOVE, pass, hall);
        }
        self.run_i(list, k::GRID, pass, all);
        if semi {
            if kmax > 0 || slaves {
                self.run_i(list, k::PUSH_RHS, pass, hall);
            }
            self.run_i(list, k::FREE, pass, all);
            self.apply(list, G_X, dt, 0, 0, all, hall);
            self.run_i(list, k::R0, pass, all);
            if cg > 0 {
                self.apply(list, G_Z, dt, 1, 0, all, hall);
            }
            for it in 0..cg {
                self.run_i(list, k::PCG_NODE, Pass { dt, it, ..Default::default() }, all);
                if it + 1 < cg {
                    self.apply(list, G_Z, dt, 1, it + 1, all, hall);
                }
            }
            // (2026-11-18, A, F_PRESS) the pressure projection on the viscous solve's x (LiquidAmpm.hlsl AmpmPInit ...),
            // handed to the finish as a force; B and D off with it (slaves / shares) until the data says otherwise
            if self.p.pressure {
                let hang = self.p.k > 0 || self.p.slaves();
                if hang {
                    self.run_i(list, k::PULL3, Pass { src: G_X, ..pass }, hall);
                }
                self.run_i(list, k::P_INIT, pass, all);
                for it in 0..self.p.p_iters.min(62) {
                    self.run_i(list, k::P_SCATTER, Pass { it, idx: 0, ..pass }, all);
                    if hang {
                        self.run_i(list, k::PUSH3, pass, hall);
                    }
                    self.run_i(list, k::P_NODE, Pass { idx: 0, ..pass }, all);
                    if hang {
                        self.run_i(list, k::PULL3, Pass { src: G_PU, ..pass }, hall);
                    }
                    self.run_i(list, k::P_DIV, Pass { it, ..pass }, all);
                    self.run_i(list, k::P_UPDATE, Pass { it, ..pass }, all);
                }
                self.run_i(list, k::P_SCATTER, Pass { idx: 1, ..pass }, all);
                if hang {
                    self.run_i(list, k::PUSH3, pass, hall);
                }
                self.run_i(list, k::P_NODE, Pass { idx: 1, ..pass }, all);
            }
            self.apply(list, G_X, dt, 0, 0, all, hall);
            // (2026-11-17, D) the momentum the solve misses, shared by mass in the finish
            if self.p.shares() {
                self.run_i(list, k::MOM_SUM, pass, all);
                self.run(list, k::MOM_FIX, pass, 1);
            }
            self.run_i(list, k::FINISH, Pass { idx: self.list_steps, ..pass }, all);
        } else if kmax > 0 || slaves {
            self.run_i(list, k::PULL, pass, hall);
        }
        // (p_idx: the substep in this command list, for the first-fast diagnostics)
        self.run_i(list, k::G2P, Pass { idx: self.list_steps, ..pass }, part);
        self.step_i += 1;
        self.t += dt as f64;
    }

    /// sort_particles (after the touch pass: the lists give the keys): counting sort into the other buffer, which becomes
    /// the particles'
    fn record_sort(&mut self, list: &ID3D12GraphicsCommandList4) {
        let g = self.loop_groups();
        let groups = self.sort_bins.div_ceil(1024);
        self.run(list, k::SORT_CLEAR, Pass::default(), g);
        self.run(list, k::SORT_COUNT, Pass::default(), g);
        self.run(list, k::SCAN_LOCAL, Pass::default(), groups);
        self.run(list, k::SCAN_SUMS, Pass::default(), 1);
        self.run(list, k::SCAN_ADD, Pass::default(), groups);
        self.run(list, k::SORT_SCATTER, Pass::default(), g);
        self.cur = 1 - self.cur;
        self.bind(list);
    }

    /// The bricks the next passes read (the game's double buffer); None: no solids
    pub fn set_solid(&mut self, bricks: Option<ID3D12Resource>) {
        self.solid_ext = bricks;
    }

    /// Bytes of a solid bricks' buffer for this engine (the map, then `max_requests` bricks)
    pub fn brick_bytes(&self) -> u64 {
        let map = (self.p.ntiles.iter().map(|&n| n as u64).product::<u64>() * 4).div_ceil(16) * 16;
        map + self.p.max_requests as u64 * 512 * 4
    }

    /// Bytes of a render snapshot for this engine (header, the requests, the particles: 32 bytes each)
    pub fn snapshot_bytes(&self) -> u64 {
        self.left_at() + LEFT_CAP * 32
    }

    /// (2026-11-17) where a snapshot's leftovers start (after its particles): the liquid past the box's faces on a surface,
    /// slow, for the bridge's films - AMPM's ring as it was (32 bytes each: world position, volume, the solid's normal, the
    /// liquid's kind; the entries so far at the header's byte 48, entry i at place i % LEFT_CAP)
    pub fn left_at(&self) -> u64 {
        (256 + self.p.max_requests as u64 * 4).div_ceil(16) * 16 + self.n_cap as u64 * 32
    }

    /// The chunk's end: the tiles that want solid bricks (those the particles are in and go through within `lag` s, and
    /// those within `radius` tiles of them) and the render snapshot into `snap`
    /// `seeds`: the emitters' paths to ask bricks along (8 floats each: the nozzle in the box, -, its velocity, -)
    pub fn record_snapshot(&mut self, list: &ID3D12GraphicsCommandList4, snap: &ID3D12Resource, lag: f32, radius: u32, seeds: &[[f32; 8]]) {
        self.snap = Some(snap.clone());
        self.bind(list);
        let g = self.loop_groups();
        self.run(list, k::PREP, Pass::default(), 1);
        self.run(list, k::REQ_RESET, Pass::default(), g);
        self.run(list, k::REQ_ZERO, Pass::default(), 1);
        // every particle's own tile first (n 1), then the tiles ahead of it (n 2): the list holds where the liquid is before
        // any look-ahead, so a list that runs out (14 mL in the game, 2026-11-13) leaves out the look-ahead, never the liquid
        self.run(list, k::REQ_MARK, Pass { dt: lag, n: 1, ..Default::default() }, g);
        self.run(list, k::REQ_MARK, Pass { dt: lag, n: 2, ..Default::default() }, g);
        if !seeds.is_empty() {
            let bytes = unsafe { std::slice::from_raw_parts(seeds.as_ptr().cast::<u8>(), seeds.len() * 32) };
            self.upload_to_io(list, bytes);
            self.bind(list);
            self.run(list, k::REQ_EMIT, Pass { dt: lag, n: seeds.len() as u32, ..Default::default() }, g);
        }
        // the widest dilation: the coarsest level's 2.5 h and a tile (radius in tiles of 4 h0)
        let rmax = (2.5 * f64::from(1u32 << self.p.k) / 4.0).ceil() as u32 + 1;
        let _ = radius;
        // in rings, nearest first (a tile once): a list that runs out leaves out the farthest ring of every seed, where it
        // left out every tile of the seeds dilated last (their own too: the liquid there had no solid under it)
        for r in [1, 3].into_iter().filter(|&r| r < rmax).chain(std::iter::once(rmax)) {
            self.run(list, k::REQ_DILATE, Pass { n: r, ..Default::default() }, g);
        }
        self.run(list, k::SNAPSHOT, Pass::default(), g);
        self.run(list, k::SNAPSHOT_HEADER, Pass::default(), 1);
        self.snap = None;
        self.bind(list);
    }

    /// The particles (records) into the read-back buffer; read them with `read_export` after the list ran
    /// (ours, 2026-11-17, the polymer's unit test) every particle's conformation advanced `steps` steps of `dt` under its own C
    /// as the velocity gradient (AmpmFeneProbe); the stress of its last step with read_fene_probe after the list ran
    pub fn record_fene_probe(&mut self, list: &ID3D12GraphicsCommandList4, dt: f32, steps: u32) {
        self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        self.bind(list);
        self.run(list, k::FENE_PROBE, Pass { dt, idx: steps, ..Default::default() }, self.loop_groups());
        self.io_to(list, D3D12_RESOURCE_STATE_COPY_SOURCE);
        let bytes = u64::from(self.n_host) * 36;
        unsafe { list.CopyBufferRegion(&self.readback, 0, &self.io, 0, bytes) };
    }

    pub fn read_fene_probe(&self) -> Vec<[f32; 9]> {
        let n = self.n_host as usize;
        let mut out = vec![[0f32; 9]; n];
        unsafe { std::ptr::copy_nonoverlapping(self.readback_ptr, out.as_mut_ptr().cast::<u8>(), n * 36) };
        out
    }

    pub fn record_export(&mut self, list: &ID3D12GraphicsCommandList4) {
        self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        self.bind(list);
        self.run(list, k::EXPORT, Pass::default(), self.loop_groups());
        let bytes = self.n_host as u64 * RECORD_FLOATS as u64 * 4;
        self.io_to(list, D3D12_RESOURCE_STATE_COPY_SOURCE);
        if bytes > 0 {
            unsafe { list.CopyBufferRegion(&self.readback, 0, &self.io, 0, bytes) };
        }
    }

    pub fn read_export(&self) -> Vec<[f32; RECORD_FLOATS]> {
        let n = self.n_host as usize;
        let mut out = vec![[0f32; RECORD_FLOATS]; n];
        unsafe { std::ptr::copy_nonoverlapping(self.readback_ptr, out.as_mut_ptr().cast::<u8>(), n * RECORD_FLOATS * 4) };
        out
    }

    /// The counters and the reduction slots into the read-back buffer (after the particles' records, if exported in
    /// the same list); `read_counters` after the list ran
    pub fn record_counters(&mut self, list: &ID3D12GraphicsCommandList4) {
        let words = (COUNTER_WORDS + SCALAR_WORDS * SUB) as u32;
        self.io_to(list, D3D12_RESOURCE_STATE_UNORDERED_ACCESS);
        self.bind(list);
        self.run(list, k::COPY_OUT, Pass { idx: self.meta.counters as u32, n: words, ..Default::default() }, self.loop_groups());
        let at = self.readback_counters_at();
        self.io_to(list, D3D12_RESOURCE_STATE_COPY_SOURCE);
        unsafe { list.CopyBufferRegion(&self.readback, at, &self.io, 0, words as u64 * 4) };
    }

    /// past the particles' records (the read-back buffer has 4 KiB more than io)
    fn readback_counters_at(&self) -> u64 {
        self.io_bytes
    }

    /// (counters, scalars) as last copied by `record_counters`
    pub fn read_counters(&self) -> (Vec<u32>, Vec<f32>) {
        let at = self.readback_counters_at() as usize;
        let mut c = vec![0u32; COUNTER_WORDS as usize];
        let mut slots = vec![0f32; (SCALAR_WORDS * SUB) as usize];
        unsafe {
            std::ptr::copy_nonoverlapping(self.readback_ptr.add(at), c.as_mut_ptr().cast::<u8>(), c.len() * 4);
            std::ptr::copy_nonoverlapping(self.readback_ptr.add(at + c.len() * 4), slots.as_mut_ptr().cast::<u8>(), slots.len() * 4);
        }
        // the reduced scalars: the sum of their slots
        let s = slots.chunks_exact(SUB as usize).map(|c| c.iter().sum()).collect();
        (c, s)
    }

    /// max_speed (ampm.py:619-623): clear the slot, the reduction; read with `read_counters` (index C_VMAX, |v|^2)
    pub fn record_max_speed(&mut self, list: &ID3D12GraphicsCommandList4) {
        self.poke(list, self.meta.counters + C_VMAX as u64 * 4, &[0]);
        self.poke(list, self.meta.counters + C_FENE_C2 as u64 * 4, &[0]);
        self.bind(list);
        self.run(list, k::PREP, Pass::default(), 1);
        self.run(list, k::MAX_SPEED, Pass::default(), self.loop_groups());
    }

    pub fn vmax_from(counters: &[u32]) -> f32 {
        f32::from_bits(counters[C_VMAX as usize]).max(0.0).sqrt()
    }

    /// (ours, 2026-11-17) the polymer's fastest tangent wave (m/s; LiquidAmpm.hlsl FeneWave2), as record_max_speed left it:
    /// the step rule takes the larger of it and the fastest particle (0 without the polymer)
    pub fn polymer_wave_from(counters: &[u32]) -> f32 {
        let w = f32::from_bits(counters[C_FENE_C2 as usize]);
        if w.is_finite() { w.max(0.0).sqrt() } else { f32::INFINITY }
    }

    pub fn wall_impulse_from(scalars: &[f32]) -> [f32; 3] {
        [scalars[S_WALL as usize], scalars[S_WALL as usize + 1], scalars[S_WALL as usize + 2]]
    }

    pub fn listed_from(counters: &[u32]) -> u32 {
        counters[C_NALL as usize]
    }
}
